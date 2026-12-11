// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): live light-effects overlay (-lightstats). Shows what
// the speed lighting pass actually received this frame: every light's source,
// radius, energy, reach and shadow row, plus the pass and cache counters. It
// exists to diagnose lights vanishing near walls; it draws over the world and
// never changes state.
using System;
using System.Collections.Generic;
using System.Text;
using Godot;
using GUO.Configuration;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Renderer;
using GUO.Renderer.DepthWorld;
using GUO.Renderer.Lights;
using GUO.Renderer.SpeedMode;
using GUO.Utility;
using GUO.Compat;

namespace GUO.Game.UI.Gumps
{
    internal sealed class LightStatsGump : Gump
    {
        private static Point _lastPosition = new Point(-1, -1);
        private readonly AlphaBlendControl _background;
        private readonly List<GameScene.SpeedLightDebugEntry> _entries = new List<GameScene.SpeedLightDebugEntry>(8);
        private readonly StringBuilder _builder = new StringBuilder(4096);
        private uint _nextRefresh;
        private string _cache = string.Empty;

        private long _prevDraws, _prevReachUploads, _prevGridTicks, _prevReachTicks;
        private uint _prevSampleTicks;
        private double _drawsPerSecond, _reachUploadsPerSecond, _gridMs, _reachMs;

        public LightStatsGump(World world, int x, int y) : base(world, 0, 0)
        {
            CanMove = true;
            CanCloseWithEsc = false;
            CanCloseWithRightClick = true;
            AcceptMouseInput = true;
            AcceptKeyboardInput = false;

            GUO.Game.Scenes.StaticDrawStats.Enabled = true;
            GUO.Game.Scenes.StaticDrawStats.Reset();

            X = _lastPosition.X <= 0 ? x : _lastPosition.X;
            Y = _lastPosition.Y <= 0 ? y : _lastPosition.Y;
            Width = 640;
            Height = 180;

            Add(_background = new AlphaBlendControl(0.72f) { Width = Width, Height = Height });
            LayerOrder = UILayer.Over;
            WantUpdateSize = false;
        }

        public override void Dispose()
        {
            GUO.Game.Scenes.StaticDrawStats.Enabled = false;
            base.Dispose();
        }

