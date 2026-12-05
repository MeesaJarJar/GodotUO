// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned, ADR-0050: shared water state.
using System;
using GUO.Renderer.SpeedMode.Shadows;

namespace GUO.Renderer.Water;

/// <summary>
/// The water's only source of time and motion. Everything here is a pure
/// function of the shard clock and fixed constants, so two clients at the same
/// shard time compute the same sea: same wave phase, same tide, same shoreline.
/// No local wall clock, no RNG, no per-client seed.
/// </summary>
internal static class WaterField
{
    /// <summary>Seconds into the shard day, derived from the last validated 0x5B.</summary>
    internal static double SecondsOfDay(in ShardClockState clock, uint now)
    {
        if (!clock.Valid) return 0d;
        double baseSeconds = clock.Hour * 3600.0 + clock.Minute * 60.0 + clock.Second;
        double elapsed = unchecked(now - clock.ReceivedTicks) / 1000.0;
        return (baseSeconds + elapsed) % 86400.0;
    }

    /// <summary>Continuous wave phase in seconds; wraps with the shard day.</summary>
    internal static double WavePhase(in ShardClockState clock, uint now) =>
        SecondsOfDay(clock, now);

    /// <summary>
    /// Tide height in UO Z units. <paramref name="periodMinutes"/> is shard
    /// minutes, so a 720 gives two tides per shard day — every client agrees.
    /// </summary>
    internal static float Tide(in ShardClockState clock, uint now, float mean, float amplitude, int periodMinutes)
    {
        float amp = Math.Clamp(amplitude, 0f, 40f);
        if (amp <= 0f) return mean;
        int period = Math.Clamp(periodMinutes, 1, 1440);
        double t = SecondsOfDay(clock, now);
        double phase = 2.0 * Math.PI * t / (period * 60.0);
        return mean + amp * (float)Math.Sin(phase);
    }

    /// <summary>
    /// Shoreline run-out for the seismic event: a decaying drop below the mean
    /// level, in UO Z units. Inputs are shard-side values so every client sees
    /// the same retreat at the same moment.
    /// </summary>
    internal static float SeismicOffset(double shardSeconds, double startedAt, float drop, float durationSeconds)
    {
        if (drop <= 0f || durationSeconds <= 0f) return 0f;
        double age = shardSeconds - startedAt;
        if (age < 0 || age > durationSeconds) return 0f;
        // Fast retreat, slow return: 15% of the window drains, the rest refills.
        double k = age / durationSeconds;
        double shape = k < 0.15 ? k / 0.15 : 1.0 - (k - 0.15) / 0.85;
        return -drop * (float)Math.Clamp(shape, 0.0, 1.0);
    }

    /// <summary>
    /// Surface level for this frame: mean + tide + seismic, clamped so the plane
    /// can never rise above the walkable ground datum.
    /// </summary>
    internal static float Level(in ShardClockState clock, uint now, float mean, float tideAmplitude,
        int tidePeriodMinutes, double seismicStartedAt, float seismicDrop, float seismicSeconds)
    {
        double t = SecondsOfDay(clock, now);
        float level = Tide(clock, now, mean, tideAmplitude, tidePeriodMinutes)
            + SeismicOffset(t, seismicStartedAt, seismicDrop, seismicSeconds);
        return Math.Clamp(level, mean - 40f, mean + 40f);
    }
}
