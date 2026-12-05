// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using GUO.Assets;
using GUO.Game;
using GUO.Game.GameObjects;
using GUO.Game.Managers;
using GUO.Game.Map;
using Color = Godot.Color;
using Environment = System.Environment;
using HttpClient = System.Net.Http.HttpClient;
using HttpClientHandler = System.Net.Http.HttpClientHandler;
using HttpResponseMessage = System.Net.Http.HttpResponseMessage;
using Rectangle = GUO.Compat.Rectangle;
using VariantImage = GUO.Assets.VariantAtlas.VariantImage;

namespace GUO.Labs;

/// <summary>
/// L4: lazy per-tile neural terrain variants. The client asks a local sidecar
/// for one 44x44 (flat) or 64x64 (stretched texmap) PNG per 3x3 material
/// layout and variant index, packs the answers into a 4x4 atlas page per
/// layout, and draws the cell instead of the native land art. Off by default;
/// every entry point returns immediately when disabled, so the default path
/// is byte-for-byte the old one.
///
/// No GPU or model code lives here: the sidecar owns generation. The client
/// only fetches loopback PNGs, decodes them on the main thread and caches.
/// </summary>
internal static class TerrainVariants
{
    internal const int PageSide = 4;
    internal const int PageCells = PageSide * PageSide;
    internal const int LandCell = 44;
    internal const int TexmapCell = 64;
    private const string DefaultServer = "http://127.0.0.1:8767";
    private const string DefaultServerCommand = "python scripts/tile_server.py";
    // The v1 compositor needs the softer mask; a layout-conditioned checkpoint
    // ignores these parameters and keeps the same request shape.
    private const string DefaultLayoutQuery = "&mask_style=soft&keep_ratio=0.35";
    private const string ServerEnv = "GUO_TERRAIN_VARIANTS_SERVER";
    private const string ServerCommandEnv = "GUO_TERRAIN_VARIANTS_SERVER_CMD";

    internal static bool Enabled { get; private set; }
    internal static string LastError { get; private set; } = "";
    internal static int PageLimit
    {
        get => _pageLimit;
        set
        {
            _pageLimit = Math.Clamp(value, 1, 512);
            TrimPages();
        }
    }

    private static int _pageLimit = 256;
    private static int _generation;
    private static string _serverOverride;
    private static bool _failureReported;
    private static long _clock;
    private static HttpClient _http;
    private static readonly object OwnedMarker = new();
    private static ConditionalWeakTable<Land, object> _owned = new();
    private const int MaxInFlight = 4;
    private const int MaxQueued = 512;
    private static int _inFlight;
    private static int _httpGenerated;
    private static int _httpCached;
    private static double _lastRequestMs;
    private static CanvasLayer _gumpLayer;
    private static Label _gumpLabel;
    private static long _gumpNextMs;
    private static readonly Queue<PendingFetch> _queue = new();
    private static readonly Dictionary<PageKey, Page> _pages = new();
    private static readonly Dictionary<RequestKey, HashSet<(int X, int Y)>> _waiting = new();
    private static readonly ConcurrentQueue<Download> _completed = new();
    private static readonly TerrainMaterial[] _layoutScratch = new TerrainMaterial[9];

    /// <summary>One cached 4x4 page. Cells are filled independently as PNG replies arrive.</summary>
    private sealed class Page
    {
        public Image Image;
        public ImageTexture Texture;
        public string LayoutText;
        public VariantImage[] Cells = new VariantImage[PageCells];
        public bool[] Filled = new bool[PageCells];
        public bool[] Pending = new bool[PageCells];
        public long LastUse;
        public int FilledCount;
    }

    private readonly record struct RequestKey(ulong Hash, VariantKind Kind, int Variant)
    {
        public PageKey Page => new(Hash, Kind);
    }

    private readonly record struct PageKey(ulong Hash, VariantKind Kind);

    private readonly record struct Download(RequestKey Request, ushort Graphic, string Layout, byte[] Bytes,
        string Error, int Generation, bool Cached, double ElapsedMs);

    private readonly record struct PendingFetch(RequestKey Request, ushort Graphic, string Layout, int Generation);

