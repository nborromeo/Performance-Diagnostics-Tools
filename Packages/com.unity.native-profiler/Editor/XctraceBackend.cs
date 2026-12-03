using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace NativeProfiler
{
    /// <summary>macOS: Apple's xctrace (Instruments Time Profiler). Native frames come symbolicated in the export.</summary>
    internal sealed class XctraceBackend : ICaptureBackend
    {
        const string k_TimeProfileXPath = "/trace-toc/run[@number=\"1\"]/data/table[@schema=\"time-profile\"]";

        public string ToolName => "xctrace";
        public string ViewerName => "Instruments";
        public string TraceExtension => "trace";

        public string StartRecording(string dir, string target, float timeLimitSeconds, out int scriptPid)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#!/bin/sh");
            sb.AppendLine("cd \"$(dirname \"$0\")\"");
            sb.AppendLine("XCTRACE=\"$(xcrun --find xctrace)\" || { echo 127 > record.exit; echo 127 > done; exit 1; }");
            var limit = timeLimitSeconds > 0 ? $" --time-limit {Mathf.CeilToInt(timeLimitSeconds * 1000)}ms" : string.Empty;
            sb.AppendLine($"\"$XCTRACE\" record --template 'Time Profiler' --attach {Quote(target)}{limit} --output capture.trace --no-prompt > record.log 2>&1");
            sb.AppendLine("echo $? > record.exit");
            AppendExport(sb);
            scriptPid = RunScript(dir, sb.ToString());
            return null;
        }

        public string ImportTrace(string dir, string tracePath, out int scriptPid)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#!/bin/sh");
            sb.AppendLine("cd \"$(dirname \"$0\")\"");
            sb.AppendLine("XCTRACE=\"$(xcrun --find xctrace)\" || { echo 127 > done; exit 1; }");
            sb.AppendLine($"ln -s {Quote(tracePath)} capture.trace");
            sb.AppendLine("echo 0 > record.exit");
            AppendExport(sb);
            scriptPid = RunScript(dir, sb.ToString());
            return null;
        }

        public void StopRecording(string dir, int scriptPid)
        {
            // xctrace finalizes the trace on SIGINT (same as Ctrl-C). It is the child of our shell script.
            if (scriptPid > 0)
                RunAndWait("/usr/bin/pkill", $"-INT -P {scriptPid}");
        }

        public bool HasRecordingStarted(string dir) => true;

        // xctrace exits non-zero when interrupted with SIGINT but still writes a valid trace.
        public bool RecordSucceeded(string dir, int exitCode) => exitCode == 0 || Directory.Exists(Path.Combine(dir, "capture.trace"));

        public bool IsScriptAlive(string dir, int scriptPid) => kill(scriptPid, 0) == 0;

        public bool IsCaptureReady(string dir) => File.Exists(Path.Combine(dir, "time-profile.xml"));

        public string TracePath(string dir) => Path.Combine(dir, "capture.trace");

        public ProfileData Parse(string dir, ParseSettings settings, Action<string> progress)
        {
            var data = new ProfileData { CaptureDirectory = dir, TracePath = TracePath(dir) };
            var toc = Path.Combine(dir, "toc.xml");
            if (File.Exists(toc))
                XctraceParser.ParseToc(toc, data);
            XctraceParser.ParseTimeProfile(Path.Combine(dir, "time-profile.xml"), data);
            return data;
        }

        public List<(int pid, string name)> ListProcesses()
        {
            var result = new List<(int, string)>();
            var output = RunAndWait("/bin/ps", "-axo pid=,comm=");
            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();
                var space = trimmed.IndexOf(' ');
                if (space <= 0 || !int.TryParse(trimmed.Substring(0, space), out var pid))
                    continue;
                var path = trimmed.Substring(space + 1).Trim();
                if (!path.Contains(".app/Contents/MacOS/"))
                    continue;
                result.Add((pid, Path.GetFileName(path)));
            }
            result.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        // ---------------------------------------------------------------------------------------

        static void AppendExport(StringBuilder sb)
        {
            sb.AppendLine("\"$XCTRACE\" export --input capture.trace --toc --output toc.xml > export.log 2>&1 &&");
            sb.AppendLine($"\"$XCTRACE\" export --input capture.trace --xpath '{k_TimeProfileXPath}' --output time-profile.xml >> export.log 2>&1");
            sb.AppendLine("echo $? > done");
        }

        static int RunScript(string dir, string script)
        {
            var scriptPath = Path.Combine(dir, "run.sh");
            File.WriteAllText(scriptPath, script.Replace("\r\n", "\n"));
            var psi = new ProcessStartInfo("/bin/sh", Quote(scriptPath))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir,
            };
            var process = Process.Start(psi);
            return process?.Id ?? 0;
        }

        static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

        [DllImport("/usr/lib/libSystem.B.dylib")] static extern int kill(int pid, int sig);

        static string RunAndWait(string exe, string args)
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using (var p = Process.Start(psi))
            {
                var output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                return output;
            }
        }
    }
}
