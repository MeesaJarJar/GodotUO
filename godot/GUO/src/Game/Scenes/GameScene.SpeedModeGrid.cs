// SPDX-License-Identifier: BSD-2-Clause
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using GUO.Game.Map;
using GUO.Renderer.Lights;

namespace GUO.Game.Scenes;

internal partial class GameScene
{
    private readonly List<Chunk> _speedGridChunks=new(1024);
    private RealtimeLightField _speedGridOwner;
    private ulong _speedGridLayout;
    private ulong _speedGridContent;
    private uint _speedGridNextForce;
    internal static long SpeedGridBuilds,SpeedGridHits;
    // PORT DEVIATION (GUO): why the grid rebuilds and what it costs, so the
    // light stats overlay can tell a forced refresh from changed content.
    internal static long SpeedGridForced,SpeedGridLayoutChanged,SpeedGridContentChanged,SpeedGridLastTicks;

    // The grid only depends on land/static content. ObjectsVersion also bumps
    // for every walking mobile, which rebuilt the whole grid most frames; a
    // slow forced refresh covers dynamic static state (doors) instead.
    private const uint SpeedGridForceMs = 750;

    // Same loaded-chunk bounds and fill as BuildRealtimeGrid. Conservative
    // membership/content dependencies include moving objects too; they may
    // cause an extra rebuild but cannot hide a changed wall or upper floor.
    private bool BuildSpeedGrid()
    {
        int minX=int.MaxValue,minY=int.MaxValue,maxX=int.MinValue,maxY=int.MinValue;
        foreach(var chunk in _visibleChunks) {
            if(chunk==null || chunk.IsDestroyed) continue;
            minX=Math.Min(minX,chunk.X); minY=Math.Min(minY,chunk.Y);
            maxX=Math.Max(maxX,chunk.X); maxY=Math.Max(maxY,chunk.Y);
        }
        if(minX==int.MaxValue) throw new InvalidOperationException("No loaded chunks for lighting.");
        int ox=minX*8-RtMargin,oy=minY*8-RtMargin;
        int width=Math.Min(RtMaxSide,(maxX-minX+1)*8+RtMargin*2);
        int height=Math.Min(RtMaxSide,(maxY-minY+1)*8+RtMargin*2);
        static ulong Mix(ulong hash,int value)=>unchecked((hash^(uint)value)*1099511628211UL);
        // Two hashes: only the content stamps change while the player stands
        // still, so a rebuild can be attributed to being forced, to the chunk
        // set/bounds, or to mesh content.
        ulong layout=14695981039346656037UL;
        layout=Mix(Mix(Mix(Mix(Mix(layout,_world.MapIndex),ox),oy),width),height);
        _speedGridChunks.Clear();
        ulong content=14695981039346656037UL;
        int count=0;
        for(int cy=oy>>3;cy<=(oy+height-1)>>3;cy++)
            for(int cx=ox>>3;cx<=(ox+width-1)>>3;cx++)
            {
                var chunk=_world.Map.GetChunk(cx*8,cy*8,false);
                if(chunk==null || chunk.IsDestroyed) continue;
                _speedGridChunks.Add(chunk);
                layout=Mix(Mix(Mix(layout,RuntimeHelpers.GetHashCode(chunk)),chunk.X),chunk.Y);
                content=Mix(Mix(content,chunk.Mesh.Land.ContentStamp),chunk.Mesh.Statics.ContentStamp);
                count++;
            }
        layout=Mix(layout,count);
        bool forced=GUO.Time.Ticks>=_speedGridNextForce;
        // A different field instance invalidates the cached bounds too.
        bool sameLayout=ReferenceEquals(_speedGridOwner,_rtField) && _speedGridLayout==layout;
        if(!forced && sameLayout && _speedGridContent==content) { SpeedGridHits++; return false; }
        _speedGridNextForce=GUO.Time.Ticks+SpeedGridForceMs;
        long buildAt=Stopwatch.GetTimestamp();
        _rtField.Begin(ox,oy,width,height);
        foreach(var chunk in _speedGridChunks) FillRealtimeChunk(chunk);
        SpeedGridLastTicks=Stopwatch.GetTimestamp()-buildAt;
        if(forced) SpeedGridForced++;
        else if(!sameLayout) SpeedGridLayoutChanged++;
        else SpeedGridContentChanged++;
        _speedGridLayout=layout; _speedGridContent=content; _speedGridOwner=_rtField; SpeedGridBuilds++;
        return true;
    }
}
