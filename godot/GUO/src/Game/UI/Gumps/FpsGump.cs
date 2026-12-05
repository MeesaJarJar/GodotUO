// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): -fps overlay has no upstream counterpart. All FPS,
// draw-time, object, splat and memory counters in one place.

using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Input;
using GUO.Renderer;
using GUO.Utility;
using GUO.Compat;
using System;
using System.Xml;

namespace GUO.Game.UI.Gumps
{
    internal class FpsGump : Gump
    {
        private static Point _last_position = new Point(-1, -1);

        private uint _timeToUpdate;
        private readonly AlphaBlendControl _trans;
        private string _cacheText = string.Empty;

        // Rolling frame-ms window between 1s refreshes.
        private int _frames;
        private double _sumMs, _minMs = double.MaxValue, _maxMs;
        private double _avgMs, _minDisp, _maxDisp;

        public FpsGump(World world, int x, int y) : base(world, 0, 0)
        {
            CanMove = true;
            CanCloseWithEsc = false;
            CanCloseWithRightClick = true;
            AcceptMouseInput = true;
            AcceptKeyboardInput = false;

            X = _last_position.X <= 0 ? x : _last_position.X;
            Y = _last_position.Y <= 0 ? y : _last_position.Y;
            Width = 100;
            Height = 30;

            Add
            (
                _trans = new AlphaBlendControl(.7f)
                {
                    Width = Width,
                    Height = Height
                }
            );

            LayerOrder = UILayer.Over;

            WantUpdateSize = false;
        }

        public override GumpType GumpType => GumpType.Fps;

        /// <summary>Compact single-line view (double-click toggles).</summary>
        public bool IsMinimized { get; set; }

        protected override bool OnMouseDoubleClick(int x, int y, MouseButtonType button)
        {
            if (button == MouseButtonType.Left)
            {
                IsMinimized = !IsMinimized;

                return true;
            }

            return false;
        }

