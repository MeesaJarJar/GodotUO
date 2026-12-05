// SPDX-License-Identifier: BSD-2-Clause

using GUO.Configuration;
using GUO.Assets;
using GUO.Renderer;
using GUO.Compat;
using System;

namespace GUO.Game.GameObjects
{
    internal sealed partial class Land
    {
        public override bool Draw(UltimaBatcher2D batcher, int posX, int posY, float depth)
        {
            if (!AllowedToDraw || IsDestroyed)
            {
                return false;
            }

            // PORT DEVIATION (GUO): pick up theme changes (see
            // GameObject.ResolveTheme); themed land draws the variant PNG.
            ResolveTheme();

            //Engine.DebugInfo.LandsRendered++;

            Vector3 hueVec = ResolveLandDrawHue();

            if (IsStretched)
            {
                posY += Z << 2;

                ref readonly var texmapInfo = ref Client.Game.UO.Texmaps.GetTexmap(
                    Client.Game.UO.FileManager.TileData.LandData[Graphic].TexID
                );

                // PORT DEVIATION (GUO): stretched land is drawn by the chunk
                // mesh (ADR-0004), and UltimaBatcher2D.DrawStretchedLand
                // throws: a canvas quad cannot carry per-vertex normals. A
                // stretched tile that reaches here outside a mesh -- changed
                // without its chunk being rebuilt -- is drawn flat instead of
                // crashing the frame.
                if (texmapInfo.Texture != null && InChunkMesh)
                {
                    batcher.DrawStretchedLand(
                        texmapInfo.Texture,
                        new Vector2(posX, posY),
                        texmapInfo.UV,
                        ref YOffsets,
                        ref NormalTop,
                        ref NormalRight,
                        ref NormalLeft,
                        ref NormalBottom,
                        hueVec,
                        depth + 0.5f
                    );
                }
                else
                {
                    DrawStatic(
                        batcher,
                        Graphic,
                        posX,
                        posY,
                        hueVec,
                        depth,
                        ThemedVariant
                    );
                }
            }
            else
            {
                return DrawFlat(batcher, posX, posY, hueVec, depth, null);
            }

            return true;
        }


        // PORT DEVIATION (GUO): cold canvas recovery shares flat-land preparation.
        // It does not rerun GameObject.Draw or mutable mobile/effect simulation.
        internal void ReplayFlatCover(UltimaBatcher2D batcher, int group)
        {
            if (IsStretched || !AllowedToDraw || IsDestroyed) return;
            ResolveTheme();
            DrawFlat(batcher, RealScreenPosition.X, RealScreenPosition.Y,
                ResolveLandDrawHue(), CalculateDepthZ(), group);
        }

        private Vector3 ResolveLandDrawHue()
        {
            ushort hue = Hue;

            if (ProfileManager.CurrentProfile.HighlightGameObjects && SelectedObject.Object == this)
            {
                hue = Constants.HIGHLIGHT_CURRENT_OBJECT_HUE;
            }
            else if (
                ProfileManager.CurrentProfile.NoColorObjectsOutOfRange
                && Distance > World.ClientViewRange
            )
            {
                hue = Constants.OUT_RANGE_COLOR;
            }
            else if (World.Player.IsDead && ProfileManager.CurrentProfile.EnableBlackWhiteEffect)
            {
                hue = Constants.DEAD_RANGE_COLOR;
            }

            Vector3 hueVec;
            if (hue != 0)
            {
                hueVec.X = hue - 1;
                hueVec.Y = IsStretched
                    ? ShaderHueTranslator.SHADER_LAND_HUED
                    : ShaderHueTranslator.SHADER_HUED;
            }
            else
            {
                hueVec.X = 0;
                hueVec.Y = IsStretched
                    ? ShaderHueTranslator.SHADER_LAND
                    : ShaderHueTranslator.SHADER_NONE;
            }
            hueVec.Z = 1f;

            return hueVec;
        }

