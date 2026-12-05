// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: frame-local nearest-wall-atlas mapping.
using System;
using Godot;
using N3 = System.Numerics.Vector3;

namespace GUO.Renderer.SpeedMode.Shadows;

internal sealed class LampShadowFrame : IDisposable
{
    private readonly int[] _selected=new int[128];
    private readonly ShadowLamp[] _lamps=new ShadowLamp[128];
    // Last frame's winning positions (see Select): indices shift when the
    // source list is re-sorted or a pointer light moves a tile.
    private readonly N3[] _previousPositions=new N3[128];
    private readonly PolarShadowMapRd _map=new();
    private int _count;
    private bool _disposed;
    public Rid Atlas => _map.Atlas;
    public string Failure => _map.Failure;
    public bool Render(RenderingDevice device,WallShadowGrid grid,ReadOnlySpan<ShadowLamp> offers,N3 viewer,int requested)
    {
        // Sticky selection: last frame's rows keep their place unless a lamp is
        // clearly closer, so a marginal distance change cannot swap the atlas
        // rows (and the shadow mode of two lamps) every frame. Matched by
        // position, not index, so a re-sorted/re-ordered source list keeps the
        // bonus with the same physical lamp.
        int previousCount=_count;
        _count=0;
        for(int i=0;i<previousCount;i++) _previousPositions[i]=_lamps[i].Position;
        int count=PolarShadowGeometry.Select(offers,viewer,requested,_selected,
            ReadOnlySpan<N3>.Empty,_previousPositions.AsSpan(0,previousCount));
        for (int i=0;i<count;i++) _lamps[i]=offers[_selected[i]];
        if (!_map.Render(device,grid,_lamps.AsSpan(0,count))) return false;
        _count=count; return true;
    }
    public int RowForOffer(int offer)
    {
        for (int i=0;i<_count;i++) if (_selected[i]==offer) return i;
        return -1;
    }
    public void Dispose() { if (_disposed) return; _disposed=true; _count=0; _map.Dispose(); _map.Texture.Dispose(); }
}
