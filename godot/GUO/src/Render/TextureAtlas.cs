// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using Godot;
using StbRectPackSharp;

// Compat's Rectangle is the one the ported signature returns. Godot's Rect2I
// is the one the blit takes. Both are in scope; say which is meant.
using Rectangle = GUO.Compat.Rectangle;

namespace GUO.Renderer
{
    /// <summary>
    /// Packs many small UO sprites into a few large textures, so the renderer
    /// switches texture rarely. The packing is upstream's, unchanged; what
    /// changes is how a packed sprite reaches the GPU.
    /// </summary>
    /// <remarks>
    /// <para>
    /// PORT DEVIATION (GUO) — uploads are batched at frame start and after drawing.
    /// Upstream uploads just the packed rectangle through FNA's
    /// <c>SetDataPointerEXT</c>. Godot has no partial texture upload at all:
    /// <c>ImageTexture.Update</c> and <c>RenderingServer.Texture2DUpdate</c>
    /// both replace the whole image. Uploading per sprite would therefore mean
    /// rewriting the entire page every time one 44x44 tile is decoded.
    /// </para>
    /// <para>
    /// Measured by <c>launchers\dev\atlas_probe.bat</c>, cost of adding one
    /// 44x44 sprite:
    /// </para>
    /// <code>
    ///    512 x  512    1 MB    blit 0.9us    upload    359us
    ///   1024 x 1024    4 MB    blit 0.7us    upload  1,676us
    ///   2048 x 2048   16 MB    blit 1.2us    upload  1,909us
    ///   4096 x 4096   64 MB    blit 3.2us    upload 11,377us
    /// </code>
    /// <para>
    /// Upstream's page size is 4096, which on Godot would be eleven
    /// milliseconds — a dropped frame — for every sprite decoded, and a walk
    /// across a map decodes many per second. Two things follow from the
    /// numbers. The blit into the CPU-side page is free, so sprites are
    /// blitted as they arrive and dirty pages are uploaded at frame boundaries,
    /// by <see cref="FlushAll"/>. And the page is capped at
    /// <see cref="MaxPageSize"/>: 2048 measured no dearer than 1024 while
    /// needing a quarter as many pages, and 4096 is six times dearer again.
    /// </para>
    /// <para>
    /// PORT DEVIATION (GUO) — the constructor drops upstream's
    /// <c>GraphicsDevice</c> and <c>SurfaceFormat</c>. Godot has no device,
    /// and every caller asks for <c>SurfaceFormat.Color</c>, which is
    /// <c>Rgba8</c>.
    /// </para>
    /// </remarks>
    public sealed partial class TextureAtlas : IDisposable
    {
        /// <summary>
        /// The largest page this will allocate, whatever a caller asks for.
        /// See the cost table above.
        /// </summary>
        public const int MaxPageSize = 2048;

        /// <summary>
        /// PORT DEVIATION (GUO): atlas split B (docs/perf/2026-10-24_atlas_1024_pages.md).
        /// With <c>GUO_ATLAS_PAGE_1024=1</c> (off by default) the dynamic atlases
        /// (art, animation, gump, glyph) use <see cref="DynamicPageSize"/> pages,
        /// a quarter of the bytes per whole-page upload. Read once at start;
        /// the batcher probe flips it for atlases it makes itself.
        /// </summary>
        public static bool SmallDynamicPages { get; internal set; } = System.Environment.GetEnvironmentVariable("GUO_ATLAS_PAGE_1024") == "1";

        public const int DynamicPageSize = 1024;

        // Every live atlas, so one call a frame can flush all of them without
        // each owner having to remember to. An atlas whose page is stale draws
        // sprites that are not there yet, which looks like a decode bug and is
        // not one.
        private static readonly List<TextureAtlas> _live = new List<TextureAtlas>();

        // Main-thread only, like page creation and disposal. Atlas pages never
        // resize: content uploads preserve these values. Keep other textures
        // on the caller's fresh-query path (viewports and standalone images can resize).
        internal readonly record struct PageMetadata(int Width, int Height, Rid Rid);
        private static readonly Dictionary<Texture2D, PageMetadata> _metadata = new(ReferenceEqualityComparer.Instance);

        internal static bool TryGetMetadata(Texture2D texture, out PageMetadata metadata)
            => _metadata.TryGetValue(texture, out metadata);

        private readonly int _width;
        private readonly int _height;
        private readonly string _diagnosticOwner;

        // PORT DEVIATION (GUO): pages that can never change again give up their
        // CPU copy after the upload. Art/animations only ever write to the page
        // currently being packed, so a closed page's Image is dead weight --
        // and on the web 16 MB per page is the difference between playing and
        // an OutOfMemoryException. Readback users (gump minimap, land layers)
        // keep the default.
        private readonly bool _dropClosedPages;
        private readonly List<Image> _pages = new List<Image>();
        private readonly List<ImageTexture> _textures = new List<ImageTexture>();

