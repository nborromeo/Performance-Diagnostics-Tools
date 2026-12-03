using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace NativeProfiler
{
    /// <summary>
    /// While this Editor records itself, logs a timestamp at every Editor tick (EditorApplication.update, which also
    /// drives Play Mode frames) into frames.txt in the capture folder, so the window can show per-frame bars.
    ///
    /// Aligning those timestamps with the samples:
    /// - Windows: the clock is QueryPerformanceCounter, the same clock ETW stack events carry, so alignment is exact.
    /// - Everywhere (and the only option with xctrace): a sync pulse. Right after sampling starts (and after each domain
    ///   reload) the main thread spins ~30 ms inside <see cref="SyncPulse"/> and logs the timestamps around it; the
    ///   samples that land in that method give the clock offset (to about one sample interval).
    ///
    /// The file is appended every half second, so a domain reload loses at most the last few ticks.
    /// </summary>
    [InitializeOnLoad]
    internal static class FrameMarkerRecorder
    {
        const double k_PulseSeconds = 0.03;

        static readonly bool s_UseQpc = Application.platform == RuntimePlatform.WindowsEditor;
        static readonly List<long> s_Ticks = new List<long>(1024);
        static readonly StringBuilder s_Pending = new StringBuilder();
        static string s_Directory;
        static bool s_Pulsed;
        static double s_NextFlush;

        [DllImport("kernel32.dll")] static extern bool QueryPerformanceCounter(out long value);
        [DllImport("kernel32.dll")] static extern bool QueryPerformanceFrequency(out long value);

        static FrameMarkerRecorder()
        {
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += Flush;
            EditorApplication.quitting += Flush;
        }

        static long Now()
        {
            if (s_UseQpc && QueryPerformanceCounter(out var qpc))
                return qpc;
            return Stopwatch.GetTimestamp();
        }

        static long Frequency()
        {
            if (s_UseQpc && QueryPerformanceFrequency(out var f))
                return f;
            return Stopwatch.Frequency;
        }

        static void Tick()
        {
            var dir = CaptureSession.MarkerDirectory;
            if (dir == null)
            {
                if (s_Directory != null)
                    Flush();
                s_Directory = null;
                return;
            }

            if (dir != s_Directory)
            {
                Flush();
                s_Directory = dir;
                s_Pulsed = false; // one pulse per capture, plus one after every domain reload (statics reset)
                if (!File.Exists(Path.Combine(dir, FrameMarkers.FileName)))
                    s_Pending.Append("clock ").Append(s_UseQpc ? "qpc" : "stopwatch").Append(' ')
                        .Append(Frequency().ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            if (!s_Pulsed)
            {
                s_Pulsed = true;
                var start = Now();
                SyncPulse(start, (long)(k_PulseSeconds * Frequency()));
                var end = Now();
                s_Pending.Append("pulse ").Append(start.ToString(CultureInfo.InvariantCulture)).Append(' ')
                    .Append(end.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            s_Ticks.Add(Now());
            if (EditorApplication.timeSinceStartup >= s_NextFlush)
                Flush();
        }

        /// <summary>Busy loop with a unique name, so its samples can be found in the trace. Never inlined.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SyncPulse(long start, long duration)
        {
            var spin = 0;
            while (Now() - start < duration)
                spin++;
            GC.KeepAlive(spin);
        }

        static void Flush()
        {
            s_NextFlush = EditorApplication.timeSinceStartup + 0.5;
            if (s_Directory == null || (s_Ticks.Count == 0 && s_Pending.Length == 0))
                return;
            foreach (var t in s_Ticks)
                s_Pending.Append("tick ").Append(t.ToString(CultureInfo.InvariantCulture)).Append('\n');
            s_Ticks.Clear();
            try
            {
                if (Directory.Exists(s_Directory))
                    File.AppendAllText(Path.Combine(s_Directory, FrameMarkers.FileName), s_Pending.ToString());
            }
            catch (IOException)
            {
                // Next flush retries with the same content.
                return;
            }
            s_Pending.Clear();
        }
    }
}
