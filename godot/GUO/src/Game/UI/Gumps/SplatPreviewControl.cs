// SPDX-License-Identifier: BSD-2-Clause

using System;
using Godot;
using GUO.Assets;
using GUO.Compat;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Input;
using GUO.Renderer;
using Control = GUO.Game.UI.Controls.Control;
using Color = Godot.Color;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): draws the MoGe splat for the current paperdoll
    /// loadout where the flat doll would be. The gaussian cloud is rasterised
    /// on the CPU into a texture per yaw step: the gump canvas cannot draw the
    /// world's splat mesh reliably, and a texture always draws.
    /// Mouse-over yaws it a few degrees from the front; a click hands control
    /// back to the flat doll.
    /// </summary>
    internal sealed class SplatPreviewControl : Control
    {
        private const float MaxYaw = 12f;
        private const float StepDegrees = 2f;

        private readonly PaperDollGump _gump;
        private SplatLodChain _chain;
        private readonly ImageTexture[] _textures = new ImageTexture[13];
        private readonly int[] _quads = new int[13];
        private float _yaw;
        private bool _logged;

        public SplatPreviewControl(PaperDollGump gump, int x, int y, int width, int height)
        {
            _gump = gump;
            X = x;
            Y = y;
            Width = width < 16 ? 257 : width;
            Height = height < 16 ? 341 : height;
            AcceptMouseInput = true;
            CanMove = false;
        }

        public Action Clicked { get; set; }

        /// <summary>True once a yaw step has produced a texture with pixels.</summary>
        public bool HasMesh => _textures[Math.Clamp((int)MathF.Round(_yaw / StepDegrees), -6, 6) + 6] != null;

        public void SetChain(SplatLodChain chain)
        {
            if (ReferenceEquals(_chain, chain))
            {
                return;
            }

            _chain = chain;
            Array.Clear(_textures, 0, _textures.Length);
            Array.Clear(_quads, 0, _quads.Length);
            _yaw = 0f;
            EnsureTexture(0);
        }

        public override void Update()
        {
            base.Update();
            if (_chain == null || IsDisposed)
            {
                return;
            }

            Point mouse = Mouse.Position;
            int left = _gump.X + X;
            int top = _gump.Y + Y;
            bool over = mouse.X >= left && mouse.X < left + Width && mouse.Y >= top && mouse.Y < top + Height;
            float target = over
                ? Math.Clamp((mouse.X - (left + Width * 0.5f)) / (Width * 0.5f), -1f, 1f) * MaxYaw
                : 0f;

            if (Math.Abs(target - _yaw) > 0.2f)
            {
                _yaw += (target - _yaw) * 0.2f;
                EnsureTexture(_yaw);
            }
        }

        protected override void OnMouseDown(int x, int y, MouseButtonType button)
        {
            if (button == MouseButtonType.Left)
            {
                Clicked?.Invoke();
            }

            base.OnMouseDown(x, y, button);
        }

        public override bool AddToRenderLists(RenderLists renderLists, int x, int y, ref float layerDepthRef)
        {
            if (_chain == null || !IsVisible)
            {
                return false;
            }

            int step = Math.Clamp((int)MathF.Round(_yaw / StepDegrees), -6, 6);
            ImageTexture texture = _textures[step + 6] ?? EnsureTexture(step * StepDegrees);
            if (texture == null)
            {
                return false;
            }

            float layerDepth = layerDepthRef;
            var rect = new Rectangle(x, y, Width, Height);
            renderLists.AddGumpNoAtlas(batcher =>
            {
                batcher.Draw(texture, rect, ShaderHueTranslator.GetHueVector(0), layerDepth);
                return true;
            });

            return true;
        }

        private ImageTexture EnsureTexture(float yawDegrees)
        {
            int step = Math.Clamp((int)MathF.Round(yawDegrees / StepDegrees), -6, 6);
            int index = step + 6;
            if (_textures[index] != null)
            {
                return _textures[index];
            }

            ImageTexture built = BuildTexture(step * StepDegrees, out int quads);
            _textures[index] = built;
            _quads[index] = quads;
            return built;
        }

        private ImageTexture BuildTexture(float yawDegrees, out int quads)
        {
            quads = 0;
            try
            {
                SplatSet set = _chain.Levels[0];
                int count = set.Gaussians.Length;

                // Fit by the projected silhouette, not the 3D bounds: the depth
                // extent of a relief would otherwise decide the size and shrink
                // the doll. Sample the cloud at unit scale.
                int stride = Math.Max(1, count / 2000);
                float minX = float.MaxValue, maxX = float.MinValue;
                float minY = float.MaxValue, maxY = float.MinValue;
                for (int i = 0; i < count; i += stride)
                {
                    SplatGaussian g = set.Gaussians[i];
                    SplatBatcher.IsoPoint(1f, yawDegrees, g.X, g.Y, g.Z, out float px, out float py);
                    minX = Math.Min(minX, px);
                    maxX = Math.Max(maxX, px);
                    minY = Math.Min(minY, py);
                    maxY = Math.Max(maxY, py);
                }

                float projectedWidth = Math.Max(0.001f, maxX - minX);
                float projectedHeight = Math.Max(0.001f, maxY - minY);
                float scale = Math.Min(Width * 0.95f / projectedWidth, Height * 0.95f / projectedHeight);
                float offsetX = (minX + maxX) * 0.5f * scale;
                float offsetY = (minY + maxY) * 0.5f * scale;

                SplatBatcher.BakeLevel(set, scale, yawDegrees, 1f,
                    out float[] pos, out Color[] colors, out _, out quads);

                if (quads <= 0)
                {
                    GD.Print($"[GUO] paperdoll splat: 0 quads (scale {scale:0.###})");
                    return null;
                }

                var image = Image.CreateEmpty(Width, Height, false, Image.Format.Rgba8);
                image.Fill(Colors.Transparent);

                float cx = Width * 0.5f;
                float cy = Height * 0.5f;

                for (int q = 0; q < quads; q++)
                {
                    int v = q * 6;
                    float sx = 0f, sy = 0f;
                    float quadMinX = float.MaxValue, quadMaxX = float.MinValue;
                    float quadMinY = float.MaxValue, quadMaxY = float.MinValue;
                    for (int i = 0; i < 6; i++)
                    {
                        float px = pos[(v + i) * 3];
                        float py = pos[(v + i) * 3 + 1];
                        sx += px;
                        sy += py;
                        quadMinX = Math.Min(quadMinX, px);
                        quadMaxX = Math.Max(quadMaxX, px);
                        quadMinY = Math.Min(quadMinY, py);
                        quadMaxY = Math.Max(quadMaxY, py);
                    }

                    // MoGe's camera convention is mirrored against the art's
                    // x axis; fold it back around the control centre.
                    sx = cx - (sx / 6f - offsetX);
                    sy = cy + (sy / 6f - offsetY);
                    float rx = Math.Max(0.6f, (quadMaxX - quadMinX) * 0.5f);
                    float ry = Math.Max(0.6f, (quadMaxY - quadMinY) * 0.5f);
                    Color colour = colors[v];

                    int x0 = Math.Max(0, (int)(sx - rx));
                    int x1 = Math.Min(Width - 1, (int)(sx + rx));
                    int y0 = Math.Max(0, (int)(sy - ry));
                    int y1 = Math.Min(Height - 1, (int)(sy + ry));

                    for (int y = y0; y <= y1; y++)
                    {
                        float dy = (y - sy) / ry;
                        for (int x = x0; x <= x1; x++)
                        {
                            float dx = (x - sx) / rx;
                            float d = dx * dx + dy * dy;
                            if (d > 1f)
                            {
                                continue;
                            }

                            float a = colour.A * (1f - d * 0.7f);
                            if (a <= 0.01f)
                            {
                                continue;
                            }

                            Color under = image.GetPixel(x, y);
                            float na = a + under.A * (1f - a);
                            if (na <= 0.001f)
                            {
                                continue;
                            }

                            image.SetPixel(x, y, new Color(
                                (colour.R * a + under.R * under.A * (1f - a)) / na,
                                (colour.G * a + under.G * under.A * (1f - a)) / na,
                                (colour.B * a + under.B * under.A * (1f - a)) / na,
                                na));
                        }
                    }
                }

                if (!_logged)
                {
                    _logged = true;
                    GD.Print($"[GUO] paperdoll splat: rasterised {quads} quads, projected {projectedWidth:0.###}x{projectedHeight:0.###}, scale {scale:0.###}");
                }

                return ImageTexture.CreateFromImage(image);
            }
            catch (Exception e)
            {
                GD.Print($"[GUO] paperdoll splat: raster failed: {e.Message}");
                quads = 0;
                return null;
            }
        }

        public string Describe()
        {
            int step = Math.Clamp((int)MathF.Round(_yaw / StepDegrees), -6, 6) + 6;
            return _chain == null
                ? "no chain"
                : $"gaussians {_chain.Levels[0].Gaussians.Length}, quads {_quads[step]}, texture {(_textures[step] != null ? "yes" : "no")}";
        }
    }
}
