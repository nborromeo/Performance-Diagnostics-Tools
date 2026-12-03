using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace NativeProfiler
{
    /// <summary>
    /// Windows: kernel sampled profile with stack walks, recorded through ETW by WPR (wpr.exe ships with Windows 10+).
    /// Kernel sampling needs administrator rights, so the recording script runs elevated (one UAC prompt per capture)
    /// and is driven through marker files. Native frames are symbolicated afterwards with dbghelp and PDBs.
    /// </summary>
    internal sealed class EtwBackend : ICaptureBackend
    {
        const string k_InstanceName = "NativeProfiler";
        const string k_InfoFile = "capture.txt";
        const string k_TraceFile = "capture.etl";

        public string ToolName => "ETW (wpr)";
        public string ViewerName => "WPA";
        public string TraceExtension => "etl";

        // SampledProfile stacks + the image/thread events needed to map addresses and name threads.
        const string k_Profile = @"<?xml version=""1.0"" encoding=""utf-8""?>
<WindowsPerformanceRecorder Version=""1.0"">
  <Profiles>
    <SystemCollector Id=""NP_Collector"" Name=""NativeProfiler"">
      <BufferSize Value=""1024""/>
      <Buffers Value=""128""/>
    </SystemCollector>
    <EventCollector Id=""NP_Events"" Name=""NativeProfiler Events"">
      <BufferSize Value=""256""/>
      <Buffers Value=""32""/>
    </EventCollector>
    <SystemProvider Id=""NP_Provider"">
      <Keywords>
        <Keyword Value=""ProcessThread""/>
        <Keyword Value=""Loader""/>
        <Keyword Value=""SampledProfile""/>
      </Keywords>
      <Stacks>
        <Stack Value=""SampledProfile""/>
      </Stacks>
    </SystemProvider>
    <!-- Microsoft-Windows-DXGI: Present_Start gives frame boundaries of D3D11/12 processes (same source as PresentMon). -->
    <EventProvider Id=""NP_Dxgi"" Name=""CA11C036-0102-4A2D-A6AD-F03CFED5D3C9"" Level=""4"" NonPagedMemory=""true""/>
    <Profile Id=""NativeCpu.Verbose.File"" Name=""NativeCpu"" Description=""Native CPU Profiler sampling"" LoggingMode=""File"" DetailLevel=""Verbose"">
      <Collectors>
        <SystemCollectorId Value=""NP_Collector"">
          <SystemProviderId Value=""NP_Provider""/>
        </SystemCollectorId>
        <EventCollectorId Value=""NP_Events"">
          <EventProviders>
            <EventProviderId Value=""NP_Dxgi""/>
          </EventProviders>
        </EventCollectorId>
      </Collectors>
    </Profile>
  </Profiles>
</WindowsPerformanceRecorder>
";

        // {0} time limit in ms (0 = until the stop file appears), {1} Editor pid, {2} target pid.
        const string k_Script = @"$ErrorActionPreference = 'Continue'
Set-Location -LiteralPath $PSScriptRoot
function Mark([string]$name, $value) {{
    # Write then rename, so the Editor never reads a half-written marker.
    $path = Join-Path $PSScriptRoot $name
    [IO.File]::WriteAllText(""$path.tmp"", ""$value"")
    Move-Item -LiteralPath ""$path.tmp"" -Destination $path -Force
}}
Mark 'script.pid' $PID
$wpr = Join-Path $env:SystemRoot 'System32\wpr.exe'
if (-not (Test-Path $wpr)) {{ 'wpr.exe not found (needs Windows 10 or later).' | Out-File record.log; Mark 'record.exit' 127; Mark 'done' 127; exit 1 }}
& $wpr -cancel -instancename {3} *> $null
& $wpr -start ""$PSScriptRoot\profile.wprp!NativeCpu"" -filemode -instancename {3} *> record.log
if ($LASTEXITCODE -ne 0) {{ Mark 'record.exit' $LASTEXITCODE; Mark 'done' $LASTEXITCODE; exit 1 }}
Mark 'started' 0
$limitMs = {0}
$sw = [Diagnostics.Stopwatch]::StartNew()
while (-not (Test-Path 'stop')) {{
    if ($limitMs -gt 0 -and $sw.ElapsedMilliseconds -ge $limitMs) {{ break }}
    if (-not (Get-Process -Id {1} -ErrorAction SilentlyContinue)) {{ break }}
    if (-not (Get-Process -Id {2} -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 100
}}
Mark 'record.exit' 0
& $wpr -stop ""$PSScriptRoot\{4}"" -skipPdbGen -instancename {3} *> export.log
Mark 'done' $LASTEXITCODE
";

        public string StartRecording(string dir, string target, float timeLimitSeconds, out int scriptPid)
        {
            scriptPid = 0;
            if (!ResolveTarget(target, out var pid, out var name, out var error))
                return error;

            File.WriteAllText(Path.Combine(dir, "profile.wprp"), k_Profile);
            WriteInfo(dir, pid, name, Path.Combine(dir, k_TraceFile));
            var limitMs = timeLimitSeconds > 0 ? (int)Math.Ceiling(timeLimitSeconds * 1000) : 0;
            var script = string.Format(CultureInfo.InvariantCulture, k_Script, limitMs, Process.GetCurrentProcess().Id, pid, k_InstanceName, k_TraceFile);
            var scriptPath = Path.Combine(dir, "run.ps1");
            File.WriteAllText(scriptPath, script, new UTF8Encoding(true));

            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            var psi = new ProcessStartInfo(powershell, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
            {
                UseShellExecute = true,
                Verb = "runas", // kernel sampling needs admin rights: UAC prompt unless the Editor is already elevated
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = dir,
            };
            try
            {
                using (var process = Process.Start(psi))
                    scriptPid = process?.Id ?? 0;
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                return "Recording cancelled: ETW kernel sampling needs administrator rights (the UAC prompt was declined).";
            }
            catch (Win32Exception e)
            {
                return "Could not start the elevated recording script: " + e.Message;
            }
            return null;
        }

        public string ImportTrace(string dir, string tracePath, out int scriptPid)
        {
            // No script: the trace is parsed in place, the busiest process becomes the target.
            scriptPid = 0;
            WriteInfo(dir, 0, null, tracePath);
            File.WriteAllText(Path.Combine(dir, "record.exit"), "0");
            File.WriteAllText(Path.Combine(dir, "done"), "0");
            return null;
        }

        public void StopRecording(string dir, int scriptPid)
        {
            // The script runs elevated: we can't signal it, it polls for this file instead.
            File.WriteAllText(Path.Combine(dir, "stop"), "1");
        }

        public bool HasRecordingStarted(string dir) => File.Exists(Path.Combine(dir, "started"));

        public bool RecordSucceeded(string dir, int exitCode) => exitCode == 0;

        public bool IsScriptAlive(string dir, int scriptPid)
        {
            // Only trust the pid the elevated script reports itself: until it exists the UAC prompt may still be up,
            // and the launcher pid from ShellExecute isn't reliable.
            var pidFile = Path.Combine(dir, "script.pid");
            if (!File.Exists(pidFile) || !int.TryParse(SafeRead(pidFile), out var pid) || pid <= 0)
                return true;
            return IsProcessRunning(pid);
        }

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const int STILL_ACTIVE = 259;
        const int ERROR_ACCESS_DENIED = 5;

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// Works for elevated processes from a non-elevated Editor (limited query access is granted across integrity levels),
        /// unlike Mono's Process.GetProcessById / HasExited which fail on them.
        /// </summary>
        static bool IsProcessRunning(int pid)
        {
            var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
                return System.Runtime.InteropServices.Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED; // exists but protected
            try
            {
                return !GetExitCodeProcess(handle, out var code) || code == STILL_ACTIVE;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public bool IsCaptureReady(string dir)
        {
            var info = ReadInfo(dir);
            return info != null && File.Exists(Path.Combine(dir, "done")) && SafeRead(Path.Combine(dir, "done")) == "0" && File.Exists(info.Value.etl);
        }

        public string TracePath(string dir) => ReadInfo(dir)?.etl ?? Path.Combine(dir, k_TraceFile);

        public ProfileData Parse(string dir, ParseSettings settings, Action<string> progress)
        {
            var info = ReadInfo(dir) ?? throw new FileNotFoundException("Missing " + k_InfoFile);
            var pid = (uint)info.pid;
            var name = info.name;
            if (pid == 0)
            {
                progress?.Invoke("Looking for the busiest process in the trace…");
                pid = EtwParser.FindBusiestProcess(info.etl, out var error);
                if (error != null)
                    throw new IOException(error);
                if (pid == 0)
                    throw new InvalidDataException("The trace has no sampled stacks (it needs the SampledProfile kernel flag with stack walks).");
                WriteInfo(dir, (int)pid, null, info.etl);
            }

            progress?.Invoke("Reading ETW events…");
            var data = EtwParser.Parse(info.etl, pid, name);
            data.CaptureDirectory = dir;
            data.TracePath = info.etl;
            DbgHelpSymbolicator.Symbolicate(data, settings.DownloadSymbols, settings.SymbolServers, progress);
            return data;
        }

        public List<(int pid, string name)> ListProcesses()
        {
            var result = new List<(int, string)>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero)
                        continue;
                    var title = p.MainWindowTitle;
                    if (title.Length > 50)
                        title = title.Substring(0, 50) + "…";
                    result.Add((p.Id, string.IsNullOrEmpty(title) ? p.ProcessName : $"{p.ProcessName} — {title}"));
                }
                catch (InvalidOperationException) { }
                finally { p.Dispose(); }
            }
            result.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        // ---------------------------------------------------------------------------------------

        static bool ResolveTarget(string target, out int pid, out string name, out string error)
        {
            error = null;
            name = null;
            target = target.Trim();
            if (int.TryParse(target, out pid))
            {
                try
                {
                    using (var p = Process.GetProcessById(pid))
                        name = p.ProcessName + ".exe";
                    return true;
                }
                catch (ArgumentException)
                {
                    error = $"No running process with pid {pid}.";
                    return false;
                }
            }

            var processName = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target.Substring(0, target.Length - 4) : target;
            var matches = Process.GetProcessesByName(processName);
            if (matches.Length == 0)
            {
                error = $"No running process named '{target}'.";
                return false;
            }
            // Several matches (helper processes...): prefer the one with a window.
            var best = matches[0];
            foreach (var p in matches)
                if (p.MainWindowHandle != IntPtr.Zero)
                {
                    best = p;
                    break;
                }
            pid = best.Id;
            name = best.ProcessName + ".exe";
            foreach (var p in matches)
                p.Dispose();
            return true;
        }

        static void WriteInfo(string dir, int pid, string name, string etl)
        {
            File.WriteAllText(Path.Combine(dir, k_InfoFile), $"pid={pid}\nname={name}\netl={etl}\n");
        }

        static (int pid, string name, string etl)? ReadInfo(string dir)
        {
            var path = Path.Combine(dir, k_InfoFile);
            if (!File.Exists(path))
                return null;
            int pid = 0;
            string name = null, etl = null;
            foreach (var line in File.ReadAllLines(path))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                var value = line.Substring(eq + 1);
                switch (line.Substring(0, eq))
                {
                    case "pid": int.TryParse(value, out pid); break;
                    case "name": name = string.IsNullOrEmpty(value) ? null : value; break;
                    case "etl": etl = value; break;
                }
            }
            return etl == null ? ((int, string, string)?)null : (pid, name, etl);
        }

        static string SafeRead(string path)
        {
            try { return File.ReadAllText(path).Trim(); }
            catch (IOException) { return null; }
        }
    }
}
