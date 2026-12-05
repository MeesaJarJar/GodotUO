// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GUO.Utility;

/// <summary>Main-thread diagnostic wall times, never GPU or exclusive CPU time.</summary>
internal static class RuntimeTimings
{
    // PORT DEVIATION (GUO): fine-grained scopes for the world draw, enabled
    // with GUO_PERF_RUNTIME_ATTRIBUTION=1; all are main-thread, never GPU.
    // Frame is the wall-clock period between successive _Process entries and
    // the only safe denominator: every other scope nests inside it or inside
    // Process.
    internal enum Stage { Process, Input, Packets, Plugins, SceneUpdate, UiUpdate, Pacing, Cursor, Audio, QueuedActions, Draw, DrawBegin, PerObject, PostFxId, MeshSprite, SpriteDraw, CoverDraw, CoverSeek, Gather, RecordsFind, Quad, ResidentAdd, ResidentMerge, ResidentUpload, ResidentRender, ResidentDraws, TextureSetRT, SurfaceRT, LightsRT, SoftenRT, SurfaceTexturesRT, SurfaceDrawLoop, Frame, Count }
    internal static bool Enabled;
    private static readonly long[] Ticks = new long[(int)Stage.Count];
    private static readonly long[] Calls = new long[(int)Stage.Count];
    internal static long Now() => Enabled ? Stopwatch.GetTimestamp() : 0;
    internal static long Elapsed(long start) => Enabled && start != 0 ? Stopwatch.GetTimestamp() - start : 0;
    internal static long Add(Stage stage, long start)
    {
        if (!Enabled || start == 0) return 0;
        long now = Stopwatch.GetTimestamp();
        Ticks[(int)stage] += now - start;
        Calls[(int)stage]++;
        return now;
    }
    internal static void Reset()
    {
        Array.Clear(Ticks);
        Array.Clear(Calls);
        Array.Clear(_deltaMark);
        Array.Clear(_deltaCalls);
        _frameLast = 0;
    }

    // PORT DEVIATION (GUO): the true frame period, sampled at the top of
    // _Process; the -profile header needs it because Process includes Draw.
    private static long _frameLast;

    internal static void FrameTick()
    {
        // Disabled frames clear the mark so enabling never reports the gap.
        if (!Enabled) { _frameLast = 0; return; }
        long now = Stopwatch.GetTimestamp();
        if (_frameLast != 0)
        {
            Ticks[(int)Stage.Frame] += now - _frameLast;
            Calls[(int)Stage.Frame]++;
        }
        _frameLast = now;
    }

    // PORT DEVIATION (GUO): delta sampling for the -profile overlay: the time in
    // a stage since the previous call, so the gump can show ms/frame.
    private static readonly long[] _deltaMark = new long[(int)Stage.Count];
    private static readonly long[] _deltaCalls = new long[(int)Stage.Count];

    internal static void ResetDeltas()
    {
        for (int i = 0; i < (int)Stage.Count; i++)
        {
            _deltaMark[i] = Ticks[i];
            _deltaCalls[i] = Calls[i];
        }
    }

    internal static double TakeMs(Stage stage)
    {
        int i = (int)stage;
        long ticks = Ticks[i];
        double ms = (ticks - _deltaMark[i]) * 1000.0 / Stopwatch.Frequency;
        _deltaMark[i] = ticks;
        return ms;
    }

    // For scopes recorded once per frame but read less often: the mean per-call
    // time since the previous call, which is the frame period for Stage.Frame.
    internal static double TakeAverageMs(Stage stage)
    {
        int i = (int)stage;
        long calls = Calls[i];
        long count = calls - _deltaCalls[i];
        double total = (Ticks[i] - _deltaMark[i]) * 1000.0 / Stopwatch.Frequency;
        _deltaMark[i] = Ticks[i];
        _deltaCalls[i] = calls;
        return count > 0 ? total / count : 0;
    }
    // Called outside the timed interval. Process includes the other stages;
    // Draw includes existing world/UI scopes. Do not add overlapping totals.
    internal static Dictionary<string, object> Report(long draws)
    {
        var result = new Dictionary<string, object>();
        for (int i = 0; i < (int)Stage.Count; i++)
            result[((Stage)i).ToString()] = new Dictionary<string, object>
            {
                ["calls"] = Calls[i],
                ["total_ms"] = Math.Round(Ticks[i] * 1000.0 / Stopwatch.Frequency, 4),
                ["ms_per_draw"] = draws > 0 ? Math.Round(Ticks[i] * 1000.0 / Stopwatch.Frequency / draws, 6) : 0.0,
            };
        return result;
    }
}
