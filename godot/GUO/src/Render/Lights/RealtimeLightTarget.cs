// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned (ADR-0039): draws the light field into a light target of its own.

using System;
using System.Collections.Generic;
using Godot;

namespace GUO.Renderer.Lights
{
    /// <summary>
    /// The Realtime lights target: a <see cref="RenderTarget2D"/> the size of
    /// the classic light target, filled each frame with the land as iso quads
    /// and the tall statics as their own sprites, each pixel lit from the
    /// field's samples at its own world position (the field rides in as a
    /// texture). <c>RenderTargets.Draw</c> blends its texture where it blends
    /// the classic light target.
    /// </summary>
    /// <remarks>
    /// A vertex's colour carries where it is, not its colour: R, G the field
    /// texture coordinate of its world point, B its height above the face's
    /// base ((px + 256) / 1024), A = 1. A = 0 is a flat vertex (a roof, or
    /// what stands above every light): its RGB scales the target's roof
    /// ambient, a uniform refreshed with the field.
    /// </remarks>
    /// <remarks>
    /// PERF (2026-11-27): the geometry is built once in world-anchored pixels
    /// and retained. A camera move only changes the item's view transform
    /// (<see cref="SetView"/>); the field texture uploads only when the field
    /// it carries changes. Rebuilding the land and static quads (a full tile
    /// walk) is done only by <see cref="BeginGeometry"/> ... <see cref="End"/>,
    /// on a structural change. Before this, the quads carried camera-relative
    /// positions, so every camera frame re-walked and re-uploaded them.
    /// </remarks>
    internal sealed class RealtimeLightTarget : IDisposable
    {
        private const string ShaderCode = @"shader_type canvas_item;
render_mode blend_disabled;
// ADR-0039: the light comes from the field texture at each pixel's world
// point; the art texture only masks it. The vertex data rides a varying:
// fragment COLOR is already multiplied by the texture sample, and a
// sprite's own colours must not tint its light.
uniform sampler2D field : filter_linear, repeat_disable;
uniform vec3 roof_ambient = vec3(1.0);
varying vec4 data;
void vertex() { data = COLOR; }
void fragment() {
    float a = texture(TEXTURE, UV).a;
    if (a < 0.5) { discard; }
    vec3 light;
    if (data.a > 0.5) {
        vec3 e = texture(field, data.xy).rgb;
        light = e * e * 8.0;
        float m = max(light.r, max(light.g, light.b));
        if (m > 1.0) { light /= m; }
        // Light falls off going up a wall: its top course takes less, and
        // 30 Z above the floor (a gable, a roof edge) only the roof ambient.
        float h = data.z * 1024.0 - 256.0;
        light = mix(light, roof_ambient, smoothstep(0.0, 120.0, h));
    } else {
        // A flat vertex (roof, above every light): the frame's roof ambient.
        light = roof_ambient * data.rgb;
    }
    COLOR = vec4(light, 1.0);
}";

        private RenderTarget2D _target;
        private Rid _item;
        private ShaderMaterial _material;
        private Image _fieldImage;
        private ImageTexture _fieldTexture;
        private Texture2D _boundField;
        private int _fieldW, _fieldH;
        private byte[] _uploadedField = Array.Empty<byte>();
        private Transform2D _view = Transform2D.Identity;
        private int _originX, _originY, _gridW = 1, _gridH = 1;
        private readonly List<Vector2> _points = new();
        private readonly List<Color> _colors = new();
        private readonly List<int> _indices = new();
        private readonly List<(Rect2 rect, Texture2D texture, Rect2 source, Color c0, Color c1, Color c2, Color c3)> _sprites = new();
        private bool _disposed;
        // Set by BeginGeometry, cleared when End commits: the item keeps the
        // previous build until the whole new build is ready.
        private bool _rebuilding;

        public bool IsBuilt => _target != null && !_target.IsDisposed && !_disposed;
        public Texture2D Texture => _target?.Texture;
        public int Width => _target?.Width ?? 0;
        public int Height => _target?.Height ?? 0;

