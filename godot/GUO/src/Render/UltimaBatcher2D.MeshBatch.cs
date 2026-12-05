// SPDX-License-Identifier: BSD-2-Clause
//
// --meshbatch / --meshbatch-array: the batched sprite run's mesh submission.
// Stage A sent each run as one ArrayMesh under its single texture; Stage B
// (/--meshbatch-array) carries the atlas layer per vertex in CUSTOM0.x and
// draws every page from one Texture2DArray. GUO-owned, not in ClassicUO.
// See ADR-0007.

using System;
using System.Collections.Generic;
using Godot;

using Color = Godot.Color;

namespace GUO.Renderer
{
    public sealed partial class UltimaBatcher2D
    {
        /// <summary>
        /// PORT DEVIATION (GUO): Stage B of the layered-atlas rework,
        /// --meshbatch-array. The batched run samples every atlas page from one
        /// <see cref="Texture2DArray"/> as a layer of it, so a texture change no
        /// longer ends the run: only the item, the material and other commands
        /// do. Implied by <c>-meshbatch-array</c>, which also turns on
        /// <see cref="MeshBatchWorld"/>. Off by default.
        /// </summary>
        public static bool MeshBatchArray;

        /// <summary>
        /// The hue shader over the page array. Built on first use from the
        /// plain material's uniforms and kept in step by SetOnAllMaterials,
        /// like the MultiMesh variant. Only ever put on an item whose run is
        /// entirely drawable from layers.
        /// </summary>
        private ShaderMaterial _arrayMaterial;

        /// <summary>The array object <see cref="_arrayMaterial"/> is bound to.</summary>
        private Texture2DArray _boundSpritePages;

        private static readonly StringName SpritePagesParam = "sprite_pages";

        // CUSTOM0 per vertex, four floats each, for the array run. Parallel to
        // _runPoints, so it is only appended to when the run has a layer.
        private readonly List<float> _runCustom0 = new();

        /// <summary>Whether the pending run is drawn from the page array (its item carries the array material).</summary>
        private bool _runArray;

        /// <summary>The last frame the page array was synced for, so a run does not re-check every flush.</summary>
        private long _arraySyncFrame = -1;

        private ShaderMaterial ArrayMaterial => _arrayMaterial ??= CreateArrayMaterial();

        private ShaderMaterial CreateArrayMaterial()
        {
            var material = new ShaderMaterial { Shader = GD.Load<Shader>(SPRITE_ARRAY_SHADER_PATH) };
            foreach (Godot.Collections.Dictionary uniform in _material.Shader.GetShaderUniformList())
            {
                StringName name = uniform["name"].AsStringName();
                material.SetShaderParameter(name, _material.GetShaderParameter(name));
            }

            return material;
        }

        /// <summary>Binds the page array to the array material, once per array object.</summary>
        private void BindSpritePages()
        {
            Texture2DArray pages = TextureArrayAtlas.Array;
            if (pages == null || ReferenceEquals(_boundSpritePages, pages))
            {
                return;
            }

            ArrayMaterial.SetShaderParameter(SpritePagesParam, pages);
            _boundSpritePages = pages;
        }

        /// <summary>
        /// One pooled ArrayMesh and the arrays a run is written into before
        /// submission.
        /// </summary>
        /// <remarks>
        /// PORT DEVIATION (GUO): this is the same run the triangle-array path
        /// sends — same four corners, same UVs, same per-vertex colours, same
        /// winding, same item — only carried as mesh arrays rather than a
        /// triangle array. A canvas mesh has CUSTOM0 and friends, which
        /// CanvasItemAddTriangleArray does not, which is what makes the layered
        /// atlas possible at all.
        ///
        /// One ArrayMesh per run. Stage A bound one texture per call, exactly
        /// like MeshLayer's runs; Stage B binds none, because the shader samples
        /// the page array and the layer comes per vertex. The mesh and its
        /// arrays are pooled across frames, one slot per run in submission
        /// order, so the steady state allocates no mesh at all. A slot is only
        /// rewritten on an item this frame submits to, and the retained canvas
        /// either replaces an item's stream (clearing the native item first) or
        /// hides it before it renders, so no visible item is left pointing at a
        /// slot another run rewrote.
        /// </remarks>
        private sealed class MeshRun
        {
            public ArrayMesh Mesh;
            public Vector2[] Points = System.Array.Empty<Vector2>();
            public Vector2[] UVs = System.Array.Empty<Vector2>();
            public Color[] Colors = System.Array.Empty<Color>();
            public float[] Custom0 = System.Array.Empty<float>();
            public int[] Indices = System.Array.Empty<int>();

            // Reused, so the submission does not hand a new Godot Array to the
            // finalizer thread every flush (MeshLayer pays that at each rebuild).
            // One per shape: the array run adds CUSTOM0, Stage A must not.
            public readonly Godot.Collections.Array Arrays = NewMeshArrays();
            public readonly Godot.Collections.Array ArrayShapeArrays = NewMeshArrays();

            private static Godot.Collections.Array NewMeshArrays()
            {
                var arrays = new Godot.Collections.Array();
                arrays.Resize((int)Godot.Mesh.ArrayType.Max);

                return arrays;
            }
        }

        private readonly List<MeshRun> _meshRuns = new();
        private int _meshRunsUsed;

        /// <summary>One mesh slot from a pool, created on first use.</summary>
        private static MeshRun TakeMeshRun(List<MeshRun> pool, ref int used)
        {
            if (used == pool.Count)
            {
                pool.Add(new MeshRun { Mesh = new ArrayMesh() });
            }

            return pool[used++];
        }

