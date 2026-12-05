using GUO.Compat;
using GUO.Assets;
using GUO.Configuration;
using GUO.Renderer.SuperRes;
using System;
using System.Runtime.CompilerServices;

namespace GUO.Renderer.Animations
{
    public sealed class Animations
    {
        const int MAX_ANIMATIONS_DATA_INDEX_COUNT = 2048;

        private readonly TextureAtlas _atlas;
        private readonly PixelPicker _picker = new PixelPicker();
        private readonly AnimationsLoader _animationLoader;
        private IndexAnimation[] _dataIndex = new IndexAnimation[MAX_ANIMATIONS_DATA_INDEX_COUNT];

        private AnimationDirection[][][] _cache;
        // GUO addition: pack frames share the standard atlas and pixel picker.
        private readonly System.Collections.Generic.Dictionary<(ushort, byte, byte), SpriteInfo[]> _packFrames = new();

        // PORT DEVIATION (GUO): SuperRes 4x for animation frames. LRU-capped;
        // gated by Profile.JarJarSuperRes. Worker fills the disk cache; on a
        // miss TryGetSrFrame returns false so draws stay native.
        private sealed class SrEntry
        {
            public Texture2D Texture;
            public int SrW;
            public int SrH;
            public int NativeW;
            public int NativeH;
            public int Tick;
        }

        private readonly System.Collections.Generic.Dictionary<ulong, SrEntry> _srCache =
            new System.Collections.Generic.Dictionary<ulong, SrEntry>();
        private int _srTick;
        private const int SrCacheCap = 512;
        private static readonly System.Collections.Generic.HashSet<Texture2D> _srTextures =
            new System.Collections.Generic.HashSet<Texture2D>();