        /// <summary>The camera transform last applied to the retained item (<see cref="SetView"/> or <see cref="BeginGeometry"/>).</summary>
        internal Transform2D ViewTransform => _view;

        /// <summary>Per-frame transform updates that submitted no geometry.</summary>
        internal int ViewUpdates { get; private set; }

        /// <summary>Times <see cref="End"/> submitted a rebuilt geometry run.</summary>
        internal int GeometryBuilds { get; private set; }

        /// <summary>Triangle arrays sent by <see cref="End"/> (the CanvasItemAdd calls; the rebuild cost).</summary>
        internal int GeometryAdds { get; private set; }

        /// <summary>Land quads and sprite quads sent by the last <see cref="End"/> (the cost log).</summary>
        public int LastQuads { get; private set; }
        public int LastSprites { get; private set; }
        internal int FieldUploads { get; private set; }

        /// <summary>Times a GPU-computed field texture was bound (ADR-0039 GPU field).</summary>
        internal int GpuFieldBinds { get; private set; }

        public void EnsureSize(Node parent, int width, int height)
        {
            if (parent == null || width <= 0 || height <= 0) return;
            if (_target != null && !_target.IsDisposed && _target.Width == width && _target.Height == height) return;

            Teardown();
            _target = new RenderTarget2D(parent, width, height);
            _material = new ShaderMaterial { Shader = new Shader { Code = ShaderCode } };
            _item = RenderingServer.CanvasItemCreate();
            RenderingServer.CanvasItemSetParent(_item, _target.CanvasItem);
            RenderingServer.CanvasItemSetMaterial(_item, _material.GetRid());
            // The art masks stay nearest; only the field uniform is linear.
            RenderingServer.CanvasItemSetDefaultTextureFilter(_item, RenderingServer.CanvasItemTextureFilter.Nearest);
        }

        /// <summary>
        /// The item transform for world-anchored geometry: <paramref name="view"/>
        /// over a world point already moved by the camera's offset, exactly as
        /// the main world draw composes it (<c>screen = view * (world - offset)</c>).
        /// </summary>
        public static Transform2D AnchoredView(Transform2D view, Vector2 offset)
            => view * new Transform2D(1, 0, 0, 1, -offset.X, -offset.Y);

        /// <summary>
        /// Per-frame view: move the retained geometry with the camera and set
        /// what shows outside it. Never clears the geometry or the lists.
        /// </summary>
        public void SetView(Transform2D view, Color clear)
        {
            if (!IsBuilt) return;
            _target.ClearColor = new Color(clear.R, clear.G, clear.B, 1f);
            RenderingServer.CanvasItemSetTransform(_item, view);
            _view = view;
            ViewUpdates++;
        }

        /// <summary>
        /// Start a geometry rebuild at <paramref name="view"/>: everything
        /// outside the drawn land is <paramref name="clear"/>. Only for a
        /// structural change; a camera move calls <see cref="SetView"/>.
        /// </summary>
        /// <remarks>
        /// The canvas item is <em>not</em> cleared here: it keeps presenting the
        /// last complete build until <see cref="End"/> commits the new one. A
        /// rebuild that throws, or is abandoned, therefore leaves the previous
        /// light texture intact instead of presenting an empty target (which
        /// read as the lights going out for a frame or until the next rebuild).
        /// </remarks>
        public void BeginGeometry(Transform2D view, Color clear)
        {
            if (!IsBuilt) return;
            SetView(view, clear);
            _rebuilding = true;
            _points.Clear();
            _colors.Clear();
            _indices.Clear();
            _sprites.Clear();
        }

        /// <summary>True between a <see cref="BeginGeometry"/> and its <see cref="End"/>.</summary>
        internal bool Rebuilding => _rebuilding;


