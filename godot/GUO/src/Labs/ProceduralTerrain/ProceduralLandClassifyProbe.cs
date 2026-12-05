// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.IO;
using System.Text;
using Godot;
using GUO.Assets;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// Classification proof against the real UO tiledata/art: exact water must
/// stay native, an empty void id must stay native, and at least one
/// grass/dirt transition must resolve to a ground material through the
/// TexID, loose-name or average-colour fallback. Needs UO_CLIENT_DATA; without
/// it the probe prints SKIP and exits 0.
/// </summary>
public partial class ProceduralLandClassifyProbe : Node
{
    public override void _Ready()
    {
        try
        {
            Run();
        }
        catch (Exception ex)
        {
            GD.PrintErr("[procedural-land-classify] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private void Run()
    {
        string data = System.Environment.GetEnvironmentVariable("UO_CLIENT_DATA");
        if (string.IsNullOrWhiteSpace(data) || !Directory.Exists(data))
        {
            GD.Print("[procedural-land-classify] SKIP no UO_CLIENT_DATA");
            GetTree().Quit(0);
            return;
        }

        string version = System.Environment.GetEnvironmentVariable("UO_CLIENT_VERSION")
            ?? "7.0.107.76";

        using var files = new UOFileManager(GUO.Host.UoDataProbe.ParseVersion(version), data);
        files.Load(false, "enu");

        LandTiles[] land = files.TileData.LandData;
        if (land == null || land.Length == 0)
        {
            throw new InvalidOperationException("no land tiledata loaded");
        }

        int failures = 0;

        void Check(string what, bool ok)
        {
            GD.Print($"[procedural-land-classify] {(ok ? "ok  " : "FAIL")} {what}");
            if (!ok)
            {
                failures++;
            }
        }

        // Exact water: native, flat and stretched.
        ushort waterTex = land[0x00A8].TexID;
        LandClassification water = ProceduralLandMaterials.ClassifyDetailed(
            0x00A8, false, waterTex, files);
        Check("water 0x00A8 is Water and stays 255",
            water.Class == ProceduralLandClass.Water &&
            ProceduralLandMaterials.Map(water.Class) == ProceduralLandMaterials.Native &&
            ProceduralLandMaterials.MaterialIdFor(0x00A8, true, waterTex, files)
                == ProceduralLandMaterials.Native);

        // Warm custom road art: hue-aware colour fallback must find a ground
        // material, never Water/native.
        foreach (ushort road in new ushort[] { 0x3FF9, 0x3FF8 })
        {
            if (TryAverageArt(files, road, out float rr, out float rg, out float rb,
                    out int rn))
            {
                GD.Print($"[procedural-land-classify] road 0x{road:X4} art " +
                    $"rgb=({rr:0.0},{rg:0.0},{rb:0.0}) pixels={rn}");
            }

            LandClassification classified = ProceduralLandMaterials.ClassifyDetailed(
                road, false, land[road].TexID, files);
            byte material = ProceduralLandMaterials.Map(classified.Class);
            Check($"road 0x{road:X4} -> ground {material} " +
                $"(class {classified.Class}, source {classified.Source})",
                material == 1 || material == 3);
            Check($"road 0x{road:X4} is not Water/native",
                classified.Class != ProceduralLandClass.Water &&
                material != ProceduralLandMaterials.Native);
        }

        // Black void art: no colour fallback may turn it into ground.
        LandClassification black = ProceduralLandMaterials.ClassifyDetailed(
            0x0244, false, land[0x0244].TexID, files);
        Check($"black void 0x0244 stays 255 " +
            $"(class {black.Class}, source {black.Source})",
            ProceduralLandMaterials.Map(black.Class) == ProceduralLandMaterials.Native);

        // An empty/void graphic: no art, no name, no texmap. It must stay native.
        ushort voidId = 0;
        for (int g = 1; g < land.Length; g++)
        {
            if (land[g].TexID != 0 || !string.IsNullOrWhiteSpace(land[g].Name))
            {
                continue;
            }

            ArtInfo art = files.Arts.GetArt((uint)g);
            if (art.Pixels.IsEmpty)
            {
                voidId = (ushort)g;
                break;
            }
        }

        if (voidId == 0)
        {
            GD.Print("[procedural-land-classify] no empty art id found; " +
                "void check skipped");
        }
        else
        {
            LandClassification empty = ProceduralLandMaterials.ClassifyDetailed(
                voidId, false, land[voidId].TexID, files);
            Check($"void 0x{voidId:X4} stays 255 (source {empty.Source})",
                ProceduralLandMaterials.Map(empty.Class) == ProceduralLandMaterials.Native);
        }

        // Every transition id: count where the fallbacks land.
        int transitions = 0;
        int mapped = 0;
        int nativeWater = 0;
        int nativeVoid = 0;
        int byTexId = 0;
        int byName = 0;
        int byColour = 0;
        ushort texExample = 0;
        ushort nameExample = 0;
        ushort colourExample = 0;
        ushort waterExample = 0;
        ushort grassExample = 0;
        ushort dirtExample = 0;
        var examples = new StringBuilder();

        for (int g = 0; g < land.Length; g++)
        {
            ushort id = (ushort)g;
            if (!ProceduralLandMaterials.IsTransition(id))
            {
                continue;
            }

            transitions++;
            LandClassification classified = ProceduralLandMaterials.ClassifyDetailed(
                id, false, land[g].TexID, files);
            byte material = ProceduralLandMaterials.Map(classified.Class);

            if (material < ProceduralLandMaterials.Native)
            {
                mapped++;
                switch (classified.Source)
                {
                    case ProceduralLandSource.TexId:
                        byTexId++;
                        if (texExample == 0)
                        {
                            texExample = id;
                        }
                        break;
                    case ProceduralLandSource.Name:
                        byName++;
                        if (nameExample == 0)
                        {
                            nameExample = id;
                        }
                        break;
                    case ProceduralLandSource.Colour:
                        byColour++;
                        if (colourExample == 0)
                        {
                            colourExample = id;
                        }
                        break;
                }

                if (material == 0 && grassExample == 0)
                {
                    grassExample = id;
                }
                else if (material == 1 && dirtExample == 0)
                {
                    dirtExample = id;
                }

                if (examples.Length < 220)
                {
                    if (examples.Length > 0)
                    {
                        examples.Append(", ");
                    }

                    examples.Append("0x").Append(id.ToString("X4"))
                        .Append("->").Append(material)
                        .Append('(').Append(classified.Source).Append(')');
                }
            }
            else if (classified.Class == ProceduralLandClass.Water)
            {
                nativeWater++;
                if (waterExample == 0)
                {
                    waterExample = id;
                }
            }
            else
            {
                nativeVoid++;
            }
        }

        GD.Print($"[procedural-land-classify] transitions={transitions} mapped={mapped}, " +
            $"native water={nativeWater}, native void={nativeVoid}");
        GD.Print($"[procedural-land-classify] mapped sources texid={byTexId} " +
            $"(e.g. 0x{texExample:X4}), name={byName} (e.g. 0x{nameExample:X4}), " +
            $"colour={byColour} (e.g. 0x{colourExample:X4})");
        GD.Print($"[procedural-land-classify] native water e.g. 0x{waterExample:X4}");
        GD.Print($"[procedural-land-classify] examples {examples}");
        GD.Print($"[procedural-land-classify] grass example=0x{grassExample:X4}, " +
            $"dirt example=0x{dirtExample:X4}");

        Check("at least one transition maps to a ground material", mapped > 0);
        Check("a grass/dirt transition maps to a ground material",
            grassExample != 0 || dirtExample != 0);

        // A stretched sample: the texmap path is allowed to stay native when
        // the average is water; report it rather than forcing a ground id.
        if (grassExample != 0)
        {
            LandClassification stretched = ProceduralLandMaterials.ClassifyDetailed(
                grassExample, true, land[grassExample].TexID, files);
            GD.Print($"[procedural-land-classify] stretched 0x{grassExample:X4}: " +
                $"{stretched.Class} via {stretched.Source} -> " +
                $"{ProceduralLandMaterials.Map(stretched.Class)}");
        }

        if (failures == 0)
        {
            GD.Print("[procedural-land-classify] PASS water native, void native, " +
                "grass/dirt transition mapped");
            GetTree().Quit(0);
            return;
        }

        GD.PrintErr($"[procedural-land-classify] FAIL {failures} check(s)");
        GetTree().Quit(1);
    }

    private static bool TryAverageArt(UOFileManager files, ushort graphic,
        out float r, out float g, out float b, out int count)
    {
        r = g = b = 0f;
        count = 0;
        ArtInfo art = files.Arts.GetArt(graphic);
        if (art.Pixels.IsEmpty)
        {
            return false;
        }

        long sr = 0, sg = 0, sb = 0;
        foreach (uint pixel in art.Pixels)
        {
            if ((pixel >> 24) == 0)
            {
                continue;
            }

            sr += pixel & 0xFF;
            sg += (pixel >> 8) & 0xFF;
            sb += (pixel >> 16) & 0xFF;
            count++;
        }

        if (count == 0)
        {
            return false;
        }

        r = (float)sr / count;
        g = (float)sg / count;
        b = (float)sb / count;
        return true;
    }
}
#endif
