// SPDX-License-Identifier: BSD-2-Clause
//
// Warm-up of the sprite canvas pipelines before the first world draw.
// GUO-owned; no upstream counterpart.

using System.Collections.Generic;
using Godot;

namespace GUO.Renderer
{
    public sealed partial class UltimaBatcher2D
    {
        // PORT DEVIATION (GUO): the browser's first world frame paid for
        // compiling every sprite canvas pipeline inside the world draw. One
        // 1x1 fully transparent quad per sprite material, drawn first on the
        // world target's canvas, makes the pipelines compile while the world is
        // still being prepared. It cannot show: the texture is transparent and
        // the hue shaders discard on alpha 0. It never enters a run, a counter
        // or the id mirror.
        private readonly List<Rid> _warmItems = new();
        private Texture2D _warmTexture;
        private Texture2DArray _warmArray;
        private int _warmFramesLeft;

        /// <summary>
        /// Draws one tiny transparent quad per sprite material on the current
        /// target's canvas, so the shaders compile before the world uses them.
        /// The items are hidden and freed a couple of frames later.
        /// </summary>
        public void WarmSpriteShaders()
        {
            if (_warmItems.Count > 0)
            {
                return;
            }

            _warmTexture ??= SolidWarmTexture();
            WarmMaterial(_material);
            if (_plainSpriteMaterial != null)
            {
                WarmMaterial(_plainSpriteMaterial);
            }

            if (MeshBatchArray)
            {
                // PORT DEVIATION (GUO): --meshbatch-array. Bind the real page
                // array when it exists; before the first page is published a
                // 1x1 array keeps the sampler valid for the warm draw.
                BindSpritePages();
                if (TextureArrayAtlas.Array == null)
                {
                    _warmArray ??= SolidWarmArray();
                    if (_warmArray != null)
                    {
                        ArrayMaterial.SetShaderParameter(SpritePagesParam, _warmArray);
                    }
                }

                WarmMaterial(ArrayMaterial);
            }

            _warmFramesLeft = 1;
        }

        private void WarmMaterial(ShaderMaterial material)
        {
            Rid item = RenderingServer.CanvasItemCreate();
            RenderingServer.CanvasItemSetParent(item, CurrentCanvasItem);
            RenderingServer.CanvasItemSetMaterial(item, material.GetRid());
            RenderingServer.CanvasItemSetDefaultTextureFilter(item, RenderingServer.CanvasItemTextureFilter.Nearest);
            RenderingServer.CanvasItemAddTextureRectRegion(item, new Rect2(0, 0, 1, 1), _warmTexture.GetRid(),
                new Rect2(0, 0, 1, 1), Colors.Transparent, false, false);
            _warmItems.Add(item);
        }

        /// <summary>BeginFrame: hide and free the warm items once they have been through a frame.</summary>
        private void RetireWarmShaders()
        {
            if (_warmItems.Count == 0)
            {
                return;
            }

            if (_warmFramesLeft > 0)
            {
                _warmFramesLeft--;
                return;
            }

            for (int i = 0; i < _warmItems.Count; i++)
            {
                RenderingServer.CanvasItemSetVisible(_warmItems[i], false);
                RenderingServer.FreeRid(_warmItems[i]);
            }

            _warmItems.Clear();
        }

        private static ImageTexture SolidWarmTexture()
        {
            using Image image = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
            return ImageTexture.CreateFromImage(image);
        }

        private static Texture2DArray SolidWarmArray()
        {
            using Image image = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
            var images = new Godot.Collections.Array<Image> { image };
            var array = new Texture2DArray();
            if (array.CreateFromImages(images) != Error.Ok)
            {
                array.Dispose();
                return null;
            }

            return array;
        }

        private void DisposeWarmShaders()
        {
            for (int i = 0; i < _warmItems.Count; i++)
            {
                RenderingServer.FreeRid(_warmItems[i]);
            }

            _warmItems.Clear();
            _warmTexture?.Dispose();
            _warmTexture = null;
            _warmArray?.Dispose();
            _warmArray = null;
        }
    }
}
