// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: immutable-at-submit camera-relative wall data for the compute pass.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using GUO.Assets;
using GUO.Renderer.Lights;

namespace GUO.Renderer.SpeedMode.Shadows;

internal sealed class WallShadowGrid
{
    // Two RGBA32F layers preserve signed UO Z and exact sub-tile wall offsets.
    // layer 0: solid top, X-running edge top/offset, Y-running edge top.
    // layer 1: Y-running edge offset; remaining channels reserved.
    // Populate during the existing blocker walk, before tree information is
    // lost in its combined per-cell maximum. No sprite cards are submitted.
    public int OriginX { get; private set; }
    public int OriginY { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    internal ulong Version { get; private set; }
    private float[] _cells = Array.Empty<float>();
    // PORT DEVIATION (GUO): a 1024x1024 R8 atlas of wall-art silhouettes, 64x64
    // cells, so the polar ray can test the actual art at a wall crossing. A
    // window or doorway is transparent in that art and transmits.
    public const int MaskCell=64, MaskRow=16, MaskPixels=MaskRow*MaskCell;
    private readonly Dictionary<ushort,int> _maskCells=new();
    private readonly byte[] _maskBytes=new byte[MaskPixels*MaskPixels];
    private int _maskCount;
    public byte[] MaskBytes => _maskBytes;
    public ulong MaskVersion { get; private set; }
    public ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(_cells.AsSpan());
    public const float NoBlock = -32768;

    public void Begin(int x,int y,int width,int height)
    {
        if (width is < 1 or > 512 || height is < 1 or > 512)
            throw new ArgumentOutOfRangeException(nameof(width),"Wall grid must fit 512 by 512 tiles.");
        OriginX=x; OriginY=y; Width=width; Height=height;
        Version++;
        int size=checked(width*height*12);
        if (_cells.Length != size) _cells=new float[size];
        Array.Clear(_cells);
        for (int i=0; i<width*height; i++)
        { _cells[i*4]=NoBlock; _cells[i*4+1]=NoBlock; _cells[i*4+3]=NoBlock; }
        // Layer 2: per-tile wall aperture masks (x X-cell, y X-base Z, z Y-cell, w Y-base Z).
        int l2=2*width*height*4;
        for (int i=0; i<width*height; i++)
        { _cells[l2+i*4]=-1; _cells[l2+i*4+1]=0; _cells[l2+i*4+2]=-1; _cells[l2+i*4+3]=0; }
        _maskCells.Clear(); _maskCount=0; Array.Clear(_maskBytes); MaskVersion++;
    }

    private int Index(int x,int y) => x<OriginX || y<OriginY || x>=OriginX+Width || y>=OriginY+Height
        ? -1 : ((y-OriginY)*Width+x-OriginX)*4;

    // The reach field's aggregate BlockTop cannot be copied: its tallest
    // impassable can be a tree. Filter at source while flags are still known.
    public bool AddBlocker(int x,int y,float top,TileFlag flags,int height,string name,bool foliageOnTile)
    {
        if (!Accepts(flags,height,name,foliageOnTile)) return false;
        int i=Index(x,y);
        if (i<0 || !float.IsFinite(top)) return false;
        if (top>_cells[i]) { _cells[i]=top; Version++; }
        return true;
    }

    // Apply the same source filter before submitting exact wall planes.
    internal static bool Accepts(TileFlag flags,int height,string name,bool foliageOnTile)
    {
        if (TreeRule(flags,name,foliageOnTile)!=null) return false;
        // PORT DEVIATION (GUO): arrow loops carry the Window flag but are solid
        // wall pieces for light; keep them in the shadow grid.
        if ((flags & TileFlag.Window)!=0 && LightOpenings.IsArrowLoop(name))
            flags &= ~TileFlag.Window;
        const TileFlag excluded=TileFlag.Foliage | TileFlag.Roof |
            TileFlag.Door | TileFlag.Window | TileFlag.LightSource |
            TileFlag.Background | TileFlag.Translucent;
        if ((flags & excluded)!=0) return false;
        // PORT DEVIATION (GUO): stairs, foundations and parapets carry Surface or
        // Bridge instead of Wall. They are solid geometry at lamp height and used
        // to be dropped here, which is why the stone base cast no shadow and the
        // ground under it stayed lit. Admit tall pieces of either kind; floors
        // (Surface below 8 Z) still do not block.
        bool wall=(flags & TileFlag.Wall)!=0;
        bool solid=(flags & TileFlag.Impassable)!=0 || (flags & (TileFlag.Surface|TileFlag.Bridge))!=0;
        return wall || (solid && height>=8);
    }

    // A trunk is often only Impassable, with foliage as another graphic on
    // the same tile. The scene walk must supply both pieces of source context.
    internal static string TreeRule(TileFlag flags,string name,bool foliageOnTile)
    {
        if ((flags & TileFlag.Foliage)!=0) return "foliage-flag";
        if (name!=null && (name.Contains("tree",StringComparison.OrdinalIgnoreCase) ||
            name.Contains("trunk",StringComparison.OrdinalIgnoreCase))) return "tree-trunk-name";
        return foliageOnTile ? "foliage-on-tile" : null;
    }

    public void AddEdge(int x,int y,bool alongX,float offset,float top,int baseZ=0,int maskCell=-1)
    {
        int i=Index(x,y);
        if (i<0 || !float.IsFinite(offset) || !float.IsFinite(top)) return;
        int channel=alongX ? 1 : 3;
        if (top<=_cells[i+channel]) return;
        _cells[i+channel]=top;
        _cells[alongX ? i+2 : Width*Height*4+i]=Math.Clamp(offset,0,1);
        int l2=2*Width*Height*4+i;
        if (alongX) { _cells[l2]=maskCell; _cells[l2+1]=baseZ; }
        else { _cells[l2+2]=maskCell; _cells[l2+3]=baseZ; }
        Version++;
    }

    // PORT DEVIATION (GUO): the atlas cell holding this wall graphic's silhouette.
    // Rasterized from the art alpha; 0 = transparent, 255 = opaque.
    public int CellFor(ushort graphic)
    {
        if (_maskCells.TryGetValue(graphic,out int cell)) return cell;
        if (_maskCount>=MaskRow*MaskRow) return -1;
        cell=_maskCount++; _maskCells[graphic]=cell;
        var arts=Client.Game?.UO?.FileManager?.Arts;
        if (arts==null) return cell;
        try
        {
            var art=arts.GetArt((uint)(graphic+GUO.Assets.ArtLoader.MAX_LAND_DATA_INDEX_COUNT));
            if (art.Width<=0 || art.Height<=0 || art.Pixels.Length<art.Width*art.Height) return cell;
            int cx=cell%MaskRow, cy=cell/MaskRow;
            for (int py=0; py<MaskCell; py++)
            {
                int sy=Math.Min(art.Height-1,py*art.Height/MaskCell);
                int row=((cy*MaskCell)+py)*MaskPixels+cx*MaskCell;
                for (int px=0; px<MaskCell; px++)
                {
                    int sx=Math.Min(art.Width-1,px*art.Width/MaskCell);
                    _maskBytes[row+px]=art.Pixels[sy*art.Width+sx]!=0 ? (byte)255 : (byte)0;
                }
            }
            MaskVersion++;
        }
        catch (Exception) { }
        return cell;
    }

    internal (float Solid,float Horizontal,float OffsetY,float Vertical,float OffsetX) Cell(int x,int y)
    {
        int i=Index(x,y);
        return i<0 ? (NoBlock,NoBlock,0,NoBlock,0) :
            (_cells[i],_cells[i+1],_cells[i+2],_cells[i+3],_cells[Width*Height*4+i]);
    }
}
