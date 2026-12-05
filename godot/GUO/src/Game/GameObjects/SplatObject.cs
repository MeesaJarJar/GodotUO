// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using Godot;
using GUO.Compat;
using GUO.Renderer;

namespace GUO.Game.GameObjects
{
    /// <summary>
    /// A staged gaussian splat (ComfyUI multi) as a real world object: it joins
    /// the render lists at its <see cref="GameObject.CalculateDepthZ"/>, so roofs,
    /// walls and mobiles occlude it and it occludes them, and clicks pick it.
    /// Never in a chunk or a world collection: GameScene.Splats owns the
    /// instances and queues them every frame. Nothing upstream knows this type.
    /// </summary>
    internal sealed class SplatObject : GameObject
    {
        public SplatPlacement Placement;
        public readonly ArrayMesh Mesh = new();

        /// <summary>Tile-space click rect from the lod0 bounds, set at queue time.</summary>
        public Rectangle PickRect;

        /// <summary>Camera zoom at queue time.</summary>
        public float DrawZoom = 1f;

        /// <summary>
        /// At the camera's closest zoom the splat draws lod0 (every gaussian):
        /// fully zoomed in means full fidelity. Set with <see cref="DrawZoom"/>
        /// from the queue path, which knows the camera floor.
        /// </summary>
        public bool FullDetail;

        /// <summary>Level and splats drawn by the last <see cref="Draw"/> (the smoke check).</summary>
        public int LastLevel = -2;
        public int LastDrawn;

        /// <summary>
        /// The hidden original this splat replaces (AllowedToDraw=false).
        /// Clicks landing on the splat's <see cref="PickRect"/> behave exactly
        /// as if they landed on this victim (same tile/object), so doors open,
        /// signs show and containers open through the replacement. Wired by
        /// GameScene.Splats (HideSingle, theme/skin queues); the tile-scan
        /// fallback below covers re-arms that have not propagated yet. Never
        /// drawn (the victim stays AllowedToDraw=false: no visual change).
        /// </summary>
        public GameObject Victim;

        /// <summary>
        /// The victim when it is still alive, else a live tile-scan for the
        /// hidden object carrying the placement's victim graphic at this
        /// tile (null when there is none). Never returns a destroyed object.
        /// </summary>
        public bool TryGetInteractionTarget(out GameObject victim)
        {
            if (Victim != null && !Victim.IsDestroyed)
            {
                victim = Victim;
                return true;
            }

            victim = FindHiddenVictim();
            if (victim != null)
            {
                Victim = victim;
                return true;
            }

            victim = null;
            return false;
        }

        /// <summary>
        /// This splat's click target: the hidden victim when one is alive,
        /// else this (preserving the old no-op for graphic-less placements).
        /// </summary>
        public BaseGameObject ResolveInteraction()
        {
            if (TryGetInteractionTarget(out GameObject victim))
            {
                return victim;
            }

            return this;
        }

        /// <summary>
        /// Maps a picked object to its click target (splats forward to their
        /// hidden victim; everything else passes through). Call it wherever
        /// <see cref="SelectedObject.Object"/> (or LastLeftDownObject) feeds
        /// single (select/label), double (use) or target handling, so both
        /// mouse paths (world viewport picking + cursor/target) see the
        /// victim.
        /// </summary>
        public static BaseGameObject Resolve(BaseGameObject obj)
        {
            if (obj is SplatObject splat)
            {
                return splat.ResolveInteraction();
            }

            return obj;
        }

