// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using GUO.Assets;
using GUO.Configuration;
using GUO.Game.Data;
using GUO.Game.GameObjects;
using GUO.Game.Managers;
using GUO.IO;
using GUO.Renderer;
using GUO.Compat;
using Godot;
using static GUO.Renderer.UltimaBatcher2D;

namespace GUO.Game.Map
{
    /// <summary>
    /// Tracks per-texture sprite counts and write cursors for bucket-insert building.
    /// Avoids dictionary overhead by using linear search (typically &lt; 20 unique textures per chunk).
    /// </summary>
    internal struct TextureBucketTracker
    {
        private Texture2D[] _textures;
        private int[] _counts;
        private int[] _cursors;
        private int _bucketCount;

        public TextureBucketTracker(int initialCapacity)
        {
            _textures = new Texture2D[initialCapacity];
            _counts = new int[initialCapacity];
            _cursors = new int[initialCapacity];
            _bucketCount = 0;
        }

        public void Clear()
        {
            if (_bucketCount > 0)
                Array.Clear(_textures, 0, _bucketCount);
            _bucketCount = 0;
        }

        /// <summary>
        /// Registers a texture during pass 1 (counting phase).
        /// </summary>
        public void Count(Texture2D texture)
        {
            for (int i = 0; i < _bucketCount; i++)
            {
                if (_textures[i] == texture)
                {
                    _counts[i]++;
                    return;
                }
            }

            if (_bucketCount >= _textures.Length)
            {
                int newSize = _textures.Length * 2;
                Array.Resize(ref _textures, newSize);
                Array.Resize(ref _counts, newSize);
                Array.Resize(ref _cursors, newSize);
            }

            _textures[_bucketCount] = texture;
            _counts[_bucketCount] = 1;
            _bucketCount++;
        }

        /// <summary>
        /// Computes prefix-sum offsets from the counts. Returns total sprite count.
        /// After this, GetNextIndex() can be called during pass 2.
        /// </summary>
        public int ComputeOffsets()
        {
            int offset = 0;
            for (int i = 0; i < _bucketCount; i++)
            {
                _cursors[i] = offset;
                offset += _counts[i];
            }
            return offset;
        }

        /// <summary>
        /// Returns the next write index for this texture and advances its cursor.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetNextIndex(Texture2D texture)
        {
            for (int i = 0; i < _bucketCount; i++)
            {
                if (_textures[i] == texture)
                    return _cursors[i]++;
            }

            // Should never happen if pass 1 counted correctly
            return -1;
        }

        public ReadOnlySpan<Texture2D> Textures => _textures.AsSpan(0, _bucketCount);
        public ReadOnlySpan<int> Counts => _counts.AsSpan(0, _bucketCount);
    }

    internal sealed class ChunkMesh
    {
        public readonly MeshLayer Land = new();
        public readonly MeshLayer Statics = new();

        /// <summary>PORT DEVIATION (GUO): --gpu-world keeps the chunk's statics as instances of the world depth pass (ADR-0007, GPU-01).</summary>
        public readonly ChunkInstances Instances = new();
        private bool _instanced;
        private int _tileRank;

        /// <summary>Built with instances for a pass that no longer exists: rebuild.</summary>
        public bool InstancesStale => _instanced && !Instances.Valid;

        /// <summary>Built with its statics as instances of the world depth pass.</summary>
        public bool Instanced => _instanced;

        /// <summary>The tiledata of a meshed static or multi (the only things the statics layer holds).</summary>
        public static ref StaticTiles ItemDataOf(GameObject obj)
        {
            if (obj is Static s)
                return ref s.ItemData;
            return ref Unsafe.As<Multi>(obj).ItemData;
        }

        private bool _isDirty = true;
        // PORT DEVIATION (GUO): the flag is a property so a false->true transition
        // is counted (and, with GUO_DIRTY_TRACE=1, prints its caller). Every known
        // setter reported zero while chunks still rebuilt, so this names the one
        // that is actually responsible.
        public bool IsDirty
        {
            get => _isDirty;
            set
            {
                if (value && !_isDirty)
                {
                    DirtySets++;
                    if (DirtyTrace && DirtyTracesPrinted < 3)
                    {
                        DirtyTracesPrinted++;
                        Godot.GD.PrintErr($"[GUO dirty] chunk mesh set dirty\n{System.Environment.StackTrace}");
                    }
                }
                _isDirty = value;
            }
        }
        internal static long DirtySets;
        private static readonly bool DirtyTrace =
            System.Environment.GetEnvironmentVariable("GUO_DIRTY_TRACE") == "1";
        private static int DirtyTracesPrinted;
        // PORT DEVIATION (GUO): build/dirty instrumentation for -profile.
        internal static long BuildCount;
        internal static string LastDirtyKind = "";

