// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Collections.Generic;

namespace GUO.Renderer.Lights;

// ADR-0048: reuse the existing blocker rays, without accumulating a grid field.
internal sealed partial class RealtimeLightField
{
    internal sealed class SpeedReach
    {
        internal byte[] Pixels;
        internal int Side, Scale, X, Y, Revision;
        internal ulong Blockers;
        internal float[] Scratch;
        // Frame this entry was last asked for, so a moving source's trail of
        // sub-tile cache keys can age out instead of forcing a whole-cache
        // clear (which recomputed every lamp in one frame).
        internal int Frame;
    }
    private readonly Dictionary<CacheKey,SpeedReach> _speedReach = new();
    private ulong _speedHash;
    private int _speedRevision;
    private int[] _speedPrefix=Array.Empty<int>();
    // PORT DEVIATION (GUO): instrumentation for -lightstats.
    internal static long SpeedReachComputes, SpeedReachHits, SpeedHashCalls, SpeedHashTicks;

    /// <summary>Entries in the speed path's reach cache (-lightstats).</summary>
    internal int SpeedCacheCount => _speedReach.Count;

    // PORT DEVIATION (GUO): the refresh budget as a named constant, and the
    // deferred/stale counters the -lighting-speed and -perf probes read. The
    // budget itself is spent below (see GetSpeedReach).
    internal const int ReachRefreshBudget=2;
    internal const int MaxStaleFrames=6;
    internal int LastDeferred { get; private set; }
    internal static long ReachComputedTotal, ReachDeferredTotal;

    internal void BeginSpeedReach(bool blockersChanged=true)
    {
        LastDeferred=0;
        // PORT DEVIATION (GUO): a grid rebuild used to invalidate every cached
        // reach at once, so each light recomputed an expensive map (radius 11
        // at 388% range is a 100x100 field) in the same frame. Refresh at most
        // two stale maps per frame instead; the rest keep last frame's map
        // until their turn. The budget refills every frame, not only on a
        // geometry change: otherwise maps deferred on the change frame would
        // never be picked up again until the next change.
        _reachRefreshBudget=ReachRefreshBudget;
        if(blockersChanged) {
            long start=System.Diagnostics.Stopwatch.GetTimestamp();
            _speedHash=HashBlockers();
            SpeedHashTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
            SpeedHashCalls++;
            _speedHash^=((ulong)(uint)_width<<32)|(uint)_height;
        }
        // Frame clock for reach aging. The speed path never calls Prepare, so
        // without this the cache had no aging at all and grew until the old
        // 512-entry clear.
        _frame++;
        LastComputed=0;
        LastEvicted=0;
    }

    private int _reachRefreshBudget;

    internal SpeedReach GetSpeedReach(in Source source)
    {
        var key=new CacheKey(in source, 1);
        // PORT DEVIATION (GUO): very large light ranges (up to 2000%) would make
        // a 4-samples-per-tile reach texture enormous, so coarse the sample
        // scale for big radii. Normal lights keep the 1/8-tile feather.
        int radius=source.Radius+1;
        int scale=radius>48?1:radius>24?2:4;
        int side=(radius*2+1)*scale;
        if (!_speedReach.TryGetValue(key,out var reach))
            _speedReach.Add(key,reach=new SpeedReach());
        bool sameShape=reach.Pixels!=null && reach.Side==side
            && reach.X==source.X-radius && reach.Y==source.Y-radius;
        if (sameShape) {
            if (reach.Blockers==_speedHash) { SpeedReachHits++; return Touch(key,reach); }
            // PORT DEVIATION (GUO): stale geometry. Spend the frame's refresh
            // budget first; otherwise reuse the previous map and let the next
            // frame take it. A rebuild therefore never recomputes every light
            // in one frame, which is what made pointer movement dip the frame.
            if (_reachRefreshBudget<=0) { SpeedReachHits++; LastDeferred++; ReachDeferredTotal++; return Touch(key,reach); }
            _reachRefreshBudget--;
        }
        SpeedReachComputes++; ReachComputedTotal++;
        // ComputeReach leaves its exact binary rays in _scratchVis. Its existing
        // classic blurred result stays private to this cache and is never summed.
        int classicScale=_fineScale;
        var raySource=new Source(source.X,source.Y,source.Z+10,source.Radius,source.Color,
            source.OffsetX,source.OffsetY);
        try { _fineScale=scale; reach.Scratch=ComputeReach(in raySource,reach.Scratch,1); }
        finally { _fineScale=classicScale; }
        reach.Pixels ??= new byte[side*side*2];
        if (reach.Pixels.Length!=side*side*2) reach.Pixels=new byte[side*side*2];
        int stride=side+1;
        if(_speedPrefix.Length<stride*stride) _speedPrefix=new int[stride*stride];
        Array.Clear(_speedPrefix,0,stride*stride);
        for(int y=0;y<side;y++) {
            int row=0;
            for(int x=0;x<side;x++) {
                row+=_scratchVis[y*side+x]>0f ? 1 : 0;
                _speedPrefix[(y+1)*stride+x+1]=row+_speedPrefix[y*stride+x+1];
            }
        }
        for (int y=0;y<side;y++) for(int x=0;x<side;x++)
        {
            int index=y*side+x;
            reach.Pixels[index*2]=_scratchVis[index]>0f ? (byte)255 : (byte)0;
            // One tile of support; the fragment feathers the exact edge 1/8 tile.
            // A summed-area table makes dilation O(samples), including large
            // dark regions; no radius-squared scan for each pixel.
            int x0=Math.Max(0,x-scale),x1=Math.Min(side,x+scale+1);
            int y0=Math.Max(0,y-scale),y1=Math.Min(side,y+scale+1);
            int count=_speedPrefix[y1*stride+x1]-_speedPrefix[y0*stride+x1]
                -_speedPrefix[y1*stride+x0]+_speedPrefix[y0*stride+x0];
            reach.Pixels[index*2+1]=count>0 ? (byte)255 : (byte)0;
        }
        reach.Side=side; reach.Scale=scale; reach.X=source.X-radius; reach.Y=source.Y-radius;
        reach.Blockers=_speedHash; reach.Revision=++_speedRevision;
        LastComputed++;
        return Touch(key,reach);
    }

    /// <summary>
    /// Mark a reach used this frame, then age the cache down if it outgrew
    /// <see cref="CacheLimit"/>. Keys asked for this frame have the newest
    /// frame number, so only abandoned sub-tile keys are evicted; the lamps
    /// keep their maps and never recompute in a burst.
    /// </summary>
    private SpeedReach Touch(CacheKey key, SpeedReach reach)
    {
        reach.Frame=_frame;
        // Low-water mark: trim once per handful of abandoned keys, not every frame.
        int target=CacheLimit-CacheLimit/8;
        while (_speedReach.Count>target)
        {
            CacheKey oldestKey=default;
            int oldestFrame=int.MaxValue;
            foreach (var kv in _speedReach)
            {
                if (kv.Value.Frame>=oldestFrame) continue;
                oldestFrame=kv.Value.Frame;
                oldestKey=kv.Key;
            }

            if (!_speedReach.Remove(oldestKey)) break;
            LastEvicted++;
        }

        return reach;
    }
}