        /// <summary>PORT DEVIATION (GUO): staff diagnostics page count (cheap).</summary>
        internal int PageCount => _pages.Count;
        private readonly List<bool> _dirty = new List<bool>();

        // PORT DEVIATION (GUO): not upstream's. How many times each page's
        // CPU content changed, so LandPages (--merged-land=array, Epic B) can
        // tell when its copy of a page is stale -- it copies the CPU image, so
        // it must not wait for the GPU upload.
        private readonly List<int> _versions = new List<int>();

        private Packer _packer;
        private int _packingPageIndex = -1;

        public TextureAtlas(int width, int height) : this(width, height, "unclassified") { }

        internal TextureAtlas(int width, int height, bool dynamicPages) : this(width, height, "unclassified", dynamicPages) { }

        internal TextureAtlas(int width, int height, string diagnosticOwner, bool dynamicPages = false,
            bool dropClosedPages = false)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "Atlas dimensions must be positive.");

            int cap = PageCap(dynamicPages, diagnosticOwner);
            _width = Math.Min(width, cap);
            _height = Math.Min(height, cap);
            _diagnosticOwner = diagnosticOwner;
            _dropClosedPages = dropClosedPages;

            _live.Add(this);
        }

        /// <summary>
        /// PORT DEVIATION (GUO): page cap per atlas. A browser experiment with
        /// 4096 art pages showed no draw-call gain at a large VRAM cost, so the
        /// cap stays at MaxPageSize; the switch is kept here to rerun it.
        /// </summary>
        private static int PageCap(bool dynamicPages, string owner)
        {
            if (dynamicPages && SmallDynamicPages)
            {
                return DynamicPageSize;
            }

            return MaxPageSize;
        }

        /// <summary>Pages per live atlas, for the frame-watch stats line.</summary>
        internal static string PagesSummary()
        {
            var sb = new System.Text.StringBuilder(48);
            foreach (TextureAtlas atlas in _live)
            {
                if (atlas._textures.Count == 0)
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(atlas._diagnosticOwner).Append('=').Append(atlas._textures.Count);
            }

            return sb.ToString();
        }

        public int TexturesCount => _textures.Count;

        /// <summary>Page width after the cap; for the batcher probe.</summary>
        internal int PageWidth => _width;

        /// <summary>
        /// PORT DEVIATION (GUO): whole pages re-sent to the GPU by
        /// <see cref="Flush"/>, and pages created, since start; the perf probe
        /// reports their deltas (review item G). Main thread only.
        /// </summary>
        internal static long PageUploads, PageCreations;

        /// <summary>
        /// Uploads every page that has changed since the last call. Cheap when
        /// nothing has: the whole point is that it collapses a frame's worth of
        /// decoded sprites into one upload per page.
        /// </summary>
        public static void FlushAll()
        {
            for (int i = 0; i < _live.Count; i++)
            {
                _live[i].Flush();
            }
        }

#if DEBUG
        internal static bool IsPending(Texture2D texture)
            => TryFindPage(texture, out var atlas, out int index) && atlas._dirty[index];

        // Diagnostic invariant: no decoded pixels may remain pending at presentation.
        internal static int PendingPages
        {
            get
            {
                int count = 0;
                foreach (var atlas in _live)
                    foreach (bool dirty in atlas._dirty)
                        if (dirty) count++;
                return count;
            }
        }
