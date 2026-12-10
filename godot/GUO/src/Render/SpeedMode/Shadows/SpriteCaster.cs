// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: native sprite silhouettes admitted to the 3D depth passes so a
// mobile, tree or other art card casts a real shadow instead of a projected 2D
// mask. The card is billboarded toward the light; its alpha is the native art.
using Godot;
using N3 = System.Numerics.Vector3;

namespace GUO.Renderer.SpeedMode.Shadows;

/// <summary>
/// One sprite card in world space. <paramref name="U"/> is the art UV of the
/// bottom-left corner, <paramref name="V"/> bottom-right, <paramref name="W"/>
/// top-left (the same corners NativeShadowQuad exposes).
/// </summary>
internal readonly record struct SpriteCaster(Texture2D Texture, N3 Foot, float Width, float Height,
    Vector2 U, Vector2 V, Vector2 W, bool SunOnly = false, Rid RdOverride = default)
{
    /// <summary>Virtual-screen sprite pixels per world tile (UO art metric).</summary>
    internal const float PixelsPerTile = 44, PixelsPerZ = 4;

    internal static SpriteCaster FromQuad(NativeShadowQuad quad, N3 foot, float heightPixels, bool sunOnly)
    {
        float widthPixels = Mathf.Max(1f, Mathf.Abs(quad.B.X - quad.A.X));
        return new(quad.Texture, foot, widthPixels / PixelsPerTile,
            Mathf.Max(1f, heightPixels) / PixelsPerZ, quad.U, quad.V, quad.W, sunOnly);
    }

    /// <summary>The RD texture the depth pass binds; fixtures may supply a raw RID.</summary>
    internal Rid RdRid => RdOverride.IsValid ? RdOverride
        : Texture is Texture2Drd rd ? rd.TextureRdRid : Texture != null ? Texture.GetRid() : default;
    internal bool Usable => RdRid.IsValid
        && float.IsFinite(Foot.X) && float.IsFinite(Foot.Y) && float.IsFinite(Foot.Z)
        && Width > 0 && Height > 0;
}
