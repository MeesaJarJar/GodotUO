// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.Collections.Generic;
using GUO.Assets;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>Land classes the procedural material block can shade.</summary>
internal enum ProceduralLandClass : byte
{
    Grass = 0,
    Dirt = 1,
    Sand = 2,
    Stone = 3,
    Forest = 4,
    Moss = 5,
    Water = 6,
    Snow = 7,
    Unknown = 8,
}

/// <summary>Which fallback step produced a classification.</summary>
internal enum ProceduralLandSource : byte
{
    Exact,
    TexId,
    Name,
    Colour,
    Native,
}

internal readonly record struct LandClassification(
    ProceduralLandClass Class, ProceduralLandSource Source);

/// <summary>
/// The procedural land classifier. It keeps the exact MapGen/TerrainVariants
/// ranges and strict name path, then resolves Unknown/transition tiles through:
///
///   1. the land TexID, which often names the base material texture;
///   2. a loose tiledata-name check that ignores transition/blend tokens;
///   3. the average colour of the native art (or stretched texmap), nearest to
///      the dataset class means.
///
/// Water always stays native. A near-black or empty tile stays native, so void
/// and cutout art is never painted as ground. Land's OriginalGraphic is used,
/// never the seasonal Graphic.
/// </summary>
internal static class ProceduralLandMaterials
{
    /// <summary>Native art: the land shader hued/light path, not procedural.</summary>
    internal const byte Native = 255;

    /// <summary>
    /// Shader material id for a land graphic using the exact path only. Kept
    /// for probes and for callers that have no TexID/art context yet.
    /// </summary>
    internal static byte Classify(ushort graphic)
    {
        return Map(ClassOf(graphic));
    }

    /// <summary>Full classification: exact, then TexID, name and colour.</summary>
    internal static byte Classify(ushort graphic, bool stretched, ushort texId)
    {
        return Map(ClassifyDetailed(graphic, stretched, texId).Class);
    }

    internal static byte Classify(ushort graphic, bool stretched, ushort texId,
        UOFileManager files)
    {
        return Map(ClassifyDetailed(graphic, stretched, texId, files).Class);
    }

    internal static LandClassification ClassifyDetailed(ushort graphic, bool stretched,
        ushort texId)
    {
        return ClassifyDetailed(graphic, stretched, texId, Files());
    }

