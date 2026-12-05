// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned, ADR-0048 amendment: common shadow selection and eligibility.
using System;
using GUO.Assets;
using N3 = System.Numerics.Vector3;

namespace GUO.Renderer.SpeedMode.Shadows;

// XY and radius are tiles; Z is UO units, matching the surface buffer.
internal readonly record struct ShadowLamp(N3 Position, float Radius, uint Id);

internal static class PolarShadowGeometry
{
    internal const int AngleSamples = 256, AtlasRows = 128, MaxLamps = 100;
    internal const float EmptyDistance = 65504;

    /// <summary>Two lamps are the same lamp for hysteresis within this many tiles.</summary>
    private const float SameLampEpsilon = 0.01f;

    public static bool Casts(TileFlag flags,int height,bool mobile = false)
    {
        const TileFlag excluded = TileFlag.Roof | TileFlag.Surface | TileFlag.Bridge |
            TileFlag.Background | TileFlag.Translucent | TileFlag.LightSource;
        return (flags & excluded) == 0 && (mobile || height >= 3);
    }

    public static int Select(ReadOnlySpan<ShadowLamp> lamps,N3 viewer,int requested,Span<int> selected)
        => Select(lamps,viewer,requested,selected,ReadOnlySpan<N3>.Empty,ReadOnlySpan<N3>.Empty);

    // PORT DEVIATION (GUO): lamps that only matter to a mobile used to be
    // dropped, so only lamps near the player ever cast a character shadow. A
    // lamp that reaches a visible character now competes on that distance.
    //
    // `previous` holds last frame's winning lamp **positions**, not offer
    // indices: the frame's source list is re-sorted every frame and the pointer
    // light can move one tile, which shifts every index after it. Matching by
    // position keeps the sticky advantage with the same physical lamp.
    //
    // A lamp that won last frame keeps that advantage (half the squared
    // distance), so a marginal distance change cannot swap two near-equal
    // lamps. Without it the swapped-out lamp loses its polar reach and its
    // structural certification for that frame: it flickers. A clearly closer
    // lamp still wins.
    public static int Select(ReadOnlySpan<ShadowLamp> lamps,N3 viewer,int requested,Span<int> selected,
        ReadOnlySpan<N3> observers,ReadOnlySpan<N3> previous)
    {
        int limit = Math.Min(Math.Clamp(requested,0,MaxLamps),selected.Length),count = 0;
        Span<float> distances = stackalloc float[MaxLamps];
        // Copy last frame's winners: `selected` may alias `previous`, and the
        // insertion below shifts it.
        Span<N3> prev = stackalloc N3[MaxLamps];
        int prevCount = Math.Min(previous.Length, MaxLamps);
        for (int i = 0; i < prevCount; i++) prev[i] = previous[i];
        for (int i = 0; i < lamps.Length; i++)
        {
            if (!(lamps[i].Radius > 0) || !float.IsFinite(lamps[i].Radius)) continue;
            // Selection is horizontal: Z is in UO units, not tile lengths.
            float x = lamps[i].Position.X-viewer.X,y = lamps[i].Position.Y-viewer.Y;
            float d = x*x+y*y;
            if (!float.IsFinite(d)) continue;
            float reach = (lamps[i].Radius+1f)*(lamps[i].Radius+1f);
            for (int o = 0; o < observers.Length; o++)
            {
                float ox = lamps[i].Position.X-observers[o].X, oy = lamps[i].Position.Y-observers[o].Y;
                float od = ox*ox+oy*oy;
                // Only a lamp that actually reaches the character competes; a
                // distant lamp beside a distant walker must not outrank the
                // lamp at the player's feet.
                if (od <= reach && od < d) d = od;
            }
            // Sticky win: halve the squared distance of last frame's lamps.
            if (WasSelected(prev[..prevCount],in lamps[i])) d *= 0.5f;
            // Total order: equal relevance is broken by position, so the sort is
            // deterministic even with no history at all.
            int at = count;
            while (at > 0 && (d < distances[at-1]
                || (d == distances[at-1] && ComesBefore(in lamps[i],in lamps[selected[at-1]])))) at--;
            if (at >= limit) continue;
            for (int j = Math.Min(count,limit-1); j > at; j--)
            { selected[j] = selected[j-1]; distances[j] = distances[j-1]; }
            selected[at] = i; distances[at] = d; count = Math.Min(count+1,limit);
        }
        return count;
    }

    private static bool WasSelected(ReadOnlySpan<N3> previous,in ShadowLamp lamp)
    {
        for (int i = 0; i < previous.Length; i++)
        {
            N3 delta = lamp.Position - previous[i];
            if (delta.X*delta.X + delta.Y*delta.Y <= SameLampEpsilon*SameLampEpsilon) return true;
        }

        return false;
    }

    private static bool ComesBefore(in ShadowLamp a,in ShadowLamp b)
    {
        int c = a.Position.X.CompareTo(b.Position.X); if (c != 0) return c < 0;
        c = a.Position.Y.CompareTo(b.Position.Y); if (c != 0) return c < 0;
        c = a.Position.Z.CompareTo(b.Position.Z); if (c != 0) return c < 0;
        c = a.Radius.CompareTo(b.Radius); if (c != 0) return c < 0;
        return a.Id.CompareTo(b.Id) < 0;
    }
}
