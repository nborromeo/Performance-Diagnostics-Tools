using System;
using System.Collections.Generic;

namespace NativeProfiler
{
    internal enum FunctionKind
    {
        Native,
        Managed,
        Unknown,   // unsymbolicated address (JIT code we couldn't resolve, stripped binaries...)
        Synthetic, // thread roots, "[native only]" buckets, etc.
    }

    internal sealed class FunctionInfo
    {
        public string Name;
        public string Module;
        public FunctionKind Kind;
    }

    /// <summary>One unique frame (address) as reported by the recorder (xctrace or ETW).</summary>
    internal sealed class RawFrame
    {
        public ulong Address;
        public string Name;
        public string Module;
        public string ModulePath;
        /// <summary>No owning binary and no symbol: most likely Mono JIT code.</summary>
        public bool IsJitCandidate;
        /// <summary>ETW only: index into <see cref="ProfileData.Modules"/> of the image owning this address, -1 if none.</summary>
        public int ModuleIndex = -1;
        /// <summary>Function this frame maps to (set by the parser for native frames, by symbolication for JIT ones).</summary>
        public int FunctionId = -1;
    }

    internal sealed class ThreadInfo
    {
        public string Name;
        public long Tid;
        public long TotalWeightNs;
        public bool IsMain => Name != null && Name.StartsWith("Main Thread", StringComparison.Ordinal);
    }

    /// <summary>ETW only: an image mapped in the target process (or the kernel), used to symbolicate raw addresses.</summary>
    internal sealed class ModuleInfo
    {
        public string Name;   // file name, e.g. "Unity.exe"
        public string Path;   // DOS path on disk
        public ulong Base;
        public ulong Size;
        public bool IsKernel;
    }

    internal struct Sample
    {
        public int Thread;
        public long TimeNs;    // relative to trace start
        public long WeightNs;
        public int[] Frames;   // RawFrame indices, leaf first (same order as xctrace)
        public bool Stale;     // captured before the current scripting domain was loaded
    }

    internal sealed class ProfileData
    {
        public string CaptureDirectory;
        public string TracePath;
        public int TargetPid;
        public string TargetName;
        public DateTime StartUtc;
        public double DurationSeconds;
        /// <summary>Human readable description of the recorder, used in reports.</summary>
        public string Recorder = "Apple's xctrace (Instruments Time Profiler)";

        public readonly List<FunctionInfo> Functions = new List<FunctionInfo>();
        public readonly List<RawFrame> Frames = new List<RawFrame>();
        public readonly List<ThreadInfo> Threads = new List<ThreadInfo>();
        public readonly List<Sample> Samples = new List<Sample>();
        public readonly List<ModuleInfo> Modules = new List<ModuleInfo>();

        public int JitFramesTotal;
        public int JitFramesResolved;
        public string SymbolicationNote;

        /// <summary>
        /// Frame start times (ns, same origin as samples), sorted. Frame i spans [FrameStartsNs[i], FrameStartsNs[i + 1]),
        /// so there are Count - 1 complete frames. Empty when the capture has no frame boundaries.
        /// </summary>
        public readonly List<long> FrameStartsNs = new List<long>();
        /// <summary>Where frame boundaries came from ("Editor ticks", "DXGI Present"...), null if none.</summary>
        public string FrameSource;
        public int FrameCount => Math.Max(0, FrameStartsNs.Count - 1);

        /// <summary>ETW only: maps QueryPerformanceCounter values onto the sample timeline (0 frequency = unavailable).</summary>
        public long QpcFrequency, QpcAnchor, QpcAnchorTimeNs;

        public long QpcToTimeNs(long qpc) => QpcAnchorTimeNs + (long)((qpc - QpcAnchor) * (1e9 / QpcFrequency));

        readonly Dictionary<(string, string, FunctionKind), int> m_FunctionLookup = new Dictionary<(string, string, FunctionKind), int>();

        public long MaxTimeNs
        {
            get
            {
                long max = 0;
                foreach (var s in Samples)
                    max = Math.Max(max, s.TimeNs + s.WeightNs);
                return max;
            }
        }

        public int InternFunction(string name, string module, FunctionKind kind)
        {
            var key = (name, module ?? string.Empty, kind);
            if (m_FunctionLookup.TryGetValue(key, out var id))
                return id;
            id = Functions.Count;
            Functions.Add(new FunctionInfo { Name = name, Module = module ?? string.Empty, Kind = kind });
            m_FunctionLookup.Add(key, id);
            return id;
        }
    }
}
