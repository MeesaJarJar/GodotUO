// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned diagnostic: no upstream counterpart.

using Godot;
using GUO.Game;
using GUO.Game.Scenes;

namespace GUO.Renderer
{
    /// <summary>
    /// Diagnostic: can the Compatibility canvas renderer draw many quads that
    /// sample one <see cref="Texture2DArray"/> with a per-quad layer index, as
    /// one draw command, without binding a texture per quad? A yes makes a
    /// unified-atlas rework worthwhile; a no means texture changes keep
    /// breaking runs.
    /// </summary>
    /// <remarks>
    /// The probe is toggled with <c>-batchprobe</c>. While on it submits one
    /// mesh of <see cref="BatchProbeNode.Quads"/> quads every frame, with the
    /// two array layers alternating quad by quad so layer changes interleave
    /// inside the same command. Once a second, and once after it is turned
    /// off, it prints the frame's draw calls and primitives so the two cases
    /// can be compared in the console.
    /// </remarks>
    /// <remarks>
    /// PORT DEVIATION (GUO): the probe was specified to carry the layer in
    /// UV2. Godot 4.7.2's canvas_item shaders have no UV2 at all (the compiler
    /// registers UV, CUSTOM0 and CUSTOM1 only -- servers/rendering/
    /// shader_types.cpp), and RenderingServer.CanvasItemAddTriangleArray takes
    /// no UV2 either (item, indices, points, colors, uvs, bones, weights,
    /// texture). The layer therefore rides CUSTOM0.x on one ArrayMesh drawn
    /// with CanvasItemAddMesh, which is the channel the world's land-array
    /// shader already uses (CUSTOM0.w, uo_hue_land_array.gdshader).
    /// </remarks>
    internal static class BatchProbe
    {
        public static bool Enabled { get; private set; }

        private static BatchProbeNode _node;

        /// <summary>Turns the probe on, or asks the live one to report off and retire.</summary>
        public static void Toggle(World world)
        {
            if (Enabled)
            {
                Enabled = false;
                _node?.Disable();

                return;
            }

            if (world == null || !world.InGame || Client.Game == null || Client.Game.GetScene<GameScene>() == null)
            {
                GD.PrintErr("[batchprobe] no game scene to attach to; enter the world first.");

                return;
            }

            // A Scene is not a Node, so there is no GameScene node to parent to.
            // The probe rides the controller's canvas through a layer above the
            // game's (layer 0), which also keeps it out of the world render
            // targets and the batcher.
            var layer = new CanvasLayer { Name = "BatchProbeLayer", Layer = 100 };
            Client.Game.AddChild(layer);
            _node = new BatchProbeNode { Name = "BatchProbe" };
            layer.AddChild(_node);
            Enabled = true;
        }

        internal static void Forget(BatchProbeNode node)
        {
            if (!ReferenceEquals(_node, node))
            {
                return;
            }

            _node = null;
            Enabled = false;
        }
    }

    /// <summary>
    /// The probe's live node: owns the array, the material, the mesh and the
    /// canvas item, resubmits the mesh every frame and reports the frame's
    /// counters once a second.
    /// </summary>
    internal sealed partial class BatchProbeNode : Node2D
    {
        internal const int Quads = 2000;

        private const int Columns = 50;
        private const float QuadSize = 16f;
        private const float Pitch = 18f;
        private const float Origin = 8f;

        private static readonly StringName AtlasParam = "atlas";

        private const string ShaderCode = @"shader_type canvas_item;
render_mode unshaded;

// PORT DEVIATION (GUO): one Texture2DArray for every quad; the layer rides
// the vertex's CUSTOM0.x, so a layer change never rebinds a texture.
// (canvas_item has no UV2 in Godot 4.)
uniform sampler2DArray atlas : source_color, filter_nearest, repeat_disable;

varying float atlas_layer;

void vertex() {
    atlas_layer = CUSTOM0.x;
}

void fragment() {
    COLOR = texture(atlas, vec3(UV, atlas_layer));
}";

        private Rid _item;
        private ArrayMesh _mesh;
        private ShaderMaterial _material;
        private Texture2DArray _atlas;
        private double _sinceReport;
        private int _offFrames;
        private bool _off;

        public override void _Ready()
        {
            _atlas = BuildAtlas();
            if (_atlas == null)
            {
                GD.PrintErr("[batchprobe] Texture2DArray.CreateFromImages failed.");
                QueueFree();

                return;
            }

            _material = new ShaderMaterial { Shader = new Shader { Code = ShaderCode } };
            _material.SetShaderParameter(AtlasParam, _atlas);
            _mesh = BuildMesh();

            _item = RenderingServer.CanvasItemCreate();
            RenderingServer.CanvasItemSetParent(_item, GetCanvasItem());
            RenderingServer.CanvasItemSetMaterial(_item, _material.GetRid());
            RenderingServer.CanvasItemSetDefaultTextureFilter(_item, RenderingServer.CanvasItemTextureFilter.Nearest);

            GD.Print($"[batchprobe] on: {Quads} quads, two array layers, layer in CUSTOM0.x, one draw command a frame.");
        }

