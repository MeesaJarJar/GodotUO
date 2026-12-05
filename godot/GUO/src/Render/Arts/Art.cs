using GUO.Compat;
using GUO.Assets;
using GUO.Utility;
using GUO.Utility.Logging;
using GUO.Renderer.SuperRes;
using static GUO.Platform.Sdl.SDL;
using Godot;

// Both namespaces define Color. The hue path below wants Compat's, the
// byte-packed XNA one with a PackedValue; Godot's is four floats.
using Color = GUO.Compat.Color;
using System;
using System.Buffers;

namespace GUO.Renderer.Arts
{
    public sealed class Art
    {
        private readonly SpriteInfo[] _spriteInfos;
        private readonly TextureAtlas _atlas;
        // PORT DEVIATION (GUO): Epic B, land-array step 2. With
        // --merged-land=array, land art gets pages of its own: every page land
        // is drawn from is a layer of LandPages' Texture2DArray, and a static
        // packed onto a shared page made that layer stale and cost a copy of
        // the whole page (the bump counter: 32 of 34 sprites packed onto land
        // layers on a desktop walk were statics). Upstream shares one atlas.
        private TextureAtlas _landAtlas;
        // END PORT DEVIATION (GUO)
        // PORT DEVIATION (GUO): per-sprite normal maps for the speed-mode light
        // pass. A second atlas is packed in lockstep with the colour atlas --
        // every sprite is added to both in the same order with the same
        // dimensions -- so a sprite's normal rect equals its art rect on the
        // matching page. Sprites with no baked map get a flat (128,128,255)
        // block, which decodes to the +Z normal the pass used before. The page
        // map carries that correspondence from the colour page to the normal
        // page; it is static because parameter pages outlive one Art and the
        // render thread reads it while the main thread decodes.
        private readonly TextureAtlas _normalAtlas;
        private TextureAtlas _normalLandAtlas;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Rid, Rid> _normalPageMap = new();
        internal const uint FlatNormalPixel = 0xFFFF8080u; // RGBA bytes 128,128,255,255

        /// <summary>
        /// Diagnostic: the packed height alpha at a page UV, from the normal
        /// atlas CPU image (kept on desktop for the lazy-bake repair).
        /// </summary>
        internal static bool TrySampleNormalHeight(Rid artPage, Vector2 uv,
            out int alpha, out int pageW, out int pageH)
        {
            alpha = 0; pageW = pageH = 0;
            if (!_normalPageMap.TryGetValue(artPage, out Rid normalRid)
                || !_normalPageTextures.TryGetValue(normalRid, out Texture2D normalPage)
                || !TextureAtlas.TryGetPage(normalPage, out Image page, out _) || page == null)
            {
                return false;
            }

            pageW = page.GetWidth();
            pageH = page.GetHeight();
            int x = Math.Clamp((int)(uv.X * pageW), 0, pageW - 1);
            int y = Math.Clamp((int)(uv.Y * pageH), 0, pageH - 1);
            alpha = page.GetPixel(x, y).A8;
            return true;
        }

        /// <summary>Max height alpha over a 3x3 sample of the sprite's UV box.</summary>
        internal static bool TrySampleNormalHeightMax(Rid artPage, Vector2 uvMin, Vector2 uvMax,
            out int maxAlpha, out int pageW, out int pageH)
        {
            maxAlpha = 0; pageW = pageH = 0;
            bool any = false;
            for (int iy = 0; iy < 3; iy++)
            {
                for (int ix = 0; ix < 3; ix++)
                {
                    Vector2 uv = new Vector2(
                        Mathf.Lerp(uvMin.X, uvMax.X, (ix + 0.5f) / 3f),
                        Mathf.Lerp(uvMin.Y, uvMax.Y, (iy + 0.5f) / 3f));
                    if (!TrySampleNormalHeight(artPage, uv, out int a, out pageW, out pageH))
                    {
                        return false;
                    }

                    any = true;
                    if (a > maxAlpha) maxAlpha = a;
                }
            }

            return any;
        }

        // PORT DEVIATION (GUO): Stage 1 diagnostics + the lazy-bake repair.
        // A page's Texture2D is kept so a freshly baked normal can be written
        // into its existing rect; the worker only enqueues, the main thread
        // drains, so no atlas state is touched off-thread.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Rid, Texture2D> _normalPageTextures = new();
        private static readonly System.Collections.Concurrent.ConcurrentQueue<(bool IsLand, ushort Graphic)> _normalRefresh = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Rid, byte> _heightPagesLogged = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Rid, byte> _missingNormalLogged = new();
        private static long _heightSprites, _heightFlat;
        private static readonly System.Collections.Generic.HashSet<string> _normalSourceLogged = new();
        private static long _normalSourcesPng, _normalSourcesGenerated, _normalSourcesFlat;

        /// <summary>Normal page (RenderingServer RID) packed for an art page, if any.</summary>
        internal static bool TryGetNormalPage(Rid artPage, out Rid normalPage)
        {
            if (_normalPageMap.TryGetValue(artPage, out normalPage))
            {
                return true;
            }

            // A missing page is legitimate (mobiles, HD/SR, gumps); say it once
            // per art page so the owner can see which source the wall used.
            if (artPage.IsValid && _missingNormalLogged.TryAdd(artPage, 0))
            {
                GD.Print($"[normal] no normal page for art RID={artPage.Id}; flat fallback");
            }

            return false;
        }
        // END PORT DEVIATION (GUO)
        private readonly PixelPicker _picker = new PixelPicker();
        private readonly Rectangle[] _realArtBounds;
        private readonly ArtLoader _artLoader;
        private readonly HuesLoader _huesLoader;

        // PORT DEVIATION (GUO): Enhanced HD repaint detail. Standalone
        // mipmapped textures from verified hd-art pack components (never the atlas,
        // never picking/cursor/containers). Pack-memory-bounded; the toggle gates
        // the resolver so off stays byte-identical native.
        private sealed class HdEntry
        {
            public Texture2D Texture;
            public int HdW;
            public int HdH;
            public int NativeW;
            public int NativeH;
            public int Tick;
        }

        private readonly System.Collections.Generic.Dictionary<(bool IsLand, ushort Graphic), HdEntry> _hdCache =
            new System.Collections.Generic.Dictionary<(bool, ushort), HdEntry>();
        private int _hdTick;

        // PORT DEVIATION (GUO): which live textures are HD (for the
        // batcher's mesh runs, which share canvas items across textures).
        private static readonly System.Collections.Generic.HashSet<Texture2D> _hdTextures =
            new System.Collections.Generic.HashSet<Texture2D>();

