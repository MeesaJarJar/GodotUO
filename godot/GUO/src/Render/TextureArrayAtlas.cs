// SPDX-License-Identifier: BSD-2-Clause
//
// --meshbatch-array: the atlas pages a batched sprite run draws from, as the
// layers of one Texture2DArray. GUO-owned; no upstream counterpart.

using System.Collections.Generic;
using Godot;

namespace GUO.Renderer
{
    /// <summary>
    /// Every atlas page the batched sprite run has drawn from, as the layers of
    /// one <see cref="Texture2DArray"/>, keyed by the page texture's RID.
    /// A page becomes a layer the first time a sprite from it is batched, so
    /// only pages the world actually draws cost anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// PORT DEVIATION (GUO): ClassicUO has no texture arrays; this exists so a
    /// canvas mesh can sample any page without rebinding a texture, which is
    /// what lets a sprite run survive a texture change (ADR-0007's step 1,
    /// applied to sprites; LandPages does the same for land).
    /// </para>
    /// <para>
    /// Layers are <see cref="TextureAtlas.MaxPageSize"/> square because a
    /// Texture2DArray requires one size for every layer and every atlas page is
    /// capped there. A page of another size (a dedicated oversized sprite, or
    /// 1024 pages with <c>GUO_ATLAS_PAGE_1024</c>) is refused, reported once,
    /// and that texture keeps the one-mesh-per-texture path.
    /// </para>
    /// <para>
    /// The layer count is fixed at creation, so the array is created with a
    /// power-of-two capacity and a page added inside it is one
    /// <c>UpdateLayer</c>. Growing the capacity needs a full
    /// <c>CreateFromImages</c>, which re-sends every layer; it is only possible
    /// while every published page still has its CPU image. The art and
    /// animation atlases release a closed page's image, so once that has
    /// happened growth is refused (reported) rather than blanking the layers
    /// already in use -- and pages beyond the capacity keep the per-texture
    /// path. Layer indices never change, so a refused rebuild cannot invalidate
    /// a mesh already submitted this frame.
    /// </para>
    /// </remarks>
    internal static class TextureArrayAtlas
    {
        private const int Size = TextureAtlas.MaxPageSize;

        /// <summary>
        /// A Texture2DArray's layer count is fixed at creation. Four covers the
        /// pages a browser scene shows (one per atlas) with room to grow.
        /// </summary>
        private const int MinCapacity = 4;

        // Main thread only, like the atlases they come from.
        private static readonly List<Texture2D> _pages = new();
        private static readonly List<int> _versions = new();

        // RID -> layer, or -1 for a texture that can never be a layer. The
        // refusals are cached too: LayerOf is asked once per sprite, and a
        // scan of every atlas page per sprite would be worse than the draw.
        private static readonly Dictionary<Rid, int> _index = new();

        private static bool _dirty;
        private static bool _growthRefused;
        private static int _capacity;

        public static Texture2DArray Array { get; private set; }

        /// <summary>Bumped by <see cref="Reset"/>; a mesh built before it must be rebuilt.</summary>
        public static int Generation { get; private set; }

        /// <summary>A page was added since the last <see cref="Sync"/>.</summary>
        public static bool Dirty => _dirty;

        /// <summary>
        /// The array could not be created at all (a Texture2DArray failure).
        /// Nothing new is published or drawn from it until the atlases reset.
        /// </summary>
        public static bool Broken => _growthRefused && Array == null;

        /// <summary>Layer copies made, for the perf probe.</summary>
        public static int Uploads;

        /// <summary>Of <see cref="Uploads"/>: whole-array copies (capacity growth) and single-layer copies.</summary>
        public static int Rebuilds, Bumps;

        /// <summary>Textures refused a layer (odd size, array full, growth refused); reported once each.</summary>
        public static int Refused;

        /// <summary>Layers the array holds, spares included.</summary>
        public static int Capacity => _capacity;

        /// <summary>Pages published as layers.</summary>
        public static int Layers => _pages.Count;

        /// <summary>The layer of an atlas page, publishing it if new; -1 when it cannot be one.</summary>
        public static int LayerOf(Texture2D texture)
        {
            if (texture == null)
            {
                return -1;
            }

            Rid rid = texture.GetRid();
            if (!rid.IsValid)
            {
                return -1;
            }

            if (_index.TryGetValue(rid, out int known))
            {
                return known;
            }

            if (!TextureAtlas.TryGetPage(texture, out Image page, out _))
            {
                // Not an atlas page: a standalone image, a viewport, a solid.
                // Those keep CanvasItemAddTextureRectRegion / their own mesh.
                // Cached so a busy UI does not scan every atlas per sprite.
                _index[rid] = -1;
                return -1;
            }

            if (page.GetWidth() != Size || page.GetHeight() != Size)
            {
                return Refuse(rid,
                    $"a {page.GetWidth()}x{page.GetHeight()} page, not {Size}x{Size}");
            }

            if (_growthRefused)
            {
                return Refuse(rid, "the array stopped growing");
            }

            // The layer count is fixed at creation, so a page beyond the
            // capacity needs the whole array rebuilt from its CPU images. Check
            // that before publishing the page: a published layer index that no
            // layer backs would sample garbage.
            if (Array != null && _pages.Count >= _capacity && !CanGrow())
            {
                return Refuse(rid, $"the {_capacity}-layer array cannot grow");
            }

            int layer = _pages.Count;
            _pages.Add(texture);
            _versions.Add(-1);
            _index[rid] = layer;
            _dirty = true;
            return layer;
        }