    // ---------------------------------------------------------------------
    // Public seams (called from ported files behind #if GUO_LABS)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Called at the head of ChunkMesh.CountLand. Resolves a filled page cell
    /// or asks for one. Never waits: a tile without a cell keeps native art
    /// until the page reply is pumped on the main thread.
    /// </summary>
    public static void Ensure(Land land)
    {
        if (!Enabled || land == null || land.IsDestroyed ||
            !land.AllowedToDraw || land.World?.Map == null)
        {
            return;
        }

        VariantKind kind = land.IsStretched ? VariantKind.Texmap : VariantKind.Land;
        TerrainLayoutKey key = BuildKey(land.World, land.X, land.Y, land.OriginalGraphic,
            land.World.MapIndex);
        if (key.HasUnknown)
        {
            // Transition/blend ids have no single material; keep native art
            // rather than ask the sidecar to paint an Unknown slice.
            if (_owned.Remove(land))
            {
                land.UpdateGraphicBySeason();
            }

            return;
        }

        int variant = VariantIndex(land.X, land.Y);
        VariantImage image = GetCell(key, kind, variant);
        if (image != null)
        {
            land.ThemedVariant = image;
            _owned.AddOrUpdate(land, OwnedMarker);
            return;
        }

        // A page that was evicted under this tile: restore the native/theme
        // look before falling back. Otherwise the stale page texture stays.
        if (_owned.Remove(land))
        {
            land.UpdateGraphicBySeason();
        }

        Request(land.World, key, kind, variant, land.OriginalGraphic, land.X, land.Y);
    }

    /// <summary>
    /// VariantAtlas.Resolve seam, after previews and before themed files. It
    /// returns only a cached cell; requests are made by <see cref="Ensure"/>.
    /// </summary>
    public static VariantImage Resolve(World world, int x, int y, VariantKind kind, ushort graphic)
    {
        if (!Enabled)
        {
            return null;
        }

        if (kind == VariantKind.Land && IsStretchedAt(world, x, y, graphic))
        {
            kind = VariantKind.Texmap;
        }

        TerrainLayoutKey key = BuildKey(world, x, y, graphic, world?.MapIndex ?? -1);
        return key.HasUnknown ? null : GetCell(key, kind, VariantIndex(x, y));
    }

    /// <summary>Main-thread pump; GameScene.Update calls it once per frame.</summary>
    public static void Pump(World world)
    {
        UpdateGump();
        if (!Enabled)
        {
            while (_completed.TryDequeue(out _))
            {
            }

            return;
        }

        bool touched = false;
        while (_completed.TryDequeue(out Download download))
        {
            if (download.Generation != _generation)
            {
                continue;
            }

            if (Apply(world, download))
            {
                touched = true;
            }
        }

        // A screen can select hundreds of page cells at once. Firing one HTTP
        // request per cell exhausted the local ephemeral ports and made the
        // sidecar look unreachable, so keep a small window and queue the rest.
        while (_inFlight < MaxInFlight && _queue.Count > 0)
        {
            PendingFetch pending = _queue.Dequeue();
            if (pending.Generation != _generation)
            {
                continue;
            }

            Interlocked.Increment(ref _inFlight);
            _ = Fetch(pending.Request, pending.Graphic, pending.Layout, pending.Generation);
        }

        if (touched)
        {
            ThemeManager.Touch();
        }
    }

    // ---------------------------------------------------------------------
    // Command surface
    // ---------------------------------------------------------------------

    internal static void Command(World world, string[] args)
    {
        string arg = args != null && args.Length > 1 ? args[1].Trim().ToLowerInvariant() : "";
        switch (arg)
        {
            case "on":
                Enable(world);
                Print(world, "Neural terrain variants: on.");
                break;

            case "off":
                Disable(world);
                Print(world, "Neural terrain variants: off.");
                break;

            case "doctor":
                Doctor(world);
                break;

            case "retry":
                Retry(world);
                break;

            case "status":
                Status(world);
                break;

            case "gump":
                ToggleGump(world);
                break;

            default:
                if (Enabled)
                {
                    Disable(world);
                    Print(world, "Neural terrain variants: off.");
                }
                else
                {
                    Enable(world);
                    Print(world, "Neural terrain variants: on.");
                }

                break;
        }
    }

    internal static void Enable(World world, string server = null)
    {
        if (Enabled)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(server))
        {
            _serverOverride = server.TrimEnd('/');
        }