        /// <summary>Whether a live texture is an Enhanced HD one.</summary>
        public static bool IsHdTexture(Texture2D texture)
        {
            return texture != null && _hdTextures.Contains(texture);
        }

        public Art(ArtLoader artLoader, HuesLoader huesLoader)
        {
            _artLoader = artLoader;
            _huesLoader = huesLoader;
            _atlas = new TextureAtlas(4096, 4096, "art", dynamicPages: true, dropClosedPages: true);
            // PORT DEVIATION (GUO): same page geometry and packing as _atlas.
            // The CPU copy is kept (desktop): a lazy MoGe bake can finish
            // after the page was packed, and the normal/height block is then
            // rewritten in place. The browser never samples normals.
            _normalAtlas = new TextureAtlas(4096, 4096, "normal-art", dynamicPages: true,
                dropClosedPages: !OperatingSystem.IsBrowser());
            _spriteInfos = new SpriteInfo[_artLoader.File.Entries.Length];
            _realArtBounds = new Rectangle[_spriteInfos.Length];
        }

        // PORT DEVIATION (GUO): Epic B, the land-array bump counter. Sprites
        // packed onto a page LandPages already holds as a layer, split by
        // what they are: each makes that layer stale, so the next frame
        // copies the whole page again.
        public static int LandOntoLandLayer, StaticOntoLandLayer;
        // END PORT DEVIATION (GUO)

        public ref readonly SpriteInfo GetLand(uint idx)
            => ref Get((uint)(idx & ~0x4000));

        public ref readonly SpriteInfo GetArt(uint idx)
            => ref Get(idx + 0x4000);

        /// <summary>
        /// Forgets one cached sprite so the next draw re-reads it from the
        /// loader (the repaint gump's override files land between draws).
        /// The old atlas rect leaks; testing-grade repaints don't care.
        /// </summary>
        public void Refresh(uint idx)
        {
            // PORT DEVIATION (GUO): invalidate native physical coverage recipes.
            _artLoader.NotifyDataChanged();
            // PORT DEVIATION (GUO): wall-plane classification follows native
            // art edits along with the sprite cache (ADR-0039).
            if (idx >= 0x4000 && idx - 0x4000 <= ushort.MaxValue)
                GUO.Renderer.Lights.WallFaces.Invalidate((ushort)(idx - 0x4000));
            if (idx < _spriteInfos.Length)
            {
                _spriteInfos[idx] = default;
            }
        }

        /// <summary>Forgets one static's sprite (graphic without the 0x4000 base).</summary>
        public void RefreshStatic(ushort graphic)
        {
            Refresh(0x4000u + graphic);
            DropHd(false, graphic);
            DropDlss(graphic);
            DropSr(false, graphic);
        }

        /// <summary>Forgets one land tile's sprite.</summary>
        public void RefreshLand(ushort graphic)
        {
            Refresh(graphic);
            DropHd(true, graphic);
            DropSr(true, graphic);
        }

        /// <summary>
        /// Forgets every Enhanced HD texture (toggle flips). Native atlas
        /// entries are untouched; chunks are dirtied by the caller.
        /// Textures are forgotten, not disposed: a baked chunk mesh may
        /// still reference one until its rebuild (like the native atlas
        /// rect leak above).
        /// </summary>
        public void RefreshAllHD()
        {
            foreach (var kv in _hdCache)
            {
                try
                {
                    _hdTextures.Remove(kv.Value.Texture);
                    _hdScales.Remove(kv.Value.Texture);
                }
                catch
                {
                }
            }

            _hdCache.Clear();
            _hdBad.Clear();
        }

        private void DropHd(bool isLand, ushort graphic)
        {
            var key = (isLand, graphic);
            if (_hdCache.TryGetValue(key, out HdEntry entry))
            {
                try
                {
                    _hdTextures.Remove(entry.Texture);
                    _hdScales.Remove(entry.Texture);
                }
                catch
                {
                }

                _hdCache.Remove(key);
            }
        }

        /// <summary>
        /// Enhanced HD resolver for world-draw callers ONLY (Option B):
        /// View.DrawStatic*, LandView's flat path and ChunkMesh's land bake.
        /// Cursor, containers, thumbnails and picking stay native via
        /// GetArt/GetLand. Returns the HD texture plus its full-rect UV and
        /// the native footprint to draw it into. False means draw native.
        /// Only verified pack payloads are accepted; a different native canvas falls back.
        /// </summary>
        internal bool TryGetHd(bool isLand, ushort graphic, out Texture2D texture, out Rectangle hdUv, out int nativeW, out int nativeH)
        {
            texture = null; hdUv = default; nativeW = nativeH = 0;
            if (Configuration.ProfileManager.CurrentProfile?.EnhancedHD != true) return false;
            var key = (isLand, graphic);
            if (_hdBad.Contains(key)) return false;
            if (_hdCache.TryGetValue(key, out var cached))
            {
                texture = cached.Texture; hdUv = new Rectangle(0, 0, cached.HdW, cached.HdH);
                nativeW = cached.NativeW; nativeH = cached.NativeH;
                return true;
            }
            var content = Client.Game?.UO?.FileManager?.Content;
            if (content == null || !content.TryHd(isLand, graphic, out var asset)) return false;
            var native = _artLoader.GetArt(isLand ? graphic : 0x4000u + graphic);
            if (native.Width != asset.NativeWidth || native.Height != asset.NativeHeight)
            {
                _hdBad.Add(key);
                Log.Warn($"HD pack graphic {graphic} has a different native canvas; using native.");
                return false;
            }
            texture = asset.Texture();
            _hdCache[key] = new HdEntry { Texture = texture, HdW = asset.Width, HdH = asset.Height,
                NativeW = asset.NativeWidth, NativeH = asset.NativeHeight, Tick = ++_hdTick };
            _hdTextures.Add(texture);
            _hdScales[texture] = asset.Scale;
            hdUv = new Rectangle(0, 0, asset.Width, asset.Height);
            nativeW = asset.NativeWidth; nativeH = asset.NativeHeight;
            return true;
        }

        private static readonly System.Collections.Generic.Dictionary<Texture2D, double> _hdScales = new();
        private readonly System.Collections.Generic.HashSet<(bool, ushort)> _hdBad = new();
        internal static SamplerState HdSampler(Texture2D texture)
        {
            if (!_hdScales.TryGetValue(texture, out double scale)) return SamplerState.PointClamp;
            double zoom = Client.Game?.GetScene<GUO.Game.Scenes.GameScene>()?.Camera.Zoom ?? 1f;
            return HdSampling.Select(scale, zoom, Configuration.ProfileManager.CurrentProfile?.HdFilter ?? Configuration.HdFilterMode.Auto);
        }

