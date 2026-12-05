// SPDX-License-Identifier: BSD-2-Clause
// GUO (ours): freeze/hang breadcrumbs for the exported client, especially the
// browser where a stuck main thread cannot be inspected live. Every frame we
// measure the gap since the last one; a gap over SlowMs prints how long it was
// and the last few events that preceded it (clips, plays, churn). A 30 s ticker
// prints heap and FPS so a slow leak shows up before the lockup.
using System;
using System.Diagnostics;
using Godot;

namespace GUO.Utility
{
    internal static class FrameWatch
    {
        private const double SlowMs = 750;
        private const int Notes = 8;

        private static readonly string[] _ring = new string[Notes];
        private static int _next;
        private static int _count;
        private static long _last;
        private static double _statsAt;
        private static long _clips;
        private static long _frames;

        /// <summary>Remember one event, newest kept; printed when a frame stalls.</summary>
        internal static void Note(string text)
        {
            _ring[_next] = $"{Godot.Time.GetTicksMsec() / 1000.0:0.0}s {text}";
            _next = (_next + 1) % Notes;
            if (_count < Notes)
            {
                _count++;
            }
        }

        internal static void Clip()
        {
            _clips++;
        }

        internal static void Tick()
        {
            long now = Stopwatch.GetTimestamp();

            if (_last != 0)
            {
                double ms = (now - _last) * 1000.0 / Stopwatch.Frequency;
                if (ms > SlowMs)
                {
                    Report(ms);
                }
            }

            _last = now;
            _frames++;

            double seconds = Godot.Time.GetTicksMsec() / 1000.0;
            if (seconds - _statsAt >= 30.0)
            {
                _statsAt = seconds;
                int[] cuts = GUO.Renderer.UltimaBatcher2D.LastCuts;
                int batches = GUO.Renderer.UltimaBatcher2D.LastKinds.Batches;

                GD.Print($"[GUO] stats t={seconds:0}s frames={_frames} clips={_clips} " +
                         $"heap={GC.GetTotalMemory(false) / 1048576.0:0.0}MB " +
                         $"static={Performance.GetMonitor(Performance.Monitor.MemoryStatic) / 1048576.0:0.0}MB " +
                         $"draws={(int)Godot.RenderingServer.GetRenderingInfo(Godot.RenderingServer.RenderingInfo.TotalDrawCallsInFrame)} " +
                         $"prims={(int)Godot.RenderingServer.GetRenderingInfo(Godot.RenderingServer.RenderingInfo.TotalPrimitivesInFrame)} " +
                         $"batches={batches} cuts(mat={cuts[2]},clip={cuts[5]},cover={cuts[1]},begin={cuts[6]}) " +
                         $"stAdm(head={GUO.Game.Scenes.GameScene.StaticsHeadMs:0.0}," +
                         $"alpha={GUO.Game.Scenes.GameScene.StaticsAlphaMs:0.0}," +
                         $"tail={GUO.Game.Scenes.GameScene.StaticsTailMs:0.0}) " +
                         $"pages={GUO.Renderer.TextureAtlas.PagesSummary()} " +
                         $"fps={Engine.GetFramesPerSecond():0.0}");
            }
        }

        private static void Report(double ms)
        {
            GD.Print($"[GUO] slow frame {ms:0}ms fps={Engine.GetFramesPerSecond():0.0} after:");
            for (int i = 0; i < _count; i++)
            {
                GD.Print("   " + _ring[(_next - 1 - i + Notes * 2) % Notes]);
            }
        }
    }
}