        /// <summary>
        /// Fills a pooled slot as an array-shaped mesh: Vertex, Color, TexUV,
        /// CUSTOM0 (the atlas layer, four floats per vertex) and Index, with
        /// CUSTOM0 declared RGBAFloat. Shared by the visible run and the id
        /// mirror's run (Stage C).
        /// </summary>
        private static void AddArraySurface(MeshRun run, int vertices, List<Vector2> points, List<Vector2> uvs,
            List<Color> colors, List<float> custom0, List<int> indices)
        {
            run.Points = Fit(run.Points, vertices);
            run.UVs = Fit(run.UVs, vertices);
            run.Colors = Fit(run.Colors, vertices);
            run.Custom0 = Fit(run.Custom0, vertices * 4);
            run.Indices = Fit(run.Indices, indices.Count);
            points.CopyTo(run.Points, 0);
            uvs.CopyTo(run.UVs, 0);
            colors.CopyTo(run.Colors, 0);
            custom0.CopyTo(0, run.Custom0, 0, vertices * 4);
            indices.CopyTo(run.Indices, 0);

            Godot.Collections.Array arrays = run.ArrayShapeArrays;
            arrays[(int)Mesh.ArrayType.Vertex] = run.Points;
            arrays[(int)Mesh.ArrayType.Color] = run.Colors;
            arrays[(int)Mesh.ArrayType.TexUV] = run.UVs;
            arrays[(int)Mesh.ArrayType.Custom0] = run.Custom0;
            arrays[(int)Mesh.ArrayType.Index] = run.Indices;

            run.Mesh.ClearSurfaces();
            // CUSTOM0 defaults to an 8-bit packed attribute; RgbaFloat is the
            // layout the shader's CUSTOM0.x read expects, as MergedLand declares
            // it (BatchProbe measures the same path).
            run.Mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays, null, null,
                (Mesh.ArrayFormat)((ulong)Mesh.ArrayCustomFormat.RgbaFloat
                    << (int)Mesh.ArrayFormat.FormatCustom0Shift));
        }

        /// <summary>
        /// Sends the pending quad run as one ArrayMesh. The caller has already
        /// counted it in <see cref="Commands"/> and kind 3, as it does for the
        /// triangle-array path.
        /// </summary>
        private void FlushQuadRunMesh()
        {
            if (_runArray)
            {
                FlushQuadRunMeshArray(TakeMeshRun(_meshRuns, ref _meshRunsUsed));
                return;
            }

            int vertices = _runPoints.Count;
            MeshRun run = TakeMeshRun(_meshRuns, ref _meshRunsUsed);
            // Grown runs change length frame to frame; a matching length reuses
            // the buffers, which is the steady state once the camera settles.
            run.Points = Fit(run.Points, vertices);
            run.UVs = Fit(run.UVs, vertices);
            run.Colors = Fit(run.Colors, vertices);
            run.Indices = Fit(run.Indices, _runIndices.Count);
            _runPoints.CopyTo(run.Points, 0);
            _runUVs.CopyTo(run.UVs, 0);
            _runColors.CopyTo(run.Colors, 0);
            _runIndices.CopyTo(run.Indices, 0);

            Godot.Collections.Array arrays = run.Arrays;
            arrays[(int)Mesh.ArrayType.Vertex] = run.Points;
            arrays[(int)Mesh.ArrayType.Color] = run.Colors;
            arrays[(int)Mesh.ArrayType.TexUV] = run.UVs;
            arrays[(int)Mesh.ArrayType.Index] = run.Indices;

            run.Mesh.ClearSurfaces();
            run.Mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

            // Identity: the corners are already in the item's own canvas
            // space, exactly as the triangle array is; the view and world
            // offsets ride the item's transform as before.
            CanvasMesh(_runItem, run.Mesh.GetRid(), Transform2D.Identity, Colors.White, RidOf(_runTexture));
        }

        /// <summary>
        /// Copies changed pages into the page array: once a frame, as the atlas's
        /// own upload is, plus at once when a page was published mid-frame
        /// (otherwise its first sprites would be invisible until the next).
        /// </summary>
        private void EnsureSpritePages()
        {
            if (TextureArrayAtlas.Dirty || _arraySyncFrame != FramesBegun)
            {
                TextureArrayAtlas.Sync();
                _arraySyncFrame = FramesBegun;
            }
        }

        /// <summary>
        /// PORT DEVIATION (GUO): --meshbatch-array submission. CUSTOM0.x carries
        /// the atlas layer for all four vertices of each quad; the item carries
        /// no texture at all, because the shader reads the page array instead.
        /// </summary>
        private void FlushQuadRunMeshArray(MeshRun run)
        {
            EnsureSpritePages();
            BindSpritePages();

            AddArraySurface(run, _runPoints.Count, _runPoints, _runUVs, _runColors, _runCustom0, _runIndices);
            CanvasMesh(_runItem, run.Mesh.GetRid(), Transform2D.Identity, Colors.White, default);
        }

        private static T[] Fit<T>(T[] buffer, int count) =>
            buffer.Length == count ? buffer : new T[count];

        /// <summary>BeginFrame: reuse the pool from the first run again.</summary>
        private void NextMeshBatchFrame()
        {
            _meshRunsUsed = 0;
        }

        private void DisposeMeshBatch()
        {
            for (int i = 0; i < _meshRuns.Count; i++)
            {
                MeshRun run = _meshRuns[i];
                run.Mesh?.Dispose();
                run.Arrays.Dispose();
                run.ArrayShapeArrays.Dispose();
            }

            _meshRuns.Clear();
            _meshRunsUsed = 0;
            _arrayMaterial?.Dispose();
            _arrayMaterial = null;
            _boundSpritePages = null;
        }
    }
}
