using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NativeProfiler
{
    /// <summary>
    /// Reads a kernel .etl (as recorded by WPR with SampledProfile stacks, image loads and thread rundown) through
    /// the ETW consumer API (OpenTrace/ProcessTrace), keeping the stacks of a single process. Thread-safe (no Unity API).
    /// Output frames are raw addresses mapped to images: symbolication happens afterwards (<see cref="DbgHelpSymbolicator"/>
    /// for images, <see cref="Symbolicator"/> for Mono JIT code).
    /// </summary>
    internal sealed class EtwParser
    {
        // Classic kernel event classes (MOF).
        static readonly Guid k_PerfInfo = new Guid("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc");
        static readonly Guid k_StackWalk = new Guid("def2fe46-7bd6-4b80-bd94-f57fe20d0ce3");
        static readonly Guid k_Image = new Guid("2cb15d1d-5fc1-11d2-abe1-00a0c911f518");
        static readonly Guid k_Thread = new Guid("3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c");
        // Manifest provider Microsoft-Windows-DXGI: Present_Start marks a frame for D3D11/12 apps (what PresentMon uses).
        static readonly Guid k_Dxgi = new Guid("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");
        const ushort k_DxgiPresentStart = 42;

        const byte k_OpSampledProfile = 46, k_OpCollectionStart = 73, k_OpCollectionEnd = 74;
        const byte k_OpStack = 32;
        const byte k_OpImageLoad = 10, k_OpImageDcStart = 3, k_OpImageDcEnd = 4;
        const byte k_OpThreadStart = 1, k_OpThreadDcStart = 3, k_OpThreadDcEnd = 4, k_OpThreadSetName = 72;

        const ushort k_Flag32BitHeader = 0x20;
        const ulong k_KernelSpaceStart = 0xFFFF800000000000UL;

        /// <summary>One sampled stack, split into the kernel part and the (possibly deferred) user part.</summary>
        struct PendingSample
        {
            public long TimeStamp;  // FILETIME
            public uint Tid;
            public int KernelStack; // index into m_Stacks, -1 if none
            public int UserStack;
        }

        sealed class ThreadState
        {
            public uint Tid;
            public string Name;
            public int Order; // creation order as seen in the trace (rundown lists the main thread first)
        }

        readonly uint m_FilterPid;
        readonly bool m_CountOnly;
        readonly Dictionary<uint, int> m_SamplesPerPid = new Dictionary<uint, int>();

        readonly List<PendingSample> m_Samples = new List<PendingSample>(1 << 16);
        readonly Dictionary<(ulong, uint), int> m_SampleByKey = new Dictionary<(ulong, uint), int>();
        readonly List<ulong[]> m_Stacks = new List<ulong[]>();
        readonly Dictionary<ulong[], int> m_StackLookup = new Dictionary<ulong[], int>(new StackComparer());
        readonly Dictionary<uint, ThreadState> m_Threads = new Dictionary<uint, ThreadState>();
        readonly List<ModuleInfo> m_Modules = new List<ModuleInfo>();
        readonly Dictionary<(ulong, uint), int> m_ModuleByBase = new Dictionary<(ulong, uint), int>();
        string m_ProcessImage;
        long m_IntervalHns = 10000; // 1ms, the kernel default
        readonly List<long> m_Presents = new List<long>(); // FILETIME of the target's DXGI Present_Start events
        // Stack events carry the raw QPC of their sample next to the header's converted FILETIME: one pair anchors
        // QueryPerformanceCounter values recorded elsewhere (the Editor's frame markers) onto the trace timeline.
        long m_QpcFrequency, m_AnchorQpc, m_AnchorFileTime;
        ulong[] m_Buffer = new ulong[256];
        long[] m_LongBuffer = new long[256];

        EtwParser(uint pid, bool countOnly)
        {
            m_FilterPid = pid;
            m_CountOnly = countOnly;
        }

        /// <summary>Process with the most sampled stacks (used when importing a trace with no known target).</summary>
        public static uint FindBusiestProcess(string etlPath, out string error)
        {
            var parser = new EtwParser(0, true);
            error = parser.Run(etlPath);
            uint best = 0;
            var bestCount = 0;
            foreach (var kv in parser.m_SamplesPerPid)
            {
                if (kv.Key <= 4 || kv.Value <= bestCount) // 0 = Idle, 4 = System
                    continue;
                best = kv.Key;
                bestCount = kv.Value;
            }
            return best;
        }

        public static ProfileData Parse(string etlPath, uint pid, string targetName)
        {
            var parser = new EtwParser(pid, false);
            var error = parser.Run(etlPath);
            if (error != null)
                throw new IOException(error);
            return parser.Build(pid, targetName);
        }

        // -----------------------------------------------------------------------------------------------
        // ETW consumer

        string Run(string etlPath)
        {
            var logFile = Marshal.AllocHGlobal(Native.LogFileSize);
            var fileName = Marshal.StringToHGlobalUni(etlPath);
            Native.EventRecordCallback callback = OnEvent;
            try
            {
                for (var i = 0; i < Native.LogFileSize; i += 8)
                    Marshal.WriteInt64(logFile, i, 0);
                Marshal.WriteIntPtr(logFile, Native.OffLogFileName, fileName);
                Marshal.WriteInt32(logFile, Native.OffProcessTraceMode, Native.ProcessTraceModeEventRecord);
                Marshal.WriteIntPtr(logFile, Native.OffEventRecordCallback, Marshal.GetFunctionPointerForDelegate(callback));

                var handle = Native.OpenTraceW(logFile);
                if (handle == Native.InvalidTraceHandle)
                    return $"OpenTrace failed for {etlPath} (Win32 error {Marshal.GetLastWin32Error()}).";
                m_QpcFrequency = Marshal.ReadInt64(logFile, Native.OffPerfFreq);
                try
                {
                    var status = Native.ProcessTrace(new[] { handle }, 1, IntPtr.Zero, IntPtr.Zero);
                    if (status != 0)
                        return $"ProcessTrace failed (Win32 error {status}).";
                }
                finally
                {
                    Native.CloseTrace(handle);
                }
                return null;
            }
            finally
            {
                GC.KeepAlive(callback);
                Marshal.FreeHGlobal(fileName);
                Marshal.FreeHGlobal(logFile);
            }
        }

        void OnEvent(IntPtr record)
        {
            try
            {
                var flags = (ushort)Marshal.ReadInt16(record, Native.OffFlags);
                if ((flags & k_Flag32BitHeader) != 0)
                    return; // 32-bit traces are not supported
                var opcode = Marshal.ReadByte(record, Native.OffOpcode);
                var provider = ReadGuid(record, Native.OffProviderId);
                var data = Marshal.ReadIntPtr(record, Native.OffUserData);
                var length = (ushort)Marshal.ReadInt16(record, Native.OffUserDataLength);
                if (data == IntPtr.Zero)
                    return;

                if (provider == k_StackWalk && opcode == k_OpStack)
                    OnStack(record, data, length);
                else if (m_CountOnly)
                    return;
                else if (provider == k_Dxgi)
                {
                    if ((ushort)Marshal.ReadInt16(record, Native.OffEventId) == k_DxgiPresentStart
                        && (uint)Marshal.ReadInt32(record, Native.OffProcessId) == m_FilterPid)
                        m_Presents.Add(Marshal.ReadInt64(record, Native.OffTimeStamp));
                }
                else if (provider == k_Image && (opcode == k_OpImageLoad || opcode == k_OpImageDcStart || opcode == k_OpImageDcEnd))
                    OnImage(data, length);
                else if (provider == k_Thread && (opcode == k_OpThreadStart || opcode == k_OpThreadDcStart || opcode == k_OpThreadDcEnd))
                    OnThread(data, length, Marshal.ReadByte(record, Native.OffVersion));
                else if (provider == k_Thread && opcode == k_OpThreadSetName)
                    OnThreadName(data, length);
                else if (provider == k_PerfInfo && (opcode == k_OpCollectionStart || opcode == k_OpCollectionEnd) && length >= 8)
                {
                    // ProfileSource (0 = timer), NewInterval, OldInterval in 100ns units.
                    if (Marshal.ReadInt32(data, 0) == 0 && Marshal.ReadInt32(data, 4) > 0)
                        m_IntervalHns = Marshal.ReadInt32(data, 4);
                }
            }
            catch
            {
                // Never let an exception unwind through ProcessTrace's native frames.
            }
        }

        static Guid ReadGuid(IntPtr p, int offset)
        {
            var bytes = new byte[16];
            Marshal.Copy(p + offset, bytes, 0, 16);
            return new Guid(bytes);
        }

        void OnStack(IntPtr record, IntPtr data, int length)
        {
            // EventTimeStamp (u64, raw), StackProcess (u32), StackThread (u32), Stack[N] (pointers)
            if (length < 24)
                return;
            var pid = (uint)Marshal.ReadInt32(data, 8);
            if (m_CountOnly)
            {
                m_SamplesPerPid.TryGetValue(pid, out var c);
                m_SamplesPerPid[pid] = c + 1;
                return;
            }
            if (pid != m_FilterPid)
                return;

            var rawTs = (ulong)Marshal.ReadInt64(data, 0);
            var tid = (uint)Marshal.ReadInt32(data, 12);
            var count = (length - 16) / 8;
            if (count <= 0)
                return;
            if (m_LongBuffer.Length < count)
                m_LongBuffer = new long[count * 2];
            Marshal.Copy(data + 16, m_LongBuffer, 0, count);
            var stack = new ulong[count];
            for (var i = 0; i < count; i++)
                stack[i] = (ulong)m_LongBuffer[i];
            var stackIndex = Intern(stack);
            var isKernel = stack[0] >= k_KernelSpaceStart;

            // The user part of a sample taken in kernel mode is delivered later, keyed by the same raw timestamp.
            if (m_SampleByKey.TryGetValue((rawTs, tid), out var existing))
            {
                var s = m_Samples[existing];
                if (isKernel && s.KernelStack < 0)
                    s.KernelStack = stackIndex;
                else if (!isKernel && s.UserStack < 0)
                    s.UserStack = stackIndex;
                m_Samples[existing] = s;
                return;
            }

            var timeStamp = Marshal.ReadInt64(record, Native.OffTimeStamp);
            if (m_AnchorQpc == 0)
            {
                m_AnchorQpc = (long)rawTs;
                m_AnchorFileTime = timeStamp;
            }
            m_SampleByKey[(rawTs, tid)] = m_Samples.Count;
            m_Samples.Add(new PendingSample
            {
                TimeStamp = timeStamp,
                Tid = tid,
                KernelStack = isKernel ? stackIndex : -1,
                UserStack = isKernel ? -1 : stackIndex,
            });
            if (!m_Threads.ContainsKey(tid))
                m_Threads[tid] = new ThreadState { Tid = tid, Order = int.MaxValue };
        }

        int Intern(ulong[] stack)
        {
            if (m_StackLookup.TryGetValue(stack, out var index))
                return index;
            index = m_Stacks.Count;
            m_Stacks.Add(stack);
            m_StackLookup.Add(stack, index);
            return index;
        }

        void OnImage(IntPtr data, int length)
        {
            // ImageBase, ImageSize (pointers), ProcessId, CheckSum, TimeDateStamp, Reserved0 (u32),
            // DefaultBase (pointer), Reserved1-4 (u32), FileName (wide string)
            if (length < 58)
                return;
            var pid = (uint)Marshal.ReadInt32(data, 16);
            if (pid != m_FilterPid && pid != 0)
                return;
            var imageBase = (ulong)Marshal.ReadInt64(data, 0);
            if (m_ModuleByBase.ContainsKey((imageBase, pid)))
                return;
            var size = (ulong)Marshal.ReadInt64(data, 8);
            var fileName = ReadString(data, 56, length);
            var path = DevicePaths.ToDosPath(fileName);
            var module = new ModuleInfo
            {
                Base = imageBase,
                Size = size,
                Path = path,
                Name = Path.GetFileName(path),
                IsKernel = imageBase >= k_KernelSpaceStart,
            };
            m_ModuleByBase[(imageBase, pid)] = m_Modules.Count;
            m_Modules.Add(module);
            if (pid == m_FilterPid && m_ProcessImage == null && module.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                m_ProcessImage = module.Name;
        }

        void OnThread(IntPtr data, int length, byte version)
        {
            if (length < 8)
                return;
            var pid = (uint)Marshal.ReadInt32(data, 0);
            if (pid != m_FilterPid)
                return;
            var tid = (uint)Marshal.ReadInt32(data, 4);
            if (!m_Threads.TryGetValue(tid, out var t))
                m_Threads[tid] = t = new ThreadState { Tid = tid, Order = int.MaxValue };
            if (t.Order == int.MaxValue)
                t.Order = m_ThreadOrder++;
            // Thread V4 (Windows 10+) appends the thread name after 72 bytes of fixed fields.
            if (version >= 4 && length > 74)
            {
                var name = ReadString(data, 72, length);
                if (!string.IsNullOrEmpty(name))
                    t.Name = name;
            }
        }

        int m_ThreadOrder;

        void OnThreadName(IntPtr data, int length)
        {
            if (length < 10)
                return;
            var pid = (uint)Marshal.ReadInt32(data, 0);
            if (pid != m_FilterPid)
                return;
            var tid = (uint)Marshal.ReadInt32(data, 4);
            if (!m_Threads.TryGetValue(tid, out var t))
                m_Threads[tid] = t = new ThreadState { Tid = tid, Order = int.MaxValue };
            var name = ReadString(data, 8, length);
            if (!string.IsNullOrEmpty(name))
                t.Name = name;
        }

        static string ReadString(IntPtr data, int offset, int length)
        {
            var chars = (length - offset) / 2;
            if (chars <= 0)
                return string.Empty;
            var buffer = new char[chars];
            Marshal.Copy(data + offset, buffer, 0, chars);
            var end = Array.IndexOf(buffer, '\0');
            return new string(buffer, 0, end < 0 ? chars : end);
        }

        // -----------------------------------------------------------------------------------------------
        // Build ProfileData

        ProfileData Build(uint pid, string targetName)
        {
            var data = new ProfileData
            {
                TargetPid = (int)pid,
                TargetName = !string.IsNullOrEmpty(targetName) ? targetName : m_ProcessImage ?? $"pid {pid}",
                Recorder = "Windows ETW (WPR kernel sampled profile with stack walks)",
            };
            data.Modules.AddRange(m_Modules);
            var modules = new List<ModuleInfo>(m_Modules);
            modules.Sort((a, b) => a.Base.CompareTo(b.Base));
            var moduleIndex = new Dictionary<ModuleInfo, int>();
            for (var i = 0; i < data.Modules.Count; i++)
                moduleIndex[data.Modules[i]] = i;

            // Threads: names from the trace, the main thread is the first one in the process' thread list.
            var threads = new List<ThreadState>(m_Threads.Values);
            threads.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Tid.CompareTo(b.Tid));
            var liveNames = ThreadNames.Query(pid);
            var threadIndex = new Dictionary<uint, int>();
            for (var i = 0; i < threads.Count; i++)
            {
                var t = threads[i];
                if (string.IsNullOrEmpty(t.Name) && liveNames.TryGetValue(t.Tid, out var live))
                    t.Name = live;
                var isMain = i == 0 && t.Order != int.MaxValue;
                var name = isMain ? $"Main Thread {t.Tid}" : string.IsNullOrEmpty(t.Name) ? $"Thread {t.Tid}" : $"{t.Name} {t.Tid}";
                threadIndex[t.Tid] = data.Threads.Count;
                data.Threads.Add(new ThreadInfo { Name = name, Tid = t.Tid });
            }

            // Frames: one per lookup address. Return addresses point after the call: use addr-1 so the
            // lookup lands inside the calling function (the leaf is the sampled IP itself).
            var frameByAddress = new Dictionary<ulong, int>();
            int FrameFor(ulong address, bool leaf)
            {
                var lookup = leaf || address == 0 ? address : address - 1;
                if (frameByAddress.TryGetValue(lookup, out var index))
                    return index;
                var module = FindModule(modules, lookup);
                var frame = new RawFrame
                {
                    Address = lookup,
                    Name = "0x" + lookup.ToString("x"),
                    Module = module?.Name,
                    ModulePath = module?.Path,
                    ModuleIndex = module != null ? moduleIndex[module] : -1,
                    IsJitCandidate = module == null && lookup < k_KernelSpaceStart && lookup != 0,
                };
                if (module == null && !frame.IsJitCandidate)
                    frame.FunctionId = data.InternFunction(frame.Name, lookup >= k_KernelSpaceStart ? "kernel" : null, FunctionKind.Unknown);
                index = data.Frames.Count;
                data.Frames.Add(frame);
                frameByAddress.Add(lookup, index);
                return index;
            }

            var frameStacks = new Dictionary<(int, int), int[]>();
            long origin = 0;
            if (m_Samples.Count > 0)
                origin = m_Samples[0].TimeStamp;
            var weightNs = m_IntervalHns * 100;
            var scratch = new List<int>(128);
            foreach (var s in m_Samples)
            {
                if (!frameStacks.TryGetValue((s.KernelStack, s.UserStack), out var frames))
                {
                    scratch.Clear();
                    if (s.KernelStack >= 0)
                        foreach (var a in m_Stacks[s.KernelStack])
                            scratch.Add(FrameFor(a, scratch.Count == 0));
                    if (s.UserStack >= 0)
                        foreach (var a in m_Stacks[s.UserStack])
                            scratch.Add(FrameFor(a, scratch.Count == 0));
                    frames = scratch.ToArray();
                    frameStacks[(s.KernelStack, s.UserStack)] = frames;
                }
                if (frames.Length == 0)
                    continue;
                data.Samples.Add(new Sample
                {
                    Thread = threadIndex[s.Tid],
                    TimeNs = (s.TimeStamp - origin) * 100,
                    WeightNs = weightNs,
                    Frames = frames,
                });
            }

            if (m_Samples.Count > 0)
            {
                data.StartUtc = DateTime.FromFileTimeUtc(origin);
                data.DurationSeconds = (m_Samples[m_Samples.Count - 1].TimeStamp - origin) / 1e7;
                data.QpcFrequency = m_QpcFrequency;
                data.QpcAnchor = m_AnchorQpc;
                data.QpcAnchorTimeNs = (m_AnchorFileTime - origin) * 100;
                if (m_Presents.Count >= 2)
                {
                    m_Presents.Sort();
                    foreach (var ft in m_Presents)
                        data.FrameStartsNs.Add((ft - origin) * 100);
                    data.FrameSource = "DXGI Present";
                }
            }
            foreach (var s in data.Samples)
                data.Threads[s.Thread].TotalWeightNs += s.WeightNs;
            return data;
        }

        static ModuleInfo FindModule(List<ModuleInfo> sorted, ulong address)
        {
            int lo = 0, hi = sorted.Count - 1, found = -1;
            while (lo <= hi)
            {
                var mid = (lo + hi) >> 1;
                if (sorted[mid].Base <= address)
                {
                    found = mid;
                    lo = mid + 1;
                }
                else
                    hi = mid - 1;
            }
            // Walk back over overlapping entries (same range loaded twice, kernel + user collisions...).
            for (var i = found; i >= 0 && i > found - 4; i--)
                if (address >= sorted[i].Base && address < sorted[i].Base + sorted[i].Size)
                    return sorted[i];
            return null;
        }

        sealed class StackComparer : IEqualityComparer<ulong[]>
        {
            public bool Equals(ulong[] a, ulong[] b)
            {
                if (a.Length != b.Length)
                    return false;
                for (var i = 0; i < a.Length; i++)
                    if (a[i] != b[i])
                        return false;
                return true;
            }

            public int GetHashCode(ulong[] a)
            {
                unchecked
                {
                    var h = (ulong)a.Length * 0x9E3779B97F4A7C15UL;
                    foreach (var v in a)
                        h = (h ^ v) * 0x100000001B3UL;
                    return (int)(h ^ (h >> 32));
                }
            }
        }

        // -----------------------------------------------------------------------------------------------
        // Interop

        static class Native
        {
            // EVENT_TRACE_LOGFILEW (x64)
            public const int LogFileSize = 448;
            public const int OffLogFileName = 0;
            public const int OffProcessTraceMode = 28;
            public const int OffEventRecordCallback = 424;
            public const int ProcessTraceModeEventRecord = 0x10000000;

            // EVENT_RECORD (x64)
            public const int OffPerfFreq = 120 + 256; // LogfileHeader.PerfFreq

            public const int OffFlags = 4;
            public const int OffProcessId = 12;
            public const int OffTimeStamp = 16;
            public const int OffEventId = 40;
            public const int OffProviderId = 24;
            public const int OffVersion = 42;
            public const int OffOpcode = 45;
            public const int OffUserDataLength = 86;
            public const int OffUserData = 96;

            public const ulong InvalidTraceHandle = ulong.MaxValue;

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            public delegate void EventRecordCallback(IntPtr eventRecord);

            [DllImport("advapi32.dll", SetLastError = true)]
            public static extern ulong OpenTraceW(IntPtr logFile);

            [DllImport("advapi32.dll")]
            public static extern int ProcessTrace(ulong[] handles, int count, IntPtr startTime, IntPtr endTime);

            [DllImport("advapi32.dll")]
            public static extern int CloseTrace(ulong handle);
        }
    }

    /// <summary>Converts NT device paths found in kernel events ("\Device\HarddiskVolume3\...") to DOS paths.</summary>
    internal static class DevicePaths
    {
        static List<(string device, string drive)> s_Map;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern int QueryDosDeviceW(string deviceName, StringBuilder targetPath, int max);

        public static string ToDosPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path.Substring(12));
            if (path.StartsWith(@"\??\", StringComparison.Ordinal))
                return path.Substring(4);
            if (!path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
                return path;

            if (s_Map == null)
            {
                var map = new List<(string, string)>();
                var sb = new StringBuilder(1024);
                for (var c = 'A'; c <= 'Z'; c++)
                {
                    var drive = c + ":";
                    if (QueryDosDeviceW(drive, sb, sb.Capacity) > 0)
                        map.Add((sb.ToString(), drive));
                }
                s_Map = map;
            }
            foreach (var (device, drive) in s_Map)
            {
                if (path.Length > device.Length && path[device.Length] == '\\' && path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
                    return drive + path.Substring(device.Length);
            }
            return path;
        }
    }

    /// <summary>Thread descriptions (SetThreadDescription) of a live process, as a fallback when the trace has no names.</summary>
    internal static class ThreadNames
    {
        const uint TH32CS_SNAPTHREAD = 0x4;
        const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;

        [StructLayout(LayoutKind.Sequential)]
        struct THREADENTRY32
        {
            public uint dwSize, cntUsage, th32ThreadID, th32OwnerProcessID;
            public int tpBasePri, tpDeltaPri;
            public uint dwFlags;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll")] static extern bool Thread32First(IntPtr snapshot, ref THREADENTRY32 entry);
        [DllImport("kernel32.dll")] static extern bool Thread32Next(IntPtr snapshot, ref THREADENTRY32 entry);
        [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] static extern int GetThreadDescription(IntPtr thread, out IntPtr description);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

        public static Dictionary<uint, string> Query(uint pid)
        {
            var result = new Dictionary<uint, string>();
            try
            {
                var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
                if (snapshot == new IntPtr(-1))
                    return result;
                try
                {
                    var entry = new THREADENTRY32 { dwSize = (uint)Marshal.SizeOf<THREADENTRY32>() };
                    for (var ok = Thread32First(snapshot, ref entry); ok; ok = Thread32Next(snapshot, ref entry))
                    {
                        if (entry.th32OwnerProcessID != pid)
                            continue;
                        var handle = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, false, entry.th32ThreadID);
                        if (handle == IntPtr.Zero)
                            continue;
                        if (GetThreadDescription(handle, out var text) >= 0 && text != IntPtr.Zero)
                        {
                            var name = Marshal.PtrToStringUni(text);
                            if (!string.IsNullOrEmpty(name))
                                result[entry.th32ThreadID] = name;
                            LocalFree(text);
                        }
                        CloseHandle(handle);
                    }
                }
                finally
                {
                    CloseHandle(snapshot);
                }
            }
            catch (EntryPointNotFoundException)
            {
                // GetThreadDescription needs Windows 10 1607+.
            }
            return result;
        }
    }
}
