// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): one simulated day drives the sun instead of three
// independent sliders. 06:00 is sunrise, 12:00 high noon, 18:00 sunset, and
// 18:00-06:00 is a low moon. The existing shard clock still owns the game's
// own time; this is the lighting look, persisted as speed_mode_time_of_day.
using System;
using Godot;
using GUO.Configuration;
using N2 = System.Numerics.Vector2;

namespace GUO.Renderer.SpeedMode.Shadows;

internal static class SunCycle
{
    internal readonly record struct State(
        float Time,
        float ElevationDeg,
        float AzimuthDeg,
        float Brightness,
        float Strength,
        Vector3 Tint,
        N2 Direction,
        float Length,
        string Body);

    // Day 06..18: a half sine from the horizon to 85 degrees and back. Night
    // is the opposite low moon arc (8..30 degrees). Brightness is the ambient
    // multiplier (0.12 dim horizon .. 1 noon); strength is the shadow mask's
    // share (.10 dim horizon .. .55 noon, moon .12). The tint warms toward the
    // horizon and is neutral at noon, cool for the moon.
    internal static State At(float hour)
    {
        float h = ((hour % 24f) + 24f) % 24f;
        bool day = h >= 6f && h <= 18f;
        float phase = day
            ? Math.Clamp((h - 6f) / 12f, 0f, 1f)
            : (h >= 18f ? (h - 18f) / 12f : (h + 6f) / 12f);
        float arc = MathF.Sin(Math.Clamp(phase, 0f, 1f) * MathF.PI);

        int minute = (int)MathF.Round(h * 60f) % 1440;
        // At exactly 18:00 keep the sunset side of the shard arc instead of
        // flipping to the moon at the same minute.
        int solarMinute = day ? Math.Clamp(minute, 360, 1079) : minute;
        var solar = SunShadowProjection.FromShardMinute(solarMinute);
        N2 direction = solar.Direction;
        float length = solar.Length;

        // The shadow length is 1/sin(altitude) clamped .8..4; report the
        // altitude that length actually implies so dawn/dusk read low.
        float altitude = Math.Clamp(1f / MathF.Max(length, 0.01f), 0f, 1f);
        float elevation = day
            ? MathF.Asin(altitude) * (180f / MathF.PI)
            : 8f + arc * 22f;
        float azimuth = MathF.Atan2(direction.Y, direction.X) * (180f / MathF.PI);
        float brightness = day
            ? Math.Clamp(0.12f + 0.88f * arc, 0f, 1f)
            : 0.08f + 0.10f * arc;
        float strength = day ? 0.10f + 0.45f * arc : 0.12f;
        Vector3 tint = day
            ? new Vector3(1f, Mathf.Lerp(0.74f, 1f, arc), Mathf.Lerp(0.52f, 1f, arc))
            : new Vector3(0.58f, 0.70f, 1f);

        return new State(h, elevation, azimuth, brightness, strength, tint,
            direction, length, day ? "sun" : "moon");
    }

    /// <summary>The manual Sun / moon slider when auto is off, the derived
    /// percentage when it is on.</summary>
    internal static int AmbientPercent(Profile profile)
    {
        if (profile == null)
        {
            return 100;
        }

        if (profile.SpeedModeTimeOfDayAuto)
        {
            return Math.Clamp((int)MathF.Round(At(profile.SpeedModeTimeOfDay).Brightness * 100f), 0, 200);
        }

        return Math.Clamp(profile.SpeedModeAmbientBrightness, 0, 200);
    }

    internal static float AmbientMultiplier(Profile profile) => AmbientPercent(profile) * 0.01f;

    internal static Vector3 AmbientTint(Profile profile)
        => profile != null && profile.SpeedModeTimeOfDayAuto
            ? At(profile.SpeedModeTimeOfDay).Tint
            : Vector3.One;
}