        /// <summary>
        /// This frame's field: <paramref name="rgba"/> from <see cref="RealtimeLightField.FillTexture"/>,
        /// <paramref name="width"/> x <paramref name="height"/> samples over the tiles
        /// [originX, originX + gridW) x [originY, originY + gridH).
        /// </summary>
        public void SetField(byte[] rgba, int width, int height, int originX, int originY, int gridW, int gridH, Color roofAmbient)
        {
            if (!IsBuilt) return;
            _originX = originX;
            _originY = originY;
            _gridW = Math.Max(1, gridW);
            _gridH = Math.Max(1, gridH);
            bool resized = _fieldImage == null || _fieldW != width || _fieldH != height;
            bool changed = resized || !rgba.AsSpan().SequenceEqual(_uploadedField);
            if (resized)
            {
                if (ReferenceEquals(_boundField, _fieldTexture)) _boundField = null;
                _fieldTexture?.Dispose();
                _fieldImage?.Dispose();
                _fieldImage = Image.CreateFromData(width, height, false, Image.Format.Rgba8, rgba);
                _fieldTexture = ImageTexture.CreateFromImage(_fieldImage);
                _fieldW = width;
                _fieldH = height;
            }
            else if (changed)
            {
                _fieldImage.SetData(width, height, false, Image.Format.Rgba8, rgba);
                _fieldTexture.Update(_fieldImage);
            }
            if (changed)
            {
                if (_uploadedField.Length != rgba.Length) _uploadedField = new byte[rgba.Length];
                rgba.CopyTo(_uploadedField, 0);
                FieldUploads++;
            }

            // The fallback must rebind the CPU texture even when its bytes did
            // not change: the material may still hold a GPU field texture from
            // a previous frame (compute failed or the grid resized).
            if (!ReferenceEquals(_boundField, _fieldTexture))
            {
                _material.SetShaderParameter("field", _fieldTexture);
                _boundField = _fieldTexture;
            }

            _material.SetShaderParameter("roof_ambient", new Vector3(roofAmbient.R, roofAmbient.G, roofAmbient.B));
        }

        /// <summary>
        /// ADR-0039 GPU field: bind the compute-written RGBA8 field texture.
        /// The target geometry, UVs and roof ambient are the same as
        /// <see cref="SetField"/>; only the sampler source differs.
        /// </summary>
        public void SetFieldGpu(Texture2D texture, int originX, int originY, int gridW, int gridH, Color roofAmbient)
        {
            if (!IsBuilt || texture == null) return;
            _originX = originX;
            _originY = originY;
            _gridW = Math.Max(1, gridW);
            _gridH = Math.Max(1, gridH);
            if (!ReferenceEquals(_boundField, texture))
            {
                _material.SetShaderParameter("field", texture);
                _boundField = texture;
                GpuFieldBinds++;
            }

            _material.SetShaderParameter("roof_ambient", new Vector3(roofAmbient.R, roofAmbient.G, roofAmbient.B));
        }

        /// <summary>A vertex's data for the world point (wx, wy) in tiles, <paramref name="height"/> pixels above its base.</summary>
        public Color At(float wx, float wy, float height = 0f)
            => new((wx - _originX) / _gridW, (wy - _originY) / _gridH, (height + 256f) / 1024f, 1f);

        /// <summary>A flat vertex taking the whole roof ambient (a roof, what stands above every light).</summary>
        public static Color Flat() => new(1f, 1f, 1f, 0f);

        /// <summary>One land tile: top, right, bottom, left corners and their data (<see cref="At"/>).</summary>
        public void AddLand(Vector2 top, Vector2 right, Vector2 bottom, Vector2 left,
            Color cTop, Color cRight, Color cBottom, Color cLeft)
        {
            int b = _points.Count;
            _points.Add(top); _points.Add(right); _points.Add(bottom); _points.Add(left);
            _colors.Add(cTop); _colors.Add(cRight); _colors.Add(cBottom); _colors.Add(cLeft);
            _indices.Add(b); _indices.Add(b + 1); _indices.Add(b + 2);
            _indices.Add(b); _indices.Add(b + 2); _indices.Add(b + 3);
        }

        /// <summary>
        /// One quad of a static's sprite: <paramref name="rect"/> on screen,
        /// <paramref name="source"/> in the art texture, and each corner's data
        /// (top left, top right, bottom right, bottom left).
        /// </summary>
        public void AddSprite(Rect2 rect, Texture2D texture, Rect2 source, Color c0, Color c1, Color c2, Color c3)
        {
            if (texture == null) return;
            _sprites.Add((rect, texture, source, c0, c1, c2, c3));
        }

