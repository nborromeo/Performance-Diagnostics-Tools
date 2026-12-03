using System;
using System.Collections.Generic;

namespace NativeProfiler
{
    /// <summary>
    /// Platform specific recorder. Recording and export run in a detached script that leaves marker files in the
    /// capture directory (record.exit once recording ended, done once the trace is ready to parse, plus record.log /
    /// export.log), so a capture survives domain reloads: <see cref="CaptureSession"/> just keeps polling the directory.
    /// </summary>
    internal interface ICaptureBackend
    {
        /// <summary>Short name of the recording tool, used in status and error messages.</summary>
        string ToolName { get; }
        /// <summary>Application able to open the raw trace (Instruments, WPA).</summary>
        string ViewerName { get; }
        /// <summary>Extension of traces that can be imported, without the dot.</summary>
        string TraceExtension { get; }

        /// <summary>Launches the recording script. Returns an error message, or null on success.</summary>
        /// <param name="target">pid or process name.</param>
        /// <param name="timeLimitSeconds">0 = until <see cref="StopRecording"/>.</param>
        string StartRecording(string dir, string target, float timeLimitSeconds, out int scriptPid);
        string ImportTrace(string dir, string tracePath, out int scriptPid);
        void StopRecording(string dir, int scriptPid);

        /// <summary>False while the script hasn't started sampling yet (e.g. waiting for a UAC prompt).</summary>
        bool HasRecordingStarted(string dir);
        /// <summary>Called once record.exit exists: whether a usable trace was produced despite the exit code.</summary>
        bool RecordSucceeded(string dir, int exitCode);
        bool IsScriptAlive(string dir, int scriptPid);
        /// <summary>Whether the capture directory holds a finished capture that <see cref="Parse"/> can load.</summary>
        bool IsCaptureReady(string dir);
        string TracePath(string dir);

        /// <summary>Loads and symbolicates native frames. Runs on a background thread: no Unity API.</summary>
        ProfileData Parse(string dir, ParseSettings settings, Action<string> progress);

        List<(int pid, string name)> ListProcesses();
    }

    /// <summary>Main-thread snapshot of the preferences a background parse needs.</summary>
    internal sealed class ParseSettings
    {
        public bool DownloadSymbols;
        public List<string> SymbolServers = new List<string>();
    }
}
