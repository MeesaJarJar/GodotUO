// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.Threading.Tasks;
using Godot;
using GUO.Assets;
using Environment = System.Environment;
using VariantImage = GUO.Assets.VariantAtlas.VariantImage;

namespace GUO.Labs;

/// <summary>
/// Headless contract probe for the L4 neural terrain lab. It needs no UO
/// install, world, shard, GPU or sidecar: classification, layout order, key
/// stability, page cells and the off-state are all in-process. If
/// GUO_TERRAIN_PROBE_SERVER names a fake sidecar, it additionally proves the
/// HTTP decode/blit path; otherwise that step is skipped.
/// </summary>
public partial class TerrainVariantsProbe : Node
{
    public override async void _Ready()
    {
        try
        {
            // Off state: no page is read and VariantAtlas.Resolve must stay null.
            TerrainVariants.Disable(null);
            Require(!TerrainVariants.Enabled, "the lab must default off");
            Require(TerrainVariants.Resolve(null, 10, 20, VariantKind.Land, 0x03) == null,
                "off state must resolve null");

            CheckMaterials();
            CheckLayout();
            CheckPageCache();
            CheckGump();
            await CheckHttpAsync();

            GD.Print("[terrain-variants] PASS: default off, classifier ranges, transition Unknown, " +
                "NW N NE W C E SW S SE order, stable FNV-1a layout keys, 4x4 page cells, " +
                "44/64 cell sizes, bounded LRU, off-state null, gump toggle");
            GetTree().Quit();
        }
        catch (Exception ex)
        {
            GD.PrintErr("[terrain-variants] FAIL: " + ex);
            GetTree().Quit(1);
        }
    }

    private static void CheckMaterials()
    {
        Require(TerrainVariants.Classify(0x03) == TerrainMaterial.Grass, "0x03 must be grass");
        Require(TerrainVariants.Classify(0x06) == TerrainMaterial.Grass, "grass pool end");
        Require(TerrainVariants.Classify(0x71) == TerrainMaterial.Dirt, "0x71 must be dirt");
        Require(TerrainVariants.Classify(0x16E) == TerrainMaterial.Dirt, "0x16E must be dirt");
        Require(TerrainVariants.Classify(0x16) == TerrainMaterial.Sand, "0x16 must be sand");
        Require(TerrainVariants.Classify(0x1D) == TerrainMaterial.Sand, "0x1D must be sand");
        Require(TerrainVariants.Classify(0x22C) == TerrainMaterial.Stone, "0x22C must be stone");
        Require(TerrainVariants.Classify(0xC4) == TerrainMaterial.Forest, "0xC4 must be forest");
        Require(TerrainVariants.Classify(0xAC) == TerrainMaterial.Forest, "jungle must map forest");
        Require(TerrainVariants.Classify(0x3DEB) == TerrainMaterial.Moss, "swamp must be moss");
        Require(TerrainVariants.Classify(0xA8) == TerrainMaterial.Water, "water pool");
        Require(TerrainVariants.Classify(0x11A) == TerrainMaterial.Snow, "snow pool");
        Require(TerrainVariants.Classify(0x39) == TerrainMaterial.Unknown,
            "grass/sand edge family must stay Unknown");
        Require(TerrainVariants.Classify(0xB0) == TerrainMaterial.Unknown,
            "grass/jungle edge family must stay Unknown");
        Require(TerrainVariants.Classify(0xD8) == TerrainMaterial.Unknown,
            "grass/forest edge family must stay Unknown");
        Require(TerrainVariants.Classify(0xC8) == TerrainMaterial.Unknown,
            "forest blend tile must stay Unknown");
        Require(TerrainVariants.Classify(0xFFFF) == TerrainMaterial.Unknown,
            "unknown id must stay Unknown");
    }

    private static void CheckLayout()
    {
        TerrainMaterial[] cells =
        {
            TerrainMaterial.Grass, TerrainMaterial.Dirt, TerrainMaterial.Sand,
            TerrainMaterial.Stone, TerrainMaterial.Forest, TerrainMaterial.Moss,
            TerrainMaterial.Water, TerrainMaterial.Snow, TerrainMaterial.Unknown,
        };

        TerrainLayoutKey key = TerrainVariants.KeyForProbe(cells, 0x03, 0);
        Require(key.Text == "0,1,2,3,4,5,6,7,8",
            "layout text must keep NW N NE W C E SW S SE order");
        Require(key.HasUnknown, "an Unknown slice must be flagged, not requested");
        Require(key.Hash == TerrainVariants.KeyForProbe((TerrainMaterial[])cells.Clone(), 0x03, 0).Hash,
            "the same layout must hash the same");

        TerrainMaterial[] swapped = (TerrainMaterial[])cells.Clone();
        (swapped[0], swapped[2]) = (swapped[2], swapped[0]);
        Require(key.Hash != TerrainVariants.KeyForProbe(swapped, 0x03, 0).Hash,
            "a different cell order must hash differently");
        Require(key.Hash == TerrainVariants.KeyForProbe(cells, 0x04, 0).Hash,
            "the centre graphic must not split one class layout into pages");
        Require(key.Hash != TerrainVariants.KeyForProbe(cells, 0x03, 1).Hash,
            "the facet must be part of the key");

        int variant = TerrainVariants.VariantIndex(1234, 5678);
        Require(variant >= 0 && variant < 16, "variant index must be 0..15");
        Require(variant == TerrainVariants.VariantIndex(1234, 5678), "variant index must be stable");
    }

