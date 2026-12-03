using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace NativeProfiler
{
    /// <summary>
    /// Loads the Editor tick markers written by <see cref="FrameMarkerRecorder"/> and places them on the sample timeline.
    /// Must run after managed symbolication: the sync pulse is found through its resolved C# method name. No Unity API.
    /// </summary>
    internal static class FrameMarkers
    {
        public const string FileName = "frames.txt";
        public const string PulseMethodName = "FrameMarkerRecorder:SyncPulse";

        /// <summary>Samples further apart than this belong to different pulses.</summary>
        const long k_PulseGapNs = 100_000_000;

        /// <param name="forcePulse">Ignore the exact QPC path (tests: validate the pulse alignment against it).</param>
        public static void Apply(ProfileData data, bool forcePulse = false)
        {
            if (string.IsNullOrEmpty(data.CaptureDirectory))
                return;
            var path = Path.Combine(data.CaptureDirectory, FileName);
            if (!File.Exists(path))
                return;

            string clock = null;
            long frequency = 0;
            var pulses = new List<(long start, long end)>();
            var ticks = new List<long>();
            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Split(' ');
                switch (parts[0])
                {
                    case "clock" when parts.Length >= 3:
                        clock = parts[1];
                        long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out frequency);
                        break;
                    case "pulse" when parts.Length >= 3:
                        if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a)
                            && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
                            pulses.Add((a, b));
                        break;
                    case "tick" when parts.Length >= 2:
                        if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
                            ticks.Add(t);
                        break;
                }
            }
            if (ticks.Count < 2 || frequency <= 0)
                return;

            Func<long, long> toNs;
            string how;
            if (!forcePulse && clock == "qpc" && data.QpcFrequency > 0)
            {
                toNs = data.QpcToTimeNs;
                how = "exact (QueryPerformanceCounter)";
            }
            else if (TryPulseOffset(data, pulses, frequency, out var anchorClock, out var anchorNs, out var error))
            {
                var nsPerTick = 1e9 / frequency;
                toNs = t => anchorNs + (long)((t - anchorClock) * nsPerTick);
                how = "sync pulse (±1 sample)";
            }
            else
            {
                data.SymbolicationNote = Append(data.SymbolicationNote, "Editor frame markers couldn't be aligned with the samples: " + error);
                return;
            }

            ticks.Sort();
            var maxNs = data.MaxTimeNs;
            data.FrameStartsNs.Clear();
            foreach (var t in ticks)
            {
                var ns = toNs(t);
                if (ns >= 0 && ns <= maxNs)
                    data.FrameStartsNs.Add(ns);
            }
            data.FrameSource = data.FrameStartsNs.Count >= 2 ? $"Editor ticks, aligned {how}" : null;
        }

        /// <summary>
        /// Matches the last pulse the Editor logged with the last cluster of samples inside the pulse method (earlier
        /// pulses may predate a domain reload, whose JIT code can't be resolved anymore). Returns a clock value and the
        /// trace time it corresponds to: the middle of the pulse on both sides.
        /// </summary>
        static bool TryPulseOffset(ProfileData data, List<(long start, long end)> pulses, long frequency, out long anchorClock, out long anchorNs, out string error)
        {
            anchorClock = anchorNs = 0;
            if (pulses.Count == 0)
            {
                error = "no sync pulse was recorded.";
                return false;
            }

            var pulseFunctions = new HashSet<int>();
            for (var i = 0; i < data.Functions.Count; i++)
                if (data.Functions[i].Kind == FunctionKind.Managed && data.Functions[i].Name.Contains(PulseMethodName))
                    pulseFunctions.Add(i);
            if (pulseFunctions.Count == 0)
            {
                error = "the sync pulse method wasn't found in the resolved managed frames.";
                return false;
            }

            var times = new List<(long time, long weight)>();
            foreach (var s in data.Samples)
            {
                if (s.Stale)
                    continue;
                foreach (var fi in s.Frames)
                {
                    if (pulseFunctions.Contains(data.Frames[fi].FunctionId))
                    {
                        times.Add((s.TimeNs, s.WeightNs));
                        break;
                    }
                }
            }
            if (times.Count == 0)
            {
                error = "no samples landed in the sync pulse.";
                return false;
            }
            times.Sort((x, y) => x.time.CompareTo(y.time));

            // Last cluster of consecutive pulse samples.
            var first = times.Count - 1;
            while (first > 0 && times[first].time - times[first - 1].time < k_PulseGapNs)
                first--;
            var clusterStart = times[first].time;
            var clusterEnd = times[times.Count - 1].time + times[times.Count - 1].weight;

            var pulse = pulses[pulses.Count - 1];
            anchorClock = pulse.start + (pulse.end - pulse.start) / 2;
            anchorNs = clusterStart + (clusterEnd - clusterStart) / 2;
            error = null;
            return true;
        }

        static string Append(string a, string b) => string.IsNullOrEmpty(a) ? b : a + " " + b;
    }
}