        public override void Update()
        {
            base.Update();
            if (IsDisposed || Time.Ticks < _nextRefresh) return;
            uint now = Time.Ticks;
            _nextRefresh = now + 200;

            GameScene scene = Client.Game.GetScene<GameScene>();
            if (scene == null || !World.InGame) return;

            GameScene.SpeedLightDebugInfo info = scene.GetSpeedLightDebug();
            scene.GetSpeedLightDebugEntries(_entries);
            Profile profile = ProfileManager.CurrentProfile;

            GameScene.SpeedLightDebugInfo frame = info;
            SpeedModeBindings.Frame published = SpeedModeBindings.Current;

            float level = MathF.Max(World.Light.Personal, 32 - World.Light.Overall) * 0.03125f;

            // Per-second deltas; the pass counters are cumulative.
            uint elapsed = now - _prevSampleTicks;
            if (_prevSampleTicks != 0 && elapsed > 0)
            {
                _drawsPerSecond = (OrderedWorldDevice.SpeedLightDrawCalls - _prevDraws) * 1000.0 / elapsed;
                _reachUploadsPerSecond = (OrderedWorldDevice.SpeedReachUploads - _prevReachUploads) * 1000.0 / elapsed;
                double freq = System.Diagnostics.Stopwatch.Frequency / 1000.0;
                _gridMs = (SpeedLightFrame.GridTicks - _prevGridTicks) / freq;
                _reachMs = (SpeedLightFrame.ReachTicks - _prevReachTicks) / freq;
            }
            _prevDraws = OrderedWorldDevice.SpeedLightDrawCalls;
            _prevReachUploads = OrderedWorldDevice.SpeedReachUploads;
            _prevGridTicks = SpeedLightFrame.GridTicks;
            _prevReachTicks = SpeedLightFrame.ReachTicks;
            _prevSampleTicks = now;

            _builder.Clear();
            _builder.Append("GUO light effects\n");
            _builder.Append($"mode  active={SpeedModeDebug.Active} req={SpeedModeDebug.Requested} sup={SpeedModeDebug.Supported}");
            if (!string.IsNullOrEmpty(SpeedModeDebug.UnavailableReason)) _builder.Append($" reason={SpeedModeDebug.UnavailableReason}");
            _builder.Append('\n');
            _builder.Append($"world player={World.Player.X},{World.Player.Y},{World.Player.Z} map={World.Map.Index}");
            _builder.Append($" inGame={World.InGame} noDrawRoofs={scene.SpeedNoDrawRoofs} maxZ={scene.SpeedMaxDrawZ}\n");
            _builder.Append($"light overall={World.Light.Overall} personal={World.Light.Personal} level={level:0.00}");
            _builder.Append($" roofShare={frame.RoofShare:0.00} amb={frame.AmbR:0.00},{frame.AmbG:0.00},{frame.AmbB:0.00}\n");
            _builder.Append($"prof  range={profile?.SpeedModeLightRange}% bright={profile?.SpeedModeLightBrightness}%");
            _builder.Append($" sun={profile?.SpeedModeAmbientBrightness}% lampShadows={profile?.SpeedModeLampShadows}");
            _builder.Append($" sunShadows={profile?.SpeedModeSunShadows} ao={profile?.SpeedModeAmbientOcclusion}");
            _builder.Append($" shadows={GuoEffectPolicy.EnhancedShadowsProduced}\n");
            _builder.Append($" frame offers={frame.Offers} origin={frame.OriginX},{frame.OriginY} soften={frame.Soften}");
            _builder.Append($" atlas={(frame.AtlasValid ? "yes" : "no")} lamps3d={frame.Lamp3dCount} seq={published.Sequence}");
            _builder.Append($" target={(published.LightTarget != null ? "yes" : "no")} surface={(published.Surface != null ? "yes" : "no")}");
            _builder.Append($" amb={published.Ambient.X:0.00},{published.Ambient.Y:0.00},{published.Ambient.Z:0.00}\n");
            _builder.Append($"pass  draws={OrderedWorldDevice.SpeedLightDrawCalls} (+{_drawsPerSecond:0.0}/s)");
            _builder.Append($" reachUploads={OrderedWorldDevice.SpeedReachUploads} (+{_reachUploadsPerSecond:0.0}/s)");
            _builder.Append($" lightReady={scene.UseSpeedLights} grid={_gridMs:0.0}ms reach={_reachMs:0.0}ms");
            _builder.Append($" gridBuilds={GameScene.SpeedGridBuilds} gridHits={GameScene.SpeedGridHits}\n");
            // PORT DEVIATION (GUO): which rebuild cause fired, and its cost.
            _builder.Append($"grid  forced={GameScene.SpeedGridForced} set={GameScene.SpeedGridLayoutChanged}");
            _builder.Append($" content={GameScene.SpeedGridContentChanged}");
            _builder.Append($" last={GameScene.SpeedGridLastTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.0}ms\n");
            // PORT DEVIATION (GUO): the SpeedShadow stage split, and whether the
            // window/god-ray gather was replayed from its cache this frame.
            _builder.Append($"shad  grid={GameScene.SpeedShadowGridMs:0.00} phys={GameScene.SpeedShadowPhysicalMs:0.00}");
            _builder.Append($" scan={GameScene.SpeedShadowScanMs:0.00} cast={GameScene.SpeedShadowCastMs:0.00}ms");
            _builder.Append($" winCache={GameScene.SpeedShadowWindowHits}/{GameScene.SpeedShadowWindowMisses}\n");
            // PORT DEVIATION (GUO): mobile shadow pipeline counters.
            _builder.Append($"mob   captured={scene.SpeedMobileCaptureCount} quads={scene.SpeedMobileQuadCount}");
            _builder.Append($" lamps={scene.SpeedMobileLampCount} stamps={scene.SpeedMobileStampCount}\n");
            _builder.Append($"cursor on={GUO.Renderer.Lights.RealtimeLightEffects.CursorOn}");
            _builder.Append($" at={GUO.Renderer.Lights.RealtimeLightEffects.CursorX:0.00},{GUO.Renderer.Lights.RealtimeLightEffects.CursorY:0.00}");
            _builder.Append($" r={GUO.Renderer.Lights.RealtimeLightEffects.CursorRadius}");
            _builder.Append($" frame={scene.SpeedLightCount} last={scene.SpeedLightLastX},{scene.SpeedLightLastY}\n");
            // PORT DEVIATION (GUO): why statics are (not) instanced this frame.
            _builder.Append($"depth admitted={GUO.Renderer.DepthWorldProbe.FrameAdmitted}");
            _builder.Append($" resident={GUO.Renderer.DepthWorldProbe.ResidentEnabled}");
            _builder.Append($" gpuWorld={GUO.Renderer.GpuWorld.Building}");
            _builder.Append($" enhancedHD={profile?.EnhancedHD == true}\n");
            _builder.Append($"chunk {GUO.Game.Map.ChunkMesh.InstanceSummary()}\n");
            _builder.Append($"reach computes={GUO.Renderer.Lights.RealtimeLightField.SpeedReachComputes}");
            _builder.Append($" hits={GUO.Renderer.Lights.RealtimeLightField.SpeedReachHits}");
            _builder.Append($" hashCalls={GUO.Renderer.Lights.RealtimeLightField.SpeedHashCalls}");
            _builder.Append($" hashMs={GUO.Renderer.Lights.RealtimeLightField.SpeedHashTicks * 1000L / System.Diagnostics.Stopwatch.Frequency}");
            // PORT DEVIATION (GUO): the reach cache's aging, so a recompute burst
            // (the old whole-cache wipe) is visible here.
            _builder.Append($" cache={scene.SpeedReachCached} computed={scene.SpeedReachLastComputed}");
            _builder.Append($" evicted={scene.SpeedReachLastEvicted}\n");

            if (_entries.Count == 0)
            {
                _builder.Append("L0    (no light source reached the pass this frame)\n");
            }
            else
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    GameScene.SpeedLightDebugEntry e = _entries[i];
                    _builder.Append($"L{i}    {e.X},{e.Y},{e.Z} r={e.Radius} e={e.Energy:0.00}");
                    _builder.Append($" reach={e.ReachSide}x{e.ReachScale} row={e.ShadowRow} px={e.PixelRadius:0}\n");
                }
            }
            // PORT DEVIATION (GUO): which statics the sorted pass draws this
            // window; shown when -lightstats is open.
            if (GUO.Game.Scenes.StaticDrawStats.Enabled)
            {
                _builder.Append($"sta   {GUO.Game.Scenes.StaticDrawStats.Total:N0} static draws this window\n");
                foreach (var e in GUO.Game.Scenes.StaticDrawStats.Top(12))
                {
                    ref GUO.Assets.StaticTiles td = ref Client.Game.UO.FileManager.TileData.StaticData[e.Graphic];
                    string name = td.Name ?? string.Empty;
                    if (name.Length > 28) name = name.Substring(0, 28);
                    _builder.Append($"{e.Graphic:X4} {e.Count,6}  {name,-28} f={((ulong)td.Flags):X}\n");
                }
                GUO.Game.Scenes.StaticDrawStats.Reset();
            }
            _builder.Append("Double-click to compact; right-click closes.");

            _cache = _builder.ToString();
            Vector2 size = Fonts.Bold.MeasureString(_cache);
            _background.Width = Width = (int)(size.X + 20);
            _background.Height = Height = (int)(size.Y + 18);
            WantUpdateSize = true;
        }

        public override bool AddToRenderLists(RenderLists renderLists, int x, int y, ref float layerDepthRef)
        {
            if (!base.AddToRenderLists(renderLists, x, y, ref layerDepthRef)) return false;
            float layerDepth = layerDepthRef;
            Vector3 hue = ShaderHueTranslator.GetHueVector(0);
            renderLists.AddGumpNoAtlas(batcher =>
            {
                batcher.DrawString(Fonts.Bold, _cache, x + 10, y + 8, hue, layerDepth);
                return true;
            });
            return true;
        }

        protected override void OnDragEnd(int x, int y)
        {
            base.OnDragEnd(x, y);
            _lastPosition.X = ScreenCoordinateX;
            _lastPosition.Y = ScreenCoordinateY;
        }

        protected override void OnMove(int x, int y)
        {
            base.OnMove(x, y);
            _lastPosition.X = ScreenCoordinateX;
            _lastPosition.Y = ScreenCoordinateY;
        }
    }
}