        public override void Update()
        {
            base.Update();

            if (IsDisposed)
            {
                return;
            }

            // Every frame: feed the ms window. Time.Delta is seconds/frame.
            double ms = Time.Delta * 1000.0;
            if (ms >= 0 && ms < 1000)
            {
                _frames++;
                _sumMs += ms;
                if (ms < _minMs) _minMs = ms;
                if (ms > _maxMs) _maxMs = ms;
            }

            if (Time.Ticks < _timeToUpdate)
            {
                return;
            }

            _timeToUpdate = Time.Ticks + 1000;

            if (_frames > 0)
            {
                _avgMs = _sumMs / _frames;
                _minDisp = _minMs;
                _maxDisp = _maxMs;
            }
            _frames = 0;
            _sumMs = 0;
            _minMs = double.MaxValue;
            _maxMs = 0;

            GameScene scene = Client.Game.GetScene<GameScene>();

            Span<char> span = stackalloc char[2048];
            ValueStringBuilder sb = new ValueStringBuilder(span);

            uint fps = CUOEnviroment.CurrentRefreshRate;

            if (IsMinimized)
            {
                sb.Append($"FPS: {fps} ({_avgMs:0.0}ms)");
            }
            else
            {
                sb.Append($"- FPS: {fps}  frame {_avgMs:0.0}ms (min {_minDisp:0.0} max {_maxDisp:0.0})\n");

                // Draw times from the profiler when it runs (DepthWorldProbe uncapped enables it).
                if (Profiler.Enabled)
                {
                    double prep = Profiler.GetContext(Profiler.ProfilerContext.RENDER_FRAME_WORLD_PREPARE).AverageTime;
                    double world = Profiler.GetContext(Profiler.ProfilerContext.RENDER_FRAME_WORLD).AverageTime;
                    double ui = Profiler.GetContext(Profiler.ProfilerContext.RENDER_FRAME_UI).AverageTime;
                    double upd = Profiler.GetContext(Profiler.ProfilerContext.UPDATE_WORLD).AverageTime;
                    sb.Append($"- draw: prepare {prep:0.0}ms world {world:0.0}ms ui {ui:0.0}ms update {upd:0.0}ms\n");
                }
                else
                {
                    sb.Append($"- draw: profiler off (uncapped speed mode enables it)\n");
                }

                // Godot renderer counters (GetRenderingInfo returns ulong).
                int draws = (int)Godot.RenderingServer.GetRenderingInfo(Godot.RenderingServer.RenderingInfo.TotalDrawCallsInFrame);
                int objects = (int)Godot.RenderingServer.GetRenderingInfo(Godot.RenderingServer.RenderingInfo.TotalObjectsInFrame);
                int prims = (int)Godot.RenderingServer.GetRenderingInfo(Godot.RenderingServer.RenderingInfo.TotalPrimitivesInFrame);
                long vram = (long)Godot.RenderingServer.GetRenderingInfo(Godot.RenderingServer.RenderingInfo.VideoMemUsed);
                sb.Append($"- godot: draws {draws} objects {objects} prims {prims} vram {vram >> 20}MB\n");

                // PORT DEVIATION (GUO): who is issuing the draws. The batcher's
                // own counters show what it submitted and what broke its runs;
                // the rest of the renderer's draw calls are the UI/gumps.
                int Cut(UltimaBatcher2D.CutReason reason) => UltimaBatcher2D.LastCuts[(int)reason];
                sb.Append($"- submit: cmds {UltimaBatcher2D.LastFrame.Commands} items {UltimaBatcher2D.LastFrame.Items} " +
                          $"texSwitch {UltimaBatcher2D.LastFrame.TextureSwitches} estBatches {UltimaBatcher2D.LastKinds.Batches} " +
                          $"world/ui ≈ {UltimaBatcher2D.LastKinds.Batches}/{Math.Max(0, draws - UltimaBatcher2D.LastKinds.Batches)}\n");
                sb.Append($"- kinds: rect {UltimaBatcher2D.LastKinds.Rects} affine {UltimaBatcher2D.LastKinds.Affine} " +
                          $"mesh {UltimaBatcher2D.LastKinds.Meshes} tri {UltimaBatcher2D.LastKinds.Triangles} " +
                          $"cover {UltimaBatcher2D.LastKinds.CoverMeshes} coverRuns {UltimaBatcher2D.LastKinds.CoverRuns}\n");
                sb.Append($"- cuts: begin {Cut(UltimaBatcher2D.CutReason.Begin)} mat {Cut(UltimaBatcher2D.CutReason.Material)} " +
                          $"clip {Cut(UltimaBatcher2D.CutReason.Clip)} cover {Cut(UltimaBatcher2D.CutReason.Cover)} " +
                          $"offset {Cut(UltimaBatcher2D.CutReason.Offset)} sampler {Cut(UltimaBatcher2D.CutReason.Sampler)}\n");
                sb.Append($"- statics: head {GUO.Game.Scenes.GameScene.StaticsHeadMs:0.00}ms " +
                          $"alpha {GUO.Game.Scenes.GameScene.StaticsAlphaMs:0.00}ms " +
                          $"tail {GUO.Game.Scenes.GameScene.StaticsTailMs:0.00}ms | " +
                          $"cot {GUO.Game.Scenes.GameScene.StaticsCotMs:0.00}ms " +
                          $"hue {GUO.Game.Scenes.GameScene.StaticsHueMs:0.00}ms " +
                          $"draw {GUO.Game.Scenes.GameScene.StaticsAppendMs:0.00}ms\n");

                if (scene != null && World.InGame)
                {
                    scene.GetFpsViewStats(out int mobiles, out int items, out int statics, out int multis, out int lands, out int fx);
                    int rendered = scene.RenderedObjectsCount;
                    int worldMobs = World.Mobiles.Count;
                    int worldItems = World.Items.Count;
                    sb.Append($"- view: {rendered} drawn (mob {mobiles} item {items} static {statics} multi {multis} land {lands} fx {fx})\n");
                    sb.Append($"- world: {worldMobs} mobiles {worldItems} items\n");
                }
                else
                {
                    sb.Append($"- view: (not in game)\n");
                }

                // Splats: placements, gaussian totals, batcher accounting.
                int staged = scene != null ? scene.SplatCount : 0;
                int live = 0, full = 0;
                long lod0 = 0, drawnG = 0;
                if (scene != null)
                {
                    scene.GetSplatStats(out live, out full, out lod0, out drawnG);
                }
                sb.Append($"- splats: {staged} staged {live} live lod0 {lod0} drawn {drawnG} full {full}/{live}\n");
                sb.Append($"- batcher: built {SplatBatcher.LastBuilt} skip alpha {SplatBatcher.LastSkippedAlpha} degen {SplatBatcher.LastSkippedDegenerate} data {SplatBatcher.LastSkippedData}\n");

                if (scene != null && World.InGame)
                {
                    float zoom = scene.Camera.Zoom;
                    bool atFloor = zoom <= scene.Camera.ZoomMin;
                    sb.Append($"- camera: zoom {zoom:0.00} (min {scene.Camera.ZoomMin:0.00} max {scene.Camera.ZoomMax:0.00}) floor-full {(atFloor ? "yes" : "no")}\n");
                }

                long managed = GC.GetTotalMemory(false);
                sb.Append($"- mem: managed {managed >> 20}MB video {vram >> 20}MB");
            }

            _cacheText = sb.ToString();

            sb.Dispose();

            Vector2 size = Fonts.Bold.MeasureString(_cacheText);

            _trans.Width = Width = (int)(size.X + 20);
            _trans.Height = Height = (int)(size.Y + 20);
            WantUpdateSize = true;
        }

        public override bool AddToRenderLists(RenderLists renderLists, int x, int y, ref float layerDepthRef)
        {
            if (!base.AddToRenderLists(renderLists, x, y, ref layerDepthRef))
            {
                return false;
            }
            float layerDepth = layerDepthRef;

            Vector3 hueVector = ShaderHueTranslator.GetHueVector(0);

            uint fps = CUOEnviroment.CurrentRefreshRate;
            if (fps >= 50)
            {
                hueVector.X = 0x44; // green
            }
            else if (fps >= 25)
            {
                hueVector.X = 0x34; // yellow
            }
            else if (fps >= 15)
            {
                hueVector.X = 0x31; // orange
            }
            else
            {
                hueVector.X = 0x20; // red
            }

            hueVector.Y = 1;

            renderLists.AddGumpNoAtlas(
                batcher =>
                {
                    batcher.DrawString
                    (
                        Fonts.Bold,
                        _cacheText,
                        x + 10,
                        y + 10,
                        hueVector,
                        layerDepth
                    );
                    return true;
                }
            );

            return true;
        }

        public override void Save(XmlTextWriter writer)
        {
            base.Save(writer);

            writer.WriteAttributeString("minimized", IsMinimized.ToString());
        }

        public override void Restore(XmlElement xml)
        {
            base.Restore(xml);

            bool.TryParse(xml.GetAttribute("minimized"), out bool b);
            IsMinimized = b;
        }

        protected override void OnDragEnd(int x, int y)
        {
            base.OnDragEnd(x, y);
            _last_position.X = ScreenCoordinateX;
            _last_position.Y = ScreenCoordinateY;
        }

        protected override void OnMove(int x, int y)
        {
            base.OnMove(x, y);

            _last_position.X = ScreenCoordinateX;
            _last_position.Y = ScreenCoordinateY;
        }
    }
}
