// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): -sr4xstats overlay: SuperRes 4x generation stats.

using GUO.Assets;
using GUO.Compat;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Input;
using GUO.Renderer;
using GUO.Renderer.SuperRes;
using GUO.Utility;
using System;
using System.IO;
using System.Xml;

namespace GUO.Game.UI.Gumps
{
    internal class Sr4xGump : Gump
    {
        private static Point _last_position = new Point(-1, -1);

        private uint _time_to_update;
        private readonly AlphaBlendControl _trans;
        private string _cacheText = string.Empty;

        public Sr4xGump(World world, int x, int y) : base(world, 0, 0)
        {
            CanMove = true;
            CanCloseWithEsc = true;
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

            RefreshText();
        }

        public override GumpType GumpType => GumpType.Sr4x;

        public bool IsMinimized { get; set; }

        public static void Show(World world)
        {
            try
            {
                if (world == null) return;
                Sr4xGump gump = Managers.UIManager.GetGump<Sr4xGump>();
                if (gump == null || gump.IsDisposed)
                {
                    gump = new Sr4xGump(world, 100, 100);
                    Managers.UIManager.Add(gump);
                }
                else
                {
                    gump.IsVisible = true;
                    gump.SetInScreen();
                }
            }
            catch
            {
            }
        }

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

            if (IsDisposed) return;

            if (Time.Ticks > _time_to_update)
            {
                _time_to_update = Time.Ticks + 1000;
                RefreshText();
            }
        }

        private void RefreshText()
        {
            int pending = 0;
            int completed = 0;
            int done = 0;
            int failed = 0;
            int srCachedArt = 0;
            int srCachedGump = 0;
            int srCachedTex = 0;
            string backend = "?";

            try { pending = SrRequestQueue.PendingCount; } catch { }
            try { completed = SrRequestQueue.CompletedCount; } catch { }
            try { done = SrRequestQueue.TotalCompleted; } catch { }
            try { failed = SrRequestQueue.TotalFailed; } catch { }
            try { backend = SrWorker.Backend ?? "?"; } catch { }

            try
            {
                var uo = Client.Game?.UO;
                if (uo?.Arts != null) srCachedArt = uo.Arts.SrCachedCount;
                if (uo?.Gumps != null) srCachedGump = uo.Gumps.SrCachedCount;
                if (uo?.Texmaps != null) srCachedTex = uo.Texmaps.SrCachedCount;
            }
            catch
            {
            }

            int srDone = SrDoneCount();

            Span<char> span = stackalloc char[512];
            ValueStringBuilder sb = new ValueStringBuilder(span);

            if (IsMinimized)
            {
                sb.Append($"SR: {srDone}  pending: {pending}");
            }
            else
            {
                sb.Append($"SR done: {srDone}\n");
                sb.Append($"SR queued: {pending}  in-flight: {completed}\n");
                sb.Append($"SR generated: {done}  failed: {failed}\n");
                sb.Append($"SR cached: {srCachedArt + srCachedGump + srCachedTex}");
                sb.Append($" (art {srCachedArt} gump {srCachedGump} tex {srCachedTex})\n");
                sb.Append($"Anim: pending {SrRequestQueue.AnimPending} done {SrRequestQueue.AnimCompleted} failed {SrRequestQueue.AnimFailed}\n");
                sb.Append($"Worker: {backend}");
            }

            _cacheText = sb.ToString();
            sb.Dispose();

            Vector2 size = Fonts.Bold.MeasureString(_cacheText);

            _trans.Width = Width = (int)(size.X + 20);
            _trans.Height = Height = (int)(size.Y + 20);
            WantUpdateSize = true;
        }

        private static int SrDoneCount()
        {
            try
            {
                return CountPngs(Path.Combine(ArtLoader.OverrideDir(), "SR4x"));
            }
            catch
            {
                return 0;
            }
        }

        private static int CountPngs(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
                int n = 0;
                foreach (string _ in Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories)) n++;
                return n;
            }
            catch
            {
                return 0;
            }
        }

        public override bool AddToRenderLists(RenderLists renderLists, int x, int y, ref float layerDepthRef)
        {
            if (!base.AddToRenderLists(renderLists, x, y, ref layerDepthRef))
            {
                return false;
            }
            float layerDepth = layerDepthRef;

            Vector3 hueVector = ShaderHueTranslator.GetHueVector(0x0481);

            renderLists.AddGumpNoAtlas(
                batcher =>
                {
                    batcher.DrawString(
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
