// SPDX-License-Identifier: BSD-2-Clause

using GUO.Compat;
using GUO.Assets;
using GUO.Configuration;
using GUO.Renderer.SuperRes;
using System;
using System.Collections.Generic;

namespace GUO.Renderer.Gumps
{
    public sealed class Gump
    {
        private readonly TextureAtlas _atlas;
        private readonly SpriteInfo[] _spriteInfos;
        private readonly PixelPicker _picker = new PixelPicker();
        private readonly GumpsLoader _gumpsLoader;

        // PORT DEVIATION (GUO): SuperRes 4x for gumps. LRU-capped; gated by
        // Profile.JarJarSuperRes. Worker fills the disk cache; on a miss
        // TryGetSr returns false so draws stay native.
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

        // PORT DEVIATION (GUO): prewarm every gump, not just the ones a player
        // happens to open. The login painting and rarely-seen panels should be
        // upscaled by the time they appear. The cursor walks the gump id space a
        // few at a time so the queue and memory stay bounded.
        private uint _prewarmCursor;
        private const uint GumpPrewarmLimit = 0x10000;

        public bool PrewarmDone => _prewarmCursor >= GumpPrewarmLimit;

        public void RestartPrewarm() => _prewarmCursor = 0;

        public int PrewarmSrStep(int budget)
        {
            try
            {
                if (Configuration.ProfileManager.CurrentProfile?.JarJarSuperRes != true)
                {
                    return 0;
                }

                if (_gumpsLoader == null || SuperRes.SrRequestQueue.PendingCount > 384)
                {
                    return 0;
                }

                int stepped = 0;
                while (stepped < budget && _prewarmCursor < GumpPrewarmLimit)
                {
                    uint id = _prewarmCursor++;
                    stepped++;
                    try
                    {
                        if (TryGetSrPath(id, out _))
                        {
                            continue;
                        }

                        var native = _gumpsLoader.GetGump(id);
                        if (native.Width > 0 && native.Height > 0 && !native.Pixels.IsEmpty)
                        {
                            SuperRes.SrRequestQueue.Enqueue(
                                SuperRes.SrKind.Gump, (int)id,
                                native.Width, native.Height, native.Pixels.ToArray());
                            SuperRes.SrWorker.EnsureStarted();
                        }
                    }
                    catch
                    {
                    }
                }

                return stepped;
            }
            catch
            {
                return 0;
            }
        }

        public void RefreshAllSR()
        {
            _prewarmCursor = 0;
            foreach (var kv in _srCache)
            {
                try { _srTextures.Remove(kv.Value.Texture); } catch { }
            }
            _srCache.Clear();
            try { SuperRes.SrRequestQueue.Clear(); } catch { }
        }

        private void DropSr(uint graphic)
        {
            if (_srCache.TryGetValue(graphic, out SrEntry entry))
            {
                try { _srTextures.Remove(entry.Texture); } catch { }
                _srCache.Remove(graphic);
            }
        }

        private bool TryGetSrPath(uint graphic, out string path)
        {
            path = null;
            try
            {
                string over = System.IO.Path.Combine(
                    ArtLoader.OverrideDir(), "SR4x", "Gumps", graphic + ".png");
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
                string basePath = _gumpsLoader?.FileManager?.BasePath;
                if (!string.IsNullOrEmpty(basePath))
                {
                    string under = System.IO.Path.Combine(
                        basePath, "SR4x", "Gumps", graphic + ".png");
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

        public bool TryGetSr(uint graphic, out Texture2D texture, out Rectangle srUv, out int nativeW, out int nativeH)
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

            if (_srCache.TryGetValue(graphic, out SrEntry cached))
            {
                cached.Tick = ++_srTick;
                texture = cached.Texture;
                srUv = new Rectangle(0, 0, cached.SrW, cached.SrH);
                nativeW = cached.NativeW;
                nativeH = cached.NativeH;
                return texture != null;
            }

            if (!TryGetSrPath(graphic, out string path) || string.IsNullOrEmpty(path))
            {
                try
                {
                    var native = _gumpsLoader.GetGump(graphic);
                    if (native.Width > 0 && native.Height > 0 && !native.Pixels.IsEmpty)
                    {
                        uint[] copy = native.Pixels.ToArray();
                        SuperRes.SrRequestQueue.Enqueue(
                            SuperRes.SrKind.Gump, (int)graphic,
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

                var native = _gumpsLoader.GetGump(graphic);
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
                _srCache[graphic] = entry;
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
        public Gump(GumpsLoader gumpsLoader)
        {
            _gumpsLoader = gumpsLoader;
            _atlas = new TextureAtlas(4096, 4096, "gump", dynamicPages: true);
            _spriteInfos = new SpriteInfo[gumpsLoader.File.Entries.Length];
        }

        public ref readonly SpriteInfo GetGump(uint idx)
        {
            if (idx >= _spriteInfos.Length)
                return ref SpriteInfo.Empty;

            ref var spriteInfo = ref _spriteInfos[idx];

            if (spriteInfo.Texture == null)
            {
                var gumpInfo = _gumpsLoader.GetGump(idx);
                if (!gumpInfo.Pixels.IsEmpty)
                {
                    spriteInfo.Texture = _atlas.AddSprite(
                        gumpInfo.Pixels,
                        gumpInfo.Width,
                        gumpInfo.Height,
                        out spriteInfo.UV
                    );

                    _picker.Set(idx, gumpInfo.Width, gumpInfo.Height, gumpInfo.Pixels);
                }
            }

            return ref spriteInfo;
        }

        public bool PixelCheck(uint idx, int x, int y) => _picker.Get(idx, x, y);
    }
}