#endif

        public void Flush()
        {
            for (int i = 0; i < _pages.Count; i++)
            {
                if (_dirty[i])
                {
                    long uploadAt = GUO.Utility.RuntimeTimings.Now();
                    long watchAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    _textures[i].Update(_pages[i]);
                    double uploadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - watchAt)
                        * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    long uploadTicks = GUO.Utility.RuntimeTimings.Elapsed(uploadAt);
                    ObserveUpload(i, uploadTicks, false);
                    PageUploads++;
                    _dirty[i] = false;

                    // PORT DEVIATION (GUO): a 2048 page upload is megabytes over
                    // WebGL; leave a trail for the frame watchdog.
                    if (uploadMs > 25)
                    {
                        GUO.Utility.FrameWatch.Note($"atlas upload {_diagnosticOwner} {_width}x{_height} {uploadMs:0}ms");
                    }
                }

                // PORT DEVIATION (GUO): a closed page is final; release its CPU
                // image once the GPU has it. The packing page keeps its image
                // because AddSprite still blits into it.
                if (_dropClosedPages && i != _packingPageIndex && _pages[i] != null)
                {
                    _pages[i].Dispose();
                    _pages[i] = null;
                }
            }
        }


        /// <summary>
        /// Copies a region of whichever atlas page <paramref name="texture"/>
        /// is, into <paramref name="dest"/>.
        /// </summary>
        /// <remarks>
        /// PORT DEVIATION (GUO): upstream reads and writes the texture itself,
        /// through XNA's Texture2D.GetData and SetDataPointerEXT. A Godot
        /// texture is write-only from the CPU side and reading one back means
        /// a GPU round trip -- but the atlas already keeps every page as an
        /// Image, so the data never has to leave the CPU. The one caller is
        /// MiniMapGump, which paints the map into its own gump's atlas region
        /// and needs the untouched gump back to start from.
        ///
        /// Returns false when the texture is not an atlas page, so a caller
        /// that is handed a standalone texture finds out rather than silently
        /// reading zeroes.
        /// </remarks>
        public static bool TryReadRegion(Texture2D texture, Rectangle region, Span<uint> dest)
        {
            if (!TryFindPage(texture, out TextureAtlas atlas, out int index)
                || atlas._pages[index] == null)
            {
                return false;
            }

            Image part = atlas._pages[index].GetRegion(
                new Rect2I(region.X, region.Y, region.Width, region.Height)
            );

            ReadOnlySpan<uint> pixels = System.Runtime.InteropServices.MemoryMarshal
                .Cast<byte, uint>(part.GetData());

            int count = Math.Min(dest.Length, pixels.Length);

            pixels.Slice(0, count).CopyTo(dest);

            return true;
        }

        /// <summary>
        /// Paints <paramref name="src"/> back into a region of whichever atlas
        /// page <paramref name="texture"/> is. The upload happens in the next
        /// <see cref="FlushAll"/>, as it does for a decoded sprite.
        /// </summary>
        /// <inheritdoc cref="TryReadRegion" path="/remarks"/>
        public static bool TryWriteRegion(
            Texture2D texture, Rectangle region, ReadOnlySpan<uint> src
        )
        {
            if (!TryFindPage(texture, out TextureAtlas atlas, out int index)
                || atlas._pages[index] == null)
            {
                return false;
            }

            var rgba = new byte[region.Width * region.Height * 4];

            System.Runtime.InteropServices.MemoryMarshal
                .AsBytes(src.Slice(0, region.Width * region.Height))
                .CopyTo(rgba);

            Image part = Image.CreateFromData(
                region.Width, region.Height, false, Image.Format.Rgba8, rgba
            );

            atlas._pages[index].BlitRect(
                part,
                new Rect2I(0, 0, region.Width, region.Height),
                new Vector2I(region.X, region.Y)
            );

            atlas._dirty[index] = true;
            atlas._versions[index]++;

            return true;
        }

        /// <summary>
        /// The CPU copy of the atlas page <paramref name="texture"/> is, and how
        /// many times its content has changed; false when it is not an atlas page.
        /// </summary>
        /// <remarks>PORT DEVIATION (GUO): for LandPages (Epic B), not upstream's.</remarks>
        internal static bool TryGetPage(Texture2D texture, out Image page, out int version)
        {
            if (TryFindPage(texture, out TextureAtlas atlas, out int index) && atlas._pages[index] != null)
            {
                page = atlas._pages[index];
                version = atlas._versions[index];
                return true;
            }

            page = null;
            version = 0;
            return false;
        }

        private static bool TryFindPage(Texture2D texture, out TextureAtlas atlas, out int index)
        {
            for (int i = 0; i < _live.Count; i++)
            {
                int page = _live[i]._textures.IndexOf(texture as ImageTexture);

                if (page >= 0)
                {
                    atlas = _live[i];
                    index = page;

                    return true;
                }
            }

            atlas = null;
            index = -1;

            return false;
        }

        public Texture2D AddSprite(
            ReadOnlySpan<uint> pixels,
            int width,
            int height,
            out Rectangle pr
        )
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "Sprite dimensions must be positive.");

            int pixelCount = checked(width * height);
            int byteCount = checked(pixelCount * 4);
            if (pixels.Length < pixelCount)
                throw new ArgumentException("Not enough pixels for the sprite dimensions.", nameof(pixels));

            // PackRect adds two pixels of padding. An oversized sprite cannot
            // fit even on a fresh page; retain it as a dedicated texture instead.
            if (width > _width - 2 || height > _height - 2)
            {
                var data = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.Slice(0, pixelCount)).ToArray();
                Image page = Image.CreateFromData(width, height, false, Image.Format.Rgba8, data);
                long uploadAt = GUO.Utility.RuntimeTimings.Now();
                var texture = CreatePage(page);
                long uploadTicks = GUO.Utility.RuntimeTimings.Elapsed(uploadAt);
                _pages.Add(page);
                _textures.Add(texture);
                _metadata.Add(texture, new PageMetadata(width, height, texture.GetRid()));
                _dirty.Add(false);
                _versions.Add(0);
                ObserveUpload(_textures.Count - 1, uploadTicks, true);
                pr = new Rectangle(0, 0, width, height);
                return texture;
            }

            int index = _packingPageIndex;

            if (index < 0)
            {
                CreateNewPage();
                index = _packingPageIndex;
            }

            while (!_packer.PackRect(width, height, out pr))
            {
                CreateNewPage();
                index = _packingPageIndex;
            }

            // A uint here is 0xAABBGGRR, so its bytes in memory are already
            // R,G,B,A -- the order Rgba8 wants. Same reasoning as the art
            // decoder in UoDataProbe and SolidColorTextureCache.
            var rgba = new byte[byteCount];
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.Slice(0, pixelCount))
                .CopyTo(rgba);

            using Image sprite = Image.CreateFromData(width, height, false, Image.Format.Rgba8, rgba);

            _pages[index].BlitRect(
                sprite,
                new Rect2I(0, 0, width, height),
                new Vector2I(pr.X, pr.Y));

            // Not uploaded here. See the remarks: the upload is the expensive
            // half and it happens once a frame, in Flush.
            _dirty[index] = true;
            _versions[index]++;

            return _textures[index];
        }

        private static ImageTexture CreatePage(Image page)
        {
            PageCreations++;
            return ImageTexture.CreateFromImage(page);
        }

        private void CreateNewPage()
        {
            GUO.Utility.Logging.Log.Trace($"creating atlas page: {_width}x{_height}");

            long watchAt = System.Diagnostics.Stopwatch.GetTimestamp();
            Image page = Image.CreateEmpty(_width, _height, false, Image.Format.Rgba8);

            _pages.Add(page);
            long uploadAt = GUO.Utility.RuntimeTimings.Now();
            var texture = CreatePage(page);
            long uploadTicks = GUO.Utility.RuntimeTimings.Elapsed(uploadAt);
            _textures.Add(texture);
            _metadata.Add(texture, new PageMetadata(_width, _height, texture.GetRid()));
            _dirty.Add(false);
            _versions.Add(0);
            _packingPageIndex = _textures.Count - 1;
            ObserveUpload(_packingPageIndex, uploadTicks, true);

            _packer?.Dispose();
            _packer = new Packer(_width, _height);

            double createMs = (System.Diagnostics.Stopwatch.GetTimestamp() - watchAt)
                * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (createMs > 25)
            {
                GUO.Utility.FrameWatch.Note($"atlas page {_diagnosticOwner} {_width}x{_height} {createMs:0}ms");
            }
        }

        public void SaveImages(string name)
        {
            DirAccess.MakeDirRecursiveAbsolute("user://atlas");

            for (int i = 0, count = _pages.Count; i < count; ++i)
            {
                _pages[i]?.SavePng($"user://atlas/{name}_atlas_{i}.png");
            }
        }

        /// <summary>
        /// Drops every live atlas.
        /// </summary>
        /// <remarks>
        /// PORT DEVIATION (GUO): upstream has no equivalent, because in FNA
        /// the graphics device owns every texture and takes them all down with
        /// itself. Here each loader builds an atlas and most of them never let
        /// go of it, so at exit Godot reports the pages as leaked RIDs -- and
        /// those errors sit in the log next to real ones. Called from the
        /// controller's teardown, which is where the device going away used to
        /// be.
        /// </remarks>
        public static void DisposeAll()
        {
            for (int i = _live.Count - 1; i >= 0; i--)
            {
                _live[i].Dispose();
            }

            _live.Clear();

            // PORT DEVIATION (GUO): the land-array layers (LandPages, B4) hold
            // these pages; forget them with the atlases.
            LandPages.Reset();

            // PORT DEVIATION (GUO): the sprite-array layers (--meshbatch-array)
            // hold these pages too.
            TextureArrayAtlas.Reset();
        }

        public void Dispose()
        {
            _live.Remove(this);

            // PORT DEVIATION (GUO): Godot reference-counts both, but the C#
            // wrappers hold that reference until they are disposed or
            // finalised; dispose them so the pages are freed now rather than at
            // some later collection.
            for (int i = 0; i < _textures.Count; i++)
            {
                _metadata.Remove(_textures[i]);
                _textures[i]?.Dispose();
            }
            for (int i = 0; i < _pages.Count; i++)
                _pages[i]?.Dispose();
            _pages.Clear();
            _textures.Clear();
            _dirty.Clear();

            _packer?.Dispose();
            _packer = null;
            _packingPageIndex = -1;
        }
    }
}