        internal static void ReleaseHd(Texture2D texture)
        {
            _hdTextures.Remove(texture);
            _hdScales.Remove(texture);
        }

        // PORT DEVIATION (GUO): offline pre-baked DLSS5 static-art overrides.
        // Separate, fresh cache: these are native-resolution 1:1 PNGs drawn
        // with nearest sampling (rule 7), so they are deliberately NOT added
        // to _hdTextures/_hdScales (which opt a texture into the user's
        // possibly-Linear HdFilter). No runtime inference: the PNGs are made
        // offline; the client only loads and draws them.
        private sealed class DlssEntry
        {
            public Texture2D Texture;
            public int W;
            public int H;
        }

        private readonly System.Collections.Generic.Dictionary<ushort, DlssEntry> _dlssCache =
            new System.Collections.Generic.Dictionary<ushort, DlssEntry>();
        private readonly System.Collections.Generic.HashSet<ushort> _dlssBad =
            new System.Collections.Generic.HashSet<ushort>();

        /// <summary>
        /// Resolver for offline pre-baked DLSS5 static-art PNGs (world draw only).
        /// Land tiles are never baked and the toggle gates the resolver, so the
        /// off-state is byte-identical native. Returns the PNG texture, its
        /// full-rect UV and the native footprint. False means draw native. A
        /// wrong-size bake or any read/parse failure is rejected without ever
        /// breaking rendering.
        /// </summary>
        internal bool TryGetDlss(bool isLand, ushort graphic, out Texture2D texture, out Rectangle dlssUv, out int nativeW, out int nativeH)
        {
            texture = null; dlssUv = default; nativeW = nativeH = 0;
            if (isLand || Configuration.ProfileManager.CurrentProfile?.DlssBake != true) return false;
            if (_dlssBad.Contains(graphic)) return false;
            if (_dlssCache.TryGetValue(graphic, out var cached))
            {
                texture = cached.Texture; dlssUv = new Rectangle(0, 0, cached.W, cached.H);
                nativeW = cached.W; nativeH = cached.H;
                return true;
            }
            if (!_artLoader.TryGetDlssPath(graphic, out string path))
            {
                _dlssBad.Add(graphic);
                return false;
            }
            try
            {
                var native = _artLoader.GetArt(0x4000u + graphic);
                var image = Godot.Image.LoadFromFile(path);
                if (image == null || image.IsEmpty())
                {
                    _dlssBad.Add(graphic);
                    return false;
                }
                int w = image.GetWidth(), h = image.GetHeight();
                if (w != native.Width || h != native.Height)
                {
                    _dlssBad.Add(graphic);
                    Log.Warn($"DLSS bake graphic {graphic} has a different native canvas; using native.");
                    return false;
                }
                texture = Godot.ImageTexture.CreateFromImage(image);
                _dlssCache[graphic] = new DlssEntry { Texture = texture, W = w, H = h };
                dlssUv = new Rectangle(0, 0, w, h);
                nativeW = w; nativeH = h;
                return true;
            }
            catch (Exception e)
            {
                _dlssBad.Add(graphic);
                Log.Warn($"DLSS bake graphic {graphic} could not load: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// The art texture for this graphic: HD if the profile enables HD, SuperRes
        /// if the profile runs SuperRes, DLSS-baked PNGs if the offline bake is on,
        /// else the native canvas. Returns false only when no art exists at all.
        /// Callers that need the dest footprint read GetArt's native UV; the src UVs
        /// are full-frame rectangles of whichever texture is returned.
        /// </summary>
        internal bool TryPreferredArt(bool isLand, ushort graphic, out Texture2D texture, out Rectangle uv)
        {
            // PORT DEVIATION (GUO): SuperRes is the universal upscaler, so it is
            // consulted before HD. A frame with no SR yet enqueues itself and
            // falls through to HD/native, so nothing regresses while it bakes.
            if (TryGetSr(isLand, graphic, out Texture2D srTex, out Rectangle srUv, out _, out _) && srTex != null)
            {
                texture = srTex;
                uv = srUv;
                return true;
            }
            if (TryGetHd(isLand, graphic, out Texture2D hdTex, out Rectangle hdUv, out _, out _) && hdTex != null)
            {
                texture = hdTex;
                uv = hdUv;
                return true;
            }
            if (TryGetDlss(isLand, graphic, out Texture2D dlssTex, out Rectangle dlssUv, out _, out _) && dlssTex != null)
            {
                texture = dlssTex;
                uv = dlssUv;
                return true;
            }
            texture = null;
            uv = default;
            return false;
        }

        private bool TryGetSrPath(bool isLand, ushort graphic, out string path)
        {
            path = null;
            try
            {
                string over = System.IO.Path.Combine(
                    ArtLoader.OverrideDir(), "SR4x", "Art",
                    isLand ? "Land" : "Statics", graphic + ".png");
                if (System.IO.File.Exists(over))
                {
                    path = over;
                    return true;
                }
            }
            catch
            {
            }

            try
            {
                string basePath = _artLoader?.FileManager?.BasePath;
                if (!string.IsNullOrEmpty(basePath))
                {
                    string under = System.IO.Path.Combine(
                        basePath, "SR4x", "Art",
                        isLand ? "Land" : "Statics", graphic + ".png");
                    if (System.IO.File.Exists(under))
                    {
                        path = under;
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        /// <summary>
        /// SuperRes 4x resolver for world-draw callers ONLY: View.DrawStatic*,
        /// LandView's flat path. Returns the SR texture plus its full-rect UV
        /// and the native footprint. False means draw native (or not yet cached:
        /// the background worker fills the disk cache lazily). Gated by
        /// Profile.JarJarSuperRes (off by default, byte-identical native).
        /// </summary>
        internal bool TryGetSr(bool isLand, ushort graphic, out Texture2D texture, out Rectangle srUv, out int nativeW, out int nativeH)
        {
            texture = null;
            srUv = default;
            nativeW = 0;
            nativeH = 0;

            try
            {
                if (Configuration.ProfileManager.CurrentProfile?.JarJarSuperRes != true)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }

            var key = (isLand, graphic);
            if (_srCache.TryGetValue(key, out SrEntry cached))
            {
                cached.Tick = ++_srTick;
                texture = cached.Texture;
                srUv = new Rectangle(0, 0, cached.SrW, cached.SrH);
                nativeW = cached.NativeW;
                nativeH = cached.NativeH;
                return texture != null;
            }

            if (!TryGetSrPath(isLand, graphic, out string path) || string.IsNullOrEmpty(path))
            {
                try
                {
                    uint idx = isLand ? graphic : 0x4000u + graphic;
                    ArtInfo nativeCopy = _artLoader.GetArt(idx);
                    if (nativeCopy.Width > 0 && nativeCopy.Height > 0 && !nativeCopy.Pixels.IsEmpty)
                    {
                        uint[] copy = nativeCopy.Pixels.ToArray();
                        SuperRes.SrRequestQueue.Enqueue(
                            isLand ? SuperRes.SrKind.Land : SuperRes.SrKind.Static,
                            graphic, nativeCopy.Width, nativeCopy.Height, copy);
                        SuperRes.SrWorker.EnsureStarted();
                    }
                }
                catch
                {
                }

                return false;
            }

            byte[] bytes;
            try
            {
                bytes = System.IO.File.ReadAllBytes(path);
            }
            catch (Exception e)
            {
                Log.Warn($"SR4x {path} unreadable: {e.Message}");
                return false;
            }

            Godot.Image image = new Godot.Image();
            try
            {
                if (image.LoadPngFromBuffer(bytes) != Godot.Error.Ok)
                {
                    Log.Warn($"SR4x {path} is not a PNG; using native.");
                    image.Dispose();
                    return false;
                }

                if (image.GetFormat() != Godot.Image.Format.Rgba8)
                {
                    image.Convert(Godot.Image.Format.Rgba8);
                }

                int srW = image.GetWidth();
                int srH = image.GetHeight();
                if (srW <= 0 || srH <= 0)
                {
                    Log.Warn($"SR4x {path} is empty; using native.");
                    image.Dispose();
                    return false;
                }

                uint idx2 = isLand ? graphic : 0x4000u + graphic;
                ArtInfo native;
                try
                {
                    native = _artLoader.GetArt(idx2);
                }
                catch (Exception e)
                {
                    Log.Warn($"SR4x {path}: native unreadable ({e.Message}); using native.");
                    image.Dispose();
                    return false;
                }

                int natW = native.Width;
                int natH = native.Height;
                if (natW <= 0 || natH <= 0)
                {
                    image.Dispose();
                    return false;
                }

                if (srW < natW || srH < natH)
                {
                    Log.Warn($"SR4x {path} is {srW}x{srH}, smaller than native {natW}x{natH}; using native.");
                    image.Dispose();
                    return false;
                }

                try
                {
                    byte[] srData = image.GetData();
                    uint[] natPx = native.Pixels.ToArray();
                    if (!SuperRes.SrGray.IsSrGraySafe(srData, srW, srH, natPx, natW, natH))
                    {
                        Log.Warn($"SR4x {path} breaks the hue gray-base; regenerating, using native.");
                        image.Dispose();
                        try { System.IO.File.Delete(path); } catch { }
                        try
                        {
                            ArtInfo regen = _artLoader.GetArt(idx2);
                            if (regen.Width > 0 && regen.Height > 0 && !regen.Pixels.IsEmpty)
                            {
                                uint[] copy = regen.Pixels.ToArray();
                                SuperRes.SrRequestQueue.Enqueue(
                                    isLand ? SuperRes.SrKind.Land : SuperRes.SrKind.Static,
                                    graphic, regen.Width, regen.Height, copy);
                                SuperRes.SrWorker.EnsureStarted();
                            }
                        }
                        catch
                        {
                        }

                        return false;
                    }
                }
                catch
                {
                }

                if (srW > 1 && srH > 1)
                {
                    image.GenerateMipmaps();
                }

                Texture2D tex = Godot.ImageTexture.CreateFromImage(image);
                image.Dispose();
                if (tex == null)
                {
                    return false;
                }

                if (_srCache.Count >= SrCacheCap)
                {
                    (bool, ushort) oldest = default;
                    int oldestTick = int.MaxValue;
                    bool found = false;
                    foreach (var kv in _srCache)
                    {
                        if (kv.Value.Tick < oldestTick)
                        {
                            oldestTick = kv.Value.Tick;
                            oldest = kv.Key;
                            found = true;
                        }
                    }

                    if (found && _srCache.TryGetValue(oldest, out SrEntry evict))
                    {
                        try { _srTextures.Remove(evict.Texture); } catch { }
                        _srCache.Remove(oldest);
                    }
                }

                var entry = new SrEntry
                {
                    Texture = tex,
                    SrW = srW,
                    SrH = srH,
                    NativeW = natW,
                    NativeH = natH,
                    Tick = ++_srTick,
                };
                _srCache[key] = entry;
                _srTextures.Add(tex);

                texture = tex;
                srUv = new Rectangle(0, 0, srW, srH);
                nativeW = natW;
                nativeH = natH;
                return true;
            }
            catch (Exception e)
            {
                Log.Warn($"SR4x {path} failed ({e.Message}); using native.");
                try { image?.Dispose(); } catch { }
                return false;
            }
        }

        /// <summary>
        /// Any baked static-art override for world draw: an HD pack wins when
        /// both exist (the existing chain), else the offline DLSS5 bake, else
        /// native. Off with DlssBake=false is byte-identical classic.
        /// </summary>
        internal bool TryGetBaked(bool isLand, ushort graphic, out Texture2D texture, out Rectangle uv, out int nativeW, out int nativeH)
        {
            texture = null; uv = default; nativeW = nativeH = 0;
            if (TryGetHd(isLand, graphic, out var hdTex, out var hdUv, out int hdW, out int hdH))
            {
                texture = hdTex; uv = hdUv; nativeW = hdW; nativeH = hdH;
                return true;
            }
            return TryGetDlss(isLand, graphic, out texture, out uv, out nativeW, out nativeH);
        }

        /// <summary>Forgets every cached DLSS bake (toggle flip / rescan). Textures
        /// are forgotten, not disposed: a baked chunk mesh may still reference one.</summary>
        public void RefreshAllDlss()
        {
            _dlssCache.Clear();
            _dlssBad.Clear();
        }

        // PORT DEVIATION (GUO): offline normal-map PNGs (Normals/Statics,
        // Normals/Land) for the speed-mode lighting pass. Scaffold seam: the
        // loader exposes them; the speed-mode surface pass will sample them
        // (nearest) to perturb surface normals. Off/missing = flat shading.
        private sealed class NormalEntry
        {
            public Texture2D Texture;
            public int W;
            public int H;
        }

        private readonly System.Collections.Generic.Dictionary<(bool IsLand, ushort Graphic), NormalEntry> _normalCache =
            new System.Collections.Generic.Dictionary<(bool, ushort), NormalEntry>();

        public bool TryGetNormal(bool isLand, ushort graphic, out Texture2D texture, out Rectangle uv, out int nativeW, out int nativeH)
        {
            texture = null; uv = default; nativeW = nativeH = 0;
            var key = (isLand, graphic);
            if (_normalCache.TryGetValue(key, out NormalEntry cached))
            {
                texture = cached.Texture; uv = new Rectangle(0, 0, cached.W, cached.H);
                nativeW = cached.W; nativeH = cached.H;
                return texture != null;
            }
            if (!_artLoader.TryGetNormalPath(isLand, graphic, out string path))
            {
                _normalCache[key] = new NormalEntry { Texture = null, W = 0, H = 0 };
                // PORT DEVIATION (GUO): lazy MoGe normal generation while playing.
                try
                {
                    if (Configuration.ProfileManager.CurrentProfile?.SpeedModeNormalMaps == true
                        && Normals.NormalWorker.Available)
                    {
                        var native = _artLoader.GetArt(isLand ? graphic : 0x4000u + graphic);
                        if (native.Width > 0 && native.Height > 0 && !native.Pixels.IsEmpty)
                        {
                            Normals.NormalWorker.Enqueue(isLand, graphic, native.Width, native.Height, native.Pixels.ToArray());
                        }
                    }
                }
                catch
                {
                }
                return false;
            }
            try
            {
                var image = Godot.Image.LoadFromFile(path);
                if (image == null || image.IsEmpty())
                {
                    _normalCache[key] = new NormalEntry { Texture = null, W = 0, H = 0 };
                    return false;
                }
                int w = image.GetWidth(), h = image.GetHeight();
                texture = Godot.ImageTexture.CreateFromImage(image);
                image.Dispose();
                _normalCache[key] = new NormalEntry { Texture = texture, W = w, H = h };
                uv = new Rectangle(0, 0, w, h);
                nativeW = w; nativeH = h;
                return texture != null;
            }
            catch
            {
                _normalCache[key] = new NormalEntry { Texture = null, W = 0, H = 0 };
                return false;
            }
        }

        public void RefreshAllNormals()
        {
            _normalCache.Clear();
            _normalQueued.Clear();
        }

        /// <summary>
        /// Forgets one cached normal (the lazy MoGe worker wrote one) and queues
        /// the already-packed sprite for an in-place normal/height rewrite. The
        /// worker thread only enqueues; the next Get() rewrites the page.
        /// </summary>
        public void RefreshNormal(bool isLand, ushort graphic)
        {
            _normalRefresh.Enqueue((isLand, graphic));
        }

        // PORT DEVIATION (GUO): drain late bakes on the main thread. A sprite
        // packed while its MoGe PNG did not exist got the flat block; the art
        // page (and the chunk instance's texture) stays the same, so only the
        // normal page's own rect is rewritten and re-uploaded.
        private void DrainNormalRefresh()
        {
            while (_normalRefresh.TryDequeue(out var job))
            {
                RepackNormalInPlace(job.IsLand, job.Graphic);
            }
        }

        private void RepackNormalInPlace(bool isLand, ushort graphic)
        {
            uint idx = isLand ? graphic : 0x4000u + graphic;
            if (idx >= _spriteInfos.Length)
            {
                return;
            }

            ref SpriteInfo info = ref _spriteInfos[idx];
            if (info.Texture == null)
            {
                // Not packed yet; the next Get() reads the finished PNG.
                _normalCache.Remove((isLand, graphic));
                return;
            }

            if (!_normalPageMap.TryGetValue(info.Texture.GetRid(), out Rid normalRid)
                || !_normalPageTextures.TryGetValue(normalRid, out Texture2D normalPage))
            {
                return;
            }

            int w = info.UV.Width, h = info.UV.Height;
            if (w <= 0 || h <= 0 || !_artLoader.TryGetNormalPath(isLand, graphic, out string path))
            {
                return;
            }

            var pixels = new uint[checked(w * h)];
            pixels.AsSpan().Fill(FlatNormalPixel);
            CopyNormalPixels(path, pixels, w, h);
            PackNormalHeight(pixels, w, h, out int hMin, out int hMax, out float hMean,
                out bool flat, out int nDevMax);
            if (TextureAtlas.TryWriteRegion(normalPage, new Rectangle(info.UV.X, info.UV.Y, w, h), pixels))
            {
                _normalCache.Remove((isLand, graphic));
                GD.Print($"[height] refreshed page={normalRid.Id} sprite={graphic} " +
                    $"hMin={hMin} hMax={hMax} hMean={hMean:0.0} flat={flat} nDev={nDevMax}");
            }
        }

        // PORT DEVIATION (GUO): packs one sprite's normal into the parallel
        // atlas. Nearest-resampled when the baked PNG disagrees with the art
        // size, so the rect always matches the art rect. A missing or unreadable
        // map leaves the flat normal; never a hole in the packing.
        private void PackNormalSprite(TextureAtlas atlas, bool isLand, bool lookup, ushort graphic,
            int width, int height, Texture2D artPage)
        {
            var pixels = new uint[checked(width * height)];
            pixels.AsSpan().Fill(FlatNormalPixel);
            // PORT DEVIATION (GUO): the baked-PNG case and the generated case
            // take the SAME atlas path; the PNG bytes are copied here and the
            // height is derived below. A sprite only bypasses this method when
            // the renderer substitutes a standalone HD/SR/DLSS colour texture.
            string path = null;
            bool hasPng = lookup && _artLoader.TryGetNormalPath(isLand, graphic, out path);
            if (hasPng)
            {
                CopyNormalPixels(path, pixels, width, height);
            }
            else if (lookup && Configuration.ProfileManager.CurrentProfile?.SpeedModeNormalMaps == true)
            {
                // PORT DEVIATION (GUO): lazy MoGe generation while playing. The
                // atlas pack is the one place every drawn sprite passes, so the
                // enqueue lives here (TryGetNormal is not on this path).
                try
                {
                    var native = _artLoader.GetArt(isLand ? graphic : 0x4000u + graphic);
                    if (native.Width > 0 && native.Height > 0 && !native.Pixels.IsEmpty)
                    {
                        Normals.NormalWorker.Enqueue(isLand, graphic,
                            native.Width, native.Height, native.Pixels.ToArray());
                    }
                }
                catch
                {
                }
            }
            // PORT DEVIATION (GUO): Stage 1 parallax needs a height field, but
            // the bake (MoGe/Sobel) only produces slopes. Integrate them into
            // the normal page's spare alpha channel here, once per sprite, so
            // the peak-memory cost is one sprite's rect and the result lives in
            // the atlas page that already exists. Flat/no map: alpha 0, which
            // every POM reader treats as "no relief".
            PackNormalHeight(pixels, width, height,
                out int hMin, out int hMax, out float hMean, out bool flat, out int nDevMax);
            Texture2D page = atlas.AddSprite(pixels, width, height, out _);
            Rid artPageRid = artPage.GetRid(), normalPageRid = page.GetRid();
            if (artPageRid.IsValid && normalPageRid.IsValid)
                _normalPageMap[artPageRid] = normalPageRid;
            if (normalPageRid.IsValid)
            {
                _normalPageTextures[normalPageRid] = page;
                _heightSprites++;
                if (flat) _heightFlat++;
                string source = hasPng ? "png"
                    : (lookup && Configuration.ProfileManager.CurrentProfile?.SpeedModeNormalMaps == true)
                        ? "generated" : "flat";
                if (source == "png") _normalSourcesPng++;
                else if (source == "generated") _normalSourcesGenerated++;
                else _normalSourcesFlat++;
                string key = (isLand ? "L" : "S") + graphic;
                if (_normalSourceLogged.Count < 16 && _normalSourceLogged.Add(key))
                {
                    GD.Print($"[normal] sprite={key} source={source} " +
                        $"normalPage={normalPageRid.Id}");
                }

                long total = _normalSourcesPng + _normalSourcesGenerated + _normalSourcesFlat;
                if (total % 256 == 0)
                {
                    GD.Print($"[normal] sources png={_normalSourcesPng} " +
                        $"generated={_normalSourcesGenerated} flat={_normalSourcesFlat} total={total}");
                }

                if (_heightPagesLogged.TryAdd(normalPageRid, 0))
                {
                    GD.Print($"[height] page={normalPageRid.Id} sprite={graphic} source={source} " +
                        $"{width}x{height} hMin={hMin} hMax={hMax} hMean={hMean:0.0} " +
                        $"flat={flat} nDev={nDevMax} sprites={_heightSprites} " +
                        $"flatSprites={_heightFlat}");
                }
            }
        }

        // PORT DEVIATION (GUO): derives a relative height field from a
        // tangent-space normal map and packs it into alpha (0 low, 255 high).
        // The normal page's alpha was the source cutout mask; no shader reads
        // it (the art atlas carries the cutout), so it is free for height.
        //
        // Slopes integrate as dh/dx = -nx/nz, dh/dy = -ny/nz. A prefix along x
        // and along y, averaged, is the cheapest estimator that does not bias
        // one axis; nz is floored so a grazing normal cannot explode. The
        // result is normalised to the sprite's own min..max: bricks become
        // high, mortar low. A map whose normals are all flat leaves a zero
        // range and therefore alpha 0.
        private static void PackNormalHeight(Span<uint> pixels, int width, int height,
            out int hMin, out int hMax, out float hMean, out bool flat, out int nDevMax)
        {
            hMin = 0; hMax = 0; hMean = 0f; flat = true; nDevMax = 0;
            int count = width * height;
            if (count <= 0)
            {
                return;
            }

            // Diagnostics: how far the normal RGB is from the flat (128,128)
            // direction. 0 means the page is genuinely flat, independent of
            // the height alpha.
            int dev = 0;
            for (int i = 0; i < count; i++)
            {
                uint p = pixels[i];
                int r = (int)(p & 0xFFu), g = (int)((p >> 8) & 0xFFu);
                int d = Math.Max(Math.Abs(r - 128), Math.Abs(g - 128));
                if (d > dev) dev = d;
            }
            nDevMax = dev;

            // A single huge sprite must not allocate megabytes on a draw.
            const int HeightTexelCap = 1024 * 1024;
            if (count > HeightTexelCap)
            {
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] &= 0x00FFFFFFu;
                return;
            }

            float[] h = System.Buffers.ArrayPool<float>.Shared.Rent(count);
            try
            {
                for (int y = 0; y < height; y++)
                {
                    int row = y * width;
                    float acc = 0f;
                    for (int x = 0; x < width; x++)
                    {
                        uint p = pixels[row + x];
                        float nx = (p & 0xFFu) * (2f / 255f) - 1f;
                        float nz = ((p >> 16) & 0xFFu) * (2f / 255f) - 1f;
                        acc += -nx / MathF.Max(nz, 0.15f);
                        h[row + x] = acc;
                    }
                }

                for (int x = 0; x < width; x++)
                {
                    float acc = 0f;
                    for (int y = 0; y < height; y++)
                    {
                        int i = y * width + x;
                        uint p = pixels[i];
                        float ny = ((p >> 8) & 0xFFu) * (2f / 255f) - 1f;
                        float nz = ((p >> 16) & 0xFFu) * (2f / 255f) - 1f;
                        acc += -ny / MathF.Max(nz, 0.15f);
                        h[i] += acc;
                    }
                }

                float min = float.MaxValue, max = float.MinValue;
                for (int i = 0; i < count; i++)
                {
                    float v = h[i];
                    if (v < min) min = v;
                    if (v > max) max = v;
                }

                float range = max - min;
                if (!(range > 1e-4f))
                {
                    for (int i = 0; i < pixels.Length; i++)
                        pixels[i] &= 0x00FFFFFFu;
                    return;
                }

                float inv = 255f / range;
                int aMin = 255, aMax = 0;
                long aSum = 0;
                for (int i = 0; i < count; i++)
                {
                    int a = (int)((h[i] - min) * inv + 0.5f);
                    a = a < 0 ? 0 : a > 255 ? 255 : a;
                    if (a < aMin) aMin = a;
                    if (a > aMax) aMax = a;
                    aSum += a;
                    pixels[i] = (pixels[i] & 0x00FFFFFFu) | ((uint)a << 24);
                }

                hMin = aMin;
                hMax = aMax;
                hMean = (float)aSum / count;
                flat = aMin == aMax;
            }
            finally
            {
                System.Buffers.ArrayPool<float>.Shared.Return(h);
            }
        }

        // PORT DEVIATION (GUO): the baked normal is data, never colour: the
        // bytes are copied straight through, nearest, never colour-converted.
        private static void CopyNormalPixels(string path, Span<uint> dest, int width, int height)
        {
            try
            {
                using var image = Godot.Image.LoadFromFile(path);
                if (image == null || image.IsEmpty()) return;
                if (image.GetFormat() != Godot.Image.Format.Rgba8)
                    image.Convert(Godot.Image.Format.Rgba8);
                int sw = image.GetWidth(), sh = image.GetHeight();
                if (sw <= 0 || sh <= 0) return;
                System.ReadOnlySpan<uint> src = System.Runtime.InteropServices.MemoryMarshal
                    .Cast<byte, uint>(image.GetData());
                if (sw == width && sh == height)
                {
                    if (src.Length >= dest.Length) src.Slice(0, dest.Length).CopyTo(dest);
                    return;
                }
                for (int y = 0; y < height; y++)
                {
                    int sy = Math.Min(sh - 1, y * sh / height);
                    for (int x = 0; x < width; x++)
                    {
                        int sx = Math.Min(sw - 1, x * sw / width);
                        int i = sy * sw + sx;
                        if (i < src.Length) dest[y * width + x] = src[i];
                    }
                }
            }
            catch
            {
                // Flat normal stands.
            }
        }

        // PORT DEVIATION (GUO): SuperRes 4x upscale detail. Standalone
        // mipmapped textures from the overrides/SR4x disk cache. LRU-capped at
        // 768; the JarJarSuperRes toggle gates the resolver so off stays
        // byte-identical native. The background worker fills the disk cache;
        // on a disk miss TryGetSr returns false so draws stay native.
        private sealed class SrEntry
        {
            public Texture2D Texture;
            public int SrW;
            public int SrH;
            public int NativeW;
            public int NativeH;
            public int Tick;
        }

        private readonly System.Collections.Generic.Dictionary<(bool IsLand, ushort Graphic), SrEntry> _srCache =
            new System.Collections.Generic.Dictionary<(bool, ushort), SrEntry>();
        private int _srTick;
        private const int SrCacheCap = 768;

        private static readonly System.Collections.Generic.HashSet<Texture2D> _srTextures =
            new System.Collections.Generic.HashSet<Texture2D>();

        public static bool IsSrTexture(Texture2D texture)
        {
            return texture != null && _srTextures.Contains(texture);
        }

        public int HdCachedCount => _hdCache.Count;
        public int SrCachedCount => _srCache.Count;

        public void RefreshAllSR()
        {
            foreach (var kv in _srCache)
            {
                try { _srTextures.Remove(kv.Value.Texture); } catch { }
            }
            _srCache.Clear();
            try { SuperRes.SrRequestQueue.Clear(); } catch { }
        }

        private void DropSr(bool isLand, ushort graphic)
        {
            var key = (isLand, graphic);
            if (_srCache.TryGetValue(key, out SrEntry entry))
            {
                try { _srTextures.Remove(entry.Texture); } catch { }
                _srCache.Remove(key);
            }
        }

        private void DropDlss(ushort graphic)
        {
            _dlssCache.Remove(graphic);
            _dlssBad.Remove(graphic);
        }

        private ref readonly SpriteInfo Get(uint idx)
        {
            // PORT DEVIATION (GUO): late normal bakes update their existing
            // normal page here, on the main thread, before this draw reads it.
            DrainNormalRefresh();
            if (idx >= _spriteInfos.Length)
                return ref SpriteInfo.Empty;

            ref var spriteInfo = ref _spriteInfos[idx];

            if (spriteInfo.Texture == null)
            {
                var artInfo = _artLoader.GetArt(idx);

                if (artInfo.Pixels.IsEmpty && idx > 0)
                {
                    // Trying to load a texture that does not exist in the client MULs
                    // Degrading gracefully and only crash if not even the fallback ItemID exists
                    Log.Error(
                        $"Texture not found for sprite: idx: {idx}; itemid: {(idx > 0x4000 ? idx - 0x4000 : '-')}"
                    );
                    return ref Get(0); // ItemID of "UNUSED" placeholder
                }

                // PORT DEVIATION (GUO): land onto its own pages under --merged-land=array (above).
                TextureAtlas atlas = idx < 0x4000 && MergedLand.Array
                    ? _landAtlas ??= new TextureAtlas(4096, 4096, "land")
                    : _atlas;

                spriteInfo.Texture = atlas.AddSprite(
                    artInfo.Pixels,
                    artInfo.Width,
                    artInfo.Height,
                    out spriteInfo.UV
                );

                // PORT DEVIATION (GUO): the same sprite, same size, same order
                // into the normal atlas, so the two pack identically.
                TextureAtlas normalAtlas = idx < 0x4000 && MergedLand.Array
                    ? _normalLandAtlas ??= new TextureAtlas(4096, 4096, "normal-land",
                        dynamicPages: true, dropClosedPages: !OperatingSystem.IsBrowser())
                    : _normalAtlas;
                bool normalLookup = idx < 0x4000 || idx - 0x4000 <= ushort.MaxValue;
                ushort normalGraphic = !normalLookup ? (ushort)0
                    : idx < 0x4000 ? (ushort)idx : (ushort)(idx - 0x4000);
                PackNormalSprite(normalAtlas, normalLookup && idx < 0x4000, normalLookup, normalGraphic,
                    artInfo.Width, artInfo.Height, spriteInfo.Texture);

                // PORT DEVIATION (GUO): the bump counter above.
                if (LandPages.Holds(spriteInfo.Texture))
                {
                    if (idx < 0x4000) LandOntoLandLayer++; else StaticOntoLandLayer++;
                }

                if (idx > 0x4000)
                {
                    idx -= 0x4000;
                    _picker.Set(idx, artInfo.Width, artInfo.Height, artInfo.Pixels);

                    var pos1 = 0;
                    int minX = artInfo.Width,
                        minY = artInfo.Height,
                        maxX = 0,
                        maxY = 0;

                    for (int y = 0; y < artInfo.Height; ++y)
                    {
                        for (int x = 0; x < artInfo.Width; ++x)
                        {
                            if (artInfo.Pixels[pos1++] != 0)
                            {
                                minX = Math.Min(minX, x);
                                maxX = Math.Max(maxX, x);
                                minY = Math.Min(minY, y);
                                maxY = Math.Max(maxY, y);
                            }
                        }
                    }

                    _realArtBounds[idx] = new Rectangle(minX, minY, maxX - minX, maxY - minY);
                }
                
            }

            // PORT DEVIATION (GUO): lazy MoGe normal generation. This runs for
            // every sprite every frame, but only the dictionary lookups when
            // the option is on; the native pixels are re-read once per sprite.
            // The browser has no depth renderer to consume them, so it never
            // pays for them.
            if (!OperatingSystem.IsBrowser()
                && Configuration.ProfileManager.CurrentProfile?.SpeedModeNormalMaps == true)
            {
                EnsureNormalQueued(idx);
            }

            return ref spriteInfo;
        }

        private readonly System.Collections.Generic.HashSet<uint> _normalQueued = new();

        private void EnsureNormalQueued(uint idx) => EnsureNormalQueuedResult(idx);

        /// <summary>
        /// PORT DEVIATION (GUO): staff tool entry point — asks for one static's
        /// normal exactly the way the draw path does, and says whether a job
        /// was actually enqueued.
        /// </summary>
        internal bool EnsureNormalFor(ushort graphic) => EnsureNormalQueuedResult(0x4000u + graphic);

        /// <summary>Static normal already baked on disk (the loader's index).</summary>
        internal bool NormalBaked(ushort graphic)
            => _artLoader.TryGetNormalPath(false, graphic, out _);

        /// <summary>Allows a cleared cache entry to be queued again.</summary>
        internal void ForgetNormalQueued(ushort graphic) => _normalQueued.Remove(0x4000u + graphic);

        /// <summary>Pages the normal atlas currently holds (cheap).</summary>
        internal int NormalAtlasPageCount => _normalAtlas.PageCount;

        private bool EnsureNormalQueuedResult(uint idx)
        {
            bool isLand = idx < 0x4000;
            uint off = isLand ? idx : idx - 0x4000;
            if (off > ushort.MaxValue)
            {
                return false;
            }
            ushort graphic = (ushort)off;
            if (_artLoader.TryGetNormalPath(isLand, graphic, out _))
            {
                return false;
            }
            if (!_normalQueued.Add(idx))
            {
                return false;
            }
            try
            {
                var native = _artLoader.GetArt(idx);
                if (native.Width > 0 && native.Height > 0 && !native.Pixels.IsEmpty)
                {
                    Normals.NormalWorker.Enqueue(isLand, graphic, native.Width, native.Height, native.Pixels.ToArray());
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// Builds the mouse cursor's image out of art tile
        /// <paramref name="index"/>, and reports where in it the click point
        /// sits.
        /// </summary>
        /// <remarks>
        /// PORT DEVIATION (GUO): upstream is <c>CreateCursorSurfacePtr</c> and
        /// hands back a raw <c>SDL_Surface*</c>, because FNA's window wants
        /// one. Godot's <c>Input.SetCustomMouseCursor</c> wants a texture, so
        /// that is what this returns, and the name says so. Everything above
        /// the return -- finding the hotspot from the marker pixels, clearing
        /// the border, applying a custom hue -- is upstream's, untouched: the
        /// SDL surface was only ever the container.
        /// </remarks>
        public unsafe Texture2D CreateCursorTexture(
            int index,
            ushort customHue,
            out int hotX,
            out int hotY,
            float dpiScale
        )
        {
            hotX = hotY = 0;

            var artInfo = _artLoader.GetArt((uint)(index + 0x4000));

            if (artInfo.Pixels.IsEmpty)
            {
                return null;
            }

            int srcWidth = artInfo.Width;
            int srcHeight = artInfo.Height;

            // Make a copy of pixels to avoid modifying the original
            var rentedBuffer = ArrayPool<uint>.Shared.Rent(artInfo.Pixels.Length);
            try
            {
                var pixelsCopy = rentedBuffer.AsSpan(0, artInfo.Pixels.Length);
                artInfo.Pixels.CopyTo(pixelsCopy);

                // Process the copy: find hotX/Y and clear marker pixels
                for (int y = 0; y < srcHeight; y++)
                {
                    for (int x = 0; x < srcWidth; x++)
                    {
                        int idx = y * srcWidth + x;
                        uint pixel = pixelsCopy[idx];

                        if (pixel == 0)
                            continue;

                        // Clear black marker pixels
                        if (pixel == 0xFF_00_00_00)
                        {
                            pixelsCopy[idx] = 0;
                            continue;
                        }

                        // Check for green hotspot marker in first row/column
                        if (pixel == 0xFF_00_FF_00)
                        {
                            if (x == 0)
                                hotY = y;
                            if (y == 0)
                                hotX = x;
                            pixelsCopy[idx] = 0;
                            continue;
                        }

                        // Clear edge pixels (first/last row and column)
                        if (x == 0 || y == 0 || x == srcWidth - 1 || y == srcHeight - 1)
                        {
                            pixelsCopy[idx] = 0;
                            continue;
                        }

                        // Apply custom hue if needed
                        if (customHue > 0)
                        {
                            Color c = default;
                            c.PackedValue = pixel;
                            pixelsCopy[idx] = HuesHelper.Color16To32(
                                _huesLoader.GetColor16(
                                    HuesHelper.ColorToHue(c),
                                    customHue
                                )
                            ) | 0xFF_00_00_00;
                        }
                    }
                }

                // Scale hotX/Y by dpiScale
                hotX = (int)(hotX * dpiScale);
                hotY = (int)(hotY * dpiScale);

                // Now build the image from the cleaned pixels. Upstream asks
                // SDL for ABGR8888; a uint here is 0xAABBGGRR, whose bytes are
                // R,G,B,A, which is what Rgba8 means by the same layout.
                var rgba = new byte[srcWidth * srcHeight * 4];
                System.Runtime.InteropServices.MemoryMarshal
                    .AsBytes((ReadOnlySpan<uint>)pixelsCopy)
                    .Slice(0, rgba.Length)
                    .CopyTo(rgba);

                Image image = Image.CreateFromData(
                    srcWidth, srcHeight, false, Image.Format.Rgba8, rgba);

                if (dpiScale != 1f)
                {
                    // Nearest, as upstream asks SDL for, and as project rule 7
                    // requires of anything that touches pixel art.
                    image.Resize(
                        (int)(srcWidth * dpiScale),
                        (int)(srcHeight * dpiScale),
                        Image.Interpolation.Nearest);
                }

                return ImageTexture.CreateFromImage(image);
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(rentedBuffer);
            } 
        }


        public Rectangle GetRealArtBounds(uint idx) =>
            idx < 0 || idx >= _realArtBounds.Length
                ? Rectangle.Empty
                : _realArtBounds[idx];

        public bool PixelCheck(uint idx, int x, int y) => _picker.Get(idx, x, y);
    }
}
