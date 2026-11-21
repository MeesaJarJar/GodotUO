// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Renderer;
using GUO.Renderer.Atmosphere;
using GUO.Utility;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): where the frame's main-thread time actually goes.
    /// Two sections: the world stages (PerfStages) and the engine-side scopes
    /// (RuntimeTimings: Process, Draw, Pacing, UiUpdate, Audio, QueuedActions).
    /// Main-thread CPU only: GPU time is not observable this way.
    /// </summary>
    internal sealed class FrameProfileGump : Gump
    {
        private const int W = 640;
        private const int ROWS = (int)PerfStages.Stage.Count;
        private const int RT_ROWS = 6;
        private const int RT_PROCESS = 0;
        private const int RT_DRAW = 1;
        private const int ROW_H = 16;
        // PORT DEVIATION (GUO): the per-frame splits under the stage rows.
        private const int GATHER_ROWS = 4;
        private const int ATMO_ROWS = 1;

        private static readonly RuntimeTimings.Stage[] _rtStages =
        {
            RuntimeTimings.Stage.Process,
            RuntimeTimings.Stage.Draw,
            RuntimeTimings.Stage.Pacing,
            RuntimeTimings.Stage.UiUpdate,
            RuntimeTimings.Stage.Audio,
            RuntimeTimings.Stage.QueuedActions,
        };

        private readonly Label _header;
        private readonly Label _engineHeader;
        private readonly Label[] _rows = new Label[ROWS];
        private readonly Label[] _gatherRows = new Label[GATHER_ROWS];
        private readonly Label[] _atmoRows = new Label[ATMO_ROWS];
        private readonly Label[] _rtRows = new Label[RT_ROWS];
        private readonly double[] _ema = new double[ROWS];
        private readonly double[] _ms = new double[ROWS];
        private readonly int[] _drawn = new int[ROWS];
        private readonly double[] _rtEma = new double[RT_ROWS];
        private readonly bool _perfWasEnabled;
        private readonly bool _runtimeWasEnabled;
        private ulong _nextRefresh;
        private long _prevBuilds;
        private double _emaBuilds;
        // PORT DEVIATION (GUO): churn counters are monotonic, diffed per frame.
        private long _prevDirty, _prevAdd, _prevClr, _prevStale, _prevGathers, _prevReused, _prevEvicted;
        private double _churnDirty;
        private long _churnAdd, _churnAddDelta, _churnClr, _churnClrDelta, _churnStale, _churnStaleDelta;
        private long _churnGathers, _churnGathersDelta, _churnReused, _churnReusedDelta, _churnEvicted, _churnEvictedDelta;
        private long _meshClear, _meshClearDelta, _softClear, _softClearDelta, _creates, _createsDelta;
        private long _prevMeshClear, _prevSoftClear, _prevCreates;
        private long _sets, _setsDelta, _prevSets;
        private long _fail, _failDelta, _prevFail, _still, _stillDelta, _prevStill;
        private long _theme, _themeDelta, _prevTheme;
        private int _liveChunks;

        public FrameProfileGump(World world) : base(world, 200, 80)
        {
            _perfWasEnabled = PerfStages.Enabled;
            _runtimeWasEnabled = RuntimeTimings.Enabled;
            PerfStages.Enabled = true;
            RuntimeTimings.Enabled = true;
            RuntimeTimings.ResetDeltas();

            CanMove = true;
            CanCloseWithRightClick = true;

            int height = 46 + ROWS * ROW_H + (GATHER_ROWS + ATMO_ROWS) * ROW_H + 24 + RT_ROWS * ROW_H;
            Add(new AlphaBlendControl(0.85f)
            {
                Width = W, Height = height, AcceptMouseInput = false, CanMove = false
            });
            Add(new Label("Frame profile (main-thread ms/frame, smoothed)", true, 0x0481)
            {
                X = 10, Y = 6
            });
            _header = new Label("", true, 0x0386, W - 20, 1) { X = 10, Y = 26 };
            Add(_header);

            int y = 46;
            for (int i = 0; i < ROWS; i++)
            {
                _rows[i] = new Label("", true, 0x0021, W - 20, 1) { X = 10, Y = y };
                Add(_rows[i]);
                y += ROW_H;
            }

            // PORT DEVIATION (GUO): -profile splits of the two largest stages.
            for (int i = 0; i < GATHER_ROWS; i++)
            {
                _gatherRows[i] = new Label("", true, 0x0481, W - 20, 1) { X = 10, Y = y };
                Add(_gatherRows[i]);
                y += ROW_H;
            }

            for (int i = 0; i < ATMO_ROWS; i++)
            {
                _atmoRows[i] = new Label("", true, 0x0481, W - 20, 1) { X = 10, Y = y };
                Add(_atmoRows[i]);
                y += ROW_H;
            }

            Add(_engineHeader = new Label("engine (inclusive scopes — nested, do not sum)", true, 0x0481, W - 20, 1)
            {
                X = 10, Y = y + 4
            });
            y += 24;
            for (int i = 0; i < RT_ROWS; i++)
            {
                _rtRows[i] = new Label("", true, 0x0481, W - 20, 1) { X = 10, Y = y };
                Add(_rtRows[i]);
                y += ROW_H;
            }

            Width = W;
            Height = height;
            SetInScreen();
        }

        public override void Update()
        {
            base.Update();
            if (IsDisposed)
            {
                return;
            }

            PerfStages.Take(_ms, _drawn);
            long builds = GUO.Game.Map.ChunkMesh.BuildCount;
            _emaBuilds = _emaBuilds * 0.9 + (builds - _prevBuilds) * 0.1;
            _prevBuilds = builds;
            // PORT DEVIATION (GUO): churn counters are monotonic; diff them here so
            // the numbers are per frame regardless of when in the tick the gump
            // audio/UI update runs.
            var churn = GUO.Game.Map.ChunkMesh.DirtyMarks - _prevDirty;
            _prevDirty = GUO.Game.Map.ChunkMesh.DirtyMarks;
            _churnDirty = _churnDirty * 0.9 + churn * 0.1;
            _churnAdd = GUO.Game.Map.ChunkMesh.AddCalls; _churnAddDelta = _churnAdd - _prevAdd; _prevAdd = _churnAdd;
            _churnClr = GUO.Game.Map.ChunkMesh.ClearCalls; _churnClrDelta = _churnClr - _prevClr; _prevClr = _churnClr;
            _churnStale = GUO.Game.Map.ChunkMesh.StaleDirty; _churnStaleDelta = _churnStale - _prevStale; _prevStale = _churnStale;
            _churnGathers = GUO.Game.Map.ChunkMesh.GatherCalls; _churnGathersDelta = _churnGathers - _prevGathers; _prevGathers = _churnGathers;
            _churnReused = GUO.Game.Map.ChunkMesh.PoolReused; _churnReusedDelta = _churnReused - _prevReused; _prevReused = _churnReused;
            _churnEvicted = GUO.Game.Map.ChunkMesh.PoolEvicted; _churnEvictedDelta = _churnEvicted - _prevEvicted; _prevEvicted = _churnEvicted;
            _meshClear = GUO.Game.Map.ChunkMesh.MeshClearCalls; _meshClearDelta = _meshClear - _prevMeshClear; _prevMeshClear = _meshClear;
            _softClear = GUO.Game.Map.ChunkMesh.MeshSoftClearCalls; _softClearDelta = _softClear - _prevSoftClear; _prevSoftClear = _softClear;
            _creates = GUO.Game.Map.ChunkMesh.ChunkCreates; _createsDelta = _creates - _prevCreates; _prevCreates = _creates;
            _sets = GUO.Game.Map.ChunkMesh.DirtySets; _setsDelta = _sets - _prevSets; _prevSets = _sets;
            _fail = GUO.Game.Map.ChunkMesh.BuildFailures; _failDelta = _fail - _prevFail; _prevFail = _fail;
            _still = GUO.Game.Map.ChunkMesh.BuildStillDirty; _stillDelta = _still - _prevStill; _prevStill = _still;
            _theme = GUO.Game.Managers.ThemeManager.ReapplyCalls; _themeDelta = _theme - _prevTheme; _prevTheme = _theme;
            for (int i = 0; i < ROWS; i++)
            {
                _ema[i] = _ema[i] * 0.9 + _ms[i] * 0.1;
            }

            // PORT DEVIATION (GUO): one-line spike log. When a single frame costs
            // far more than the running average, write what was happening so a
            // one-frame hitch (a mobile walking into view, a mask allocation, an
            // atlas rebuild) names itself instead of needing to be caught live.
            LogSpike();

            for (int i = 0; i < RT_ROWS; i++)
            {
                double ms = RuntimeTimings.TakeMs(_rtStages[i]);
                _rtEma[i] = _rtEma[i] * 0.9 + ms * 0.1;
            }

            ulong now = Godot.Time.GetTicksMsec();
            if (now < _nextRefresh)
            {
                return;
            }

            _nextRefresh = now + 250;

            // PORT DEVIATION (GUO): chunk census for the header. Cheap enough at
            // the 250 ms refresh; not called per frame.
            var censusScene = Client.Game?.GetScene<GameScene>();
            _liveChunks = censusScene?.LiveChunkCount ?? 0;

            var order = new List<int>(ROWS);
            double total = 0;
            for (int i = 0; i < ROWS; i++)
            {
                total += _ema[i];
                if (_ema[i] > 0.02)
                {
                    order.Add(i);
                }
            }

            order.Sort((a, b) => _ema[b].CompareTo(_ema[a]));

            double fps = Godot.Engine.GetFramesPerSecond();
            double frame = RuntimeTimings.TakeAverageMs(RuntimeTimings.Stage.Frame);
            if (frame <= 0.01)
            {
                frame = fps > 0.1 ? 1000.0 / fps : 0;
            }

            // Process includes Draw and Draw includes the world stages, so each
            // figure is reported against the measured frame, never summed.
            double draw = _rtEma[RT_DRAW];
            double process = _rtEma[RT_PROCESS];
            double unmeasured = Math.Max(0, draw - total);
            double update = Math.Max(0, process - draw);
            double outside = Math.Max(0, frame - process);

            _header.Text = $"frame {frame:0.00}ms | world {total:0.00} ({Percent(total, frame):0}%)"
                           + $" | draw {draw:0.00} ({Percent(draw, frame):0}%) +{unmeasured:0.00}"
                           + $" | upd {update:0.00} | out {outside:0.00}";

            for (int i = 0; i < ROWS; i++)
            {
                if (i >= order.Count)
                {
                    _rows[i].Text = "";
                    continue;
                }

                int stage = order[i];
                _rows[i].Text = $"{((PerfStages.Stage)stage),-20} {_ema[stage],8:0.000} ms  {Percent(_ema[stage], frame),5:0.0}%  drawn {_drawn[stage]}";
            }

            _engineHeader.Text =
                $"engine  seen {GameScene.GatherSeen}/{Client.Game?.GetScene<GameScene>()?.RenderedObjectsCount ?? 0}"
                + $"  mesh {_emaBuilds:0.0}/f {GUO.Game.Map.ChunkMesh.LastDirtyKind}"
                + $"  builds {GUO.Game.Map.ChunkMesh.BuildsLastFrame}/f"
                + $"  live {_liveChunks} pool {GUO.Game.Map.Chunk.PoolCount}"
                + $"  dirty {GameScene.GatherDirtyChunks}"
                + $"  cap {(Godot.Engine.MaxFps == 0 ? "none" : Godot.Engine.MaxFps.ToString())}"
                + $"  dir {_churnDirty:0} g {_churnGathersDelta}"
                + $"  clear {_meshClearDelta} soft {_softClearDelta} new {_createsDelta} set {_setsDelta}"
                + $"  fail {_failDelta} still {_stillDelta} theme {_themeDelta}"
                + $"  pool {_churnReusedDelta}+{_churnEvictedDelta}-";

            // PORT DEVIATION (GUO): -profile split of Gather and Atmosphere.
            // Gather counters are the last frame's, reset in FillGameObjectList;
            // `rest` is the tile walk less the screen-position refresh it did.
            _gatherRows[0].Text =
                $"gather land {GameScene.GatherSeenLand} static {GameScene.GatherSeenStatic}"
                + $" multi {GameScene.GatherSeenMulti} other {GameScene.GatherSeenOther}"
                + $" | moved {GameScene.GatherMoved}/{GameScene.GatherSeen} mesh {GameScene.GatherInMesh}";
            _gatherRows[1].Text =
                $"  cull x {GameScene.GatherCullX} y {GameScene.GatherCullY} z {GameScene.GatherCullZ}"
                + $" alpha {GameScene.GatherCullAlpha} other {GameScene.GatherCullOther}"
                + $" | pass {GameScene.GatherPass}"
                + $" | pos {GameScene.GatherPosMs:0.00} rest {GameScene.GatherWalkMs - GameScene.GatherPosMs:0.00}";
            // PORT DEVIATION (GUO): -profile split of the rest of the Gather
            // stage: per-chunk work outside the tile walk. `other` is loop time
            // none of the blocks below covers; WidenZ nests inside `end`.
            _gatherRows[2].Text =
                $"chunks {GameScene.GatherChunks} walk {GameScene.GatherChunksWalked}"
                + $" skip clr {GameScene.GatherChunksSkipCleared}"
                + $" off {GameScene.GatherChunksSkipOffScreen} msk {GameScene.GatherChunksSkipMask}"
                + $" | begin {GameScene.GatherBeginMs:0.00} other {GameScene.GatherRestMs:0.00}"
                + $" sum {(GameScene.GatherLookupMs + GameScene.GatherReuseMs + GameScene.GatherBeginMs + GameScene.GatherWalkMs + GameScene.GatherEndMs + GameScene.GatherMeshResetMs + GameScene.GatherPostMs):0.00}";
            _gatherRows[3].Text =
                $"  walk {GameScene.GatherWalkMs:0.00} end {GameScene.GatherEndMs:0.00}"
                + $" zscan {GameScene.GatherZScanObjects}o {GameScene.GatherZScanMs:0.00} |"
                + $" mres {GameScene.GatherMeshResetMs:0.00} reuse {GameScene.GatherReuseMs:0.00}"
                + $" look {GameScene.GatherLookupMs:0.00} post {GameScene.GatherPostMs:0.00}"
                + $" | loop {GameScene.GatherLoopMs:0.00}";
            _atmoRows[0].Text =
                $"atmo emit {Atmosphere.EmitMs:0.00}"
                + $" upd {Atmosphere.UpdateMs:0.00}"
                + $" sub {Atmosphere.SubmitMs:0.00}"
                + $" | live {Atmosphere.Live}"
                + $" spawn {Atmosphere.Spawned}"
                + $" expire {Atmosphere.Expired}";

            for (int i = 0; i < RT_ROWS; i++)
            {
                _rtRows[i].Text = $"{_rtStages[i],-20} (incl.) {_rtEma[i],8:0.000} ms  {Percent(_rtEma[i], frame),5:0.0}%";
            }
        }

        private int _spikeLogs;

        /// <summary>Writes one line when this frame is far slower than the average.</summary>
        private void LogSpike()
        {
            if (_spikeLogs >= 40) return;
            double frame = 0;
            for (int i = 0; i < ROWS; i++) frame += _ms[i];
            if (frame <= 0) return;
            _frameAvg = _frameAvg <= 0 ? frame : _frameAvg * 0.98 + frame * 0.02;
            if (frame < 8 || frame < _frameAvg * 2.5) return;
            _spikeLogs++;
            var scene = Client.Game?.GetScene<GameScene>();
            Godot.GD.PrintErr(
                $"[GUO spike] world {frame:0.0} avg {_frameAvg:0.0} | "
                + $"mesh {_ms[(int)PerfStages.Stage.MeshBuild]:0.0}"
                + $" mobiles {_ms[(int)PerfStages.Stage.Mobiles]:0.0}"
                + $" gather {_ms[(int)PerfStages.Stage.Gather]:0.0}"
                + $" atmo {_ms[(int)PerfStages.Stage.Atmosphere]:0.0}"
                + $" shadow {_ms[(int)PerfStages.Stage.SpeedShadow]:0.0}"
                + $" | builds {GUO.Game.Map.ChunkMesh.BuildsLastFrame}"
                + $" dirty {GameScene.GatherDirtyChunks}"
                + $" | mobquads {scene?.SpeedMobileQuadCount ?? 0}"
                + $" moblamps {scene?.SpeedMobileLampCount ?? 0}"
                + $" stamps {scene?.SpeedMobileStampCount ?? 0}"
                + $" | reachC {GUO.Renderer.Lights.RealtimeLightField.SpeedReachComputes}"
                + $" gridB {GameScene.SpeedGridBuilds}");
        }

        private double _frameAvg;

        private static double Percent(double ms, double frame)        {
            return frame > 0.01 ? Math.Clamp(ms / frame * 100.0, 0.0, 100.0) : 0;
        }

        public override void Dispose()
        {
            PerfStages.Enabled = _perfWasEnabled;
            RuntimeTimings.Enabled = _runtimeWasEnabled;
            base.Dispose();
        }
    }
}