        Enabled = true;
        _generation++;
        _failureReported = false;
        LastError = "";
        _http ??= new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        })
        {
            // A whole 3x3 tile is generated by a slow external model; a queued
            // reply can take far longer than a normal HTTP request. A short
            // timeout here looked like "sidecar unreachable" while it was busy.
            Timeout = TimeSpan.FromSeconds(180),
        };

        WalkLands(world, Ensure);
        ThemeManager.Touch();
    }

    internal static void Disable(World world)
    {
        Enabled = false;
        _generation++;
        _failureReported = false;
        LastError = "";

        while (_completed.TryDequeue(out _))
        {
        }
        _queue.Clear();

        if (world?.Map != null)
        {
            // Re-resolve with the lab off. This restores themes and seasons for
            // every land, including a page image whose page has since evicted.
            WalkLands(world, land => land.UpdateGraphicBySeason());
            ThemeManager.Touch();
        }

        _pages.Clear();
        _waiting.Clear();
        _owned = new ConditionalWeakTable<Land, object>();
        DestroyGump();
    }

    private static void Retry(World world)
    {
        _generation++;
        _failureReported = false;
        LastError = "";
        _pages.Clear();
        _waiting.Clear();
        _queue.Clear();
        _owned = new ConditionalWeakTable<Land, object>();
        if (Enabled)
        {
            WalkLands(world, Ensure);
            ThemeManager.Touch();
        }

        Print(world, "Neural terrain variants: retry queued.");
    }

    private static int FilledCells()
    {
        int cells = 0;
        foreach (Page page in _pages.Values)
        {
            cells += page.FilledCount;
        }

        return cells;
    }

    private static void Status(World world)
    {
        Print(world,
            $"Neural terrain variants: {(Enabled ? "on" : "off")}; pages {_pages.Count}/{_pageLimit}; " +
            $"filled cells {FilledCells()}; waiting {_waiting.Count}; in-flight {_inFlight}/{MaxInFlight}; " +
            $"queued {_queue.Count}; http {_httpGenerated} generated, {_httpCached} cached; " +
            $"last {_lastRequestMs:F0} ms.");
        if (!string.IsNullOrEmpty(LastError))
        {
            Print(world, LastError);
        }
    }

    private static void ToggleGump(World world)
    {
        if (_gumpLayer != null && GodotObject.IsInstanceValid(_gumpLayer))
        {
            DestroyGump();
            Print(world, "Neural terrain variants: gump off.");
            return;
        }

        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            Print(world, "Neural terrain variants: no scene tree for the gump.");
            return;
        }

        var layer = new CanvasLayer { Name = "TerrainVariantsStats", Layer = 128 };
        var panel = new PanelContainer
        {
            Name = "Panel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = new Vector2(12, 12),
            CustomMinimumSize = new Vector2(360, 0),
        };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.03f, 0.045f, 0.055f, 0.86f),
            BorderColor = new Color(0.25f, 0.85f, 0.55f, 0.55f),
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 4,
            CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4,
            CornerRadiusBottomRight = 4,
        };
        panel.AddThemeStyleboxOverride("panel", style);

        var margin = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        margin.AddThemeConstantOverride("margin_left", 10);
        margin.AddThemeConstantOverride("margin_right", 10);
        margin.AddThemeConstantOverride("margin_top", 8);
        margin.AddThemeConstantOverride("margin_bottom", 8);

        var label = new Label
        {
            Name = "Text",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride("font_color", new Color(0.82f, 1f, 0.88f));
        label.AddThemeFontSizeOverride("font_size", 13);

        margin.AddChild(label);
        panel.AddChild(margin);
        layer.AddChild(panel);
        // Deferred: the command can be invoked from a scene _Ready (the probe
        // does), where the root is still busy setting up children.
        tree.Root.CallDeferred(Node.MethodName.AddChild, layer);

        _gumpLayer = layer;
        _gumpLabel = label;
        _gumpNextMs = 0;
        UpdateGump(force: true);
        Print(world, "Neural terrain variants: gump on.");
    }

    private static void DestroyGump()
    {
        if (_gumpLayer != null && GodotObject.IsInstanceValid(_gumpLayer))
        {
            _gumpLayer.QueueFree();
        }

        _gumpLayer = null;
        _gumpLabel = null;
    }

    private static void UpdateGump(bool force = false)
    {
        if (_gumpLabel == null || !GodotObject.IsInstanceValid(_gumpLabel))
        {
            return;
        }

        long now = Environment.TickCount64;
        if (!force && now < _gumpNextMs)
        {
            return;
        }

        _gumpNextMs = now + 250;
        _gumpLabel.Text = BuildGumpText();
    }

    private static string BuildGumpText()
    {
        var text = new StringBuilder();
        text.Append("NEURAL TERRAIN ").AppendLine(Enabled ? "[ON]" : "[OFF]");
        text.Append("pages ").Append(_pages.Count).Append('/').Append(_pageLimit)
            .Append("    cells ").Append(FilledCells())
            .Append('/').Append(_pages.Count * PageCells).AppendLine();
        text.Append("waiting ").Append(_waiting.Count)
            .Append("    in-flight ").Append(_inFlight).Append('/').Append(MaxInFlight)
            .Append("    queue ").Append(_queue.Count).AppendLine();
        text.Append("http ").Append(_httpGenerated).Append(" generated, ")
            .Append(_httpCached).Append(" cached").AppendLine();
        text.Append("last ").Append(_lastRequestMs.ToString("F1")).Append(" ms");
        if (!string.IsNullOrEmpty(LastError))
        {
            text.AppendLine().Append("error: ").Append(LastError);
        }

        text.AppendLine().Append("server: ").Append(ServerUrl);
        return text.ToString();
    }

    private static void Doctor(World world)
    {
        Print(world, "Neural terrain variants doctor (L4, off by default):");
        Print(world, $"  state: {(Enabled ? "on" : "off")}");
        Print(world, $"  server: {ServerUrl}");
        Print(world, $"  start the sidecar: {ServerCommand}");
        Print(world, $"  override: set {ServerEnv} and {ServerCommandEnv}");
        Print(world, $"  pages: {_pages.Count}/{_pageLimit}; waiting requests: {_waiting.Count}");
        if (!string.IsNullOrEmpty(LastError))
        {
            Print(world, $"  last error: {LastError}");
        }
    }

    private static void Print(World world, string message)
    {
        if (world != null)
        {
            GameActions.Print(world, message);
        }
        else
        {
            GD.Print("[terrain-variants] " + message);
        }
    }

    // ---------------------------------------------------------------------
    // Classification, layout and variant keys
    // ---------------------------------------------------------------------

    /// <summary>
    /// MapGen's land materials, reduced to the classes the sidecar paints.
    /// Tables and ranges copied from tools/mapgen:
    ///   - tools/mapgen/MapGen/Data/TileTables.cs and
    ///     tools/mapgen/MapGen/presets/tile-tables.default.json (interior pools)
    ///   - tools/mapgen/MapGen/IR/LandIdClassifier.cs (sand, dirt and forest ranges)
    ///   - tools/mapgen/MapGen/presets/transitions.guo.json (edge families)
    /// Transition ids are deliberately Unknown: the sidecar should not learn a
    /// seam tile as a whole material. 0x3DEB-0x3DEF stay Moss because MapGen's
    /// Swamp interior pool includes them even though some also draw edges.
    /// </summary>
    internal static TerrainMaterial Classify(ushort graphic)
    {
        if (graphic >= 0x03 && graphic <= 0x06)
        {
            return TerrainMaterial.Grass;
        }

        if ((graphic >= 0x16 && graphic <= 0x1D) ||
            (graphic >= 0x47 && graphic <= 0x49))
        {
            return TerrainMaterial.Sand;
        }

        if ((graphic >= 0x71 && graphic <= 0x78) ||
            (graphic >= 0x9E && graphic <= 0xA7) ||
            (graphic >= 0x16E && graphic <= 0x172))
        {
            return TerrainMaterial.Dirt;
        }

        if (graphic >= 0xAC && graphic <= 0xAF)
        {
            return TerrainMaterial.Forest;
        }

        if (graphic >= 0xA8 && graphic <= 0xAB)
        {
            return TerrainMaterial.Water;
        }

        if (graphic >= 0xC4 && graphic <= 0xC7)
        {
            return TerrainMaterial.Forest;
        }

        if (graphic >= 0x11A && graphic <= 0x11D)
        {
            return TerrainMaterial.Snow;
        }

        if (graphic >= 0x22C && graphic <= 0x22F)
        {
            return TerrainMaterial.Stone;
        }

        if (graphic >= 0x3DEB && graphic <= 0x3DEF)
        {
            return TerrainMaterial.Moss;
        }

        if (IsTransition(graphic))
        {
            return TerrainMaterial.Unknown;
        }

        return ClassifyName(LandName(graphic));
    }

    private static TerrainMaterial ClassifyName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return TerrainMaterial.Unknown;
        }

        name = name.Trim().ToLowerInvariant();
        if (name == "noname" || name.Contains("transition") || name.Contains("blend") ||
            name.Contains(" to ") || name.Contains("edge"))
        {
            return TerrainMaterial.Unknown;
        }

        if (name.Contains("grass"))
        {
            return TerrainMaterial.Grass;
        }

        if (name.Contains("dirt"))
        {
            return TerrainMaterial.Dirt;
        }

        if (name.Contains("sand"))
        {
            return TerrainMaterial.Sand;
        }

        if (name.Contains("rock") || name.Contains("stone") || name.Contains("mountain"))
        {
            return TerrainMaterial.Stone;
        }

        if (name.Contains("forest") || name.Contains("jungle") || name.Contains("tree"))
        {
            return TerrainMaterial.Forest;
        }

        if (name.Contains("swamp") || name.Contains("moss") || name.Contains("bog"))
        {
            return TerrainMaterial.Moss;
        }

        if (name.Contains("water") || name.Contains("wet"))
        {
            return TerrainMaterial.Water;
        }

        if (name.Contains("snow") || name.Contains("ice"))
        {
            return TerrainMaterial.Snow;
        }

        return TerrainMaterial.Unknown;
    }

    private static string LandName(ushort graphic)
    {
        try
        {
            GUO.Assets.TileDataLoader loader = GUO.Client.Game?.UO?.FileManager?.TileData;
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

    /// <summary>
    /// Edge/blend families from transitions.guo.json (2026-11-22). Interior
    /// pools are checked first; these ranges only keep the tiledata name
    /// fallback from claiming a seam tile is whole material.
    /// </summary>
    private static bool IsTransition(ushort id)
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

    /// <summary>
    /// Nine material classes in NW N NE W C E SW S SE order, then the centre
    /// original graphic and facet. FNV-1a is stable across runs and processes.
    /// </summary>
    private static TerrainLayoutKey BuildKey(World world, int x, int y, ushort graphic, int facet)
    {
        _layoutScratch[0] = MaterialAt(world, x - 1, y - 1);
        _layoutScratch[1] = MaterialAt(world, x, y - 1);
        _layoutScratch[2] = MaterialAt(world, x + 1, y - 1);
        _layoutScratch[3] = MaterialAt(world, x - 1, y);
        _layoutScratch[4] = Classify(graphic);
        _layoutScratch[5] = MaterialAt(world, x + 1, y);
        _layoutScratch[6] = MaterialAt(world, x - 1, y + 1);
        _layoutScratch[7] = MaterialAt(world, x, y + 1);
        _layoutScratch[8] = MaterialAt(world, x + 1, y + 1);
        return HashMaterials(_layoutScratch, graphic, facet);
    }

    private static TerrainMaterial MaterialAt(World world, int x, int y)
    {
        if (world?.Map == null || x < 0 || y < 0)
        {
            return TerrainMaterial.Unknown;
        }

        GameObject obj = world.Map.GetTile(x, y, false);
        for (; obj != null; obj = obj.TNext)
        {
            if (obj is Land land)
            {
                return Classify(land.OriginalGraphic);
            }
        }

        return TerrainMaterial.Unknown;
    }

    internal static TerrainLayoutKey KeyFromMaterials(
        IReadOnlyList<TerrainMaterial> materials, ushort graphic, int facet)
    {
        TerrainLayoutKey key = HashMaterials(materials, graphic, facet);
        return key with { Text = TextForMaterials(materials, graphic, facet) };
    }

    private static TerrainLayoutKey HashMaterials(
        IReadOnlyList<TerrainMaterial> materials, ushort graphic, int facet)
    {
        _ = graphic; // kept in the signature for the sidecar request / probes
        Span<byte> classes = stackalloc byte[9];
        bool unknown = false;
        if (materials != null && materials.Count == 9)
        {
            for (int i = 0; i < 9; i++)
            {
                byte value = (byte)Math.Clamp((int)materials[i], 0, 8);
                classes[i] = value;
                unknown |= value == 8;
            }
        }

        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < classes.Length; i++)
        {
            hash ^= classes[i];
            hash *= 1099511628211UL;
        }

        // The finetuned sidecar reads the nine classes, not the centre art:
        // one page serves every grass/stone/... graphic with the same layout.
        // The facet stays in the key so different maps cannot share pages.
        hash ^= (byte)(facet & 0xFF);
        hash *= 1099511628211UL;
        hash ^= (byte)((facet >> 8) & 0xFF);
        hash *= 1099511628211UL;
        hash ^= (byte)((facet >> 16) & 0xFF);
        hash *= 1099511628211UL;
        hash ^= (byte)((facet >> 24) & 0xFF);
        hash *= 1099511628211UL;

        return new TerrainLayoutKey(hash, null, unknown);
    }

    private static string TextForMaterials(IReadOnlyList<TerrainMaterial> materials, ushort graphic, int facet)
    {
        string text = "0,0,0,0,0,0,0,0,0";
        if (materials != null && materials.Count == 9)
        {
            var parts = new string[9];
            for (int i = 0; i < 9; i++)
            {
                byte value = (byte)Math.Clamp((int)materials[i], 0, 8);
                parts[i] = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            text = string.Join(",", parts);
        }

        // The sidecar takes the nine classes as a comma-separated list; the
        // centre graphic is a separate query parameter, and the facet is only
        // part of the client-side page key.
        return text;
    }

    /// <summary>Stable per-tile variant in 0..15, independent of layout and kind.</summary>
    internal static int VariantIndex(int x, int y)
    {
        ulong hash = 14695981039346656037UL;
        hash ^= (byte)x;
        hash *= 1099511628211UL;
        hash ^= (byte)(x >> 8);
        hash *= 1099511628211UL;
        hash ^= (byte)y;
        hash *= 1099511628211UL;
        hash ^= (byte)(y >> 8);
        hash *= 1099511628211UL;
        return (int)(hash % PageCells);
    }

    private static bool IsStretchedAt(World world, int x, int y, ushort graphic)
    {
        if (world?.Map != null)
        {
            GameObject obj = world.Map.GetTile(x, y, false);
            for (; obj != null; obj = obj.TNext)
            {
                if (obj is Land land)
                {
                    return land.IsStretched;
                }
            }
        }

        // Land.Create calls UpdateGraphicBySeason before the tile is linked;
        // use the same creation rule so its first resolve picks the texmap.
        try
        {
            GUO.Assets.TileDataLoader loader = GUO.Client.Game?.UO?.FileManager?.TileData;
            if (loader != null)
            {
                LandTiles[] data = loader.LandData;
                if (graphic < data.Length)
                {
                    return data[graphic].TexID == 0 && data[graphic].IsWet;
                }
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    internal static int CellSize(VariantKind kind) => kind == VariantKind.Texmap ? TexmapCell : LandCell;

    // ---------------------------------------------------------------------
    // Page cache and requests
    // ---------------------------------------------------------------------

    private static VariantImage GetCell(TerrainLayoutKey key, VariantKind kind, int variant)
    {
        if (!_pages.TryGetValue(new PageKey(key.Hash, kind), out Page page))
        {
            return null;
        }

        page.LastUse = ++_clock;
        return page.Filled[variant] ? page.Cells[variant] : null;
    }

    private static Page GetOrCreatePage(ulong hash, VariantKind kind)
    {
        var pageKey = new PageKey(hash, kind);
        if (_pages.TryGetValue(pageKey, out Page page))
        {
            page.LastUse = ++_clock;
            return page;
        }

        TrimPages(true);
        int cell = CellSize(kind);
        int size = cell * PageSide;
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        var texture = ImageTexture.CreateFromImage(image);
        page = new Page
        {
            Image = image,
            Texture = texture,
            LastUse = ++_clock,
        };
        _pages[pageKey] = page;
        return page;
    }

    private static bool HasPending(Page page)
    {
        for (int i = 0; i < PageCells; i++)
        {
            if (page.Pending[i])
            {
                return true;
            }
        }

        return false;
    }

    private static void TrimPages(bool leaveRoom = false)
    {
        int keep = leaveRoom ? _pageLimit - 1 : _pageLimit;
        if (keep < 0)
        {
            keep = 0;
        }

        while (_pages.Count > keep)
        {
            PageKey oldestKey = default;
            Page oldest = null;
            foreach (KeyValuePair<PageKey, Page> entry in _pages)
            {
                // Never evict a page whose cell request is in flight: that is
                // what made filled cells bounce back to native art.
                if (HasPending(entry.Value))
                {
                    continue;
                }

                if (oldest == null || entry.Value.LastUse < oldest.LastUse)
                {
                    oldest = entry.Value;
                    oldestKey = entry.Key;
                }
            }

            if (oldest == null)
            {
                // Every page has a request in flight; allow a temporary
                // overflow rather than throwing away the work.
                break;
            }

            _pages.Remove(oldestKey);
        }
    }

    private static void Request(World world, TerrainLayoutKey key, VariantKind kind,
        int variant, ushort graphic, int x, int y)
    {
        var request = new RequestKey(key.Hash, kind, variant);
        Page page = GetOrCreatePage(key.Hash, kind);
        if (page.Filled[variant])
        {
            return;
        }

        if (page.LayoutText == null)
        {
            page.LayoutText = key.Text ?? TextForMaterials(_layoutScratch, graphic,
                world?.MapIndex ?? -1);
        }

        if (!_waiting.TryGetValue(request, out HashSet<(int X, int Y)> coords))
        {
            coords = new HashSet<(int X, int Y)>();
            _waiting[request] = coords;
        }

        // Keep the dirty list bounded; the page still serves every tile, and a
        // later mesh build asks again for any coordinate missed.
        if (coords.Count < 4096)
        {
            coords.Add((x, y));
        }

        if (page.Pending[variant])
        {
            return;
        }

        // A screen can select thousands of class layouts; keep the queue
        // bounded. A later mesh build asks again for anything dropped here.
        if (_queue.Count >= MaxQueued)
        {
            return;
        }

        page.Pending[variant] = true;
        _queue.Enqueue(new PendingFetch(request, graphic, page.LayoutText, _generation));
    }

    private static async Task Fetch(RequestKey request, ushort graphic, string layout, int generation)
    {
        byte[] bytes = null;
        string error = null;
        bool cached = false;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            string kind = request.Kind == VariantKind.Texmap ? "texmap" : "land";
            string url = $"{ServerUrl}/api/layout?layout={Uri.EscapeDataString(layout)}" +
                $"&graphic={graphic}&variant={request.Variant}&kind={kind}{DefaultLayoutQuery}";
            using HttpResponseMessage response = await _http.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                error = $"the sidecar answered {(int)response.StatusCode}";
            }
            else
            {
                bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (response.Headers.TryGetValues("X-Tile-Cached", out var values))
                {
                    foreach (string value in values)
                    {
                        cached = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    }
                }
            }
        }
        catch (TaskCanceledException)
        {
            error = "the sidecar timed out while generating; it is still working";
        }
        catch (HttpRequestException)
        {
            error = "the sidecar is unreachable";
        }
        catch (IOException)
        {
            error = "the sidecar connection failed";
        }
        catch (Exception)
        {
            error = "the sidecar request failed";
        }

        if (generation == _generation)
        {
            _completed.Enqueue(new Download(request, graphic, layout, bytes, error, generation,
                cached, stopwatch.Elapsed.TotalMilliseconds));
        }

        Interlocked.Decrement(ref _inFlight);
    }

    private static bool Apply(World world, Download download)
    {
        if (download.Bytes == null || download.Bytes.Length == 0)
        {
            string message = download.Error == "the sidecar is unreachable"
                ? $"{download.Error} at {ServerUrl}. Start it with: {ServerCommand}"
                : $"{download.Error} at {ServerUrl}.";
            Fail(world, message);
            if (_pages.TryGetValue(download.Request.Page, out Page failedPage))
            {
                failedPage.Pending[download.Request.Variant] = false;
            }

            _waiting.Remove(download.Request);
            return false;
        }

        // If the page was evicted while this request was in flight, drop the
        // reply instead of recreating the page and evicting another one. The
        // next mesh build will request it again if the tile is still visible.
        if (!_pages.TryGetValue(download.Request.Page, out Page page))
        {
            _waiting.Remove(download.Request);
            return false;
        }

        page.LastUse = ++_clock;
        int cell = CellSize(download.Request.Kind);
        using var image = new Image();
        if (image.LoadPngFromBuffer(download.Bytes) != Error.Ok ||
            image.GetWidth() <= 0 || image.GetHeight() <= 0)
        {
            Fail(world, $"the sidecar returned a PNG the client could not decode. Start a fresh " +
                $"sidecar with: {ServerCommand}");
            page.Pending[download.Request.Variant] = false;
            _waiting.Remove(download.Request);
            return false;
        }

        if (image.GetFormat() != Image.Format.Rgba8)
        {
            image.Convert(Image.Format.Rgba8);
        }

        if (image.GetWidth() != cell || image.GetHeight() != cell)
        {
            image.Resize(cell, cell, Image.Interpolation.Nearest);
        }

        int cx = download.Request.Variant % PageSide;
        int cy = download.Request.Variant / PageSide;
        var destination = new Vector2I(cx * cell, cy * cell);
        page.Image.BlitRect(image, new Rect2I(0, 0, cell, cell), destination);
        page.Texture.Update(page.Image);
        page.Filled[download.Request.Variant] = true;
        page.Pending[download.Request.Variant] = false;
        page.FilledCount++;
        if (download.Cached)
        {
            _httpCached++;
        }
        else
        {
            _httpGenerated++;
        }

        _lastRequestMs = download.ElapsedMs;
        page.Cells[download.Request.Variant] ??= new VariantImage
        {
            Texture = page.Texture,
            Uv = new Rectangle(cx * cell, cy * cell, cell, cell),
            Width = cell,
            Height = cell,
        };
        LastError = "";
        _failureReported = false;

        if (_waiting.Remove(download.Request, out HashSet<(int X, int Y)> coords))
        {
            foreach ((int x, int y) in coords)
            {
                Chunk chunk = world?.Map?.GetChunk(x, y, false);
                if (chunk != null)
                {
                    chunk.Mesh.IsDirty = true;
                }
            }
        }

        return true;
    }

    private static void Fail(World world, string message)
    {
        LastError = message;
        if (_failureReported)
        {
            return;
        }

        _failureReported = true;
        Print(world, "Neural terrain variants: " + message);
    }

    private static void WalkLands(World world, Action<Land> action)
    {
        if (world?.Map == null)
        {
            return;
        }

        foreach (Chunk chunk in world.Map.GetUsedChunks())
        {
            if (chunk == null)
            {
                continue;
            }

            bool dirty = false;
            for (int x = 0; x < 8; x++)
            {
                for (int y = 0; y < 8; y++)
                {
                    for (GameObject obj = chunk.GetHeadObject(x, y); obj != null; obj = obj.TNext)
                    {
                        if (obj is not Land land)
                        {
                            continue;
                        }

                        VariantImage beforeVariant = land.ThemedVariant;
                        ushort beforeGraphic = land.Graphic;
                        action(land);
                        if (!ReferenceEquals(beforeVariant, land.ThemedVariant) ||
                            beforeGraphic != land.Graphic)
                        {
                            dirty = true;
                        }
                    }
                }
            }

            if (dirty)
            {
                chunk.Mesh.IsDirty = true;
            }
        }
    }

    internal static string ServerUrl
    {
        get
        {
            string env = Environment.GetEnvironmentVariable(ServerEnv);
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env.TrimEnd('/');
            }

            return _serverOverride ?? DefaultServer;
        }
    }

    internal static string ServerCommand
    {
        get
        {
            string env = Environment.GetEnvironmentVariable(ServerCommandEnv);
            return string.IsNullOrWhiteSpace(env) ? DefaultServerCommand : env;
        }
    }

    // ---------------------------------------------------------------------
    // Probe helpers (headless contract checks; no network unless asked)
    // ---------------------------------------------------------------------

    internal static int PageCountForProbe => _pages.Count;

    internal static bool GumpVisibleForProbe =>
        _gumpLayer != null && GodotObject.IsInstanceValid(_gumpLayer);

    internal static int CellCountForProbe
    {
        get
        {
            int cells = 0;
            foreach (Page page in _pages.Values)
            {
                cells += page.FilledCount;
            }

            return cells;
        }
    }

    internal static TerrainLayoutKey KeyForProbe(TerrainMaterial[] materials, ushort graphic, int facet) =>
        KeyFromMaterials(materials, graphic, facet);

    internal static VariantImage CellForProbe(TerrainLayoutKey key, VariantKind kind, int variant) =>
        GetCell(key, kind, variant);

    internal static Color PixelForProbe(TerrainLayoutKey key, VariantKind kind, int variant,
        int x, int y)
    {
        if (!_pages.TryGetValue(new PageKey(key.Hash, kind), out Page page) ||
            !page.Filled[variant])
        {
            return new Color(0, 0, 0, 0);
        }

        int cell = CellSize(kind);
        int cx = variant % PageSide;
        int cy = variant / PageSide;
        return page.Image.GetPixel(cx * cell + x, cy * cell + y);
    }

    internal static bool InjectCellForProbe(TerrainLayoutKey key, VariantKind kind, int variant,
        Color color)
    {
        if (!Enabled)
        {
            return false;
        }

        Page page = GetOrCreatePage(key.Hash, kind);
        int cell = CellSize(kind);
        int cx = variant % PageSide;
        int cy = variant / PageSide;
        page.Image.FillRect(new Rect2I(cx * cell, cy * cell, cell, cell), color);
        page.Texture.Update(page.Image);
        page.Filled[variant] = true;
        page.Pending[variant] = false;
        page.FilledCount++;
        page.Cells[variant] ??= new VariantImage
        {
            Texture = page.Texture,
            Uv = new Rectangle(cx * cell, cy * cell, cell, cell),
            Width = cell,
            Height = cell,
        };
        return true;
    }

    internal static bool RequestForProbe(TerrainLayoutKey key, VariantKind kind, int variant,
        ushort graphic)
    {
        if (!Enabled)
        {
            return false;
        }

        Request(null, key, kind, variant, graphic, 0, 0);
        return true;
    }
}

/// <summary>Materials the sidecar paints. IDs are part of the layout hash.</summary>
internal enum TerrainMaterial : byte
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

internal readonly record struct TerrainLayoutKey(ulong Hash, string Text, bool HasUnknown = false);
#endif