        /// <summary>Send the frame: the land first, the sprites over it in the order added.</summary>
        /// <remarks>
        /// PERF (2026-10-22 traces): this pass was 36-44% of the main thread
        /// with UO+ lights on. Two interop calls per sprite (the page's
        /// width and height) and a list-to-array copy per run were most of
        /// it; a page's size is now read once per run, and each run's arrays
        /// are sized exactly and written once (the server takes whole arrays).
        /// </remarks>
        public void End()
        {
            if (!IsBuilt) return;
            // Commit point: only now is the presented build replaced. Clearing
            // here (not in BeginGeometry) means a rebuild that never reaches
            // End leaves the last complete light texture on screen.
            if (_rebuilding)
            {
                RenderingServer.CanvasItemClear(_item);
                _rebuilding = false;
            }

            GeometryBuilds++;
            LastQuads = _points.Count / 4;
            LastSprites = _sprites.Count;
            if (_points.Count > 0)
            {
                RenderingServer.CanvasItemAddTriangleArray(
                    _item, _indices.ToArray(), _points.ToArray(), _colors.ToArray());
                GeometryAdds++;
            }

            // Sprites go as textured quads with data per corner, one
            // triangle array per run of the same atlas page, in order.
            int count = _sprites.Count;
            int start = 0;
            while (start < count)
            {
                Texture2D run = _sprites[start].texture;
                int end = start + 1;
                while (end < count && ReferenceEquals(_sprites[end].texture, run)) end++;
                FlushSprites(run, start, end);
                start = end;
            }
        }

        private void FlushSprites(Texture2D texture, int start, int end)
        {
            int n = end - start;
            if (n <= 0 || texture == null) return;

            float tw = Math.Max(1, texture.GetWidth()), th = Math.Max(1, texture.GetHeight());
            var points = new Vector2[n * 4];
            var uvs = new Vector2[n * 4];
            var colors = new Color[n * 4];
            var indices = new int[n * 6];
            var sprites = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_sprites);
            for (int i = 0; i < n; i++)
            {
                ref readonly var s = ref sprites[start + i];
                float u0 = s.source.Position.X / tw, v0 = s.source.Position.Y / th;
                float u1 = s.source.End.X / tw, v1 = s.source.End.Y / th;
                int b = i * 4, k = i * 6;
                points[b] = s.rect.Position;
                points[b + 1] = new Vector2(s.rect.End.X, s.rect.Position.Y);
                points[b + 2] = s.rect.End;
                points[b + 3] = new Vector2(s.rect.Position.X, s.rect.End.Y);
                uvs[b] = new Vector2(u0, v0); uvs[b + 1] = new Vector2(u1, v0);
                uvs[b + 2] = new Vector2(u1, v1); uvs[b + 3] = new Vector2(u0, v1);
                colors[b] = s.c0; colors[b + 1] = s.c1; colors[b + 2] = s.c2; colors[b + 3] = s.c3;
                indices[k] = b; indices[k + 1] = b + 1; indices[k + 2] = b + 2;
                indices[k + 3] = b; indices[k + 4] = b + 2; indices[k + 5] = b + 3;
            }

            RenderingServer.CanvasItemAddTriangleArray(
                _item, indices, points, colors, uvs, null, null, texture.GetRid());
            GeometryAdds++;
        }

        public void Teardown()
        {
            if (_item.IsValid)
            {
                RenderingServer.FreeRid(_item);
                _item = default;
            }

            _material?.Dispose();
            _material = null;
            _fieldTexture?.Dispose();
            _fieldTexture = null;
            _fieldImage?.Dispose();
            _fieldImage = null;
            _fieldW = _fieldH = 0;
            _boundField = null;
            _uploadedField = Array.Empty<byte>();
            _rebuilding = false;
            _target?.Dispose();
            _target = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Teardown();
        }
    }
}