        /// <summary>
        /// This chunk's meshed land, in the order it is drawn.
        /// </summary>
        /// <remarks>
        /// PORT DEVIATION (GUO): upstream buckets land by texture, like statics,
        /// for fewer draw calls, and can because every land quad carries
        /// CalculateDepthZ() + 0.5 into its depth buffer: whichever bucket is
        /// drawn last, a tile still loses to the higher tile in front of it.
        /// Without the buffer the bucket order was the answer, and flat land
        /// (art) and stretched land (texmaps) are different textures -- so a
        /// flat water or swamp tile behind a stretched bank painted over the
        /// bank in tile-shaped steps (parity night 2026-09-26, W1). Land is
        /// ordered by that same depth instead, which is the depth test's answer
        /// between two tiles; equal depths do not overlap, and are grouped by
        /// texture so runs stay as long as they can. Chunks are already drawn
        /// back to front (x outer, y inner in GameScene.FillGameObjectList), so
        /// neighbours across a chunk edge come out right as well.
        /// </remarks>
        private readonly List<(GameObjects.Land Land, float Depth, int Texture, int Seq)> _landOrder = new(64);
        private TextureBucketTracker _staticsBuckets = new(32);
        // PORT DEVIATION (GUO): ADR-0049. Only source-dependent receiver rows
        // need a live check. Owners/indices belong to this mesh build and are
        // cleared with it; native colour vertices are never rebuilt by this seam.
        private readonly record struct PhysicalReceiverOwner(GameObject Owner, int Index, bool Roof, bool Moving);
        private readonly List<PhysicalReceiverOwner> _physicalReceivers = new();
        private bool _physicalQualificationEnabled;
        internal int PhysicalReceiverCount => _physicalReceivers.Count;
        internal long PhysicalReceiverChecks { get; private set; }
        internal long PhysicalReceiverChanges { get; private set; }

