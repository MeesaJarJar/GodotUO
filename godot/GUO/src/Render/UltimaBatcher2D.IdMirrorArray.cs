// SPDX-License-Identifier: BSD-2-Clause
//
// --meshbatch-array: the picking id-mirror (ADR-0023) over the sprite page
// array, so the mirror batches alongside the visible array run. GUO-owned;
// no upstream counterpart.

using System.Collections.Generic;
using Godot;

namespace GUO.Renderer
{
    public sealed partial class UltimaBatcher2D
    {
        private const string ID_ARRAY_SHADER_PATH = "res://src/Render/shaders/uo_id_array.gdshader";

        /// <summary>
        /// The id shader over the page array: the same flat id colour from the
        /// vertex colour as <see cref="_idMaterial"/>, but the solidity test
        /// reads <c>sprite_pages</c> at CUSTOM0.x because the item has no
        /// texture of its own.
        /// </summary>
        private ShaderMaterial _idArrayMaterial;

        /// <summary>The array object <see cref="_idArrayMaterial"/> is bound to.</summary>
        private Texture2DArray _idBoundSpritePages;

        // The mirror's array runs: one pooled mesh each, so a run flushed
        // earlier in the frame keeps its geometry when a later run takes the
        // next slot. CUSTOM0 per vertex, parallel to _idRunPoints.
        private readonly List<MeshRun> _idMeshRuns = new();
        private int _idMeshRunsUsed;
        private readonly List<float> _idRunCustom0 = new();

        /// <summary>Whether the pending mirror run is an array mesh (Stage C) rather than a textured triangle array.</summary>
        private bool _idRunArray;

        private ShaderMaterial IdArrayMaterial => _idArrayMaterial ??= new ShaderMaterial
        {
            Shader = GD.Load<Shader>(ID_ARRAY_SHADER_PATH),
        };

        /// <summary>Binds the page array to the mirror material, once per array object.</summary>
        private void BindIdSpritePages()
        {
            Texture2DArray pages = TextureArrayAtlas.Array;
            if (pages == null || ReferenceEquals(_idBoundSpritePages, pages))
            {
                return;
            }

            IdArrayMaterial.SetShaderParameter(SpritePagesParam, pages);
            _idBoundSpritePages = pages;
        }

        /// <summary>
        /// Flushes the mirror's array run as one ArrayMesh into an id item under
        /// the array material: the ids ride the vertex colours and the layer
        /// rides CUSTOM0.x, exactly as in the visible run.
        /// </summary>
        private void FlushIdArrayRun()
        {
            EnsureSpritePages();
            BindIdSpritePages();

            MeshRun run = TakeMeshRun(_idMeshRuns, ref _idMeshRunsUsed);
            AddArraySurface(run, _idRunPoints.Count, _idRunPoints, _idRunUVs, _idRunColors,
                _idRunCustom0, _idRunIndices);

            RenderingServer.CanvasItemAddMesh(IdItem(array: true), run.Mesh.GetRid(),
                Transform2D.Identity, Colors.White, default);
        }

        private void DisposeIdMirrorArray()
        {
            for (int i = 0; i < _idMeshRuns.Count; i++)
            {
                MeshRun run = _idMeshRuns[i];
                run.Mesh?.Dispose();
                run.Arrays.Dispose();
                run.ArrayShapeArrays.Dispose();
            }

            _idMeshRuns.Clear();
            _idMeshRunsUsed = 0;
            _idArrayMaterial?.Dispose();
            _idArrayMaterial = null;
            _idBoundSpritePages = null;
        }
    }
}