        private static int Refuse(Rid rid, string reason)
        {
            _index[rid] = -1;
            Refused++;
            GUO.Utility.Logging.Log.Warn(
                $"[meshbatch] no array layer ({reason}); that texture keeps one mesh per run.");

            return -1;
        }

        /// <summary>
        /// Whether a whole-array rebuild could reproduce every layer already
        /// published: all of their CPU images must still exist. Art and
        /// animation free a closed page's image.
        /// </summary>
        private static bool CanGrow()
        {
            if (_growthRefused)
            {
                return false;
            }

            for (int i = 0; i < _pages.Count; i++)
            {
                if (!TextureAtlas.TryGetPage(_pages[i], out Image _, out int _))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Forgets published pages the array has no layers for: their index
        /// would otherwise point past the last layer. Their textures fall back
        /// to one mesh per run.
        /// </summary>
        private static void PruneOverflow()
        {
            for (int i = _pages.Count - 1; i >= _capacity; i--)
            {
                _index[_pages[i].GetRid()] = -1;
                Refused++;
                _pages.RemoveAt(i);
                _versions.RemoveAt(i);
            }
        }

        /// <summary>Brings the array up to date with its pages; cheap when nothing changed.</summary>
        public static void Sync()
        {
            if (_pages.Count == 0)
            {
                _dirty = false;
                return;
            }

            if (Array == null || _pages.Count > _capacity)
            {
                Rebuild();
                return;
            }

            _dirty = false;
            for (int i = 0; i < _pages.Count; i++)
            {
                if (!TextureAtlas.TryGetPage(_pages[i], out Image page, out int version)
                    || version == _versions[i])
                {
                    continue;
                }

                // A page grew: copy just that layer, not the whole array.
                Array.UpdateLayer(page, i);
                _versions[i] = version;
                Uploads++;
                Bumps++;
            }
        }

        private static void Rebuild()
        {
            int capacity = System.Math.Max(MinCapacity, _capacity);
            while (capacity < _pages.Count)
            {
                capacity *= 2;
            }

            var images = new Godot.Collections.Array<Image>();

            for (int i = 0; i < _pages.Count; i++)
            {
                if (!TextureAtlas.TryGetPage(_pages[i], out Image page, out int version))
                {
                    // The page's CPU image is gone (art/animation free a closed
                    // page): a rebuild would blank a layer sprites are already
                    // drawn from. Keep the array as it is and stop publishing
                    // pages beyond it.
                    _dirty = false;
                    PruneOverflow();
                    if (!_growthRefused)
                    {
                        _growthRefused = true;
                        GUO.Utility.Logging.Log.Warn(
                            $"[meshbatch] atlas array kept at {_capacity} layers: a published page's CPU image "
                            + "was released, so growing it would blank that layer. Further pages fall back to "
                            + "one mesh per run.");
                    }

                    return;
                }

                images.Add(page);
                _versions[i] = version;
            }

            // Spares are blank layers a later page is copied into. One blank
            // image serves them all: CreateFromImages copies, it does not keep.
            Image blank = null;
            for (int i = _pages.Count; i < capacity; i++)
            {
                blank ??= Image.CreateEmpty(Size, Size, false, Image.Format.Rgba8);
                images.Add(blank);
            }

            Array ??= new Texture2DArray();
            Error error = Array.CreateFromImages(images);
            blank?.Dispose();

            if (error != Error.Ok)
            {
                GUO.Utility.Logging.Log.Error($"[meshbatch] Texture2DArray.CreateFromImages -> {error}");
                Reset();
                _growthRefused = true;
                return;
            }

            _capacity = capacity;
            _dirty = false;
            Uploads += capacity;
            Rebuilds += capacity;
        }

        /// <summary>
        /// Forget every page and free the array: the atlases were disposed, so
        /// the textures held here are dead and the next session starts again.
        /// </summary>
        public static void Reset()
        {
            Generation++;
            _pages.Clear();
            _versions.Clear();
            _index.Clear();
            _dirty = false;
            _growthRefused = false;
            _capacity = 0;
            Array?.Dispose();
            Array = null;
        }
    }
}
