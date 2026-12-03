using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace NativeProfiler
{
    /// <summary>
    /// Resolves image-backed frames of an ETW capture to function names with dbghelp and PDBs (local, next to the
    /// image, at the linker's path or downloaded from symbol servers). Runs on a background thread with a private,
    /// renamed copy of dbghelp.dll so it never races the Editor's own use of dbghelp (crash handler, native stack traces).
    /// Results are cached next to the capture so reopening it doesn't need the PDBs again.
    /// </summary>
    internal static class DbgHelpSymbolicator
    {
        const string k_CacheFile = "native-symbols.tsv";
        const string k_NotePrefix = "#note\t";

        public static void Symbolicate(ProfileData data, bool download, IList<string> servers, Action<string> progress)
        {
            var framesByModule = new Dictionary<int, List<RawFrame>>();
            foreach (var f in data.Frames)
            {
                if (f.ModuleIndex < 0 || f.FunctionId >= 0)
                    continue;
                if (!framesByModule.TryGetValue(f.ModuleIndex, out var list))
                    framesByModule[f.ModuleIndex] = list = new List<RawFrame>();
                list.Add(f);
            }
            if (framesByModule.Count == 0)
                return;

            var cachePath = Path.Combine(data.CaptureDirectory ?? string.Empty, k_CacheFile);
            if (data.CaptureDirectory != null && TryLoadCache(data, cachePath))
                return;

            // Heaviest modules first, so progress shows what matters.
            var weight = new Dictionary<int, long>();
            foreach (var s in data.Samples)
                foreach (var fi in s.Frames)
                {
                    var m = data.Frames[fi].ModuleIndex;
                    if (m >= 0)
                    {
                        weight.TryGetValue(m, out var w);
                        weight[m] = w + s.WeightNs;
                    }
                }
            var order = framesByModule.Keys.OrderByDescending(m => weight.TryGetValue(m, out var w) ? w : 0).ToList();

            // Download every missing PDB up front, in parallel; dbghelp then only reads local files.
            if (download && servers.Count > 0)
            {
                progress?.Invoke("Looking up PDBs on symbol servers…");
                var requests = new List<(PdbIdentity, IList<string>)>();
                foreach (var moduleIndex in order)
                {
                    var module = data.Modules[moduleIndex];
                    if (string.IsNullOrEmpty(module.Path) || !File.Exists(module.Path))
                        continue;
                    var id = PdbIdentity.Read(module.Path);
                    if (id != null && !HasLocalPdb(module, id))
                        requests.Add((id, ServerOrderFor(module, servers)));
                }
                SymbolServer.FetchAll(requests, SymbolServer.ParallelDownloads, progress);
            }

            var noPdb = new List<string>();
            var cache = new StringBuilder();
            using (var dbghelp = DbgHelp.Open())
            {
                foreach (var moduleIndex in order)
                {
                    var module = data.Modules[moduleIndex];
                    progress?.Invoke($"Loading symbols for {module.Name}…");
                    var symType = dbghelp.LoadModule(module);
                    var hasPdb = symType == DbgHelp.SymPdb || symType == DbgHelp.SymDia;
                    if (!hasPdb && !module.IsKernel)
                        noPdb.Add(module.Name);

                    progress?.Invoke($"Resolving {framesByModule[moduleIndex].Count} addresses in {module.Name}…");
                    foreach (var f in framesByModule[moduleIndex])
                    {
                        string name;
                        FunctionKind kind;
                        if (symType != DbgHelp.SymNone && dbghelp.TryResolve(f.Address, out var symbol))
                        {
                            name = hasPdb ? symbol : symbol + " [export]";
                            kind = FunctionKind.Native;
                        }
                        else
                        {
                            name = $"{module.Name}+0x{f.Address - module.Base:x}";
                            kind = FunctionKind.Unknown;
                        }
                        f.Name = name;
                        f.FunctionId = data.InternFunction(name, module.Name, kind);
                        cache.Append(f.Address.ToString("x")).Append('\t').Append(kind == FunctionKind.Native ? 'N' : 'U').Append('\t')
                            .Append(name.Replace('\t', ' ')).Append('\t').Append(module.Name).Append('\n');
                    }
                }
            }

            var note = noPdb.Count == 0
                ? "Native frames symbolicated from PDBs."
                : $"No PDB for {string.Join(", ", noPdb.Take(6))}{(noPdb.Count > 6 ? "…" : "")}: names come from export tables (marked [export]) or are left as module+offset.";
            data.SymbolicationNote = note;
            if (data.CaptureDirectory != null)
            {
                try { File.WriteAllText(cachePath, k_NotePrefix + note + "\n" + cache); }
                catch (IOException) { }
            }
        }

        /// <summary>PDB next to the image or at the path the linker recorded (local builds, Editor installs ship theirs).</summary>
        static bool HasLocalPdb(ModuleInfo module, PdbIdentity id)
        {
            var imageDir = Path.GetDirectoryName(module.Path) ?? string.Empty;
            if (File.Exists(Path.Combine(imageDir, id.PdbName)))
                return true;
            try { return !string.IsNullOrEmpty(id.PdbPath) && File.Exists(id.PdbPath); }
            catch (ArgumentException) { return false; }
        }

        /// <summary>Windows binaries are on Microsoft's server: ask it first instead of waiting on a 404 elsewhere.</summary>
        static IList<string> ServerOrderFor(ModuleInfo module, IList<string> servers)
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var isWindowsBinary = module.IsKernel || module.Path.StartsWith(windows, StringComparison.OrdinalIgnoreCase);
            if (!isWindowsBinary)
                return servers;
            return servers.OrderBy(s => s.IndexOf("microsoft.com", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1).ToList();
        }

        public static void DeleteCache(string captureDirectory)
        {
            var path = Path.Combine(captureDirectory, k_CacheFile);
            if (File.Exists(path))
                File.Delete(path);
        }

        static bool TryLoadCache(ProfileData data, string path)
        {
            if (!File.Exists(path))
                return false;
            var byAddress = new Dictionary<ulong, (string name, string module, FunctionKind kind)>();
            foreach (var line in File.ReadAllLines(path))
            {
                if (line.StartsWith(k_NotePrefix, StringComparison.Ordinal))
                {
                    data.SymbolicationNote = line.Substring(k_NotePrefix.Length);
                    continue;
                }
                var parts = line.Split('\t');
                if (parts.Length < 4 || !ulong.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address))
                    continue;
                byAddress[address] = (parts[2], parts[3], parts[1] == "N" ? FunctionKind.Native : FunctionKind.Unknown);
            }
            foreach (var f in data.Frames)
            {
                if (f.ModuleIndex < 0 || f.FunctionId >= 0)
                    continue;
                if (byAddress.TryGetValue(f.Address, out var e))
                {
                    f.Name = e.name;
                    f.FunctionId = data.InternFunction(e.name, e.module, e.kind);
                }
                else
                {
                    f.Name = $"{f.Module}+0x{f.Address - data.Modules[f.ModuleIndex].Base:x}";
                    f.FunctionId = data.InternFunction(f.Name, f.Module, FunctionKind.Unknown);
                }
            }
            return true;
        }

        // -----------------------------------------------------------------------------------------------

        sealed class DbgHelp : IDisposable
        {
            public const uint SymNone = 0, SymPdb = 3, SymExport = 4, SymDia = 7;

            const uint SYMOPT_UNDNAME = 0x2;
            const uint SYMOPT_FAIL_CRITICAL_ERRORS = 0x200;
            const uint SYMOPT_EXACT_SYMBOLS = 0x400;
            const uint SYMOPT_NO_PROMPTS = 0x80000;
            const int k_SymbolInfoSize = 88;
            const int k_MaxNameChars = 2000;
            const int k_ModuleInfoSize = 3264;

            [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate uint SymSetOptionsFn(uint options);
            [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode, SetLastError = true)] delegate bool SymInitializeWFn(IntPtr process, string searchPath, bool invade);
            [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)] delegate bool SymSetSearchPathWFn(IntPtr process, string searchPath);
            [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode, SetLastError = true)] delegate ulong SymLoadModuleExWFn(IntPtr process, IntPtr file, string image, string module, ulong baseOfDll, uint size, IntPtr data, uint flags);
            [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate bool SymFromAddrWFn(IntPtr process, ulong address, out ulong displacement, IntPtr symbol);
            [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate bool SymGetModuleInfoW64Fn(IntPtr process, ulong address, IntPtr info);
            [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate bool SymCleanupFn(IntPtr process);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
            [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);

            static readonly IntPtr k_Session = new IntPtr(0x4E50524F); // any unique value when not invading a real process

            readonly SymSetSearchPathWFn m_SetSearchPath;
            readonly SymLoadModuleExWFn m_LoadModule;
            readonly SymFromAddrWFn m_FromAddr;
            readonly SymGetModuleInfoW64Fn m_ModuleInfo;
            readonly SymCleanupFn m_Cleanup;
            readonly IntPtr m_SymbolBuffer;
            readonly IntPtr m_ModuleBuffer;

            DbgHelp(IntPtr lib)
            {
                T Get<T>(string name) where T : Delegate
                {
                    var p = GetProcAddress(lib, name);
                    if (p == IntPtr.Zero)
                        throw new EntryPointNotFoundException("dbghelp!" + name);
                    return Marshal.GetDelegateForFunctionPointer<T>(p);
                }

                Get<SymSetOptionsFn>("SymSetOptions")(SYMOPT_UNDNAME | SYMOPT_FAIL_CRITICAL_ERRORS | SYMOPT_EXACT_SYMBOLS | SYMOPT_NO_PROMPTS);
                m_SetSearchPath = Get<SymSetSearchPathWFn>("SymSetSearchPathW");
                m_LoadModule = Get<SymLoadModuleExWFn>("SymLoadModuleExW");
                m_FromAddr = Get<SymFromAddrWFn>("SymFromAddrW");
                m_ModuleInfo = Get<SymGetModuleInfoW64Fn>("SymGetModuleInfoW64");
                m_Cleanup = Get<SymCleanupFn>("SymCleanup");
                if (!Get<SymInitializeWFn>("SymInitializeW")(k_Session, null, false))
                    throw new InvalidOperationException($"SymInitialize failed (Win32 error {Marshal.GetLastWin32Error()}).");
                m_SymbolBuffer = Marshal.AllocHGlobal(k_SymbolInfoSize + k_MaxNameChars * 2);
                m_ModuleBuffer = Marshal.AllocHGlobal(k_ModuleInfoSize);
            }

            public static DbgHelp Open()
            {
                var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "dbghelp.dll");
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NativeProfiler", "bin");
                var copy = Path.Combine(dir, "np_dbghelp.dll");
                Directory.CreateDirectory(dir);
                if (!File.Exists(copy) || new FileInfo(copy).Length != new FileInfo(source).Length)
                {
                    try { File.Copy(source, copy, true); }
                    catch (IOException) { } // in use by another Editor: the existing copy is fine
                }
                var lib = LoadLibraryW(copy);
                if (lib == IntPtr.Zero)
                    throw new DllNotFoundException($"Could not load {copy} (Win32 error {Marshal.GetLastWin32Error()}).");
                return new DbgHelp(lib);
            }

            /// <summary>Loads a module's symbols from local PDBs only (next to the image, linker path, or the download cache).</summary>
            public uint LoadModule(ModuleInfo module)
            {
                if (string.IsNullOrEmpty(module.Path) || !File.Exists(module.Path))
                    return SymNone;

                var search = new List<string>();
                var imageDir = Path.GetDirectoryName(module.Path);
                if (!string.IsNullOrEmpty(imageDir))
                    search.Add(imageDir);
                var id = PdbIdentity.Read(module.Path);
                if (id != null && SymbolServer.IsCached(id))
                    search.Add(SymbolServer.CacheDirectory(id));

                m_SetSearchPath(k_Session, string.Join(";", search));
                var loaded = m_LoadModule(k_Session, IntPtr.Zero, module.Path, null, module.Base, (uint)Math.Min(module.Size, uint.MaxValue), IntPtr.Zero, 0);
                if (loaded == 0 && Marshal.GetLastWin32Error() != 0)
                    return SymNone;

                for (var i = 0; i < k_ModuleInfoSize; i += 8)
                    Marshal.WriteInt64(m_ModuleBuffer, i, 0);
                Marshal.WriteInt32(m_ModuleBuffer, 0, k_ModuleInfoSize);
                return m_ModuleInfo(k_Session, module.Base, m_ModuleBuffer) ? (uint)Marshal.ReadInt32(m_ModuleBuffer, 32) : SymExport;
            }

            public bool TryResolve(ulong address, out string name)
            {
                Marshal.WriteInt32(m_SymbolBuffer, 0, k_SymbolInfoSize);   // SizeOfStruct
                Marshal.WriteInt32(m_SymbolBuffer, 80, k_MaxNameChars);    // MaxNameLen
                if (!m_FromAddr(k_Session, address, out _, m_SymbolBuffer))
                {
                    name = null;
                    return false;
                }
                var length = Marshal.ReadInt32(m_SymbolBuffer, 76);        // NameLen
                name = Marshal.PtrToStringUni(m_SymbolBuffer + 84, Math.Min(length, k_MaxNameChars));
                return !string.IsNullOrEmpty(name);
            }

            public void Dispose()
            {
                m_Cleanup(k_Session);
                Marshal.FreeHGlobal(m_SymbolBuffer);
                Marshal.FreeHGlobal(m_ModuleBuffer);
                // The library stays loaded: unloading dbghelp while it may still have mapped PDBs is not worth the risk.
            }
        }
    }
}
