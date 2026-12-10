// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned: the native wall-art silhouette atlas shared by the structural
// depth passes. A window or doorway is transparent in its art, so the 3D depth
// raster discards those texels instead of blocking a lamp or the sun.
using System;
using System.Collections.Generic;
using GUO.Assets;

namespace GUO.Renderer.SpeedMode.PhysicalWorld;

/// <summary>
/// Game-thread-only rasteriser (it reads the art loader) with a published copy
/// that the render thread uploads. Cells are assigned per graphic and never
/// move for the session, so a triangle may retain its cell index across tickets.
/// </summary>
internal static class ArtMaskAtlas
{
    // 16 by 16 cells of 64 by 64 pixels: the same 1024x1024 / 64px layout the
    // wall grid used, kept so the atlas texel for a wall pixel is exact.
    public const int CellSize = 64, CellsPerRow = 16, Size = CellsPerRow * CellSize;
    private const int Bytes = Size * Size;
    private static readonly Dictionary<ushort, int> Cells = new();
    private static readonly byte[] Raster = new byte[Bytes];
    private static readonly byte[] PublishedBytes = new byte[Bytes];
    private static int _count;
    internal static ulong Version { get; private set; }
    internal static int CellCount => _count;
    internal static ReadOnlyMemory<byte> Published => PublishedBytes;

    /// <summary>The atlas cell holding this graphic's silhouette; -1 when full.</summary>
    internal static int CellFor(ushort graphic)
    {
        if (Cells.TryGetValue(graphic, out int cell)) return cell;
        if (_count >= CellsPerRow * CellsPerRow) return -1;
        cell = _count++;
        Cells[graphic] = cell;
        var arts = Client.Game?.UO?.FileManager?.Arts;
        if (arts == null) return cell;
        try
        {
            ArtInfo art = arts.GetArt((uint)(graphic + ArtLoader.MAX_LAND_DATA_INDEX_COUNT));
            if (art.Width <= 0 || art.Height <= 0 || art.Pixels.Length < art.Width * art.Height) return cell;
            int cx = cell % CellsPerRow, cy = cell / CellsPerRow;
            for (int py = 0; py < CellSize; py++)
            {
                int sy = Math.Min(art.Height - 1, py * art.Height / CellSize);
                int row = ((cy * CellSize) + py) * Size + cx * CellSize;
                for (int px = 0; px < CellSize; px++)
                {
                    int sx = Math.Min(art.Width - 1, px * art.Width / CellSize);
                    Raster[row + px] = art.Pixels[sy * art.Width + sx] != 0 ? (byte)255 : (byte)0;
                }
            }            Buffer.BlockCopy(Raster, 0, PublishedBytes, 0, Bytes);
            Version++;
            // PORT DEVIATION (GUO): one-time silhouette dump for window art
            // verification (GUO_ARTMASK_DUMP=1); never written to the profile.
            if (System.Environment.GetEnvironmentVariable("GUO_ARTMASK_DUMP") == "1")
            {
                var sb = new System.Text.StringBuilder($"[artmask] graphic=0x{graphic:X4} cell={cell} w={art.Width} h={art.Height}\n");
                for (int y = 0; y < art.Height; y += 2)
                {
                    for (int x = 0; x < art.Width; x++)
                    {
                        uint c = art.Pixels[y * art.Width + x];
                        if (c == 0) { sb.Append(' '); continue; }
                        int lum = ((int)((c >> 16) & 0xFF) + (int)((c >> 8) & 0xFF) + (int)(c & 0xFF)) / 3;
                        sb.Append(lum < 20 ? '.' : lum < 40 ? ':' : lum < 70 ? '-' : lum < 100 ? '=' : lum < 140 ? '+' : lum < 180 ? '*' : '#');
                    }
                    sb.Append('\n');
                }
                GUO.Utility.Logging.Log.Info(sb.ToString());
            }
        }
        catch (Exception) { }
        return cell;
    }
}
