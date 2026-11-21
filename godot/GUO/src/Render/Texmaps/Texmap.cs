// SPDX-License-Identifier: BSD-2-Clause

using GUO.Compat;
using GUO.Assets;
using GUO.Configuration;
using GUO.Renderer.SuperRes;
using System;
using System.Collections.Generic;

namespace GUO.Renderer.Texmaps
{
    public sealed class Texmap
    {
        private readonly TextureAtlas _atlas;
        private readonly SpriteInfo[] _spriteInfos;
        private readonly PixelPicker _picker = new PixelPicker();
        private readonly TexmapsLoader _texmapsLoader;

        // PORT DEVIATION (GUO): SuperRes 4x for texmaps (terrain textures).
        // LRU-capped; gated by Profile.JarJarSuperRes. The worker fills the
        // disk cache; on a miss TryGetSr returns false so draws stay native.
        private sealed class SrEntry
        {
            public Texture2D Texture;
            public int SrW;
            public int SrH;
            public int NativeW;
            public int NativeH;
            public int Tick;
        }

        private readonly Dictionary<uint, SrEntry> _srCache = new Dictionary<uint, SrEntry>();
        private int _srTick;
        private const int SrCacheCap = 256;
        private static readonly HashSet<Texture2D> _srTextures = new HashSet<Texture2D>();

        public static bool IsSrTexture(Texture2D texture)
        {
            return texture != null && _srTextures.Contains(texture);
        }

        public int SrCachedCount => _srCache.Count;

        // PORT DEVIATION (GUO): offline normal-map seam (scaffold).
        private readonly Dictionary<uint, Texture2D> _normalCache = new Dictionary<uint, Texture2D>();

        public bool TryGetNormal(uint texID, out Texture2D texture, out Rectangle uv, out int w, out int h)
        {
            texture = null; uv = default; w = h = 0;
            if (_normalCache.TryGetValue(texID, out Texture2D cached))
            {
                if (cached != null)
                {
                    // width/height not tracked; load lazily below if needed
                }
                texture = cached;
                return texture != null;
            }
            if (!_texmapsLoader.FileManager.Arts.TryGetNormalPath(true, (ushort)texID, out string path))
            {
                _normalCache[texID] = null;
                return false;
            }
            try
            {
                var image = Godot.Image.LoadFromFile(path);
                if (image == null || image.IsEmpty())
                {
                    _normalCache[texID] = null;
                    return false;
                }
                w = image.GetWidth(); h = image.GetHeight();
                texture = Godot.ImageTexture.CreateFromImage(image);
                image.Dispose();
                _normalCache[texID] = texture;
                uv = new Rectangle(0, 0, w, h);
                return texture != null;
            }
            catch
            {
                _normalCache[texID] = null;
                return false;
            }
        }

        public void RefreshAllNormals()
        {
            _normalCache.Clear();
        }

        public void RefreshAllSR()
        {
            foreach (var kv in _srCache)
            {
                try { _srTextures.Remove(kv.Value.Texture); } catch { }
            }
            _srCache.Clear();
            try { SuperRes.SrRequestQueue.Clear(); } catch { }
        }

        private void DropSr(uint texID)
        {
            if (_srCache.TryGetValue(texID, out SrEntry entry))
            {
                try { _srTextures.Remove(entry.Texture); } catch { }
                _srCache.Remove(texID);
            }
        }

        private bool TryGetSrPath(uint texID, out string path)
        {
            path = null;
            try
            {
                string over = System.IO.Path.Combine(
                    ArtLoader.OverrideDir(), "SR4x", "Texmaps", texID + ".png");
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
                string basePath = _texmapsLoader?.FileManager?.BasePath;
                if (!string.IsNullOrEmpty(basePath))
                {
                    string under = System.IO.Path.Combine(
                        basePath, "SR4x", "Texmaps", texID + ".png");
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

        public bool TryGetSr(uint texID, out Texture2D texture, out Rectangle srUv, out int nativeW, out int nativeH)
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

            if (_srCache.TryGetValue(texID, out SrEntry cached))
            {
                cached.Tick = ++_srTick;
                texture = cached.Texture;
                srUv = new Rectangle(0, 0, cached.SrW, cached.SrH);
                nativeW = cached.NativeW;
                nativeH = cached.NativeH;
                return texture != null;
            }

            if (!TryGetSrPath(texID, out string path) || string.IsNullOrEmpty(path))
            {
                try
                {
                    var native = _texmapsLoader.GetTexmap(texID);
                    if (native.Width > 0 && native.Height > 0 && !native.Pixels.IsEmpty)
                    {
                        uint[] copy = native.Pixels.ToArray();
                        SuperRes.SrRequestQueue.Enqueue(
                            SuperRes.SrKind.Texmap, (int)texID,
                            native.Width, native.Height, copy);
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
            catch
            {
                return false;
            }

            Godot.Image image = new Godot.Image();
            try
            {
                if (image.LoadPngFromBuffer(bytes) != Godot.Error.Ok)
                {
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
                    image.Dispose();
                    return false;
                }

                var native = _texmapsLoader.GetTexmap(texID);
                int natW = native.Width;
                int natH = native.Height;
                if (natW <= 0 || natH <= 0)
                {
                    image.Dispose();
                    return false;
                }

                if (srW < natW || srH < natH)
                {
                    image.Dispose();
                    return false;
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
                    uint oldest = 0;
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
                _srCache[texID] = entry;
                _srTextures.Add(tex);

                texture = tex;
                srUv = new Rectangle(0, 0, srW, srH);
                nativeW = natW;
                nativeH = natH;
                return true;
            }
            catch
            {
                try { image?.Dispose(); } catch { }
                return false;
            }
        }

        // PORT DEVIATION (GUO): no GraphicsDevice; the atlas is created without one.
        public Texmap(TexmapsLoader texmapsLoader)
        {
            _texmapsLoader = texmapsLoader;
            _atlas = new TextureAtlas(2048, 2048, "texmap");
            _spriteInfos = new SpriteInfo[texmapsLoader.File.Entries.Length];
        }

        public ref readonly SpriteInfo GetTexmap(uint idx)
        {
            if (idx >= _spriteInfos.Length)
                return ref SpriteInfo.Empty;

            ref var spriteInfo = ref _spriteInfos[idx];

            if (spriteInfo.Texture == null)
            {
                var texmapInfo = _texmapsLoader.GetTexmap(idx);
                if (!texmapInfo.Pixels.IsEmpty)
                {
                    spriteInfo.Texture = _atlas.AddSprite(
                        texmapInfo.Pixels,
                        texmapInfo.Width,
                        texmapInfo.Height,
                        out spriteInfo.UV
                    );

                    _picker.Set(idx, texmapInfo.Width, texmapInfo.Height, texmapInfo.Pixels);
                }
            }

            return ref spriteInfo;
        }
    }
}
