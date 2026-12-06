// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): art-derived normals for the canvas sprite path.
//
// The Depth World derives a bump from the art's own luminance in its surface
// pass (surface_fragment.glsl.txt). The canvas path -- the web export and
// Compatibility -- has no surface pass, so the sprite shader does the same
// thing per pixel from screen-space derivatives: no baked normal map, no extra
// texture fetches. This type owns the two uniforms that drive it and the sun
// direction they are lit from.
using System;
using Godot;
using GUO.Configuration;
using GUO.Renderer.SpeedMode.Shadows;
using GUO.Utility.Logging;

namespace GUO.Renderer.Normals;

internal static class ArtNormals
{
    private const float Iso = 0.70710678f;
    private static string _last = string.Empty;

    /// <summary>0..1 strength; 0 leaves the sprite shader exactly as upstream's.</summary>
    // The option is a 0-100 percentage, but the useful range is the bottom of
    // it: 25 % of the shader's full slope was already far too strong, so a
    // full slider is scaled to a twelfth of that. 100 is the strongest the
    // canvas path should ever go; 25-40 is the natural look.
    private const float SliderScale = 0.12f;
    internal static float Relief(Profile profile)
        => profile == null ? 0f : Math.Clamp(profile.CanvasArtNormals, 0, 100) * 0.01f * SliderScale;

    /// <summary>
    /// The sun in the canvas normal's axes. Screen x runs along world (x - y)
    /// and screen y along (x + y), the same rotation the gradient uses. z is
    /// pinned at 0.70710678 so a flat surface reads the same light base as
    /// upstream's fixed direction: only the slopes change, never the overall
    /// brightness.
    /// </summary>
    internal static Vector3 LightDirection(Profile profile)
    {
        SunCycle.State sun = SunCycle.At(profile?.SpeedModeTimeOfDay ?? 12f);
        double azimuth = sun.AzimuthDeg * Math.PI / 180.0;
        float wx = (float)Math.Cos(azimuth);
        float wy = (float)Math.Sin(azimuth);
        return new Vector3((wx - wy) * Iso * Iso, (wx + wy) * Iso * Iso, Iso);
    }

    /// <summary>Pushes the two uniforms for this frame. Logs once per change.</summary>
    internal static void Push(UltimaBatcher2D batcher, Profile profile)
    {
        if (batcher == null) return;

        float relief = Relief(profile);
        Vector3 light = LightDirection(profile);
        batcher.SetGlobalUniform("art_relief", relief);
        // PORT DEVIATION (GUO): the Depth World specular slider drives the
        // canvas highlight too, so one control covers both paths.
        batcher.SetGlobalUniform("art_specular",
            profile == null ? 1f : Math.Clamp(profile.SpeedModeSpecular, 0, 200) * 0.01f);
        batcher.SetGlobalUniform("art_light", light);

        string signature = $"{relief:0.00}|{light.X:0.000},{light.Y:0.000},{light.Z:0.000}";
        if (signature == _last) return;
        _last = signature;
        Log.Info($"[artnormals] relief={relief:0.00} light={light.X:0.000},{light.Y:0.000},{light.Z:0.000} " +
                 $"(canvas art-derived normals; 0 = upstream flat shading)");
    }
}
