using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace NativeProfiler
{
    /// <summary>
    /// Unity-Profiler-like frame chart: one bar per frame (height = frame duration), with the sampled CPU time of the
    /// shown thread inside it and spikes highlighted. Click a frame, drag or shift-click to select a range of frames;
    /// the selection restricts the call tree to that time range.
    /// </summary>
    internal sealed class FrameChart
    {
        const float k_MinBarWidth = 3f;
        const float k_ScrollbarHeight = 13f;
        const long k_Frame60 = 16_666_667, k_Frame30 = 33_333_333;

        static readonly Color k_Bar = new Color(0.35f, 0.55f, 0.8f, 0.55f);
        static readonly Color k_BarCpu = new Color(0.3f, 0.65f, 1f, 0.95f);
        static readonly Color k_Spike = new Color(1f, 0.55f, 0.15f, 0.6f);
        static readonly Color k_SpikeCpu = new Color(1f, 0.45f, 0.1f, 1f);
        static readonly Color k_Selection = new Color(1f, 1f, 1f, 0.18f);
        static readonly Color k_Guide = new Color(1f, 1f, 1f, 0.15f);

        /// <summary>Selected frames (inclusive), -1 when nothing is selected.</summary>
        public int SelFirst = -1, SelLast = -1;

        ProfileData m_Data;
        int m_Thread = int.MinValue;
        long[] m_Duration, m_Cpu;
        bool[] m_IsSpike;
        long m_Median, m_P95, m_Max, m_ScaleNs;
        int m_SpikeCount;
        float m_Scroll; // first visible frame
        int m_DragAnchor = -1;
        int m_Hover = -1;

        public bool HasSelection => SelFirst >= 0;
        public int SpikeCount => m_SpikeCount;

        public (long min, long max) SelectedRange =>
            HasSelection ? (m_Data.FrameStartsNs[SelFirst], m_Data.FrameStartsNs[SelLast + 1]) : (0, 0);

        public void ClearSelection() => SelFirst = SelLast = -1;

        /// <param name="thread">Thread whose CPU time fills the bars (-1 = all threads).</param>
        void Prepare(ProfileData data, int thread)
        {
            if (ReferenceEquals(data, m_Data) && thread == m_Thread)
                return;
            if (!ReferenceEquals(data, m_Data))
            {
                ClearSelection();
                m_Scroll = 0;
            }
            m_Data = data;
            m_Thread = thread;

            var starts = data.FrameStartsNs;
            var n = data.FrameCount;
            m_Duration = new long[n];
            m_Cpu = new long[n];
            m_IsSpike = new bool[n];
            for (var i = 0; i < n; i++)
                m_Duration[i] = starts[i + 1] - starts[i];

            foreach (var s in data.Samples)
            {
                if (thread >= 0 && s.Thread != thread)
                    continue;
                var f = FrameAt(s.TimeNs);
                if (f >= 0)
                    m_Cpu[f] += s.WeightNs;
            }

            var sorted = (long[])m_Duration.Clone();
            Array.Sort(sorted);
            m_Median = n > 0 ? sorted[n / 2] : 0;
            m_P95 = n > 0 ? sorted[Math.Min(n - 1, (int)(n * 0.95))] : 0;
            m_Max = n > 0 ? sorted[n - 1] : 0;
            // Spike: clearly longer than a typical frame (2x the median and at least 5 ms more).
            m_SpikeCount = 0;
            for (var i = 0; i < n; i++)
            {
                m_IsSpike[i] = m_Duration[i] > 2 * m_Median && m_Duration[i] > m_Median + 5_000_000;
                if (m_IsSpike[i])
                    m_SpikeCount++;
            }
            // Scale on typical frames so they stay readable; taller spikes are clipped and marked.
            m_ScaleNs = Math.Max(k_Frame30, Math.Min(m_Max, Math.Max(m_P95 * 2, m_Median * 4)));
        }

        /// <summary>Frame containing <paramref name="timeNs"/>, -1 outside the framed range.</summary>
        int FrameAt(long timeNs)
        {
            var starts = m_Data.FrameStartsNs;
            int lo = 0, hi = starts.Count - 2, found = -1;
            if (hi < 0 || timeNs < starts[0] || timeNs >= starts[starts.Count - 1])
                return -1;
            while (lo <= hi)
            {
                var mid = (lo + hi) >> 1;
                if (starts[mid] <= timeNs)
                {
                    found = mid;
                    lo = mid + 1;
                }
                else
                    hi = mid - 1;
            }
            return found;
        }

        /// <summary>Selects the next/previous spike after the current selection and scrolls to it. False if none.</summary>
        public bool SelectSpike(int direction)
        {
            if (m_IsSpike == null)
                return false;
            var n = m_IsSpike.Length;
            var from = direction > 0 ? (HasSelection ? SelLast + 1 : 0) : (HasSelection ? SelFirst - 1 : n - 1);
            for (var i = from; i >= 0 && i < n; i += direction)
            {
                if (!m_IsSpike[i])
                    continue;
                SelFirst = SelLast = i;
                m_PendingReveal = i;
                return true;
            }
            return false;
        }

        int m_PendingReveal = -1;

        /// <summary>Draws the chart. Returns true when the selection changed.</summary>
        public bool Draw(Rect rect, ProfileData data, int thread)
        {
            Prepare(data, thread);
            var n = m_Duration.Length;
            var changed = false;

            var barWidth = Mathf.Max(k_MinBarWidth, rect.width / Mathf.Max(1, n));
            var visible = Mathf.Max(1, Mathf.FloorToInt(rect.width / barWidth));
            var needsScroll = n > visible;
            var chart = rect;
            if (needsScroll)
                chart.height -= k_ScrollbarHeight;

            if (m_PendingReveal >= 0)
            {
                if (m_PendingReveal < m_Scroll || m_PendingReveal >= m_Scroll + visible)
                    m_Scroll = m_PendingReveal - visible / 2f;
                m_PendingReveal = -1;
            }
            m_Scroll = Mathf.Clamp(m_Scroll, 0, Mathf.Max(0, n - visible));
            var first = Mathf.FloorToInt(m_Scroll);

            EditorGUI.DrawRect(chart, EditorGUIUtility.isProSkin ? new Color(0.13f, 0.13f, 0.13f) : new Color(0.8f, 0.8f, 0.8f));
            float Y(long ns) => chart.yMax - Mathf.Min(1f, ns / (float)m_ScaleNs) * (chart.height - 14);

            // 60 / 30 fps guides.
            foreach (var (ns, label) in new[] { (k_Frame60, "16.7ms"), (k_Frame30, "33.3ms") })
            {
                if (ns > m_ScaleNs)
                    continue;
                var y = Y(ns);
                EditorGUI.DrawRect(new Rect(chart.x, y, chart.width, 1), k_Guide);
                GUI.Label(new Rect(chart.xMax - 44, y - 13, 44, 14), label, EditorStyles.miniLabel);
            }

            for (var i = first; i < Mathf.Min(n, first + visible + 1); i++)
            {
                var x = chart.x + (i - first) * barWidth;
                var w = Mathf.Max(1, barWidth - 1);
                if (i >= SelFirst && i <= SelLast)
                    EditorGUI.DrawRect(new Rect(x, chart.y, barWidth, chart.height), k_Selection);
                var spike = m_IsSpike[i];
                var yTotal = Y(m_Duration[i]);
                EditorGUI.DrawRect(new Rect(x, yTotal, w, chart.yMax - yTotal), spike ? k_Spike : k_Bar);
                var yCpu = Y(Math.Min(m_Cpu[i], m_Duration[i]));
                EditorGUI.DrawRect(new Rect(x, yCpu, w, chart.yMax - yCpu), spike ? k_SpikeCpu : k_BarCpu);
                if (m_Duration[i] > m_ScaleNs) // clipped: mark the top
                    EditorGUI.DrawRect(new Rect(x, chart.y + 13, w, 2), Color.red);
            }

            GUI.Label(new Rect(chart.x + 4, chart.y + 1, chart.width - 8, 14), HeaderText(), EditorStyles.miniLabel);

            if (needsScroll)
            {
                var bar = new Rect(rect.x, chart.yMax, rect.width, k_ScrollbarHeight);
                m_Scroll = GUI.HorizontalScrollbar(bar, m_Scroll, visible, 0, n);
            }

            // Input
            var e = Event.current;
            int FrameUnder(Vector2 p) => Mathf.Clamp(first + Mathf.FloorToInt((p.x - chart.x) / barWidth), 0, n - 1);
            switch (e.type)
            {
                case EventType.MouseMove when chart.Contains(e.mousePosition):
                    var hover = FrameUnder(e.mousePosition);
                    if (hover != m_Hover)
                    {
                        m_Hover = hover;
                        GUI.changed = true;
                    }
                    break;
                case EventType.ScrollWheel when chart.Contains(e.mousePosition) && needsScroll:
                    m_Scroll += (Mathf.Abs(e.delta.x) > Mathf.Abs(e.delta.y) ? e.delta.x : e.delta.y) * Mathf.Max(1, visible / 40f);
                    e.Use();
                    break;
                case EventType.MouseDown when chart.Contains(e.mousePosition) && e.button == 0:
                    if (e.clickCount == 2)
                    {
                        ClearSelection();
                        changed = true;
                    }
                    else
                    {
                        var f = FrameUnder(e.mousePosition);
                        if (e.shift && HasSelection)
                        {
                            SelFirst = Math.Min(SelFirst, f);
                            SelLast = Math.Max(SelLast, f);
                            changed = true;
                        }
                        else
                        {
                            m_DragAnchor = f;
                            SelFirst = SelLast = f;
                        }
                    }
                    e.Use();
                    break;
                case EventType.MouseDrag when m_DragAnchor >= 0:
                    // Dragging past the edges scrolls.
                    if (e.mousePosition.x > chart.xMax)
                        m_Scroll += 1;
                    else if (e.mousePosition.x < chart.x)
                        m_Scroll -= 1;
                    var g = FrameUnder(e.mousePosition);
                    SelFirst = Math.Min(m_DragAnchor, g);
                    SelLast = Math.Max(m_DragAnchor, g);
                    e.Use();
                    break;
                case EventType.MouseUp when m_DragAnchor >= 0:
                    m_DragAnchor = -1;
                    changed = true;
                    e.Use();
                    break;
            }
            if (!chart.Contains(e.mousePosition) && e.type == EventType.MouseMove && m_Hover >= 0)
                m_Hover = -1;
            return changed;
        }

        string HeaderText()
        {
            if (m_Hover >= 0 && m_Hover < m_Duration.Length)
                return $"Frame {m_Hover}: {Ms(m_Duration[m_Hover])} ms, CPU {Ms(m_Cpu[m_Hover])} ms" + (m_IsSpike[m_Hover] ? "  (spike)" : "");
            if (HasSelection)
            {
                long total = 0, cpu = 0;
                for (var i = SelFirst; i <= SelLast; i++)
                {
                    total += m_Duration[i];
                    cpu += m_Cpu[i];
                }
                var count = SelLast - SelFirst + 1;
                return count == 1
                    ? $"Frame {SelFirst}: {Ms(total)} ms, CPU {Ms(cpu)} ms  (double-click to clear)"
                    : $"Frames {SelFirst}–{SelLast} ({count}): {Ms(total)} ms, avg {Ms(total / count)} ms/frame, CPU {Ms(cpu)} ms  (double-click to clear)";
            }
            return $"{m_Duration.Length} frames ({m_Data.FrameSource}) — median {Ms(m_Median)} ms, p95 {Ms(m_P95)} ms, max {Ms(m_Max)} ms, " +
                   $"{m_SpikeCount} spike{(m_SpikeCount == 1 ? "" : "s")}. Click / drag / shift-click to select frames";
        }

        static string Ms(long ns) => (ns / 1e6).ToString("0.0");

        /// <summary>Durations and spike flags for reports (same thread choice as the last draw).</summary>
        public static List<(int index, long durationNs)> TopFrames(ProfileData data, int count)
        {
            var list = new List<(int, long)>();
            for (var i = 0; i < data.FrameCount; i++)
                list.Add((i, data.FrameStartsNs[i + 1] - data.FrameStartsNs[i]));
            list.Sort((a, b) => b.Item2.CompareTo(a.Item2));
            if (list.Count > count)
                list.RemoveRange(count, list.Count - count);
            return list;
        }
    }
}