        public static bool IsSrTexture(Texture2D texture)
        {
            return texture != null && _srTextures.Contains(texture);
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

        public int SrCachedCount => _srCache.Count;

        // PORT DEVIATION (GUO): no GraphicsDevice; the atlas is created without one.
        public Animations(AnimationsLoader animationLoader)
        {
            _animationLoader = animationLoader;
            _atlas = new TextureAtlas(4096, 4096, "animation", dynamicPages: true, dropClosedPages: true);
        }


        private ref AnimationDirection GetSprite(int body, int action, int dir)
        {
            if (_cache == null)
                _cache = new AnimationDirection[Math.Max(body, MAX_ANIMATIONS_DATA_INDEX_COUNT)][][];

            if (body >= _cache.Length)
                Array.Resize(ref _cache, body);

            if (_cache[body] == null)
                _cache[body] = new AnimationDirection[AnimationsLoader.MAX_ACTIONS][];

            if (_cache[body][action] == null)
                _cache[body][action] = new AnimationDirection[AnimationsLoader.MAX_DIRECTIONS];

            return ref _cache[body][action][dir];
        }

        public int MaxAnimationCount => _dataIndex.Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public AnimationGroupsType GetAnimType(ushort graphic) => _animationLoader.FileManager.Content != null && _animationLoader.FileManager.Content.TryAnimationType(graphic, out var packedType)
            ? packedType : graphic < _dataIndex.Length ? _dataIndex[graphic]?.Type ?? 0 : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public AnimationFlags GetAnimFlags(ushort graphic) => graphic < _dataIndex.Length ? _dataIndex[graphic]?.Flags ?? 0 : 0;

        public bool PixelCheck(
            ushort animID,
            byte group,
            byte direction,
            bool uop,
            int frame,
            int x,
            int y
        )
        {
            ConvertBodyIfNeeded(ref animID);

            if (uop)
            {
                _animationLoader.ReplaceUopGroup(animID, ref group);
            }

            uint packed32 = (uint)((group | (direction << 8) | ((uop ? 0x01 : 0x00) << 16)));
            uint packed32_2 = (uint)((animID | (frame << 16)));
            ulong packed = (packed32_2 | ((ulong)packed32 << 32));

            return _picker.Get(packed, x, y);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void GetAnimDirection(ref byte dir, ref bool mirror)
        {
            switch (dir)
            {
                case 2:
                case 4:
                    mirror = dir == 2;
                    dir = 1;

                    break;

                case 1:
                case 5:
                    mirror = dir == 1;
                    dir = 2;

                    break;

                case 0:
                case 6:
                    mirror = dir == 0;
                    dir = 3;

                    break;

                case 3:
                    dir = 0;

                    break;

                case 7:
                    dir = 4;

                    break;
            }
        }

        public void GetAnimationDimensions(
            byte animIndex,
            ushort graphic,
            byte dir,
            byte animGroup,
            bool ismounted,
            byte frameIndex,
            out int centerX,
            out int centerY,
            out int width,
            out int height
        )
        {
            dir &= 0x7F;
            bool mirror = false;
            GetAnimDirection(ref dir, ref mirror);

            if (frameIndex == 0xFF)
            {
                frameIndex = (byte)animIndex;
            }

            var frames = GetAnimationFrames(graphic, animGroup, dir, out _, out _, false);

            if (!frames.IsEmpty && frames[frameIndex].Texture != null)
            {
                centerX = frames[frameIndex].Center.X;
                centerY = frames[frameIndex].Center.Y;
                width = frames[frameIndex].UV.Width;
                height = frames[frameIndex].UV.Height;
                return;
            }

            centerX = 0;
            centerY = 0;
            width = 0;
            height = ismounted ? 100 : 60;
        }

        // GUO addition (ADR-0034, AX3): the extracted art set answers a block read before the archive does. It is keyed by what
        // the loader reads (file and position, plus direction for a UOP group), which is below body conversion, so the body
        // resolution above is the loader's own. A miss reads the archive as before.
        private Span<AnimationsLoader.FrameInfo> ReadUopFrames(ushort id, byte action, byte dir, AnimationGroupsType type, int fileIndex, AnimationsLoader.AnimationDirection ff)
        {
            var content = _animationLoader.FileManager.Content;
            if (content != null && content.TryAnimationUop(fileIndex, ff.Position, dir, type == AnimationGroupsType.Equipment, out var set))
                return set;
            return _animationLoader.ReadUOPAnimationFrames(id, action, dir, type, fileIndex, ff);
        }

        private Span<AnimationsLoader.FrameInfo> ReadMulFrames(int fileIndex, AnimationsLoader.AnimationDirection ff)
        {
            var content = _animationLoader.FileManager.Content;
            if (content != null && content.TryAnimationMul(fileIndex, ff.Position, ff.Size, out var set))
                return set;
            return _animationLoader.ReadMULAnimationFrames(fileIndex, ff);
        }

        private IndexAnimation GetIndexAnim(ushort id, ref ushort hue, bool isCorpse)
        {
            if (id >= ushort.MaxValue)
                return null;

            if (id >= _dataIndex.Length)
                Array.Resize(ref _dataIndex, id + 1);

            ref var index = ref _dataIndex[id];
            do
            {
                if (index == null)
                {
                    index = new IndexAnimation();
                    var indices = _animationLoader.GetIndices
                    (
                        _animationLoader.FileManager.Version,
                        id,
                        ref hue,
                        ref index.Flags,
                        out index.FileIndex,
                        out index.Type
                    );

                    if (!indices.IsEmpty)
                    {
                        if ((index.Flags & AnimationFlags.UseUopAnimation) != 0)
                        {
                            index.UopGroups = new AnimationGroupUop[indices.Length];
                            for (int i = 0; i < index.UopGroups.Length; i++)
                            {
                                index.UopGroups[i] = new AnimationGroupUop();
                                index.UopGroups[i].FileIndex = index.FileIndex;
                                index.UopGroups[i].DecompressedLength = indices[i].UncompressedSize;
                                index.UopGroups[i].CompressedLength = indices[i].Size;
                                index.UopGroups[i].Offset = indices[i].Position;
                                index.UopGroups[i].CompressionType = indices[i].CompressionType;
                            }

                            break;
                        }

                        index.Groups = new AnimationGroup[indices.Length / AnimationsLoader.MAX_DIRECTIONS];
                        for (int i = 0; i < index.Groups.Length; i++)
                        {
                            index.Groups[i] = new AnimationGroup();

                            for (int d = 0; d < AnimationsLoader.MAX_DIRECTIONS; d++)
                            {
                                ref readonly var animIdx = ref indices[i * AnimationsLoader.MAX_DIRECTIONS + d];
                                index.Groups[i].Direction[d].Address = animIdx.Position;
                                index.Groups[i].Direction[d].Size = /*index.FileIndex > 0 ? Math.Max(1, animIdx.Size) :*/ animIdx.Size;
                            }
                        }

                        //if (index.FileIndex == 0)
                        //{
                        //    var replaced = isCorpse ? _animationLoader.ReplaceCorpse(ref id, ref hue) : _animationLoader.ReplaceBody(ref id, ref hue);
                        //    if (replaced)
                        //    {
                        //        if (id >= _dataIndex.Length)
                        //        {
                        //            Array.Resize(ref _dataIndex, id + 1);
                        //        }

                        //        index = ref _dataIndex[id];
                        //    }
                        //}
                    }
                }
            } while (index == null);

            return index;
        }

        public Span<SpriteInfo> GetAnimationFrames(
            ushort id,
            byte action,
            byte dir,
            out ushort hue,
            out bool useUOP,
            bool isEquip = false,
            bool isCorpse = false,
            bool forceUOP = false
        )
        {
            hue = 0;
            useUOP = false;

            if (_animationLoader.FileManager.Content != null && _animationLoader.FileManager.Content.TryAnimation(id, action, dir, out var packedFrames))
            {
                if (isEquip && GetAnimType(id) is not (AnimationGroupsType.Equipment or AnimationGroupsType.Human)) return Span<SpriteInfo>.Empty;
                var packKey = (id, action, dir);
                if (!_packFrames.TryGetValue(packKey, out var sprites))
                {
                    sprites = new SpriteInfo[packedFrames.Length];
                    for (int i = 0; i < sprites.Length; i++)
                    {
                        var frame = packedFrames[i];
                        ulong key = (uint)(id | (i << 16)) | ((ulong)(action | (dir << 8)) << 32);
                        _picker.Set(key, frame.Width, frame.Height, frame.Pixels);
                        sprites[i].Center.X = frame.CenterX; sprites[i].Center.Y = frame.CenterY;
                        sprites[i].Texture = _atlas.AddSprite(frame.Pixels.AsSpan(), frame.Width, frame.Height, out sprites[i].UV);
                        sprites[i].SrKey = key;

                        try
                        {
                            if (frame.Width > 0 && frame.Height > 0 && frame.Pixels != null && frame.Pixels.Length >= frame.Width * frame.Height)
                            {
                                uint[] copy = (uint[])frame.Pixels.Clone();
                                SuperRes.SrRequestQueue.Enqueue(
                                    SuperRes.SrKind.Animation, 0,
                                    frame.Width, frame.Height, copy, key);
                                SuperRes.SrWorker.EnsureStarted();
                            }
                        }
                        catch
                        {
                        }
                    }
                    _packFrames.Add(packKey, sprites);
                }
                return sprites;
            }

            if (action >= AnimationsLoader.MAX_ACTIONS || dir >= AnimationsLoader.MAX_DIRECTIONS)
            {
                return Span<SpriteInfo>.Empty;
            }

            var index = GetIndexAnim(id, ref hue, isCorpse);
            if (index == null)
                return Span<SpriteInfo>.Empty;

            useUOP = (index.Flags & AnimationFlags.UseUopAnimation) != 0;

            while (!useUOP && index.FileIndex == 0)
            {
                var replaced = isCorpse ? _animationLoader.ReplaceCorpse(ref id, ref hue) : _animationLoader.ReplaceBody(ref id, ref hue);
                if (!replaced)
                    break;

                index = GetIndexAnim(id, ref hue, isCorpse);
                if (index == null)
                    return Span<SpriteInfo>.Empty;
            }


            index.Hue = hue;

            if (useUOP)
            {
                _animationLoader.ReplaceUopGroup(id, ref action);
            }

            // When we are searching for an equipment item we must ignore any other animation which is not equipment
            var currentAnimType = GetAnimType(id);
            if (isEquip && currentAnimType != AnimationGroupsType.Equipment && currentAnimType != AnimationGroupsType.Human)
            {
                return Span<SpriteInfo>.Empty;
            }

            // NOTE:
            // for UOP: we don't call the method index.GetUopGroup(ref x) because the action has been already changed by the method ReplaceAnimationValues
            AnimationGroup groupObj = null;
            if (useUOP)
            {
                if (index.UopGroups == null || action >= index.UopGroups.Length)
                    return Span<SpriteInfo>.Empty;
                groupObj = index.UopGroups[action];
            }
            else if (index.Groups != null && action < index.Groups.Length)
            {
                groupObj = index.Groups[action];
            }

            if (groupObj == null)
            {
                return Span<SpriteInfo>.Empty;
            }

            ref var animDir = ref groupObj.Direction[dir];

            if (animDir.Address == uint.MaxValue)
            {
                return Span<SpriteInfo>.Empty;
            }

            Span<AnimationsLoader.FrameInfo> frames;

            if (animDir.FrameCount <= 0 && animDir.SpriteInfos == null)
            {
                if (useUOP
                //animDir.IsUOP ||
                ///* If it's not flagged as UOP, but there is no mul data, try to load
                //* it as a UOP anyway. */
                //(animDir.Address == 0 && animDir.Size == 0)
                )
                {
                    var uopGroupObj = (AnimationGroupUop)groupObj;
                    var ff = new AnimationsLoader.AnimationDirection()
                    {
                        Position = uopGroupObj.Offset,
                        Size = uopGroupObj.CompressedLength,
                        UncompressedSize = uopGroupObj.DecompressedLength,
                        CompressionType = uopGroupObj.CompressionType
                    };

                    frames = ReadUopFrames(
                        id,
                        action,
                        dir,
                        index.Type,
                        index.FileIndex,
                        ff
                    );
                }
                else
                {
                    var ff = new AnimationsLoader.AnimationDirection()
                    {
                        Position = groupObj.Direction[dir].Address,
                        Size = groupObj.Direction[dir].Size,
                    };

                    frames = ReadMulFrames(index.FileIndex, ff);
                }

                if (frames.IsEmpty)
                {
                    animDir.FrameCount = 0;
                    animDir.SpriteInfos = Array.Empty<SpriteInfo>();
                    return Span<SpriteInfo>.Empty;
                }

                animDir.FrameCount = (byte)frames.Length;
                animDir.SpriteInfos = new SpriteInfo[frames.Length];

                for (int i = 0; i < frames.Length; i++)
                {
                    ref var frame = ref frames[i];
                    ref var spriteInfo = ref animDir.SpriteInfos[frame.Num];

                    if (frame.Width <= 0 || frame.Height <= 0)
                    {
                        // PORT DEVIATION (GUO): distinguish empty source frames from upload failures.
                        GUO.Host.MobileRenderTrace.EmptyFrame(id, action, dir, i, frame.Num, frame.Width, frame.Height);
                        spriteInfo = SpriteInfo.Empty;

                        /* Missing frame. */
                        continue;
                    }

                    uint keyUpper = (uint)((action | (dir << 8) | ((useUOP ? 1 : 0) << 16)));
                    uint keyLower = (uint)((id | (frame.Num << 16)));
                    ulong key = (keyLower | ((ulong)keyUpper << 32));

                    _picker.Set(key, frame.Width, frame.Height, frame.Pixels);

                    spriteInfo.Center.X = frame.CenterX;
                    spriteInfo.Center.Y = frame.CenterY;
                    spriteInfo.Texture = _atlas.AddSprite(
                        frame.Pixels.AsSpan(),
                        frame.Width,
                        frame.Height,
                        out spriteInfo.UV
                    );
                    spriteInfo.SrKey = key;

                    // PORT DEVIATION (GUO): SuperRes 4x enqueue (mobile frames).
                    // Enqueue once, on first load, while we still have pixels.
                    try
                    {
                        if (frame.Width > 0 && frame.Height > 0 && frame.Pixels != null && frame.Pixels.Length >= frame.Width * frame.Height)
                        {
                            uint[] copy = (uint[])frame.Pixels.Clone();
                            SuperRes.SrRequestQueue.Enqueue(
                                SuperRes.SrKind.Animation, 0,
                                frame.Width, frame.Height, copy, key);
                            SuperRes.SrWorker.EnsureStarted();
                        }
                    }
                    catch
                    {
                    }
                }
            }

            return animDir.SpriteInfos.AsSpan(0, animDir.FrameCount);
        }

        /// <summary>
        /// Computes the frame key used for the SR cache / disk file. Mirrors
        /// the key the pixel picker uses so frames are uniquely identified.
        /// </summary>
        public static ulong GetFrameKey(ushort id, byte action, byte dir, int frame, bool uop)
        {
            uint keyUpper = (uint)((action | (dir << 8) | ((uop ? 1 : 0) << 16)));
            uint keyLower = (uint)((id | (frame << 16)));
            return (keyLower | ((ulong)keyUpper << 32));
        }

        /// <summary>
        /// SuperRes 4x resolver for animation frames. Returns the SR texture
        /// plus its full-rect UV and the native footprint. False means draw
        /// native (or not yet cached: the worker fills the disk cache lazily).
        /// Gated by Profile.JarJarSuperRes.
        /// </summary>
        public bool TryGetSrFrame(ulong frameKey, int nativeW, int nativeH, uint[] nativePixels,
            out Texture2D texture, out Rectangle srUv, out int srNativeW, out int srNativeH)
        {
            texture = null;
            srUv = default;
            srNativeW = nativeW;
            srNativeH = nativeH;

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

            if (_srCache.TryGetValue(frameKey, out SrEntry cached))
            {
                cached.Tick = ++_srTick;
                texture = cached.Texture;
                srUv = new Rectangle(0, 0, cached.SrW, cached.SrH);
                srNativeW = cached.NativeW;
                srNativeH = cached.NativeH;
                return texture != null;
            }

            string path = System.IO.Path.Combine(
                ArtLoader.OverrideDir(), "SR4x", "Animations", frameKey + ".png");
            if (!System.IO.File.Exists(path))
            {
                // Enqueue native pixels for upscaling (taken here; worker
                // never touches loaders).
                if (nativePixels != null && nativeW > 0 && nativeH > 0)
                {
                    SuperRes.SrRequestQueue.Enqueue(
                        SuperRes.SrKind.Animation, 0, nativeW, nativeH, nativePixels, frameKey);
                    SuperRes.SrWorker.EnsureStarted();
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

                if (srW < nativeW || srH < nativeH)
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
                    ulong oldest = 0;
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
                    NativeW = nativeW,
                    NativeH = nativeH,
                    Tick = ++_srTick,
                };
                _srCache[frameKey] = entry;
                _srTextures.Add(tex);

                texture = tex;
                srUv = new Rectangle(0, 0, srW, srH);
                srNativeW = nativeW;
                srNativeH = nativeH;
                return true;
            }
            catch
            {
                try { image?.Dispose(); } catch { }
                return false;
            }
        }

        public void UpdateAnimationTable(BodyConvFlags flags)
        {
            _animationLoader.ProcessBodyConvDef(flags);
            //if (flags != _lastFlags)
            //{
            //    if (_lastFlags != (BodyConvFlags)(-1))
            //    {
            //        /* This happens when you log out of an account then into another
            //         * one with different expansions activated. Just reload the anim
            //         * files from scratch. */
            //        Array.Clear(_dataIndex, 0, _dataIndex.Length);
            //        LoadInternal();
            //    }

            //    ProcessBodyConvDef(flags);
            //}

            //_lastFlags = flags;
        }

        public void ConvertBodyIfNeeded(
            ref ushort graphic,
            bool isParent = false,
            bool forceUOP = false,
            bool isCorpse = false
        )
        {
            if (graphic >= _dataIndex.Length)
                return;

            ushort hue = 0;

            if (_dataIndex[graphic] != null && _dataIndex[graphic].FileIndex == 0 && (_dataIndex[graphic].Flags & AnimationFlags.UseUopAnimation) == 0)
                _ = isCorpse ? _animationLoader.ReplaceCorpse(ref graphic, ref hue) : _animationLoader.ReplaceBody(ref graphic, ref hue);
        }

        public bool AnimationExists(ushort graphic, byte group, bool isCorpse = false)
        {
            if (graphic < _dataIndex.Length && group < AnimationsLoader.MAX_ACTIONS)
            {
                var frames = GetAnimationFrames(
                    graphic,
                    group,
                    0,
                    out var _,
                    out _,
                    false,
                    isCorpse
                );

                return !frames.IsEmpty && frames[0].Texture != null;
            }

            return false;
        }

        private sealed class IndexAnimation
        {
            public int FileIndex;
            public ushort Hue;
            public AnimationFlags Flags;
            public AnimationGroup[] Groups;
            public AnimationGroupUop[] UopGroups;
            public AnimationGroupsType Type = AnimationGroupsType.Unknown;
        }
    }
}