        // Called only with speed lighting active, before the resident layer is
        // captured. A roof's neighbouring Item can change without dirtying this
        // static mesh, including across a chunk boundary. Conservatively check
        // cached roof owners each frame; art fits remain cached by graphic/slope.
        // A Classic-built mesh qualifies all candidates once on first enable;
        // subsequent non-roof rows need only a moving/stationary transition.
        internal void RefreshPhysicalRoofReceivers()
        {
            bool changed = false;
            bool firstActive = !_physicalQualificationEnabled;
            for (int i = 0; i < _physicalReceivers.Count; i++)
            {
                var receiver = _physicalReceivers[i];
                var obj = receiver.Owner;
                if (obj.IsDestroyed || !obj.InChunkMesh || obj.MeshSpriteIndex != receiver.Index
                    || (uint)receiver.Index >= (uint)Statics.Count) continue;
                PhysicalReceiverChecks++;
                bool moving = obj.Offset.X != 0 || obj.Offset.Y != 0 || obj.Offset.Z != 0;
                if (!firstActive && !receiver.Roof && moving == receiver.Moving) continue;
                uint data = Renderer.SpeedMode.SurfaceRow.For(obj, true).Data;
                if (Statics.SurfaceData[receiver.Index] != data)
                {
                    Statics.SurfaceData[receiver.Index] = data;
                    PhysicalReceiverChanges++;
                    changed = true;
                }
                if (moving != receiver.Moving) _physicalReceivers[i] = receiver with { Moving = moving };
            }
            // DepthWorldResident.Add compares this stamp and repacks the same
            // layer's quad range, including Aux.W, before this frame uploads.
            // PORT DEVIATION (GUO): it bumps SurfaceStamp, not ContentStamp:
            // the light and shadow grids hash ContentStamp, and a roof refresh
            // must not invalidate them.
            if (changed) Statics.SurfaceStamp++;
            _physicalQualificationEnabled = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void MarkDirtyIfNeeded(GameObject obj)
        {
            if (!IsDirty && obj is GameObjects.Land or Static or Multi)
                IsDirty = true;
            if (IsDirty)
            {
                LastDirtyKind = obj?.GetType().Name ?? "";
                // PORT DEVIATION (GUO): mesh churn diagnosis for -profile. Counts
                // the marks per frame and keeps the eight busiest graphics, so
                // the overlay can name what is re-dirtying chunks.
                DirtyMarks++;
                LastDirtyGraphic = obj?.Graphic ?? 0;
                CountGraphics(obj?.Graphic ?? 0);
            }
        }

        // PORT DEVIATION (GUO): per-frame churn counters, reset by GameScene.
        internal static long DirtyMarks, AddCalls, ClearCalls, StaleDirty;
        // PORT DEVIATION (GUO): remaining IsDirty setters and chunk construction.
        internal static long MeshClearCalls, MeshSoftClearCalls, ChunkCreates;
        // PORT DEVIATION (GUO): builds that threw, and builds that left the flag set.
        internal static long BuildFailures, BuildStillDirty;
        // PORT DEVIATION (GUO): exact per-frame build count, set by the frame loop.
        internal static long BuildsLastFrame;
        // PORT DEVIATION (GUO): chunk pool churn and gather invocations per frame.
        internal static long PoolReused, PoolEvicted, GatherCalls;
        internal static ushort LastDirtyGraphic;
        internal static ushort LastDirtyGraphicLive => LastDirtyGraphic;
        internal static ushort TopDirtyGraphic;
        internal static int TopDirtyCount;
        private static readonly ushort[] _topGraphic = new ushort[8];
        private static readonly int[] _topCount = new int[8];

        private static void CountGraphics(ushort graphic)
        {
            int free = -1, weakest = 0;
            for (int i = 0; i < _topGraphic.Length; i++)
            {
                if (_topCount[i] == 0) { free = i; break; }
                if (_topGraphic[i] == graphic) { _topCount[i]++; return; }
                if (_topCount[i] < _topCount[weakest]) weakest = i;
            }
            if (free >= 0) { _topGraphic[free] = graphic; _topCount[free] = 1; return; }
            _topGraphic[weakest] = graphic; _topCount[weakest] = 1;
        }

        internal static void ResetChurnStats()
        {
            DirtyMarks = AddCalls = ClearCalls = StaleDirty = 0;
            MeshClearCalls = MeshSoftClearCalls = ChunkCreates = 0;
            PoolReused = PoolEvicted = GatherCalls = 0;
            TopDirtyGraphic = 0; TopDirtyCount = 0;
            for (int i = 0; i < _topGraphic.Length; i++)
            {
                if (_topCount[i] > TopDirtyCount)
                {
                    TopDirtyCount = _topCount[i];
                    TopDirtyGraphic = _topGraphic[i];
                }
                _topCount[i] = 0;
            }
        }

        /// <summary>Picks the busiest graphic without clearing the table (lifetime view).</summary>
        internal static void RefreshTopGraphic()
        {
            TopDirtyGraphic = 0; TopDirtyCount = 0;
            for (int i = 0; i < _topGraphic.Length; i++)
            {
                if (_topCount[i] > TopDirtyCount)
                {
                    TopDirtyCount = _topCount[i];
                    TopDirtyGraphic = _topGraphic[i];
                }
            }
        }

        /// <remarks>
        /// PORT DEVIATION (GUO): upstream's third parameter is a
        /// <c>GraphicsDevice</c>, used only for the two UploadVertexBuffer
        /// calls at the end. There is no buffer to upload to -- ADR-0004 has
        /// MeshLayer build its geometry when its visible selection is next
        /// asked for -- so both the calls and the parameter are gone.
        /// </remarks>
        public void Build(Chunk chunk, World world)
        {
            BuildCount++;
            Land.Reset();
            Statics.Reset();
            _physicalReceivers.Clear();
            _physicalQualificationEnabled = Renderer.SpeedMode.SpeedModeDebug.Active;
            IsDirty = false;

            var profile = ProfileManager.CurrentProfile;
            if (profile == null)
                return;

            // Pass 1: count sprites per texture
            _landOrder.Clear();
            _staticsBuckets.Clear();

            for (int x = 0; x < 8; x++)
            {
                for (int y = 0; y < 8; y++)
                {
                    _tileRank = 0;
                    for (var obj = chunk.GetHeadObject(x, y); obj != null; obj = obj.TNext)
                    {
                        obj.InChunkMesh = false;
                        obj.MeshSpriteIndex = -1;

                        switch (obj)
                        {
                            case GameObjects.Land land:
                                CountLand(land);
                                break;

                            case Static staticObj:
                                CountStatic(staticObj);
                                break;

                            case Multi multi:
                                CountMulti(multi);
                                break;
                        }
                    }
                }
            }

            _landOrder.Sort(static (a, b) =>
            {
                int order = a.Depth.CompareTo(b.Depth);

                if (order == 0)
                    order = a.Texture.CompareTo(b.Texture);

                return order != 0 ? order : a.Seq.CompareTo(b.Seq);
            });

            for (int i = 0; i < _landOrder.Count; i++)
                _landOrder[i].Land.MeshSpriteIndex = i;

            int landTotal = _landOrder.Count;
            int staticsTotal = _staticsBuckets.ComputeOffsets();

            Land.EnsureCapacity(landTotal);
            Land.Count = landTotal;
            Statics.EnsureCapacity(staticsTotal);
            Statics.Count = staticsTotal;

            // PORT DEVIATION (GUO): --gpu-world. The statics' quads go into the
            // pass's instance buffers, one per page, at the same indices the
            // texture buckets gave them; the MeshLayer stays empty.
            _instanced = GpuWorld.Building;
            if (_instanced)
            {
                Instances.Begin(GpuWorld.Pass, _staticsBuckets.Textures, _staticsBuckets.Counts, staticsTotal);
                Statics.Count = 0;
            }
            else
            {
                Instances.Clear();
            }

            // Pass 2: write sprites at their final sorted positions
            for (int x = 0; x < 8; x++)
            {
                for (int y = 0; y < 8; y++)
                {
                    _tileRank = 0;
                    for (var obj = chunk.GetHeadObject(x, y); obj != null; obj = obj.TNext)
                    {
                        switch (obj)
                        {
                            case GameObjects.Land land:
                                TryAddLand(land);
                                break;

                            case Static staticObj:
                                TryAddStatic(staticObj);
                                break;

                            case Multi multi:
                                TryAddMulti(multi);
                                break;
                        }
                    }
                }
            }
        }

        public void Clear()
        {
            MeshClearCalls++; // PORT DEVIATION (GUO): churn census
            Land.Reset();
            Land.Dispose();
            Statics.Reset();
            Statics.Dispose();
            _physicalReceivers.Clear();
            _physicalQualificationEnabled = false;
            Instances.Clear();
            _instanced = false;
            IsDirty = true;
        }

        /// <summary>
        /// Resets mesh state for pool reuse. Keeps GPU buffers and arrays allocated.
        /// </summary>
        public void SoftClear()
        {
            MeshSoftClearCalls++; // PORT DEVIATION (GUO): churn census
            Land.SoftReset();
            Statics.SoftReset();
            _landOrder.Clear();
            _staticsBuckets.Clear();
            _physicalReceivers.Clear();
            _physicalQualificationEnabled = false;
            Instances.Clear();
            _instanced = false;
            IsDirty = true;
        }

        #region Pass 1: Texture counting

        private void CountLand(GameObjects.Land land)
        {
#if GUO_LABS
            // PORT DEVIATION (GUO): opt-in L4 neural terrain variants resolve
            // (and request) their page cell before the chunk groups land.
            GUO.Labs.TerrainVariants.Ensure(land);
#endif
            if (!land.AllowedToDraw || land.IsDestroyed)
                return;

            // PORT DEVIATION (GUO): group by the texture the mesh will actually
            // draw. A variant PNG (theme or L4 lab page cell) wins in both the
            // flat and stretched branches; it must never fall through to the
            // native art texture for grouping.
            Texture2D texture = land.ThemedVariant?.Texture;
            if (texture == null)
            {
                if (land.IsStretched)
                {
                    ref readonly var texmapInfo = ref Client.Game.UO.Texmaps.GetTexmap(
                        Client.Game.UO.FileManager.TileData.LandData[land.Graphic].TexID
                    );

                    if (texmapInfo.Texture != null)
                        texture = texmapInfo.Texture;
                    else
                    {
                        ref readonly var artInfo = ref Client.Game.UO.Arts.GetLand(land.Graphic);
                        if (artInfo.Texture == null)
                            return;
                        texture = artInfo.Texture;
                    }
                }
                else if (Client.Game.UO.Arts.TryGetHd(true, land.Graphic, out Texture2D hdTex, out _, out _, out _)
                    && hdTex != null)
                {
                    // PORT DEVIATION (GUO): Enhanced HD flat land bakes the HD
                    // texture (native dest footprint in TryAddLand).
                    texture = hdTex;
                }
                else
                {
                    ref readonly var artInfo = ref Client.Game.UO.Arts.GetLand(land.Graphic);
                    if (artInfo.Texture == null)
                        return;
                    texture = artInfo.Texture;
                }
            }

            _landOrder.Add((land, land.CalculateDepthZ(), RuntimeHelpers.GetHashCode(texture), _landOrder.Count));
        }

        private void CountStatic(Static staticObj)
        {
            if (!staticObj.AllowedToDraw || staticObj.IsDestroyed)
                return;

            CountStaticLike(staticObj, ref staticObj.ItemData, staticObj.Graphic);
        }

        private void CountMulti(Multi multi)
        {
            if (!multi.AllowedToDraw || multi.IsDestroyed)
                return;

            if (multi.State != 0)
                return;

            CountStaticLike(multi, ref multi.ItemData, multi.Graphic);
        }

        private void CountStaticLike(GameObject obj, ref StaticTiles itemData, ushort graphic)
        {
            if (!TakeInstanceRank(obj, ref itemData, graphic))
                return;

            // Bucket statics by the art the mesh will actually draw: the
            // preferred HD/SR/DLSS texture if one exists, else native.
            if (Client.Game.UO.Arts.TryPreferredArt(false, graphic, out Texture2D preferred, out _) && preferred != null)
                _staticsBuckets.Count(preferred);
            else
                _staticsBuckets.Count(Client.Game.UO.Arts.GetArt(graphic).Texture);
        }

        /// <summary>
        /// PORT DEVIATION (GUO): whether this static is instanced, taking the
        /// next rank in its tile when it is. Both passes walk the chains in
        /// the same order, so the ranks agree. Past the slot field's seven
        /// per tile, a static stays queued (WorldDepthKey.MaxInstancedPerTile).
        /// </summary>
        private bool TakeInstanceRank(GameObject obj, ref StaticTiles itemData, ushort graphic)
        {
            if (!Instanceable(obj, ref itemData, graphic))
                return false;

            // A depth buffer orders any number per tile (ADR-0044).
            if (_tileRank >= WorldDepthKey.MaxInstancedPerTile && !DepthWorldProbe.Active)
                return false;

            _tileRank++;
            return true;
        }

        /// <summary>
        /// PORT DEVIATION (GUO): upstream's mesh rule, then what the sprite
        /// path draws as something other than one plain quad of the art:
        /// a translucent static (blended), a wet one under upstream's water
        /// wobble (two scaled draws), a themed one (its variant PNG) and an
        /// HD one (another texture under another filter). Those stay queued.
        /// </summary>
        private bool Instanceable(GameObject obj, ref StaticTiles itemData, ushort graphic)
        {
            if (IsStaticExcludedFromMesh(graphic, ref itemData))
                return false;

            // PORT DEVIATION (GUO): water joins the instanced set. Its animated
            // water-shader look is given up for these statics; the alternative
            // was one sorted draw per water tile, which dominated the static
            // list in any water-heavy view. Non-water translucents still stay on
            // the sorted path, and the upstream wobble (two scaled draws) still
            // needs it.
            if (itemData.IsTranslucent && !itemData.IsWet)
            {
                NoteReason(graphic, "IsTranslucent (not wet)");
                return false;
            }

            var profile = ProfileManager.CurrentProfile;
            // PORT DEVIATION (GUO): wet statics bake even when the upstream
            // wobble is on. The wobble is a two-draw canvas effect; keeping it
            // cost one sorted draw per water tile and was the last thing
            // excluding water from the instanced mesh.

            if (obj.ThemedVariant != null)
            {
                NoteReason(graphic, "ThemedVariant");
                return false;
            }

            // A house preview draws at half alpha, and a multi being placed
            // moves with its Offset: both are the sprite path's.
            if (obj is Multi { IsHousePreview: true } || obj.Offset != Vector3.Zero)
            {
                NoteReason(graphic, "preview/offset");
                return false;
            }

            // PORT DEVIATION (GUO): HD/SR/DLSS art is meshable now -- the mesh
            // bakes the HD/DLSS source into the native dest (WriteQuadAtHd), the
            // same mapping the HD sprite path uses. The old exclusion existed
            // because the mesh could not point at the HD source texture.
            bool meshable = Client.Game.UO.Arts.GetArt(graphic).Texture != null
                ? true
                : Client.Game.UO.Arts.TryPreferredArt(false, graphic, out Texture2D preferred, out _);
            if (meshable)
            {
                MeshableCount++;
            }
            else
            {
                NoteReason(graphic, "no art texture");
            }

            return meshable;
        }

        #endregion

        #region Pass 2: Vertex building

        private void TryAddLand(GameObjects.Land land)
        {
            if (!land.AllowedToDraw || land.IsDestroyed)
                return;

            ushort hue = land.Hue;
            Vector3 hueVec;
            if (hue != 0)
            {
                hueVec.X = hue - 1;
                hueVec.Y = land.IsStretched
                    ? ShaderHueTranslator.SHADER_LAND_HUED
                    : ShaderHueTranslator.SHADER_HUED;
            }
            else
            {
                hueVec.X = 0;
                hueVec.Y = land.IsStretched
                    ? ShaderHueTranslator.SHADER_LAND
                    : ShaderHueTranslator.SHADER_NONE;
            }
            hueVec.Z = 1f;

            float depth = land.CalculateDepthZ() + 0.5f;
            int baseX = (land.X - land.Y) * 22 - 22;
            int baseY = (land.X + land.Y) * 22 - (land.Z << 2) - 22;

            // PORT DEVIATION (GUO): themed land bakes its variant-atlas PNG.
            Texture2D variantTexture = land.ThemedVariant?.Texture;
            Rectangle variantUv = variantTexture != null
                ? land.ThemedVariant.Uv
                : default;

            if (land.IsStretched)
            {
                ref readonly var texmapInfo = ref Client.Game.UO.Texmaps.GetTexmap(
                    Client.Game.UO.FileManager.TileData.LandData[land.Graphic].TexID
                );

                if (variantTexture != null)
                {
                    int idx = land.MeshSpriteIndex;
                    // PORT DEVIATION (GUO): ADR-0048 parallel surface metadata.
                    Land.SurfaceData[idx] = Renderer.SpeedMode.SurfaceRow.For(land).Data;
                    land.MeshSpriteIndex = idx;
                    WriteStretchedLand(
                        idx,
                        variantTexture,
                        variantUv,
                        baseX,
                        baseY + (land.Z << 2),
                        ref land.YOffsets,
                        ref land.NormalTop,
                        ref land.NormalRight,
                        ref land.NormalLeft,
                        ref land.NormalBottom,
                        hueVec,
                        depth
                    );
                    SetLandMaterialId(idx, land);
                    land.InChunkMesh = true;
                }
                else if (texmapInfo.Texture != null)
                {
                    Texture2D tmTex = texmapInfo.Texture;
                    Rectangle tmUv = texmapInfo.UV;
                    try
                    {
                        uint tmId = Client.Game.UO.FileManager.TileData.LandData[land.Graphic].TexID;
                        if (Client.Game.UO.Texmaps.TryGetSr(tmId, out Texture2D srTex, out Rectangle srUv, out _, out _))
                        {
                            tmTex = srTex;
                            tmUv = srUv;
                        }
                    }
                    catch
                    {
                    }

                    int idx = land.MeshSpriteIndex;
                    // PORT DEVIATION (GUO): ADR-0048 parallel surface metadata.
                    Land.SurfaceData[idx] = Renderer.SpeedMode.SurfaceRow.For(land).Data;
                    land.MeshSpriteIndex = idx;
                    WriteStretchedLand(
                        idx,
                        tmTex,
                        tmUv,
                        baseX,
                        baseY + (land.Z << 2),
                        ref land.YOffsets,
                        ref land.NormalTop,
                        ref land.NormalRight,
                        ref land.NormalLeft,
                        ref land.NormalBottom,
                        hueVec,
                        depth
                    );
                    SetLandMaterialId(idx, land);
                    land.InChunkMesh = true;
                }
                else
                {
                    ref readonly var artInfo = ref Client.Game.UO.Arts.GetLand(land.Graphic);
                    if (artInfo.Texture != null)
                    {
                        int idx = land.MeshSpriteIndex;
                    // PORT DEVIATION (GUO): ADR-0048 parallel surface metadata.
                    Land.SurfaceData[idx] = Renderer.SpeedMode.SurfaceRow.For(land).Data;
                        land.MeshSpriteIndex = idx;
                        // PORT DEVIATION (GUO): Enhanced HD stretched
                        // fallback (no texmap): HD source, native dest.
                        if (Client.Game.UO.Arts.TryGetHd(true, land.Graphic, out Texture2D hdTex, out Rectangle hdUv, out _, out _)
                            && hdTex != null)
                        {
                            Land.WriteQuadAtHd(idx, hdTex, hdUv,
                                baseX, baseY + (land.Z << 2), artInfo.UV.Width, artInfo.UV.Height, hueVec, depth);
                        }
                        else
                        {
                            Land.WriteQuadAt(idx, artInfo.Texture, artInfo.UV,
                                baseX, baseY + (land.Z << 2), hueVec, depth);
                        }

                        SetLandMaterialId(idx, land);
                        land.InChunkMesh = true;
                    }
                }
            }
            else if (variantTexture != null)
            {
                int idx = land.MeshSpriteIndex;
                    // PORT DEVIATION (GUO): ADR-0048 parallel surface metadata.
                    Land.SurfaceData[idx] = Renderer.SpeedMode.SurfaceRow.For(land).Data;
                land.MeshSpriteIndex = idx;
                Land.WriteQuadAt(idx, variantTexture, variantUv, baseX, baseY, hueVec, depth);
                SetLandMaterialId(idx, land);
                land.InChunkMesh = true;
            }
            else
            {
                ref readonly var artInfo = ref Client.Game.UO.Arts.GetLand(land.Graphic);
                if (artInfo.Texture != null)
                {
                    int idx = land.MeshSpriteIndex;
                    // PORT DEVIATION (GUO): ADR-0048 parallel surface metadata.
                    Land.SurfaceData[idx] = Renderer.SpeedMode.SurfaceRow.For(land).Data;
                    land.MeshSpriteIndex = idx;
                    // PORT DEVIATION (GUO): Enhanced HD flat land bake.
                    // HD uses the user's chosen filter; the
                    // mesh item filter is switched per HD run in
                    // UltimaBatcher2D.DrawMeshLayer so native keeps Nearest.
                    if (Client.Game.UO.Arts.TryGetHd(true, land.Graphic, out Texture2D hdTex, out Rectangle hdUv, out _, out _)
                        && hdTex != null)
                    {
                        Land.WriteQuadAtHd(idx, hdTex, hdUv,
                            baseX, baseY, artInfo.UV.Width, artInfo.UV.Height, hueVec, depth);
                    }
                    else
                    {
                        Land.WriteQuadAt(idx, artInfo.Texture, artInfo.UV, baseX, baseY, hueVec, depth);
                    }

                    SetLandMaterialId(idx, land);
                    land.InChunkMesh = true;
                }
            }
        }

        /// <summary>
        /// PORT DEVIATION (GUO): L4 procedural land material id, written into
        /// CUSTOM0.w by MeshLayer.Write at build time. 255 means native art
        /// (water, unknown and transition tiles). Because every Labs build
        /// writes it, turning the material on or off never rebuilds a chunk.
        /// </summary>
        private void SetLandMaterialId(int index, GameObjects.Land land)
        {
#if GUO_LABS
            // Bit 4 marks stretched land so the shader's debug tint and any
            // future stretch-specific look can tell the two write branches
            // apart. The id itself is bits 0..3; 255 stays native.
            ushort texId = GUO.Labs.ProceduralTerrain.ProceduralLandMaterials
                .TexIdOf(land.OriginalGraphic);
            Land.Vertices[index].MaterialId =
                GUO.Labs.ProceduralTerrain.ProceduralLandMaterials.MaterialIdFor(
                    land.OriginalGraphic, land.IsStretched, texId);
            Land.Vertices[index].NeighborMaterials = new Vector4(
                NeighborMaterial(land, land.X + 1, land.Y),
                NeighborMaterial(land, land.X - 1, land.Y),
                NeighborMaterial(land, land.X, land.Y + 1),
                NeighborMaterial(land, land.X, land.Y - 1));
            Land.Vertices[index].TileX = land.X;
            Land.Vertices[index].TileY = land.Y;
#else
            _ = index;
            _ = land;
#endif
        }

#if GUO_LABS
        /// <summary>
        /// The first Land object on the adjacent tile's chain, classified with
        /// the full fallback. Missing chunks/tiles and water/void are 255.
        /// </summary>
        private static byte NeighborMaterial(GameObjects.Land land, int x, int y)
        {
            try
            {
                if (x < 0 || y < 0 || land.World?.Map == null)
                {
                    return GUO.Labs.ProceduralTerrain.ProceduralLandMaterials.Native;
                }

                for (GameObject obj = land.World.Map.GetTile(x, y, false);
                     obj != null; obj = obj.TNext)
                {
                    if (obj is GameObjects.Land neighbour)
                    {
                        ushort texId = GUO.Labs.ProceduralTerrain.ProceduralLandMaterials
                            .TexIdOf(neighbour.OriginalGraphic);
                        return GUO.Labs.ProceduralTerrain.ProceduralLandMaterials.MaterialIdFor(
                            neighbour.OriginalGraphic, neighbour.IsStretched, texId);
                    }
                }
            }
            catch (Exception)
            {
            }

            return GUO.Labs.ProceduralTerrain.ProceduralLandMaterials.Native;
        }
#endif

        /// <summary>
        /// Checks if a static/multi should be excluded from the chunk mesh.
        /// </summary>
        internal static bool LogInstanceReasons;
        private static readonly Dictionary<ushort, string> _instanceLog = new();
        internal static long MeshableCount, ExcludedCount;

        internal static string InstanceSummary() =>
            $"meshable={MeshableCount} excluded={ExcludedCount} logged={_instanceLog.Count}";

        private static void NoteReason(ushort graphic, string reason)
        {
            ExcludedCount++;
            if (!LogInstanceReasons)
            {
                return;
            }

            lock (_instanceLog)
            {
                if (_instanceLog.ContainsKey(graphic) || _instanceLog.Count >= 96)
                {
                    return;
                }

                _instanceLog[graphic] = reason;
                GD.Print($"[GUO] chunk instance {graphic:X4}: {reason}");
            }
        }

        private static bool IsStaticExcludedFromMesh(ushort graphic, ref StaticTiles itemData)
        {
            // PORT DEVIATION (GUO): everything, for now.
            //
            // A baked chunk cannot take part in a sort. Upstream can bake one
            // because it draws with a depth buffer, so a chunk's statics may be
            // handed to the GPU whenever it suits and still end up behind the
            // chair that stands in front of them. Without that buffer the only
            // thing deciding what covers what is the order sprites are
            // submitted in, and a baked chunk submits all of its statics before
            // any item, mobile or effect in the world -- which put furniture on
            // top of the roof it was under, and trees on top of the houses
            // behind them.
            //
            // Land is still baked, in Build: it is drawn before everything and
            // it is most of the tiles, so it keeps most of the benefit. Giving
            // statics back to the sorted pass costs a sort of a few thousand
            // objects a frame, which is measured by the frame-rate check in the
            // playtest.
            //
            // The way to have both is a depth buffer, which on Godot means
            // drawing the world through a 3D pass rather than the 2D canvas.
            // That is ADR-0007's amendment: under --gpu-world (GpuWorld.Building)
            // the rules below apply again and the statics become instances of
            // the world depth pass, ordered by its depth buffer.
            // PORT DEVIATION (GUO): the GUO deviation excludes everything from
            // the mesh when the frame is not depth-tested, because a baked chunk
            // submits before the canvas reaches it and the canvas has no depth
            // buffer to sort those against the sprites. Under the depth-tested
            // paths (GpuWorld / ADR-0044) resident draws depth-test against the
            // sprites and vice versa, so trees, rocks and foliage can bake like
            // any other plain opaque art; the translucent/wet/themed/HD cases
            // stay excluded by Instanceable().
            if (!GpuWorld.Building && !DepthWorldProbe.Active)
            {
                NoteReason(graphic, "depth world not admitted");
                return true;
            }

            if (itemData.IsInternal)
            {
                NoteReason(graphic, "IsInternal");
                return true;
            }

            // PORT DEVIATION (GUO): animated water bakes too, accepting a frozen
            // surface instead of one sorted draw per water tile. Other animated
            // statics still need their frame swap and stay on the sprite path.
            if (itemData.IsAnimated && !itemData.IsWet)
            {
                NoteReason(graphic, "IsAnimated (not wet)");
                return true;
            }

            // Ordinary static art was already meshable on the depth-tested
            // paths; foliage, trees and rocks now join it there instead of
            // being kept for the canvas sort, which has no depth buffer.
            return false;
        }

        /// <summary>
        /// Whether upstream would have baked this static or multi into its
        /// chunk mesh: the rules above, as they read before the deviation.
        /// </summary>
        /// <remarks>
        /// PORT DEVIATION (GUO): upstream adds a meshed static's light while
        /// sorting, and every other light while drawing. The light list holds
        /// LightsLoader.MAX_LIGHTS_DATA_INDEX_COUNT and drops the rest, so that
        /// order decides which lights are seen. With nothing baked here, the
        /// sort uses this to keep upstream's order (parity night 2026-09-26, L1:
        /// Nujel'm's lamp posts were lit because the town's static lights had
        /// not yet filled the list).
        /// </remarks>
        internal static bool UpstreamWouldMesh(GameObject obj, ref StaticTiles itemData)
        {
            if (!obj.AllowedToDraw || obj.IsDestroyed)
                return false;

            if (obj is Multi multi)
            {
                if (multi.State != 0)
                    return false;
            }
            else if (obj is not Static)
            {
                return false;
            }

            if (itemData.IsInternal || itemData.IsAnimated || itemData.IsFoliage)
                return false;

            if (StaticFilters.IsTree(obj.Graphic, out _) || StaticFilters.IsRock(obj.Graphic))
                return false;

            return Client.Game.UO.Arts.GetArt(obj.Graphic).Texture != null;
        }

        private void TryAddStatic(Static staticObj)
        {
            if (!staticObj.AllowedToDraw || staticObj.IsDestroyed)
                return;

            TryAddStaticLike(staticObj, ref staticObj.ItemData, staticObj.Graphic, staticObj.Hue);
        }

        private void TryAddMulti(Multi multi)
        {
            if (!multi.AllowedToDraw || multi.IsDestroyed)
                return;

            if (multi.State != 0)
                return;

            TryAddStaticLike(multi, ref multi.ItemData, multi.Graphic, multi.Hue);
        }

        private void TryAddStaticLike(GameObject obj, ref StaticTiles itemData, ushort graphic, ushort hue)
        {
            int rank = _tileRank;
            if (!TakeInstanceRank(obj, ref itemData, graphic))
                return;

            Vector3 hueVec = ShaderHueTranslator.GetHueVector(hue, itemData.IsPartialHue, 1f);

            float depth = obj.CalculateDepthZ() + 0.5f;
            int baseX = (obj.X - obj.Y) * 22 - 22;
            int baseY = (obj.X + obj.Y) * 22 - (obj.Z << 2) - 22;

            ref readonly var artInfo = ref Client.Game.UO.Arts.GetArt(graphic);
            bool preferred = Client.Game.UO.Arts.TryPreferredArt(false, graphic, out Texture2D preferredTex, out Rectangle preferredUv) && preferredTex != null;
            Texture2D srcTex = preferred ? preferredTex : artInfo.Texture;
            Rectangle srcUv = preferred ? preferredUv : artInfo.UV;
            if (srcTex == null)
                return;
            int destW = artInfo.UV.Width, destH = artInfo.UV.Height;

            ref var artIndex = ref Client.Game.UO.FileManager.Arts.File.GetValidRefEntry(graphic + 0x4000);
            artIndex.Width = (short)((artInfo.UV.Width >> 1) - 22);
            artIndex.Height = (short)(artInfo.UV.Height - 44);

            int posX = baseX - artIndex.Width;
            int posY = baseY - artIndex.Height;

            int idx = _staticsBuckets.GetNextIndex(srcTex);
            obj.MeshSpriteIndex = idx;
            if (_instanced)
            {
                // PORT DEVIATION (GUO): the instance, as Static.Draw would
                // have drawn the sprite: the same corners, source rect and
                // hue vector, plus the key parts (WorldDepthKey) and the tile slot.
                Instances.Write(idx, posX, posY, destW, destH, srcUv, hueVec,
                    obj.X, obj.Y, obj.Z, 2 * rank + 1, WorldDepthKey.DepthAbs(obj.CalculateDepthZ()));
            }
            else
            {
                // PORT DEVIATION (GUO): HD/SR/DLSS source rect, native dest --
                // the same mapping the HD sprite path uses, so zooming in on
                // baked art does not change its position.
                Statics.WriteQuadAtHd(idx, srcTex, srcUv, posX, posY, destW, destH, hueVec, depth);
                Statics.ObjectZ[idx] = obj.Z; // PORT DEVIATION (GUO): ADR-0044
                // PORT DEVIATION (GUO): ADR-0048 parallel surface metadata.
                Statics.SurfaceData[idx] = Renderer.SpeedMode.SurfaceRow.For(obj).Data;
                if (itemData.IsRoof || itemData.IsWall || itemData.IsDoor || itemData.IsSurface && itemData.Height == 0)
                    _physicalReceivers.Add(new PhysicalReceiverOwner(obj, idx, itemData.IsRoof,
                        obj.Offset.X != 0 || obj.Offset.Y != 0 || obj.Offset.Z != 0));
            }

            obj.InChunkMesh = true;
        }

        private void WriteStretchedLand(
            int index,
            Texture2D texture, Rectangle sourceRect,
            int posX, int posY,
            ref YOffsets yOffsets,
            ref Vector3 normalTop, ref Vector3 normalRight,
            ref Vector3 normalLeft, ref Vector3 normalBottom,
            Vector3 hue, float depth)
        {
            ref var vertex = ref Land.Vertices[index];
            Land.Depths[index] = depth; // PORT DEVIATION (GUO): ADR-0044

            // Half-pixel inset to prevent texture bleeding at tile seams
            float sourceX = (sourceRect.X + 0.5f) / (float)texture.GetWidth();
            float sourceY = (sourceRect.Y + 0.5f) / (float)texture.GetHeight();
            float sourceW = (sourceRect.Width - 1f) / (float)texture.GetWidth();
            float sourceH = (sourceRect.Height - 1f) / (float)texture.GetHeight();
            vertex.UvRect = new Vector4(sourceX, sourceY, sourceW, sourceH);

            vertex.TextureCoordinate0.X = sourceX;
            vertex.TextureCoordinate0.Y = sourceY;
            vertex.TextureCoordinate1.X = sourceW + sourceX;
            vertex.TextureCoordinate1.Y = sourceY;
            vertex.TextureCoordinate2.X = sourceX;
            vertex.TextureCoordinate2.Y = sourceH + sourceY;
            vertex.TextureCoordinate3.X = sourceW + sourceX;
            vertex.TextureCoordinate3.Y = sourceH + sourceY;

            vertex.Normal0 = normalTop;
            vertex.Normal1 = normalRight;
            vertex.Normal2 = normalLeft;
            vertex.Normal3 = normalBottom;

            vertex.Position0.X = posX + 22;
            vertex.Position0.Y = posY - yOffsets.Top;
            vertex.Position1.X = posX + 44;
            vertex.Position1.Y = posY + (22 - yOffsets.Right);
            vertex.Position2.X = posX;
            vertex.Position2.Y = posY + (22 - yOffsets.Left);
            vertex.Position3.X = posX + 22;
            vertex.Position3.Y = posY + (44 - yOffsets.Bottom);

            // Upstream writes `depth` into every corner's Z. Godot's 2D canvas
            // has no depth buffer; ADR-0001 keeps RenderLists, which has
            // already sorted by CalculateDepthZ() before anything is drawn.
            _ = depth;

            vertex.Hue0 = vertex.Hue1 = vertex.Hue2 = vertex.Hue3 = hue;

            Land.Textures[index] = texture;
            // PORT DEVIATION (GUO): notify the optional resident-record cache
            // after this direct stretched-quad write (ADR-0043).
            Land.InvalidateQuadRecord(index);
        }

        #endregion
    }
}
