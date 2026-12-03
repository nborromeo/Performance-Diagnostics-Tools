using System;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace NativeProfiler
{
    internal enum CapturePhase
    {
        Idle,
        Recording,
        Exporting,
        Parsing,
        Ready,
        Error,
    }

    /// <summary>
    /// Drives record -> export -> parse -> symbolicate through the platform's <see cref="ICaptureBackend"/>
    /// (xctrace on macOS, ETW on Windows). The recorder runs in a detached script that leaves marker files behind,
    /// so a capture survives domain reloads (e.g. entering Play Mode while recording): after the reload we just keep
    /// polling the capture directory.
    /// </summary>
    [InitializeOnLoad]
    internal static class CaptureSession
    {
        const string k_PhaseKey = "NativeProfiler.Phase";
        const string k_DirKey = "NativeProfiler.Dir";
        const string k_ShellPidKey = "NativeProfiler.ShellPid";
        const string k_RecordStartKey = "NativeProfiler.RecordStart";
        const string k_ErrorKey = "NativeProfiler.Error";
        const string k_TargetIsEditorKey = "NativeProfiler.TargetIsEditor";
        const string k_DownloadSymbolsPref = "NativeProfiler.DownloadSymbols";
        const string k_SymbolServersPref = "NativeProfiler.SymbolServers";

        /// <summary>When the current scripting domain came to life. JIT addresses sampled before this point are dead.</summary>
        public static readonly DateTime DomainLoadedUtc;

        public static readonly ICaptureBackend Backend;

        public static event Action Changed;

        public static CapturePhase Phase { get; private set; }
        public static string CaptureDirectory { get; private set; }
        public static string Error { get; private set; }
        public static ProfileData Data { get; private set; }
        public static DateTime RecordStartUtc { get; private set; }
        /// <summary>Background progress of the parse / symbolication phase (symbol downloads...).</summary>
        public static string ParseStatus => s_ParseStatus;

        static Task<ProfileData> s_ParseTask;
        static volatile string s_ParseStatus;
        static double s_NextPoll;

        static CaptureSession()
        {
            DomainLoadedUtc = DateTime.UtcNow;
            Backend = Application.platform == RuntimePlatform.OSXEditor ? new XctraceBackend()
                : Application.platform == RuntimePlatform.WindowsEditor ? new EtwBackend()
                : (ICaptureBackend)null;
            Phase = (CapturePhase)SessionState.GetInt(k_PhaseKey, (int)CapturePhase.Idle);
            CaptureDirectory = SessionState.GetString(k_DirKey, null);
            Error = SessionState.GetString(k_ErrorKey, null);
            RecordStartUtc = new DateTime(long.Parse(SessionState.GetString(k_RecordStartKey, "0")), DateTimeKind.Utc);

            // Data lives in memory only: re-load it from disk after a domain reload.
            if (Phase == CapturePhase.Parsing || Phase == CapturePhase.Ready)
                BeginParse(CaptureDirectory);

            EditorApplication.update += Poll;
        }

        public static string CapturesRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "NativeProfiler"));
        public static bool IsBusy => Phase == CapturePhase.Recording || Phase == CapturePhase.Exporting || Phase == CapturePhase.Parsing;
        public static bool IsSupported => Backend != null;
        public static bool IsWindows => Backend is EtwBackend;

        /// <summary>Recording requested but the recorder isn't sampling yet (Windows: waiting for the UAC prompt / WPR to start).</summary>
        /// <summary>Capture folder that should receive Editor frame markers right now: recording this Editor and sampling has started.</summary>
        public static string MarkerDirectory =>
            Phase == CapturePhase.Recording && CaptureDirectory != null && SessionState.GetBool(k_TargetIsEditorKey, false) && Backend.HasRecordingStarted(CaptureDirectory)
                ? CaptureDirectory
                : null;

        public static bool IsWaitingForRecorder => Phase == CapturePhase.Recording && CaptureDirectory != null && !Backend.HasRecordingStarted(CaptureDirectory);

        public static bool DownloadSymbols
        {
            get => EditorPrefs.GetBool(k_DownloadSymbolsPref, true);
            set => EditorPrefs.SetBool(k_DownloadSymbolsPref, value);
        }

        /// <summary>Symbol servers queried for missing PDBs, separated by ';'.</summary>
        public static string SymbolServers
        {
            get => EditorPrefs.GetString(k_SymbolServersPref, SymbolServer.UnityServer + ";" + SymbolServer.MicrosoftServer);
            set => EditorPrefs.SetString(k_SymbolServersPref, value);
        }

        // ---------------------------------------------------------------------------------------
        // Public API

        /// <param name="target">pid or process name.</param>
        /// <param name="timeLimitSeconds">0 = record until <see cref="StopRecording"/>.</param>
        public static void StartRecording(string target, float timeLimitSeconds)
        {
            if (IsBusy || Backend == null)
                return;
            var dir = NewCaptureDirectory();
            BeginCapture(dir);
            SessionState.SetBool(k_TargetIsEditorKey, target.Trim() == System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
            var error = Backend.StartRecording(dir, target, timeLimitSeconds, out var scriptPid);
            SessionState.SetInt(k_ShellPidKey, scriptPid);
            if (error != null)
            {
                Fail(error);
                return;
            }
            SetPhase(CapturePhase.Recording);
        }

        /// <summary>Imports an existing trace. Managed (Mono JIT) frames are only resolvable if a symbols cache sits next to it.</summary>
        public static void ImportTrace(string tracePath)
        {
            if (IsBusy || Backend == null)
                return;
            var dir = NewCaptureDirectory();
            BeginCapture(dir);
            var error = Backend.ImportTrace(dir, tracePath, out var scriptPid);
            SessionState.SetInt(k_ShellPidKey, scriptPid);
            if (error != null)
            {
                Fail(error);
                return;
            }
            SetPhase(CapturePhase.Exporting);
        }

        public static void StopRecording()
        {
            if (Phase != CapturePhase.Recording)
                return;
            Backend.StopRecording(CaptureDirectory, SessionState.GetInt(k_ShellPidKey, 0));
        }

        public static void OpenCapture(string dir)
        {
            if (IsBusy || !Backend.IsCaptureReady(dir))
                return;
            CaptureDirectory = dir;
            SessionState.SetString(k_DirKey, dir);
            BeginParse(dir);
        }

        /// <summary>Windows: drops the cached native symbols of the current capture and resolves them again (e.g. after adding PDBs).</summary>
        public static void Resymbolicate()
        {
            if (IsBusy || string.IsNullOrEmpty(CaptureDirectory))
                return;
            DbgHelpSymbolicator.DeleteCache(CaptureDirectory);
            BeginParse(CaptureDirectory);
        }

        public static void Clear()
        {
            if (IsBusy)
                return;
            Data = null;
            SetPhase(CapturePhase.Idle);
        }

        // ---------------------------------------------------------------------------------------
        // Pipeline

        static string NewCaptureDirectory()
        {
            var dir = Path.Combine(CapturesRoot, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void BeginCapture(string dir)
        {
            CaptureDirectory = dir;
            Error = null;
            Data = null;
            RecordStartUtc = DateTime.UtcNow;
            SessionState.SetString(k_DirKey, dir);
            SessionState.SetString(k_RecordStartKey, RecordStartUtc.Ticks.ToString());
            SessionState.EraseString(k_ErrorKey);
        }

        static void Poll()
        {
            if (EditorApplication.timeSinceStartup < s_NextPoll)
                return;
            s_NextPoll = EditorApplication.timeSinceStartup + 0.2;

            switch (Phase)
            {
                case CapturePhase.Recording:
                case CapturePhase.Exporting:
                    PollScript();
                    break;
                case CapturePhase.Parsing:
                    PollParse();
                    break;
            }
        }

        static void PollScript()
        {
            var dir = CaptureDirectory;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                Fail("Capture directory disappeared.");
                return;
            }

            // Elapsed time counts from when sampling actually began (the UAC prompt can take a while on Windows).
            var started = Path.Combine(dir, "started");
            if (Phase == CapturePhase.Recording && File.Exists(started))
            {
                var startUtc = File.GetLastWriteTimeUtc(started);
                if (startUtc > RecordStartUtc)
                {
                    RecordStartUtc = startUtc;
                    SessionState.SetString(k_RecordStartKey, RecordStartUtc.Ticks.ToString());
                }
            }

            if (Phase == CapturePhase.Recording && File.Exists(Path.Combine(dir, "record.exit")))
            {
                // The script may still be writing the marker: an unreadable / empty file means "retry next poll".
                if (!(ReadExitCode(Path.Combine(dir, "record.exit")) is int code))
                    return;
                if (!Backend.RecordSucceeded(dir, code))
                {
                    Fail($"{Backend.ToolName} record failed (exit {code}):\n" + ReadTail(Path.Combine(dir, "record.log")));
                    return;
                }
                SetPhase(CapturePhase.Exporting);
            }

            var donePath = Path.Combine(dir, "done");
            if (File.Exists(donePath))
            {
                if (!(ReadExitCode(donePath) is int code))
                    return;
                if (code != 0 || !Backend.IsCaptureReady(dir))
                {
                    Fail($"{Backend.ToolName} failed to produce the trace (exit {code}):\n" + ReadTail(Path.Combine(dir, "export.log")) + ReadTail(Path.Combine(dir, "record.log")));
                    return;
                }
                BeginParse(dir);
                return;
            }

            // Script died without leaving the marker (killed, crashed...).
            var shellPid = SessionState.GetInt(k_ShellPidKey, 0);
            if (shellPid > 0 && !Backend.IsScriptAlive(dir, shellPid) && !File.Exists(donePath))
                Fail("Capture script exited unexpectedly:\n" + ReadTail(Path.Combine(dir, "record.log")));
        }

        static void BeginParse(string dir)
        {
            if (Backend == null || string.IsNullOrEmpty(dir) || !Backend.IsCaptureReady(dir))
            {
                SetPhase(CapturePhase.Idle);
                return;
            }
            SetPhase(CapturePhase.Parsing);
            var settings = new ParseSettings { DownloadSymbols = DownloadSymbols };
            foreach (var server in SymbolServers.Split(';'))
                if (!string.IsNullOrWhiteSpace(server))
                    settings.SymbolServers.Add(server.Trim());
            s_ParseStatus = null;
            var backend = Backend;
            s_ParseTask = Task.Run(() => backend.Parse(dir, settings, status => s_ParseStatus = status));
        }

        static void PollParse()
        {
            if (s_ParseTask == null)
            {
                BeginParse(CaptureDirectory);
                return;
            }
            if (!s_ParseTask.IsCompleted)
                return;

            var task = s_ParseTask;
            s_ParseTask = null;
            if (task.IsFaulted)
            {
                Fail($"Failed to load the {Backend.ToolName} capture: " + task.Exception?.GetBaseException().Message);
                return;
            }

            var data = task.Result;
            try
            {
                Symbolicator.Symbolicate(data, DomainLoadedUtc);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                data.SymbolicationNote = "Symbolication failed: " + e.Message;
            }
            try
            {
                // After managed symbolication: the sync pulse is found by its C# name.
                FrameMarkers.Apply(data);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            Data = data;
            SetPhase(CapturePhase.Ready);
        }

        // ---------------------------------------------------------------------------------------
        // Helpers

        static void SetPhase(CapturePhase phase)
        {
            Phase = phase;
            SessionState.SetInt(k_PhaseKey, (int)phase);
            Changed?.Invoke();
        }

        static void Fail(string message)
        {
            // Don't leave a recorder running in the background (it would also clash with the next capture).
            if (Phase == CapturePhase.Recording && Backend != null && !string.IsNullOrEmpty(CaptureDirectory) && Directory.Exists(CaptureDirectory))
            {
                try { Backend.StopRecording(CaptureDirectory, SessionState.GetInt(k_ShellPidKey, 0)); }
                catch (IOException) { }
            }
            Error = message;
            SessionState.SetString(k_ErrorKey, message);
            Debug.LogError("[NativeProfiler] " + message);
            SetPhase(CapturePhase.Error);
        }

        /// <summary>Exit code written by the capture script, or null while the marker is still being written (empty / locked).</summary>
        static int? ReadExitCode(string path)
        {
            try { return int.TryParse(File.ReadAllText(path).Trim(), out var v) ? v : (int?)null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        static string ReadTail(string path, int maxChars = 2000)
        {
            if (!File.Exists(path))
                return string.Empty;
            try
            {
                var text = File.ReadAllText(path);
                return text.Length > maxChars ? text.Substring(text.Length - maxChars) : text;
            }
            catch (IOException)
            {
                return string.Empty;
            }
        }
    }
}