    private static void CheckPageCache()
    {
        TerrainVariants.Enable(null);
        try
        {
            var cells = new TerrainMaterial[9];
            Array.Fill(cells, TerrainMaterial.Grass);
            TerrainLayoutKey key = TerrainVariants.KeyForProbe(cells, 0x03, 0);
            Require(TerrainVariants.CellForProbe(key, VariantKind.Land, 1) == null,
                "an unfilled page cell must resolve null");
            Require(TerrainVariants.InjectCellForProbe(key, VariantKind.Land, 1,
                new Color(1, 0, 0, 1)), "cell injection must succeed while enabled");

            VariantImage image = TerrainVariants.CellForProbe(key, VariantKind.Land, 1);
            Require(image != null && image.Uv.X == 44 && image.Uv.Y == 0 &&
                image.Uv.Width == 44 && image.Uv.Height == 44,
                "variant 1 must be the second 44x44 land cell");
            Require(TerrainVariants.CellForProbe(key, VariantKind.Land, 2) == null,
                "only the injected cell must be filled");

            Require(TerrainVariants.InjectCellForProbe(key, VariantKind.Land, 5,
                new Color(0, 1, 0, 1)), "second cell injection");
            image = TerrainVariants.CellForProbe(key, VariantKind.Land, 5);
            Require(image != null && image.Uv.X == 44 && image.Uv.Y == 44,
                "variant 5 must be row 1, column 1");

            TerrainLayoutKey texKey = TerrainVariants.KeyForProbe(cells, 0x03, 1);
            Require(TerrainVariants.InjectCellForProbe(texKey, VariantKind.Texmap, 0,
                new Color(0, 0, 1, 1)), "texmap cell injection");
            image = TerrainVariants.CellForProbe(texKey, VariantKind.Texmap, 0);
            Require(image != null && image.Uv.Width == 64 && image.Uv.Height == 64,
                "texmap cells must be 64x64");

            int oldLimit = TerrainVariants.PageLimit;
            TerrainVariants.PageLimit = 1;
            TerrainLayoutKey third = TerrainVariants.KeyForProbe(cells, 0x03, 2);
            TerrainVariants.InjectCellForProbe(third, VariantKind.Land, 0,
                new Color(1, 1, 0, 1));
            Require(TerrainVariants.PageCountForProbe <= 1, "the page LRU must stay bounded");
            TerrainVariants.PageLimit = oldLimit;
        }
        finally
        {
            TerrainVariants.Disable(null);
        }
    }

    private static void CheckGump()
    {
        TerrainVariants.Command(null, new[] { "uopterrain", "gump" });
        Require(TerrainVariants.GumpVisibleForProbe, "gump must create an overlay");
        TerrainVariants.Command(null, new[] { "uopterrain", "gump" });
        Require(!TerrainVariants.GumpVisibleForProbe, "gump must toggle off");
    }

    private static async Task CheckHttpAsync()
    {
        string server = Environment.GetEnvironmentVariable("GUO_TERRAIN_PROBE_SERVER");
        if (string.IsNullOrWhiteSpace(server))
        {
            GD.Print("[terrain-variants] HTTP check skipped (GUO_TERRAIN_PROBE_SERVER unset)");
            return;
        }

        TerrainVariants.Enable(null, server);
        try
        {
            var cells = new TerrainMaterial[9];
            Array.Fill(cells, TerrainMaterial.Grass);
            TerrainLayoutKey key = TerrainVariants.KeyForProbe(cells, 0x03, 0);
            int variant = 3;
            Require(TerrainVariants.RequestForProbe(key, VariantKind.Land, variant, 0x03),
                "land request must queue");
            Require(TerrainVariants.RequestForProbe(key, VariantKind.Texmap, variant, 0x03),
                "texmap request must queue");

            SceneTree tree = ((SceneTree)Engine.GetMainLoop());
            for (int i = 0; i < 300; i++)
            {
                TerrainVariants.Pump(null);
                if (TerrainVariants.CellForProbe(key, VariantKind.Land, variant) != null &&
                    TerrainVariants.CellForProbe(key, VariantKind.Texmap, variant) != null)
                {
                    break;
                }

                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            VariantImage land = TerrainVariants.CellForProbe(key, VariantKind.Land, variant);
            Require(land != null, "HTTP land cell must fill (" + TerrainVariants.LastError + ")");
            VariantImage texmap = TerrainVariants.CellForProbe(key, VariantKind.Texmap, variant);
            Require(texmap != null, "HTTP texmap cell must fill (" + TerrainVariants.LastError + ")");

            // (22,22) is inside the 44x44 land diamond; (32,32) is inside the
            // 64x64 texmap. The fake server returns solid colours and the real
            // sidecar returns projected art, so assert opacity rather than a
            // particular colour: both prove decode + blit landed in the cell.
            Color landPixel = TerrainVariants.PixelForProbe(key, VariantKind.Land, variant, 22, 22);
            GD.Print($"[terrain-variants] HTTP land pixel {landPixel} in cell {variant}; " +
                $"texture {land.Texture.GetWidth()}x{land.Texture.GetHeight()}");
            Require(landPixel.A > 0.9f,
                "decoded land PNG pixel must land in its cell");
            Color texmapPixel = TerrainVariants.PixelForProbe(key, VariantKind.Texmap, variant, 32, 32);
            Require(texmapPixel.A > 0.9f,
                "decoded texmap PNG pixel must land in its cell");
        }
        finally
        {
            TerrainVariants.Disable(null);
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value)
        {
            throw new InvalidOperationException(message);
        }
    }
}
#endif