        public override void _Process(double delta)
        {
            if (_off)
            {
                // Two frames without the mesh have to render before the info
                // read here describes a frame the probe was not in.
                _offFrames++;
                if (_offFrames >= 2)
                {
                    Report(0, off: true);
                    QueueFree();
                }

                return;
            }

            if (!_item.IsValid || _mesh == null)
            {
                return;
            }

            RenderingServer.CanvasItemClear(_item);
            RenderingServer.CanvasItemAddMesh(_item, _mesh.GetRid());

            _sinceReport += delta;
            if (_sinceReport < 1.0)
            {
                return;
            }

            _sinceReport -= 1.0;
            Report(Quads, off: false);
        }

        /// <summary>Stops submitting; the node reports once more, then frees itself.</summary>
        public void Disable()
        {
            if (_off)
            {
                return;
            }

            _off = true;
            _offFrames = 0;
            if (_item.IsValid)
            {
                RenderingServer.CanvasItemClear(_item);
            }
        }

        public override void _ExitTree()
        {
            if (_item.IsValid)
            {
                RenderingServer.CanvasItemClear(_item);
                RenderingServer.FreeRid(_item);
            }

            _item = default;

            if (_mesh != null)
            {
                _mesh.Dispose();
                _mesh = null;
            }

            if (_material != null)
            {
                _material.Dispose();
                _material = null;
            }

            if (_atlas != null)
            {
                _atlas.Dispose();
                _atlas = null;
            }

            BatchProbe.Forget(this);

            Node parent = GetParent();
            if (parent is CanvasLayer)
            {
                parent.QueueFree();
            }
        }

        private static void Report(int quads, bool off)
        {
            long draws = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalDrawCallsInFrame);
            long prims = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalPrimitivesInFrame);
            GD.Print(off
                ? $"[batchprobe] OFF quads={quads} draws={draws} prims={prims}"
                : $"[batchprobe] quads={quads} draws={draws} prims={prims}");
        }

        /// <summary>Two solid 64x64 layers: red for 0, blue for 1.</summary>
        private static Texture2DArray BuildAtlas()
        {
            var images = new Godot.Collections.Array<Image>
            {
                Solid(new Color(0.90f, 0.20f, 0.20f)),
                Solid(new Color(0.20f, 0.45f, 0.90f))
            };

            var atlas = new Texture2DArray();
            Error error = atlas.CreateFromImages(images);
            if (error != Error.Ok)
            {
                GD.PrintErr($"[batchprobe] Texture2DArray.CreateFromImages -> {error}");
                atlas.Dispose();

                return null;
            }

            return atlas;
        }

        private static Image Solid(Color color)
        {
            Image image = Image.CreateEmpty(64, 64, false, Image.Format.Rgba8);
            image.Fill(color);

            return image;
        }

        /// <summary>
        /// The whole probe's geometry, built once: a grid of quads with the
        /// layer alternating 0/1 quad by quad, so layer changes interleave
        /// inside one submission. Colours are white; the array supplies the
        /// colour.
        /// </summary>
        private static ArrayMesh BuildMesh()
        {
            int vertices = Quads * 4;
            var points = new Vector2[vertices];
            var colors = new Color[vertices];
            var uvs = new Vector2[vertices];
            var custom0 = new float[vertices * 4];
            var indices = new int[Quads * 6];

            for (int q = 0; q < Quads; q++)
            {
                int column = q % Columns;
                int row = q / Columns;
                float x = Origin + column * Pitch;
                float y = Origin + row * Pitch;
                int v = q * 4;

                points[v + 0] = new Vector2(x, y);
                points[v + 1] = new Vector2(x + QuadSize, y);
                points[v + 2] = new Vector2(x, y + QuadSize);
                points[v + 3] = new Vector2(x + QuadSize, y + QuadSize);

                uvs[v + 0] = new Vector2(0f, 0f);
                uvs[v + 1] = new Vector2(1f, 0f);
                uvs[v + 2] = new Vector2(0f, 1f);
                uvs[v + 3] = new Vector2(1f, 1f);

                float layer = q % 2;
                for (int k = 0; k < 4; k++)
                {
                    colors[v + k] = Colors.White;
                    custom0[(v + k) * 4] = layer;
                }

                int i = q * 6;
                indices[i + 0] = v;
                indices[i + 1] = v + 1;
                indices[i + 2] = v + 2;
                indices[i + 3] = v + 1;
                indices[i + 4] = v + 3;
                indices[i + 5] = v + 2;
            }

            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = points;
            arrays[(int)Mesh.ArrayType.Color] = colors;
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            arrays[(int)Mesh.ArrayType.Custom0] = custom0;
            arrays[(int)Mesh.ArrayType.Index] = indices;

            var mesh = new ArrayMesh();
            // CUSTOM0 defaults to an 8-bit packed attribute, which would take
            // the floats above as a byte array; RgbaFloat is the layout the
            // shader's CUSTOM0.x read expects (as MergedLand declares it).
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays, null, null,
                (Mesh.ArrayFormat)((ulong)Mesh.ArrayCustomFormat.RgbaFloat
                    << (int)Mesh.ArrayFormat.FormatCustom0Shift));

            return mesh;
        }
    }
}