        private bool DrawFlat(UltimaBatcher2D batcher, int posX, int posY, Vector3 hueVec, float depth, int? recoveryGroup)
        {
                ref readonly var artInfo = ref Client.Game.UO.Arts.GetLand(Graphic);

                // PORT DEVIATION (GUO): themed land draws the variant PNG.
                Godot.Texture2D texture = ThemedVariant?.Texture;
                Rectangle uv = default;
                if (texture != null)
                {
                    // PORT DEVIATION (GUO): theme files are whole images; the L4
                    // lab serves cells of an atlas page. One field carries both.
                    uv = ThemedVariant.Uv;
                }
                else
                {
                    if (artInfo.Texture == null)
                    {
                        return true;
                    }

                    texture = artInfo.Texture;
                    uv = artInfo.UV;
                }

                {
                    // PORT DEVIATION (GUO): Enhanced HD flat land. Native
                    // dest footprint at 1/k, chosen filter for HD only.
                    // Native art keeps Nearest; Auto uses nearest mipmaps
                    // unless HD scale equals the current zoom.
#if GUO_LABS
                    // Loose flat land is not meshed, so it has no CUSTOM0.w;
                    // the lab returns a forced per-class material, or null for
                    // native water/unknown art.
                    Godot.ShaderMaterial landMaterial = recoveryGroup.HasValue ||
                        GUO.Renderer.DepthWorldProbe.Enabled
                        ? null
                        : GUO.Labs.ProceduralTerrain.ProceduralTerrainLab.MaterialFor(OriginalGraphic);
#else
                    Godot.ShaderMaterial landMaterial = null;
#endif
                    if (ThemedVariant == null && (Client.Game.UO.Arts.TryGetHd(true, Graphic, out Godot.Texture2D hdTex, out Rectangle hdUv, out _, out _) || Client.Game.UO.Arts.TryGetSr(true, Graphic, out hdTex, out hdUv, out _, out _)))
                    {
                        var pos = new Vector2(posX, posY);
                        var hdScale = new Vector2((float)uv.Width / hdUv.Width, (float)uv.Height / hdUv.Height);
                        EmitFlat(batcher, recoveryGroup, hdTex, pos, hdUv, hueVec, 0f, Vector2.Zero, hdScale, SpriteEffects.None, depth + 0.5f, landMaterial);

                        return true;
                    }

                    var pos2 = new Vector2(posX, posY);
                    var scale = Vector2.One;

                    EmitFlat(batcher, recoveryGroup,
                        texture,
                        pos2,
                        uv,
                        hueVec,
                        0f,
                        Vector2.Zero,
                        scale,
                        SpriteEffects.None,
                        depth + 0.5f,
                        landMaterial
                    );
                }
            return true;
        }

        private static void EmitFlat(UltimaBatcher2D batcher, int? recoveryGroup,
            Godot.Texture2D texture, Vector2 position, Rectangle? source, Vector3 hue,
            float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects, float depth,
            Godot.ShaderMaterial material = null)
        {
            if (recoveryGroup.HasValue)
            {
                // PORT DEVIATION (GUO): ordered flat-land replay records its own
                // native quad; the L4 procedural material is canvas-only.
                batcher.ReplayOrderedFlatLand(texture, position, source.Value, hue, scale, recoveryGroup.Value);
                return;
            }

#if GUO_LABS
            if (material != null)
            {
                // PORT DEVIATION (GUO): loose flat land under its per-class
                // procedural material, one sprite at a time.
                batcher.DrawLand(texture, position, source, hue, rotation, origin,
                    scale, effects, depth, material);
                return;
            }
#endif

            batcher.Draw(texture, position, source, hue, rotation, origin, scale, effects, depth);
        }

        public override bool CheckMouseSelection()
        {
            if (IsStretched)
            {
                return SelectedObject.IsPointInStretchedLand(
                    ref YOffsets,
                    RealScreenPosition.X,
                    RealScreenPosition.Y + (Z << 2)
                );
            }

            return SelectedObject.IsPointInLand(RealScreenPosition.X, RealScreenPosition.Y);
        }
    }
}