    internal static LandClassification ClassifyDetailed(ushort graphic, bool stretched,
        ushort texId, UOFileManager files)
    {
        ProceduralLandClass exact = ClassOf(graphic, files);
        if (exact != ProceduralLandClass.Unknown)
        {
            return new LandClassification(exact, ProceduralLandSource.Exact);
        }

        var key = new ClassificationKey(files, graphic, texId, stretched);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out LandClassification cached))
            {
                return cached;
            }
        }

        LandClassification result = ClassifyFallback(graphic, stretched, texId, files);

        lock (_cacheLock)
        {
            if (_cache.Count >= 16384)
            {
                _cache.Clear();
            }

            _cache[key] = result;
        }

        return result;
    }

    private static LandClassification ClassifyFallback(ushort graphic, bool stretched,
        ushort texId, UOFileManager files)
    {
        // a. The TexID often points at a base material texture. Use the same
        //    ranges, then a loose name check for the TexID's tiledata entry.
        if (texId != 0)
        {
            ProceduralLandClass byTex = ClassOf(texId, files);
            if (byTex == ProceduralLandClass.Unknown)
            {
                byTex = ClassifyNameLoose(LandName(texId, files));
            }

            if (byTex != ProceduralLandClass.Unknown)
            {
                return new LandClassification(byTex, ProceduralLandSource.TexId);
            }
        }

        // b. A transition name still contains its material word. Ignore the
        //    transition/blend tokens instead of letting them force native.
        ProceduralLandClass byName = ClassifyNameLoose(LandName(graphic, files));
        if (byName != ProceduralLandClass.Unknown)
        {
            return new LandClassification(byName, ProceduralLandSource.Name);
        }

        // c. Last resort: the native art's own average colour. Stretched land
        //    reads its texmap first; flat land reads its 44x44 art first.
        ProceduralLandClass byColour = ClassifyColour(graphic, stretched, texId, files);
        if (byColour != ProceduralLandClass.Unknown)
        {
            return new LandClassification(byColour, ProceduralLandSource.Colour);
        }

        return new LandClassification(ProceduralLandClass.Unknown,
            ProceduralLandSource.Native);
    }

    internal static void ClearCache()
    {
        lock (_cacheLock)
        {
            _cache.Clear();
        }
    }

    /// <summary>
    /// The value written to CUSTOM0.w: bits 0..3 are the material id, bit 4
    /// marks stretched land, and native remains exactly 255. The stretched bit
    /// is a debug/label distinction; the shader masks the id with &amp;15.
    /// </summary>
    internal static byte MaterialIdFor(ushort graphic, bool stretched)
    {
        byte id = Classify(graphic);
        return stretched && id < Native ? (byte)(id | 16) : id;
    }

    internal static byte MaterialIdFor(ushort graphic, bool stretched, ushort texId)
    {
        byte id = Classify(graphic, stretched, texId);
        return stretched && id < Native ? (byte)(id | 16) : id;
    }

    internal static byte MaterialIdFor(ushort graphic, bool stretched, ushort texId,
        UOFileManager files)
    {
        byte id = Classify(graphic, stretched, texId, files);
        return stretched && id < Native ? (byte)(id | 16) : id;
    }

    internal static ProceduralLandClass ClassOf(ushort graphic)
    {
        return ClassOf(graphic, Files());
    }

    internal static ProceduralLandClass ClassOf(ushort graphic, UOFileManager files)
    {
        if (graphic >= 0x03 && graphic <= 0x06)
        {
            return ProceduralLandClass.Grass;
        }

        if ((graphic >= 0x16 && graphic <= 0x1D) ||
            (graphic >= 0x47 && graphic <= 0x49))
        {
            return ProceduralLandClass.Sand;
        }

        if ((graphic >= 0x71 && graphic <= 0x78) ||
            (graphic >= 0x9E && graphic <= 0xA7) ||
            (graphic >= 0x16E && graphic <= 0x172))
        {
            return ProceduralLandClass.Dirt;
        }

        if (graphic >= 0xAC && graphic <= 0xAF)
        {
            return ProceduralLandClass.Forest;
        }

        if (graphic >= 0xA8 && graphic <= 0xAB)
        {
            return ProceduralLandClass.Water;
        }

        if (graphic >= 0xC4 && graphic <= 0xC7)
        {
            return ProceduralLandClass.Forest;
        }

        if (graphic >= 0x11A && graphic <= 0x11D)
        {
            return ProceduralLandClass.Snow;
        }

        if (graphic >= 0x22C && graphic <= 0x22F)
        {
            return ProceduralLandClass.Stone;
        }

        if (graphic >= 0x3DEB && graphic <= 0x3DEF)
        {
            return ProceduralLandClass.Moss;
        }

        if (IsTransition(graphic))
        {
            return ProceduralLandClass.Unknown;
        }

        return ClassifyName(LandName(graphic, files));
    }

    /// <summary>
    /// The exact first-proof mapping. Forest and moss read as grass, snow as
    /// fractured rock, stone as cobblestone; water and unknown stay native.
    /// </summary>
    internal static byte Map(ProceduralLandClass material)
    {
        switch (material)
        {
            case ProceduralLandClass.Grass:
            case ProceduralLandClass.Forest:
            case ProceduralLandClass.Moss:
                return 0;

            case ProceduralLandClass.Dirt:
                return 1;

            case ProceduralLandClass.Sand:
                return 2;

            case ProceduralLandClass.Stone:
                return 3;

            case ProceduralLandClass.Snow:
                return 5;

            default:
                return Native;
        }
    }

    private static ProceduralLandClass ClassifyName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return ProceduralLandClass.Unknown;
        }

        name = name.Trim().ToLowerInvariant();
        if (name == "noname" || name.Contains("transition") || name.Contains("blend") ||
            name.Contains(" to ") || name.Contains("edge"))
        {
            return ProceduralLandClass.Unknown;
        }

        return ClassifyMaterialTokens(name, waterFirst: false);
    }

    /// <summary>
    /// A looser name check for transition tiles. "transition", "blend", "edge"
    /// and " to " are ignored, but material words still count. Water is checked
    /// first so a shoreline name never becomes a ground material.
    /// </summary>
    private static ProceduralLandClass ClassifyNameLoose(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return ProceduralLandClass.Unknown;
        }

        name = name.Trim().ToLowerInvariant();
        if (name == "noname")
        {
            return ProceduralLandClass.Unknown;
        }

        return ClassifyMaterialTokens(name, waterFirst: true);
    }

    private static ProceduralLandClass ClassifyMaterialTokens(string name, bool waterFirst)
    {
        if (waterFirst && (name.Contains("water") || name.Contains("wet")))
        {
            return ProceduralLandClass.Water;
        }

        if (name.Contains("grass"))
        {
            return ProceduralLandClass.Grass;
        }

        if (name.Contains("dirt"))
        {
            return ProceduralLandClass.Dirt;
        }

        if (name.Contains("sand"))
        {
            return ProceduralLandClass.Sand;
        }

        if (name.Contains("rock") || name.Contains("stone") || name.Contains("mountain"))
        {
            return ProceduralLandClass.Stone;
        }

        if (name.Contains("forest") || name.Contains("jungle") || name.Contains("tree"))
        {
            return ProceduralLandClass.Forest;
        }

        if (name.Contains("swamp") || name.Contains("moss") || name.Contains("bog"))
        {
            return ProceduralLandClass.Moss;
        }

        if (!waterFirst && (name.Contains("water") || name.Contains("wet")))
        {
            return ProceduralLandClass.Water;
        }

        if (name.Contains("snow") || name.Contains("ice"))
        {
            return ProceduralLandClass.Snow;
        }

        return ProceduralLandClass.Unknown;
    }

    private static ProceduralLandClass ClassifyColour(ushort graphic, bool stretched,
        ushort texId, UOFileManager files)
    {
        RgbMean mean;

        if (stretched)
        {
            // A stretched tile shows its texmap, so that is the colour that
            // matters. Only when the texmap is empty do we fall back to art.
            if (texId != 0 && TryAverageTexmap(texId, files, out mean))
            {
                return IsVisibleMean(mean) ? NearestClass(mean)
                    : ProceduralLandClass.Unknown;
            }

            if (TryAverageLandArt(graphic, files, out mean))
            {
                return IsVisibleMean(mean) ? NearestClass(mean)
                    : ProceduralLandClass.Unknown;
            }

            return ProceduralLandClass.Unknown;
        }

        // Flat land shows its 44x44 art. Only an empty art tile uses texmap.
        if (TryAverageLandArt(graphic, files, out mean))
        {
            return IsVisibleMean(mean) ? NearestClass(mean)
                : ProceduralLandClass.Unknown;
        }

        if (texId != 0 && TryAverageTexmap(texId, files, out mean))
        {
            return IsVisibleMean(mean) ? NearestClass(mean)
                : ProceduralLandClass.Unknown;
        }

        return ProceduralLandClass.Unknown;
    }

    private static bool TryAverageLandArt(ushort graphic, UOFileManager files,
        out RgbMean mean)
    {
        mean = default;

        try
        {
            ArtLoader loader = files?.Arts;
            if (loader == null)
            {
                return false;
            }

            ArtInfo art = loader.GetArt(graphic);
            if (art.Pixels.IsEmpty || art.Width <= 0 || art.Height <= 0)
            {
                return false;
            }

            return TryAverage(art.Pixels, out mean);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryAverageTexmap(ushort texId, UOFileManager files,
        out RgbMean mean)
    {
        mean = default;

        try
        {
            TexmapsLoader loader = files?.Texmaps;
            if (loader == null || texId == 0)
            {
                return false;
            }

            TexmapInfo texmap = loader.GetTexmap(texId);
            if (texmap.Pixels.IsEmpty || texmap.Width <= 0 || texmap.Height <= 0)
            {
                return false;
            }

            return TryAverage(texmap.Pixels, out mean);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryAverage(ReadOnlySpan<uint> pixels, out RgbMean mean)
    {
        mean = default;
        long r = 0;
        long g = 0;
        long b = 0;
        long count = 0;

        foreach (uint pixel in pixels)
        {
            if ((pixel >> 24) == 0)
            {
                continue;
            }

            // ArtLoader/TexmapsLoader store HuesHelper.Color16To32 output:
            // 0x00BBGGRR, red in the low byte. Reading R from the high byte
            // swaps red and blue and turns warm roads into cool water.
            r += pixel & 0xFF;
            g += (pixel >> 8) & 0xFF;
            b += (pixel >> 16) & 0xFF;
            count++;
        }

        if (count == 0)
        {
            return false;
        }

        mean = new RgbMean((float)r / count, (float)g / count, (float)b / count);
        return true;
    }

    /// <summary>
    /// Below ~3% luminance the tile is void/black art; leave it native rather
    /// than guessing a ground material from a nearly black average.
    /// </summary>
    private static bool IsVisibleMean(RgbMean mean)
    {
        float luminance = mean.R * 0.299f + mean.G * 0.587f + mean.B * 0.114f;
        return luminance >= 0.03f * 255f;
    }

    private static ProceduralLandClass NearestClass(RgbMean mean)
    {
        // Hue first, brightness second. A warm brown road (R>G>B) must not be
        // pulled to cool water or green moss just because it is dark.
        float sum = MathF.Max(mean.R + mean.G + mean.B, 1f);
        float r = mean.R / sum;
        float g = mean.G / sum;
        float b = mean.B / sum;
        float luma = (mean.R * 0.299f + mean.G * 0.587f + mean.B * 0.114f)
            / 255f;
        // Real water is cool. Exact ids, names and TexIDs still identify it;
        // the colour fallback only considers Water for a cool average.
        bool coolWater = mean.G >= mean.R && mean.B >= mean.R;

        float best = float.MaxValue;
        ProceduralLandClass bestClass = ProceduralLandClass.Unknown;

        foreach (ClassMean candidate in ClassMeans)
        {
            if (candidate.Class == ProceduralLandClass.Water && !coolWater)
            {
                continue;
            }

            float candidateSum = candidate.R + candidate.G + candidate.B;
            float cr = candidate.R / candidateSum;
            float cg = candidate.G / candidateSum;
            float cb = candidate.B / candidateSum;
            float candidateLuma = (candidate.R * 0.299f + candidate.G * 0.587f
                + candidate.B * 0.114f) / 255f;

            float dr = r - cr;
            float dg = g - cg;
            float db = b - cb;
            float dl = luma - candidateLuma;
            float distance = dr * dr + dg * dg + db * db + 0.4f * dl * dl;

            if (distance < best)
            {
                best = distance;
                bestClass = candidate.Class;
            }
        }

        return bestClass;
    }

    private static string LandName(ushort graphic, UOFileManager files)
    {
        try
        {
            TileDataLoader loader = files?.TileData;
            if (loader == null)
            {
                return null;
            }

            LandTiles[] data = loader.LandData;
            return graphic < data.Length ? data[graphic].Name : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The land tile's texmap id from OriginalGraphic, or 0.</summary>
    internal static ushort TexIdOf(ushort graphic)
    {
        return TexIdOf(graphic, Files());
    }

    internal static ushort TexIdOf(ushort graphic, UOFileManager files)
    {
        try
        {
            TileDataLoader loader = files?.TileData;
            if (loader == null)
            {
                return 0;
            }

            LandTiles[] data = loader.LandData;
            return graphic < data.Length ? data[graphic].TexID : (ushort)0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static UOFileManager Files()
    {
        try
        {
            return GUO.Client.Game?.UO?.FileManager;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Edge/blend families from transitions.guo.json (2026-11-22), copied with
    /// the classifier. Exposed so the classification probe can label them.
    /// </summary>
    internal static bool IsTransition(ushort id)
    {
        for (int i = 0; i + 1 < TransitionRanges.Length; i += 2)
        {
            if (id >= TransitionRanges[i] && id <= TransitionRanges[i + 1])
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct RgbMean(float R, float G, float B);

    private readonly record struct ClassMean(ProceduralLandClass Class, float R, float G, float B);

    private readonly record struct ClassificationKey(
        UOFileManager Files, ushort Graphic, ushort TexId, bool Stretched);

    // The fallback can read art/texmap; transition graphics repeat across many
    // tiles. Exact range hits bypass this cache entirely.
    private static readonly Dictionary<ClassificationKey, LandClassification> _cache = new();
    private static readonly object _cacheLock = new();

    private static readonly ClassMean[] ClassMeans =
    {
        new(ProceduralLandClass.Grass, 79, 88, 42),
        new(ProceduralLandClass.Dirt, 84, 69, 48),
        new(ProceduralLandClass.Sand, 151, 131, 94),
        new(ProceduralLandClass.Stone, 87, 82, 67),
        new(ProceduralLandClass.Forest, 57, 76, 36),
        new(ProceduralLandClass.Moss, 60, 72, 29),
        new(ProceduralLandClass.Water, 29, 61, 49),
        new(ProceduralLandClass.Snow, 190, 186, 184),
    };

    private static readonly ushort[] TransitionRanges =
    {
        0x33, 0x3E,
        0x79, 0x7E,
        0x82, 0x83,
        0x85, 0x8C,
        0xB0, 0xB0,
        0xB3, 0xB3,
        0xB6, 0xB6,
        0xB9, 0xB9,
        0xBC, 0xC3,
        0xC8, 0xC9,
        0xCB, 0xCB,
        0xCE, 0xCF,
        0xD1, 0xD1,
        0xD4, 0xE7,
        0xEC, 0xF7,
        0x10C, 0x117,
        0x11E, 0x129,
        0x161, 0x16C,
        0x231, 0x23C,
        0x282, 0x28D,
        0x385, 0x390,
        0x3F9, 0x404,
        0x7BD, 0x7C0,
        0x3DC2, 0x3DCA,
        0x3DCF, 0x3DCF,
        0x3DD1, 0x3DD3,
        0x3DD5, 0x3DD8,
        0x3DDB, 0x3DE6,
        0x3DE8, 0x3DE8,
    };
}
#endif
