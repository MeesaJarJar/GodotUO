// SPDX-License-Identifier: BSD-2-Clause

using GUO.Configuration;
using GUO.Game.Data;
using GUO.Game.Scenes;
using GUO.IO;
using GUO.Assets;
using GUO.Renderer;
using GUO.Compat;
namespace GUO.Game.GameObjects
{
    internal sealed partial class Static
    {
        private int _canBeTransparent;

        // PORT DEVIATION (GUO): a static's art is constant per graphic, but
        // every frame used to re-resolve the theme, tree/rock flags, the art
        // entry and its width/height. The -profile Statics row (8.6 ms over
        // ~600 statics) was that. The resolved quad is kept here and only the
        // screen position, hue, COT and depth are per frame. HD variants,
        // animated statics, themed variants and shadow-casting statics keep the
        // original path.
        private bool _artCached;
        private ushort _artGraphic;
        private Godot.Texture2D _artTexture;
        private Rectangle _artUv;
        private int _artWidth, _artHeight;

        public override bool TransparentTest(int z)
        {
            bool r = true;

            if (Z <= z - ItemData.Height)
            {
                r = false;
            }
            else if (z < Z && (_canBeTransparent & 0xFF) == 0)
            {
                r = false;
            }

            return r;
        }

        public override bool Draw(UltimaBatcher2D batcher, int posX, int posY, float depth)
        {
            if (!AllowedToDraw || IsDestroyed)
            {
                return false;
            }

            // PORT DEVIATION (GUO): pick up theme changes (see
            // GameObject.ResolveTheme); themed objects draw the variant PNG.
            ResolveTheme();

            ushort graphic = Graphic;
            ushort hue = Hue;
            bool partial = ItemData.IsPartialHue;

            if (ProfileManager.CurrentProfile.HighlightGameObjects && SelectedObject.Object == this)
            {
                hue = Constants.HIGHLIGHT_CURRENT_OBJECT_HUE;
                partial = false;
            }
            else if (
                ProfileManager.CurrentProfile.NoColorObjectsOutOfRange
                && Distance > World.ClientViewRange
            )
            {
                hue = Constants.OUT_RANGE_COLOR;
                partial = false;
            }
            else if (World.Player.IsDead && ProfileManager.CurrentProfile.EnableBlackWhiteEffect)
            {
                hue = Constants.DEAD_RANGE_COLOR;
                partial = false;
            }

            long stMark = PerfStages.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            bool isTree = StaticFilters.IsTree(graphic, out _);

            // Trees and foliage stay visible inside CoT circle
            bool cot = !isTree && !ItemData.IsFoliage && TransparentTest(World.Player.Z + 5);
            if (stMark != 0)
            {
                GUO.Game.Scenes.GameScene.StaticsCotMs += System.Diagnostics.Stopwatch.GetElapsedTime(stMark).TotalMilliseconds;
                stMark = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            Vector3 hueVec = ShaderHueTranslator.GetHueVector(hue, partial, AlphaHue / 255f, circletrans: cot);
            if (stMark != 0)
            {
                GUO.Game.Scenes.GameScene.StaticsHueMs += System.Diagnostics.Stopwatch.GetElapsedTime(stMark).TotalMilliseconds;
                stMark = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            if (isTree && ProfileManager.CurrentProfile.TreeToStumps)
            {
                graphic = Constants.TREE_REPLACE_GRAPHIC;
            }

            Profile pf = ProfileManager.CurrentProfile;
            bool shadowWanted = pf.ShadowsEnabled
                && !GUO.Configuration.GuoEffectPolicy.ClassicShadowsSuppressed(pf)
                && pf.ShadowsStatics
                && (isTree || ItemData.IsFoliage || StaticFilters.IsRock(graphic));

            // HD variants are a desktop concern; the browser never resolves
            // them (they used to cost three lookups per static for nothing).
            bool hdWanted = pf.EnhancedHD || pf.JarJarSuperRes
                || (pf.DlssBake && !System.OperatingSystem.IsBrowser());

            if (!shadowWanted && !hdWanted && !ItemData.IsAnimated && ThemedVariant == null)
            {
                if (!_artCached || _artGraphic != graphic)
                {
                    ref readonly var art = ref Client.Game.UO.Arts.GetArt(graphic);
                    _artTexture = art.Texture;
                    _artUv = art.UV;
                    if (_artTexture != null)
                    {
                        _artWidth = (_artUv.Width >> 1) - 22;
                        _artHeight = _artUv.Height - 44;
                        ref var entry = ref Client.Game.UO.FileManager.Arts.File.GetValidRefEntry(graphic + 0x4000);
                        entry.Width = (short)_artWidth;
                        entry.Height = (short)_artHeight;
                    }
                    _artGraphic = graphic;
                    _artCached = true;
                }

                if (_artTexture != null)
                {
                    batcher.Draw(
                        _artTexture,
                        new Godot.Vector2(posX - _artWidth, posY - _artHeight),
                        _artUv,
                        hueVec,
                        0f,
                        Godot.Vector2.Zero,
                        Godot.Vector2.One,
                        SpriteEffects.None,
                        depth + 0.5f
                    );
                }
            }
            else
            {
                DrawStaticAnimated(
                    batcher,
                    graphic,
                    posX,
                    posY,
                    hueVec,
                    shadowWanted,
                    depth,
                    ThemedVariant
                );
            }

            // PORT DEVIATION (GUO): staff Normals overlay (no-op unless the
            // gump is open and this art has a baked normal).
            DrawNormalOverlay(batcher, graphic, posX, posY, depth);

            // PORT DEVIATION (GUO): not when the sort already added it.
            if (ItemData.IsLight && !InChunkMesh && !GUO.Game.Map.ChunkMesh.UpstreamWouldMesh(this, ref ItemData))
            {
                Client.Game.GetScene<GameScene>().AddLight(this, this, posX + 22, posY + 22);
            }

            if (stMark != 0)
            {
                GUO.Game.Scenes.GameScene.StaticsAppendMs += System.Diagnostics.Stopwatch.GetElapsedTime(stMark).TotalMilliseconds;
            }

            return true;
        }

        public override bool CheckMouseSelection()
        {
            if (
                !(
                    SelectedObject.Object == this
                    || FoliageIndex != -1
                        && Client.Game.GetScene<GameScene>().FoliageIndex == FoliageIndex
                )
            )
            {
                ushort graphic = Graphic;

                bool isTree = StaticFilters.IsTree(graphic, out _);

                if (isTree && ProfileManager.CurrentProfile.TreeToStumps)
                {
                    graphic = Constants.TREE_REPLACE_GRAPHIC;
                }

                ref var index = ref Client.Game.UO.FileManager.Arts.File.GetValidRefEntry(graphic + 0x4000);

                Point position = RealScreenPosition;
                position.X -= index.Width;
                position.Y -= index.Height;

                return Client.Game.UO.Arts.PixelCheck(
                    graphic,
                    SelectedObject.TranslatedMousePositionByViewport.X - position.X,
                    SelectedObject.TranslatedMousePositionByViewport.Y - position.Y
                );
            }

            return false;
        }
    }
}
