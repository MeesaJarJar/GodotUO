// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using Godot;

namespace GUO.Renderer.Normals
{
    /// <summary>
    /// PORT DEVIATION (GUO): staff diagnostics — a translucent green tint over
    /// every drawn static whose normal map is baked. The tint is a plain sprite
    /// draw right after the static's own art, so it is per visible object, costs
    /// one quad each, and touches neither the light pass nor depth.
    ///
    /// The same frame also records which static graphics were drawn, so the
    /// Normals gump's "Bake visible" can enqueue exactly what is on screen.
    /// </summary>
    internal static class NormalOverlay
    {
        /// <summary>Draw the green tint over baked statics.</summary>
        internal static bool Enabled;

        /// <summary>Record drawn static graphics (the gump is open).</summary>
        internal static bool Track;

        private static readonly HashSet<ushort> _baked = new();
        private static HashSet<ushort> _seen = new();
        private static HashSet<ushort> _previous = new();
        private static int _drawn;
        private static int _drawnLastFrame;

        internal static int DrawnLastFrame => _drawnLastFrame;
        internal static int BakedCount => _baked.Count;
        internal static IReadOnlyCollection<ushort> LastDrawnGraphics => _previous;

        internal static void SetBaked(IEnumerable<int> ids)
        {
            _baked.Clear();
            if (ids == null)
            {
                return;
            }

            foreach (int id in ids)
            {
                if (id is >= 0 and <= ushort.MaxValue)
                {
                    _baked.Add((ushort)id);
                }
            }
        }

        internal static bool Baked(ushort graphic) => _baked.Contains(graphic);

        /// <summary>Called once per world draw, before the statics draw.</summary>
        internal static void BeginFrame()
        {
            _previous = _seen;
            _seen = new HashSet<ushort>();
            _drawnLastFrame = _drawn;
            _drawn = 0;
        }

        /// <summary>Records that this graphic was drawn (cheap; gump-open only).</summary>
        internal static void NoteDrawn(ushort graphic)
        {
            if (Track)
            {
                _seen.Add(graphic);
            }
        }

        /// <summary>
        /// One drawn static/multi: record it, and tint its art rect when the
        /// overlay is on and its normal is baked. Uses the same anchor/size as
        /// View.DrawStatic (x -= W/2-22, y -= H-44, dest = art pixel size), so
        /// the green covers exactly the sprite, meshed or not.
        /// </summary>
        internal static void DrawStatic(UltimaBatcher2D batcher, ushort graphic,
            int posX, int posY, float depth)
        {
            NoteDrawn(graphic);
            if (!Enabled || !_baked.Contains(graphic))
            {
                return;
            }

            ref readonly SpriteInfo art = ref Client.Game.UO.Arts.GetArt(graphic);
            if (art.Texture == null || art.UV.Width <= 0 || art.UV.Height <= 0)
            {
                return;
            }

            int w = (art.UV.Width >> 1) - 22;
            int h = art.UV.Height - 44;
            Tint(batcher, posX - w, posY - h, art.UV.Width, art.UV.Height, depth + 0.49f);
        }

        internal static void Tint(UltimaBatcher2D batcher, int x, int y, int w, int h, float depth)
        {
            if (w <= 0 || h <= 0)
            {
                return;
            }

            _drawn++;
            Texture2D dot = SolidColorTextureCache.GetTexture(new GUO.Compat.Color(0, 255, 0));
            var uv = new GUO.Compat.Rectangle(0, 0, 1, 1);
            var hue = ShaderHueTranslator.GetHueVector(0, false, 0.35f);
            batcher.Draw(dot, new GUO.Compat.Rectangle(x, y, w, h), uv, hue, depth);
        }
    }
}