        private GameObject FindHiddenVictim()
        {
            try
            {
                if (World?.Map == null)
                {
                    return null;
                }

                if (!TryGetVictimGraphic(out ushort want) || want == 0)
                {
                    return null;
                }

                GameObject head;
                try
                {
                    head = World.Map.GetTile(X, Y, false);
                }
                catch (System.Exception)
                {
                    return null;
                }

                GameObject zMatch = null;
                GameObject anyMatch = null;
                for (GameObject o = head; o != null; o = o.TNext)
                {
                    if (ReferenceEquals(o, this) || o.IsDestroyed || o.AllowedToDraw)
                    {
                        continue;
                    }

                    bool graphicMatch = o.Graphic == want
                        || (o is Static st && st.OriginalGraphic == want)
                        || (o is Land l && l.OriginalGraphic == want);
                    if (!graphicMatch)
                    {
                        continue;
                    }

                    if (anyMatch == null)
                    {
                        anyMatch = o;
                    }

                    if (o.Z == Z)
                    {
                        zMatch = o;
                        break;
                    }
                }

                return zMatch ?? anyMatch;
            }
            catch (System.Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The replaced graphic: the placement's stored victim (parsed once
        /// at placement creation), falling back to the name scan only when
        /// it is unknown (0). Manifest names without a hex tag and preview
        /// keys have no victim: false, and the caller skips shadow/tree work.
        /// </summary>
        private bool TryGetVictimGraphic(out ushort graphic)
        {
            graphic = Placement != null ? Placement.VictimGraphic : (ushort)0;
            if (graphic != 0)
            {
                return true;
            }

            graphic = 0;
            string name = Placement?.Name;
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            for (int i = 0; i + 5 < name.Length; i++)
            {
                if (name[i] != '_')
                {
                    continue;
                }

                int v = 0;
                bool ok = true;
                for (int j = 1; j <= 4; j++)
                {
                    char c = name[i + j];
                    v <<= 4;
                    if (c >= '0' && c <= '9')
                    {
                        v |= c - '0';
                    }
                    else if (c >= 'a' && c <= 'f')
                    {
                        v |= c - 'a' + 10;
                    }
                    else if (c >= 'A' && c <= 'F')
                    {
                        v |= c - 'A' + 10;
                    }
                    else
                    {
                        ok = false;
                        break;
                    }
                }

                if (ok && v != 0)
                {
                    graphic = (ushort)v;
                    return true;
                }
            }

            return false;
        }

        private float _bakedX = float.NaN, _bakedY = float.NaN;
        private float _bakedScale = float.NaN, _bakedYaw = float.NaN;
        private float _bakedSizeMult = float.NaN, _bakedMinAlpha = float.NaN;
        private bool _bakedPink;
        private int _bakedLevel = -1;
        private float[] _basePos;
        private int _baseQuads;

        /// <summary>Force the next <see cref="Draw"/> to re-bake (call after
        /// changing <see cref="SplatPlacement.OffsetX"/>/<see cref="SplatPlacement.OffsetY"/>).</summary>
        public void InvalidateBake() => _bakedLevel = -1;

        /// <summary>
        /// Client-generated (MoGe) placement: raw single LOD chain, never
        /// LOD-decimated. The explicit flag is primary; the key prefix stays
        /// as the fallback for placements made before the flag existed.
        /// </summary>
        public static bool IsMogeRaw(SplatPlacement pl)
            => pl != null
               && (pl.RawOnly
                   || (!string.IsNullOrEmpty(pl.Name)
                       && pl.Name.StartsWith("moge:", StringComparison.Ordinal)));

        public SplatObject(World world, SplatPlacement placement) : base(world)
        {
            Placement = placement;
            Graphic = 0x0001;
            X = (ushort)placement.X;
            Y = (ushort)placement.Y;
            Z = (sbyte)placement.Z;
            PriorityZ = (sbyte)placement.Z;
            AllowedToDraw = true;
            // PushToRenderQueue skips AlphaHue 0; splats are opaque (their
            // translucency lives in the vertex colours, like foliage).
            AlphaHue = byte.MaxValue;
        }

        public override bool Draw(UltimaBatcher2D batcher, int posX, int posY, float depth)
        {
            if (!AllowedToDraw || IsDestroyed || Placement?.Chain == null)
            {
                return false;
            }

            // Blob size fattens each gaussian's radii in place (positions
            // stay on the base scale so the cloud keeps its shape).
            float radiiBoost = Placement.SizeMult > 0f ? Placement.SizeMult : 1f;
            float minAlpha = Placement.MinAlpha;
            if (minAlpha < 0f) minAlpha = 0f; else if (minAlpha > 1f) minAlpha = 1f;
            float s = Placement.Scale;
            int level = FullDetail && Placement.Chain.Count > 0
                ? 0
                : SplatBatcher.SelectLevel(Placement.Chain, DrawZoom, s);
            if (level < 0)
            {
                return false;
            }

            // PORT DEVIATION (GUO): keep a replaced lamp lit. The victim is
            // hidden, and the classic canvas light pass only collects a light
            // while its object is drawn (StaticView/MultiView call AddLight at
            // draw time), so standing in for a lamp removed its pool. Offer
            // the same light from the splat's draw, at the same tile, so MoGe
            // visibility never changes the light the world samples.
            EmitVictimLight(posX, posY);

            // Baked around the model origin; the placement offset rides the
            // mesh transform (like every mesh under the view transform).
            // Rebuilt only on level, scale, size-mult, min-alpha or yaw
            // change: a full 64800-splat build every camera step hitched the
            // game on CPU + uploads. Walking past a splat now costs one draw
            // call, no rebuild.
            float yaw = Placement.Yaw;
            // Sub-tile float offset rides the mesh origin: (dx-dy)*22 X,
            // (dx+dy)*22 Y screen px. Offset changes force a re-bake.
            float ox = RealScreenPosition.X + (Placement.OffsetX - Placement.OffsetY) * 22f;
            float oy = RealScreenPosition.Y + (Placement.OffsetX + Placement.OffsetY) * 22f;
            // Opaque mode flattens the shader falloff via UVs (uvScale < 1
            // samples near the falloff centre, so quads read solid). It is a
            // pure function of minAlpha, so the existing bake key covers it.
            float uvScale = minAlpha > 0f ? Math.Max(0.15f, 1f - minAlpha * 0.7f) : 1f;
            if (level != _bakedLevel || s != _bakedScale || yaw != _bakedYaw
                || radiiBoost != _bakedSizeMult || minAlpha != _bakedMinAlpha
                || Placement.Pink != _bakedPink)
            {
                SplatBatcher.BakeLevel(Placement.Chain.Levels[level], s, yaw, DrawZoom,
                    out float[] pos, out Godot.Color[] colors, out Godot.Vector2[] uvs, out int quads,
                    radiiBoost, minAlpha, uvScale, Placement.Pink);
                SplatBatcher.UploadBaked(Mesh, pos, colors, uvs, quads, ox, oy);
                _bakedLevel = level;
                _bakedScale = s;
                _bakedYaw = yaw;
                _bakedSizeMult = radiiBoost;
                _bakedMinAlpha = minAlpha;
                _bakedPink = Placement.Pink;
                _basePos = pos;
                _baseQuads = quads;
                _bakedX = ox;
                _bakedY = oy;
            }
            else if ((ox != _bakedX || oy != _bakedY) && _basePos != null)
            {
                // Camera moved: same quads, new offset. No recompute, and the
                // card keeps colours/uvs (positions alone cross the bus).
                SplatBatcher.MoveBaked(Mesh, _basePos, _baseQuads, ox, oy);
                _bakedX = ox;
                _bakedY = oy;
            }

            batcher.DrawSplatMesh(Mesh, depth);
            if (SplatPlacement.ShowOutline && Placement.ExtentW > 0)
            {
                DrawOutline(batcher, depth);
            }

            LastLevel = level;
            LastDrawn = Placement.Chain.Levels[level].Gaussians.Length;
            return true;
        }

        /// <summary>Change-only record of what each splat offered, so a
        /// still-dark lamp names itself in the client log.</summary>
        private static readonly Dictionary<(ushort Graphic, int X, int Y), bool> _lightOffers = new();

        /// <summary>
        /// The hidden victim's light, offered at this splat's tile. Mirrors the
        /// AddLight call in StaticView/MultiView.Draw, so a MoGe replacement of
        /// a lamp emits exactly what the drawn original would have. Only when
        /// the victim is actually hidden (its own draw wins otherwise, and
        /// double-adding would brighten it). Multi components are ordinary
        /// Multis here, so a lamp component is covered by the same test.
        /// </summary>
        private void EmitVictimLight(int posX, int posY)
        {
            GameObject victim = Victim;
            if (victim == null || victim.IsDestroyed)
            {
                return;
            }

            bool light = victim switch
            {
                Static s => s.ItemData.IsLight,
                Multi m => m.ItemData.IsLight,   // a multi's lamp component is a Multi
                Item i => i.ItemData.IsLight || i.LightID != 0,
                _ => false,
            };
            if (!light)
            {
                return;
            }

            // The victim's own draw offers its light when it is visible; this
            // splat only has to when it is the one standing in for a hidden
            // original.
            bool offered = !victim.AllowedToDraw;
            var key = (victim.Graphic, victim.X, victim.Y);
            if (!_lightOffers.TryGetValue(key, out bool was) || was != offered)
            {
                if (_lightOffers.Count > 4096)
                {
                    _lightOffers.Clear();
                }

                _lightOffers[key] = offered;
                GD.Print($"[moge] victim light 0x{victim.Graphic:X4} @{victim.X},{victim.Y} offered={offered}");
            }

            if (!offered)
            {
                return;
            }

            Client.Game.GetScene<GUO.Game.Scenes.GameScene>()
                ?.AddLight(victim, victim, posX + 22, posY + 22);
        }

        /// <summary>
        /// Debug outlines: cyan is the art rect the model was fitted to (the
        /// visible sprite), magenta the masked splat's 3-sigma extent. Both
        /// are anchored where View.DrawStatic puts the art: x -= W/2-22,
        /// y -= H-44 on the object's screen position.
        /// </summary>
        private void DrawOutline(UltimaBatcher2D batcher, float depth)
        {
            SplatPlacement p = Placement;
            if (p.ArtFullW <= 0 || p.ArtFullH <= 0)
            {
                return;
            }

            float bx = RealScreenPosition.X - ((p.ArtFullW >> 1) - 22) + p.ArtCropX;
            float by = RealScreenPosition.Y - (p.ArtFullH - 44) + p.ArtCropY;
            DottedRect(batcher, bx, by, p.ArtW, p.ArtH,
                new GUO.Compat.Color(30, 255, 255), depth + 0.5f);
            DottedRect(batcher, bx + p.ExtentX, by + p.ExtentY,
                p.ExtentW, p.ExtentH, new GUO.Compat.Color(255, 40, 190), depth + 0.51f);
        }

        private static void DottedRect(UltimaBatcher2D batcher, float x, float y, int w, int h,
            GUO.Compat.Color colour, float depth)
        {
            if (w <= 0 || h <= 0)
            {
                return;
            }

            Texture2D dot = SolidColorTextureCache.GetTexture(colour);
            var uv = new Rectangle(0, 0, 1, 1);
            Vector3 hue = ShaderHueTranslator.GetHueVector(0, false, 1f);
            float x1 = x + w, y1 = y + h;
            Dots(batcher, dot, uv, hue, depth, x, y, x1, y);
            Dots(batcher, dot, uv, hue, depth, x1, y, x1, y1);
            Dots(batcher, dot, uv, hue, depth, x1, y1, x, y1);
            Dots(batcher, dot, uv, hue, depth, x, y1, x, y);
        }

        private static void Dots(UltimaBatcher2D batcher, Texture2D dot, Rectangle uv,
            Vector3 hue, float depth, float ax, float ay, float bx, float by)
        {
            float len = new Vector2(bx - ax, by - ay).Length();
            int steps = Math.Max(1, (int)(len / 10f));
            for (int s = 0; s <= steps; s++)
            {
                float t = s / (float)steps;
                int px = (int)(ax + (bx - ax) * t) - 1;
                int py = (int)(ay + (by - ay) * t) - 1;
                batcher.Draw(dot, new Rectangle(px, py, 3, 3), uv, hue, depth);
            }
        }

        public override bool CheckMouseSelection()
        {
            if (SelectedObject.Object == this)
            {
                return false;
            }

            Point m = SelectedObject.TranslatedMousePositionByViewport;
            return m.X >= PickRect.X && m.X < PickRect.X + PickRect.Width
                && m.Y >= PickRect.Y && m.Y < PickRect.Y + PickRect.Height;
        }
    }
}
