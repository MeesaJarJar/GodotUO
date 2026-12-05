// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Godot;
using GUO.Configuration;
using GUO.Game;
using GUO.Game.GameObjects;
using GUO.Game.Map;
using GUO.Renderer;
using GUO.Renderer.SpeedMode.Shadows;

namespace GUO.Labs.ProceduralTerrain;

/// <summary>
/// L4: the in-game proof of the procedural land material. The chunk mesh bakes
/// a material id into CUSTOM0.w; this lab attaches one canvas ShaderMaterial to
/// the live batcher, and chunk land draws under it. Water and unknown tiles
/// carry 255 and keep the native hued/light path, diamond alpha included.
///
/// This is a canvas-world feature. The default desktop client uses Depth World,
/// which draws land from resident buffers and never reaches the canvas seam;
/// run with --canvas-world (or Compatibility) to see it.
///
/// Off by default. Every entry point returns immediately when disabled, so the
/// default path is unchanged.
/// </summary>
internal static class ProceduralTerrainLab
{
    internal const string ShaderPath =
        "res://src/Labs/ProceduralTerrain/procedural_land.gdshader";
    internal const string MaterialIncludePath =
        "res://src/Labs/ProceduralTerrain/terrain_materials.gdshaderinc";
    internal const string HueIncludePath = "res://src/Render/shaders/uo_hue_core.gdshaderinc";
    private const string MeshShaderPath = "res://src/Render/shaders/uo_hue_mesh.gdshader";

    // One 44 px land tile at about 1.5 m: metres per tile for the mesh domain.
    internal const float DefaultWorldScale = 1.5f;
    internal const float MinWorldScale = 0.25f;
    internal const float MaxWorldScale = 4.0f;
    // Loose flat sprites keep the old pixel-space density.
    internal const float SpriteWorldScale = 0.034f;

    internal static bool Enabled { get; private set; }
    internal static string LastError { get; private set; } = "";
    internal static ShaderMaterial Material { get; private set; }
    internal static float WorldScale { get; private set; } = DefaultWorldScale;
    internal static bool DebugMaterials { get; private set; }
    internal static bool TransitionsEnabled { get; private set; } = true;
    internal static float TransitionBand { get; private set; } = 0.18f;
    private const float TransitionWarp = 0.04f;
    internal static float Exposure { get; private set; } = 1.15f;
    internal static float LightEnergy { get; private set; } = 1.25f;
    internal static float Detail { get; private set; } = 1.0f;
    internal static float NormalStrength { get; private set; } = 0.72f;
    internal static float MoistureBias { get; private set; } = 0.0f;
    internal static float RoughnessScale { get; private set; } = 1.0f;
    internal static float SpecularScale { get; private set; } = 1.0f;
    internal static float HeightStrength { get; private set; } = 1.0f;
    internal static float GameLightMix { get; private set; } = 0.0f;

    internal static readonly Vector3 DefaultLightDirection =
        new Vector3(-0.55f, -0.62f, 0.60f).Normalized();
    internal static float SunMoonBrightness { get; private set; } = 1.0f;
    internal static float ClassicLight { get; private set; } = 1.0f;
    internal static Vector3 LightDirection { get; private set; } = DefaultLightDirection;
    internal static bool SunAngleActive { get; private set; }
    internal static int SunAzimuth { get; private set; }
    internal static int SunAltitude { get; private set; }

    // Loose flat land is drawn as a rect, not a mesh, so it has no CUSTOM0.w.
    // One material per class carries the forced id; a native tile gets null
    // and keeps the ordinary sprite material.
    private static readonly ShaderMaterial[] _looseMaterials = new ShaderMaterial[6];
    // Per-graphic result of the full fallback; null is cached for native/void
    // so loose land does not re-read art or tiledata every frame.
    private static readonly Dictionary<ushort, ShaderMaterial> _looseByGraphic = new();
    private static Shader _shader;
    private static Shader _originalMeshShader;
    // The lab reuses the live batcher's mesh material. The probe overrides
    // this because it has no logged-in GameScene.
    internal static UltimaBatcher2D BatcherOverride;

    // Merged-land bypasses this lab's mesh material. The proof forces those
    // paths off while enabled and restores the player's flags on disable.
    private static bool _rendererFlagsSaved;
    private static bool _savedMergedEnabled;
    private static bool _savedMergedArray;
    private static bool _savedMergedOrdered;
    private static bool _savedMergedCover;

    private static CanvasLayer _gumpLayer;
    private static Label _gumpLabel;
    private static long _gumpNextMs;

    // ---------------------------------------------------------------------
    // Command surface
    // ---------------------------------------------------------------------

    internal static void Command(World world, string[] args)
    {
        string arg = args != null && args.Length > 1
            ? args[1].Trim().ToLowerInvariant()
            : "";

        switch (arg)
        {
            case "on":
                Enable(world);
                break;

            case "off":
                Disable(world);
                break;

            case "status":
                Status(world);
                break;

            case "doctor":
                Doctor(world);
                break;

            case "audit":
                Audit(world);
                break;

            case "debug":
                ToggleDebug(world);
                break;

            case "scale":
                SetScale(world, args);
                break;

            case "transition":
                ConfigureTransition(world, args);
                break;

            case "exposure":
                SetTuning(world, "exposure", "exposure", args, 0.5f, 2.5f, Exposure,
                    value => Exposure = value);
                break;

            case "light":
                SetTuning(world, "light", "light_energy", args, 0.2f, 2.5f,
                    LightEnergy, value => LightEnergy = value);
                break;

            case "detail":
                SetTuning(world, "detail", "detail", args, 0.0f, 2.0f, Detail,
                    value => Detail = value);
                break;

            case "normal":
                SetTuning(world, "normal", "normal_strength", args, 0.0f, 2.0f,
                    NormalStrength, value => NormalStrength = value);
                break;

            case "moisture":
                SetTuning(world, "moisture", "moisture_bias", args, -1.0f, 1.0f,
                    MoistureBias, value => MoistureBias = value);
                break;

            case "roughness":
                SetTuning(world, "roughness", "roughness_scale", args, 0.2f, 2.0f,
                    RoughnessScale, value => RoughnessScale = value);
                break;

            case "specular":
                SetTuning(world, "specular", "specular_scale", args, 0.0f, 3.0f,
                    SpecularScale, value => SpecularScale = value);
                break;

            case "height":
                SetTuning(world, "height", "height_strength", args, 0.0f, 2.0f,
                    HeightStrength, value => HeightStrength = value);
                break;

            case "gamelight":
                SetTuning(world, "gamelight", "game_light_mix", args, 0.0f, 1.0f,
                    GameLightMix, value => GameLightMix = value);
                break;

            case "gump":
                ToggleGump(world);
                break;

            default:
                if (Enabled)
                {
                    Disable(world);
                }
                else
                {
                    Enable(world);
                }

                break;
        }
    }

    internal static void Enable(World world)
    {
        if (Enabled)
        {
            Print(world, "Procedural land shader: already on.");
            return;
        }

        Shader shader = GD.Load<Shader>(ShaderPath);
        if (shader == null)
        {
            Fail(world, "could not load " + ShaderPath);
            return;
        }

        ProceduralLandMaterials.ClearCache();
        _shader = shader;
        CreateLooseMaterials(shader);

        Enabled = true;
        LastError = "";
        bool attached = AdoptMeshMaterial();
        RefreshLighting(world, force: true);
        SaveAndForceRendererFlags(world);

        Print(world, "Procedural land shader: on. Grass 0, dirt 1, sand 2, " +
            "cobblestone 3, rock 5; water/unknown/native 255.");
        Print(world, "Procedural land shader: loose flat land uses six per-class " +
            "materials; meshed land reuses the batcher mesh material.");
        if (!attached)
        {
            Print(world, "Procedural land shader: no live batcher yet; will adopt its mesh material on the next frame.");
        }

        if (DepthWorldProbe.Enabled)
        {
            Print(world, "Procedural land is a canvas lab; run with --canvas-world.");
        }
        else
        {
            Print(world, "Procedural land shader: canvas world active.");
        }
    }

    internal static void Disable(World world)
    {
        bool was = Enabled;
        Enabled = false;
        LastError = "";
        DestroyGump();

        ShaderMaterial material = Material;
        Material = null;

        UltimaBatcher2D batcher = Batcher();
        if (batcher != null && batcher.LandMaterial != null)
        {
            batcher.AdoptLandMaterial(null);
        }

        RestoreMeshShader(material);
        _originalMeshShader = null;
        DisposeLooseMaterials();
        ProceduralLandMaterials.ClearCache();
        RestoreRendererFlags();
        _shader = null;

        if (was)
        {
            Print(world, "Procedural land shader: off.");
        }
    }

    /// <summary>
    /// Main-thread pump; GameScene.Update calls it once per frame. It re-adopts
    /// the batcher's mesh material after a batcher recreation, clears any
    /// legacy LandMaterial hook, and refreshes the status gump.
    /// </summary>
    internal static void Pump(World world)
    {
        if (Enabled)
        {
            UltimaBatcher2D batcher = Batcher();
            if (batcher != null)
            {
                if (!ReferenceEquals(Material, batcher.MeshMaterial))
                {
                    AdoptMeshMaterial();
                }

                if (batcher.LandMaterial != null)
                {
                    batcher.AdoptLandMaterial(null);
                }
            }
            else if (Material != null && !GodotObject.IsInstanceValid(Material))
            {
                Material = null;
            }

            if (Material != null)
            {
                RefreshLighting(world);
            }

            // A perf/probe toggle can turn a merged path back on while the
            // proof is running; keep the chunk-mesh path authoritative.
            if (MergedLand.Enabled || MergedLand.Array || UltimaBatcher2D.MergedCover)
            {
                ForceRendererFlags();
            }
        }

        UpdateGump();
    }

    /// <summary>
    /// Reads the two client light controls the procedural land can see and
    /// pushes only changed values. UO+'s sun/moon slider writes
    /// SpeedModeAmbientBrightness; ClassicUO's light level writes
    /// UseCustomLightLevel/LightLevel and World.Light. The sun-angle override
    /// uses the same FromAngles convention as SpeedMode shadows.
    /// </summary>
    internal static void RefreshLighting(World world, Profile profile = null,
        bool force = false)
    {
        profile ??= ProfileManager.CurrentProfile;
        float sunMoon = profile == null
            ? 1.0f
            : Math.Clamp(profile.SpeedModeAmbientBrightness, 0, 200) * 0.01f;
        float classic = ComputeClassicLight(world, profile);

        Vector3 direction = DefaultLightDirection;
        bool angleActive = profile != null && profile.SunAngleOverride;
        int azimuth = 0;
        int altitude = 0;
        if (angleActive)
        {
            azimuth = profile.SunAzimuth;
            altitude = profile.SunAltitude;
            direction = SunDirectionFromAngles(azimuth, altitude);
        }

        if (force || Math.Abs(sunMoon - SunMoonBrightness) > 1e-5f)
        {
            SunMoonBrightness = sunMoon;
            SetOnLabMaterials("sun_moon_brightness", sunMoon);
        }

        if (force || Math.Abs(classic - ClassicLight) > 1e-5f)
        {
            ClassicLight = classic;
            SetOnLabMaterials("classic_light", classic);
        }

        if (force || direction.DistanceSquaredTo(LightDirection) > 1e-8f)
        {
            LightDirection = direction;
            SetOnLabMaterials("light_direction", direction);
        }

        SunAngleActive = angleActive;
        SunAzimuth = azimuth;
        SunAltitude = altitude;
    }

    /// <summary>
    /// ClassicUO light level in the same 0.03125 scale as IsometricLight.
    /// Custom level off means 1.0 (the lab's own light is unchanged).
    /// </summary>
    internal static float ComputeClassicLight(World world, Profile profile = null)
    {
        profile ??= ProfileManager.CurrentProfile;
        if (profile == null || !profile.UseCustomLightLevel)
        {
            return 1.0f;
        }

        int overall = world?.Light.Overall ?? profile.LightLevel;
        overall = profile.LightLevelType == 1
            ? Math.Min(overall, profile.LightLevel)
            : profile.LightLevel;
        int personal = world?.Light.Personal ?? 0;
        return ClassicLightValue(overall, personal);
    }

    internal static float ClassicLightValue(int overall, int personal) =>
        Math.Clamp(Math.Max(personal, 32 - overall) * 0.03125f, 0.0f, 1.5f);

    internal static Vector3 SunDirectionFromAngles(int azimuthDeg, int altitudeDeg)
    {
        var pinned = SunShadowProjection.FromAngles(azimuthDeg, altitudeDeg);
        float altitude = Math.Clamp(altitudeDeg, 1, 90) * MathF.PI / 180.0f;
        // FromAngles returns the shadow heading (the direction the shadow
        // travels); the shader needs the direction towards the sun, so XY is
        // negated. This is the same convention SpeedModeShadows feeds into
        // PhysicalSunProjection.Create.
        return new Vector3(
            -pinned.Direction.X * MathF.Cos(altitude),
            -pinned.Direction.Y * MathF.Cos(altitude),
            MathF.Sin(altitude)).Normalized();
    }

    internal static string SunAngleText() =>
        SunAngleActive ? $"{SunAzimuth}/{SunAltitude}" : "default";

    private static string LightingText() =>
        $"sunmoon={SunMoonBrightness:0.###} classic={ClassicLight:0.###} " +
        $"sunangle={SunAngleText()}";

    private static void Status(World world)
    {
        UltimaBatcher2D batcher = Batcher();
        bool materialLive = Material != null && GodotObject.IsInstanceValid(Material);
        bool meshHook = batcher != null &&
            ReferenceEquals(batcher.MeshMaterial, Material) &&
            batcher.LandMaterial == null;
        Print(world, $"Procedural land shader: {(Enabled ? "on" : "off")}");
        Print(world, $"  shader: {ShaderPath}");
        Print(world, $"  mesh material: {(materialLive ? "borrowed (under light pass)" : "none")}    " +
            $"batcher: {(batcher != null ? "live" : "missing")}    " +
            $"land hook: {(meshHook ? "attached" : "off")}    " +
            $"LandMaterial: {(batcher?.LandMaterial == null ? "null" : "set")}");
        Print(world, $"  loose flat materials: {LooseMaterialCount()}/6    " +
            $"debug: {(DebugMaterials ? "on" : "off")}");
        Print(world, $"  transitions: {(TransitionsEnabled ? "on" : "off")} " +
            $"band={TransitionBand:0.###} (loose flat land hard-edged)");
        Print(world, $"  world_scale: {WorldScale:0.####} m/tile (44 px tile)    " +
            "native sentinel: 255");
        Print(world, $"  tuning: exposure={Exposure:0.###} light={LightEnergy:0.###} " +
            $"detail={Detail:0.###} normal={NormalStrength:0.###} " +
            $"moisture={MoistureBias:0.###}");
        Print(world, $"  pbr: roughness={RoughnessScale:0.###} " +
            $"specular={SpecularScale:0.###} height={HeightStrength:0.###} " +
            $"gamelight={GameLightMix:0.###}");
        Print(world, "  lighting: " + LightingText());
        Print(world, "  merged: " + MergedFlagsText());
        Print(world, DepthWorldProbe.Enabled
            ? "  render path: Depth World (canvas lab not drawn; use --canvas-world)"
            : "  render path: canvas world");

        if (!string.IsNullOrEmpty(LastError))
        {
            Print(world, "  last error: " + LastError);
        }
    }

    private static void Doctor(World world)
    {
        Shader shader = GD.Load<Shader>(ShaderPath);
        bool shaderOk = shader != null;
        bool materialInclude = Godot.FileAccess.FileExists(MaterialIncludePath);
        bool hueInclude = Godot.FileAccess.FileExists(HueIncludePath);
        UltimaBatcher2D batcher = Batcher();
        bool material = Material != null && GodotObject.IsInstanceValid(Material);
        bool meshHook = batcher != null &&
            ReferenceEquals(batcher.MeshMaterial, Material) &&
            batcher.LandMaterial == null;

        Print(world, "Procedural land shader doctor:");
        Print(world, $"  shader loads: {(shaderOk ? "yes" : "NO")} ({ShaderPath})");
        Print(world, $"  material include present: {(materialInclude ? "yes" : "NO")}");
        Print(world, $"  hue include present: {(hueInclude ? "yes" : "NO")}");
        Print(world, $"  live batcher: {(batcher != null ? "yes" : "no (login scene?)")}");
        Print(world, $"  mesh material borrowed: {(material ? "yes (under light pass)" : "no")}    " +
            $"land hook: {(meshHook ? "attached" : "off")}    " +
            $"LandMaterial: {(batcher?.LandMaterial == null ? "null" : "set")}");
        Print(world, $"  loose flat materials: {LooseMaterialCount()}/6    " +
            $"debug: {(DebugMaterials ? "on" : "off")}");
        Print(world, $"  transitions: {(TransitionsEnabled ? "on" : "off")} " +
            $"band={TransitionBand:0.###} (loose flat land hard-edged)");
        Print(world, $"  tuning: exposure={Exposure:0.###} light={LightEnergy:0.###} " +
            $"detail={Detail:0.###} normal={NormalStrength:0.###} " +
            $"moisture={MoistureBias:0.###}");
        Print(world, $"  pbr: roughness={RoughnessScale:0.###} " +
            $"specular={SpecularScale:0.###} height={HeightStrength:0.###} " +
            $"gamelight={GameLightMix:0.###}");
        Print(world, "  lighting: " + LightingText());
        Print(world, "  merged: " + MergedFlagsText());
        Print(world, $"  render path: {(DepthWorldProbe.Enabled ? "Depth World" : "canvas")}" +
            (DepthWorldProbe.Enabled ? " -- run with --canvas-world" : ""));
        Print(world, "  classifier: grass 0, dirt 1, sand 2, stone 3, forest 0, " +
            "moss 0, snow 5, water 255, unknown 255");
    }

    private static int LooseMaterialCount()
    {
        int count = 0;
        for (int i = 0; i < _looseMaterials.Length; i++)
        {
            ShaderMaterial material = _looseMaterials[i];
            if (material != null && GodotObject.IsInstanceValid(material))
            {
                count++;
            }
        }

        return count;
    }

    private static string MergedFlagsText()
    {
        string current = $"enabled={MergedLand.Enabled}, array={MergedLand.Array}, " +
            $"ordered={MergedLand.Ordered}, cover={UltimaBatcher2D.MergedCover}";
        if (!_rendererFlagsSaved)
        {
            return current;
        }

        return current + $"    saved: enabled={_savedMergedEnabled}, " +
            $"array={_savedMergedArray}, ordered={_savedMergedOrdered}, " +
            $"cover={_savedMergedCover}";
    }

    private static void Audit(World world)
    {
        if (world?.Map == null)
        {
            Print(world, "Procedural land audit: no map.");
            return;
        }

        long total = 0;
        long flatMesh = 0;
        long flatLoose = 0;
        long stretchedMesh = 0;
        long stretchedLoose = 0;
        long nativeWater = 0;
        long nativeVoid = 0;
        long fallbackTexId = 0;
        long fallbackName = 0;
        long fallbackColour = 0;
        var materials = new long[256];
        var nativeExamples = new ushort[8];
        int nativeExampleCount = 0;

        foreach (Chunk chunk in world.Map.GetUsedChunks())
        {
            if (chunk == null)
            {
                continue;
            }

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

                        total++;
                        if (land.InChunkMesh)
                        {
                            if (land.IsStretched)
                            {
                                stretchedMesh++;
                            }
                            else
                            {
                                flatMesh++;
                            }
                        }
                        else if (land.IsStretched)
                        {
                            stretchedLoose++;
                        }
                        else
                        {
                            flatLoose++;
                        }

                        LandClassification classification =
                            ProceduralLandMaterials.ClassifyDetailed(
                                land.OriginalGraphic, land.IsStretched,
                                ProceduralLandMaterials.TexIdOf(land.OriginalGraphic));
                        byte id = ProceduralLandMaterials.Map(classification.Class);
                        materials[id]++;

                        if (id < ProceduralLandMaterials.Native)
                        {
                            switch (classification.Source)
                            {
                                case ProceduralLandSource.TexId:
                                    fallbackTexId++;
                                    break;
                                case ProceduralLandSource.Name:
                                    fallbackName++;
                                    break;
                                case ProceduralLandSource.Colour:
                                    fallbackColour++;
                                    break;
                            }
                        }
                        else if (classification.Class == ProceduralLandClass.Water)
                        {
                            nativeWater++;
                        }
                        else
                        {
                            nativeVoid++;
                            bool seen = false;
                            for (int i = 0; i < nativeExampleCount; i++)
                            {
                                if (nativeExamples[i] == land.OriginalGraphic)
                                {
                                    seen = true;
                                    break;
                                }
                            }

                            if (!seen && nativeExampleCount < nativeExamples.Length)
                            {
                                nativeExamples[nativeExampleCount++] = land.OriginalGraphic;
                            }
                        }
                    }
                }
            }
        }

        Print(world, $"Procedural land audit: land={total} flat mesh={flatMesh}, " +
            $"flat loose={flatLoose}, stretched mesh={stretchedMesh}, " +
            $"stretched loose={stretchedLoose}");
        if (_rendererFlagsSaved)
        {
            Print(world, "  merged=off (enabled/array/cover saved); flat mesh " +
                "uses DrawMeshLayer/DrawMeshSprite -> batcher mesh material (under light pass)");
            Print(world, $"  saved flags: enabled={_savedMergedEnabled}, " +
                $"array={_savedMergedArray}, ordered={_savedMergedOrdered}, " +
                $"cover={_savedMergedCover}");
        }
        else
        {
            Print(world, $"  merged current {MergedFlagsText()}");
        }

        if (Enabled && !_rendererFlagsSaved)
        {
            Print(world, "  WARNING: lab is on but merged flags were not saved/forced");
        }
        Print(world, $"  materials 0:{materials[0]}, 1:{materials[1]}, 2:{materials[2]}, " +
            $"3:{materials[3]}, 4:{materials[4]}, 5:{materials[5]}, " +
            $"255:{materials[ProceduralLandMaterials.Native]}");
        Print(world, $"  transitions: {(TransitionsEnabled ? "on" : "off")} " +
            $"band={TransitionBand:0.###} (loose flat land hard-edged)");
        Print(world, "  lighting: " + LightingText());
        Print(world, $"  native water={nativeWater}, native void={nativeVoid}");
        Print(world, $"  fallback mapped texid={fallbackTexId}, name={fallbackName}, " +
            $"colour={fallbackColour}");

        var examples = new StringBuilder();
        for (int i = 0; i < nativeExampleCount; i++)
        {
            if (examples.Length > 0)
            {
                examples.Append(", ");
            }

            examples.Append("0x").Append(nativeExamples[i].ToString("X4"));
        }

        Print(world, "  native examples: " +
            (examples.Length == 0 ? "none" : examples.ToString()));
    }

    private static void ToggleDebug(World world)
    {
        DebugMaterials = !DebugMaterials;
        SetOnLabMaterials("debug_materials", DebugMaterials);
        Print(world, $"Procedural land shader: debug materials " +
            $"{(DebugMaterials ? "on (flat red, stretched blue, native magenta)" : "off")}.");
        if (DebugMaterials && !Enabled)
        {
            Print(world, "Procedural land shader: debug is set; enable the lab to see it.");
        }
    }

    private static void SetScale(World world, string[] args)
    {
        if (args == null || args.Length < 3 ||
            !float.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture,
                out float value))
        {
            Print(world, $"Procedural land shader: world_scale={WorldScale:0.####} " +
                $"(use scale {MinWorldScale:0.###}..{MaxWorldScale:0.###}).");
            return;
        }

        WorldScale = Math.Clamp(value, MinWorldScale, MaxWorldScale);
        SetOnLabMaterials("world_scale", WorldScale);
        Print(world, $"Procedural land shader: world_scale={WorldScale:0.####} m/tile " +
            "(44 px tile).");
    }

    private static void SetTuning(World world, string label, string uniform,
        string[] args, float min, float max, float current, Action<float> apply)
    {
        if (args == null || args.Length < 3 ||
            !float.TryParse(args[2], NumberStyles.Float,
                CultureInfo.InvariantCulture, out float value))
        {
            Print(world, $"Procedural land shader: {label}={current:0.###} " +
                $"(use {label} {min:0.###}..{max:0.###}).");
            return;
        }

        value = Math.Clamp(value, min, max);
        apply(value);
        SetOnLabMaterials(uniform, value);
        Print(world, $"Procedural land shader: {label}={value:0.###} " +
            $"(clamped {min:0.###}..{max:0.###}).");
    }

    private static void ConfigureTransition(World world, string[] args)
    {
        string value = args != null && args.Length > 2
            ? args[2].Trim().ToLowerInvariant()
            : "";

        if (value == "off")
        {
            TransitionsEnabled = false;
        }
        else if (value == "on")
        {
            TransitionsEnabled = true;
        }
        else if (float.TryParse(value, NumberStyles.Float,
                     CultureInfo.InvariantCulture, out float band))
        {
            TransitionBand = Math.Clamp(band, 0.0f, 0.35f);
            TransitionsEnabled = true;
        }
        else
        {
            Print(world, $"Procedural land shader: transitions " +
                $"{(TransitionsEnabled ? "on" : "off")}, band={TransitionBand:0.###} " +
                $"(use transition on|off|0..0.35).");
            return;
        }

        ApplyTransitionToMain();
        Print(world, $"Procedural land shader: transitions " +
            $"{(TransitionsEnabled ? "on" : "off")}, band={TransitionBand:0.###} " +
            "(loose flat land stays hard-edged).");
    }

    private static void ApplyTransitionToMain()
    {
        if (Material == null)
        {
            return;
        }

        Material.SetShaderParameter("transitions_enabled", TransitionsEnabled);
        Material.SetShaderParameter("transition_band", TransitionBand);
        Material.SetShaderParameter("transition_warp", TransitionWarp);
    }

    private static bool AdoptMeshMaterial()
    {
        UltimaBatcher2D batcher = Batcher();
        ShaderMaterial mesh = batcher?.MeshMaterial;
        if (mesh == null)
        {
            return false;
        }

        batcher.AdoptLandMaterial(null);

        if (ReferenceEquals(Material, mesh))
        {
            return true;
        }

        if (Material != null && GodotObject.IsInstanceValid(Material))
        {
            RestoreMeshShader(Material);
        }

        if (mesh.Shader != _shader)
        {
            _originalMeshShader = mesh.Shader;
        }
        else
        {
            _originalMeshShader ??= GD.Load<Shader>(MeshShaderPath);
        }

        Material = mesh;
        mesh.Shader = _shader;
        ApplyUniforms(mesh, -1, false);
        return true;
    }

    private static void RestoreMeshShader(ShaderMaterial material)
    {
        if (material == null || !GodotObject.IsInstanceValid(material))
        {
            return;
        }

        if (_originalMeshShader != null && material.Shader == _shader)
        {
            material.Shader = _originalMeshShader;
            ClearProceduralUniforms(material);
        }
    }

    private static void ClearProceduralUniforms(ShaderMaterial material)
    {
        material.SetShaderParameter("world_scale", DefaultWorldScale);
        material.SetShaderParameter("sprite_world_scale", SpriteWorldScale);
        material.SetShaderParameter("tile_space", true);
        material.SetShaderParameter("world_offset", Vector2.Zero);
        material.SetShaderParameter("light_direction", DefaultLightDirection);
        material.SetShaderParameter("light_color", new Color(1.00f, 0.95f, 0.86f));
        material.SetShaderParameter("light_energy", 1.25f);
        material.SetShaderParameter("sky_color", new Color(0.46f, 0.57f, 0.72f));
        material.SetShaderParameter("ground_color", new Color(0.19f, 0.16f, 0.12f));
        material.SetShaderParameter("normal_strength", 0.72f);
        material.SetShaderParameter("exposure", 1.15f);
        material.SetShaderParameter("moisture_bias", 0f);
        material.SetShaderParameter("detail", 1f);
        material.SetShaderParameter("roughness_scale", 1f);
        material.SetShaderParameter("specular_scale", 1f);
        material.SetShaderParameter("height_strength", 1f);
        material.SetShaderParameter("game_light_mix", 0f);
        material.SetShaderParameter("sun_moon_brightness", 1f);
        material.SetShaderParameter("classic_light", 1f);
        material.SetShaderParameter("forced_material", -1);
        material.SetShaderParameter("forced_stretched", false);
        material.SetShaderParameter("debug_materials", false);
        material.SetShaderParameter("debug_view", 0);
        material.SetShaderParameter("transitions_enabled", true);
        material.SetShaderParameter("transition_band", 0.18f);
        material.SetShaderParameter("transition_warp", 0.04f);
    }

    private static void SaveAndForceRendererFlags(World world)
    {
        if (!_rendererFlagsSaved)
        {
            _savedMergedEnabled = MergedLand.Enabled;
            _savedMergedArray = MergedLand.Array;
            _savedMergedOrdered = MergedLand.Ordered;
            _savedMergedCover = UltimaBatcher2D.MergedCover;
            _rendererFlagsSaved = true;
        }

        ForceRendererFlags();
        Print(world, "merged land/array/cover forced off for the proof");
    }

    private static void ForceRendererFlags()
    {
        MergedLand.Enabled = false;
        MergedLand.Array = false;
        UltimaBatcher2D.MergedCover = false;
    }

    private static void RestoreRendererFlags()
    {
        if (!_rendererFlagsSaved)
        {
            return;
        }

        MergedLand.Enabled = _savedMergedEnabled;
        MergedLand.Array = _savedMergedArray;
        MergedLand.Ordered = _savedMergedOrdered;
        UltimaBatcher2D.MergedCover = _savedMergedCover;
        _rendererFlagsSaved = false;
    }

    /// <summary>
    /// The loose flat-land material for a graphic, or null for native (255).
    /// Called once per loose flat tile from LandView.DrawFlat.
    /// </summary>
    internal static ShaderMaterial MaterialFor(ushort graphic)
    {
        if (!Enabled)
        {
            return null;
        }

        if (_looseByGraphic.TryGetValue(graphic, out ShaderMaterial cached))
        {
            return cached;
        }

        byte id = ProceduralLandMaterials.Classify(graphic, false,
            ProceduralLandMaterials.TexIdOf(graphic));
        ShaderMaterial material = id < ProceduralLandMaterials.Native &&
            id < _looseMaterials.Length
            ? _looseMaterials[id]
            : null;
        _looseByGraphic[graphic] = material;
        return material;
    }

    private static void CreateLooseMaterials(Shader shader)
    {
        DisposeLooseMaterials();
        _looseByGraphic.Clear();

        for (int id = 0; id < _looseMaterials.Length; id++)
        {
            var material = new ShaderMaterial { Shader = shader };
            ApplyUniforms(material, id, false);
            _looseMaterials[id] = material;
        }
    }

    private static void DisposeLooseMaterials()
    {
        _looseByGraphic.Clear();

        for (int i = 0; i < _looseMaterials.Length; i++)
        {
            ShaderMaterial material = _looseMaterials[i];
            _looseMaterials[i] = null;
            material?.Dispose();
        }
    }

    private static void ApplyUniforms(ShaderMaterial material, int forcedMaterial, bool forcedStretched)
    {
        material.SetShaderParameter("world_scale", WorldScale);
        material.SetShaderParameter("sprite_world_scale", SpriteWorldScale);
        material.SetShaderParameter("tile_space", forcedMaterial < 0);
        material.SetShaderParameter("world_offset", Vector2.Zero);
        material.SetShaderParameter("light_direction", LightDirection);
        material.SetShaderParameter("light_color", new Color(1.00f, 0.95f, 0.86f));
        material.SetShaderParameter("light_energy", LightEnergy);
        material.SetShaderParameter("sky_color", new Color(0.46f, 0.57f, 0.72f));
        material.SetShaderParameter("ground_color", new Color(0.19f, 0.16f, 0.12f));
        material.SetShaderParameter("normal_strength", NormalStrength);
        material.SetShaderParameter("exposure", Exposure);
        material.SetShaderParameter("moisture_bias", MoistureBias);
        material.SetShaderParameter("detail", Detail);
        material.SetShaderParameter("roughness_scale", RoughnessScale);
        material.SetShaderParameter("specular_scale", SpecularScale);
        material.SetShaderParameter("height_strength", HeightStrength);
        material.SetShaderParameter("game_light_mix", GameLightMix);
        material.SetShaderParameter("sun_moon_brightness", SunMoonBrightness);
        material.SetShaderParameter("classic_light", ClassicLight);
        material.SetShaderParameter("forced_material", forcedMaterial);
        material.SetShaderParameter("forced_stretched", forcedStretched);
        material.SetShaderParameter("debug_materials", DebugMaterials);
        material.SetShaderParameter("transitions_enabled",
            forcedMaterial < 0 && TransitionsEnabled);
        material.SetShaderParameter("transition_band", TransitionBand);
        material.SetShaderParameter("transition_warp", TransitionWarp);
    }

    private static void SetOnLabMaterials(string name, Variant value)
    {
        Material?.SetShaderParameter(name, value);
        for (int i = 0; i < _looseMaterials.Length; i++)
        {
            _looseMaterials[i]?.SetShaderParameter(name, value);
        }
    }

    private static UltimaBatcher2D Batcher()
    {
        if (BatcherOverride != null)
        {
            return BatcherOverride;
        }

        try
        {
            return GUO.Client.Game?.SpriteBatch;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Status gump
    // ---------------------------------------------------------------------

    private static void ToggleGump(World world)
    {
        if (_gumpLayer != null && GodotObject.IsInstanceValid(_gumpLayer))
        {
            DestroyGump();
            Print(world, "Procedural land shader: gump off.");
            return;
        }

        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            Print(world, "Procedural land shader: no scene tree for the gump.");
            return;
        }

        var layer = new CanvasLayer { Name = "ProceduralLandStats", Layer = 128 };
        var panel = new PanelContainer
        {
            Name = "Panel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = new Vector2(12, 12),
            CustomMinimumSize = new Vector2(390, 0),
        };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.03f, 0.045f, 0.055f, 0.86f),
            BorderColor = new Color(0.55f, 0.78f, 0.35f, 0.55f),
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
        label.AddThemeColorOverride("font_color", new Color(0.86f, 1f, 0.78f));
        label.AddThemeFontSizeOverride("font_size", 13);

        margin.AddChild(label);
        panel.AddChild(margin);
        layer.AddChild(panel);
        // Deferred: the command can come from a scene _Ready where the root is
        // still busy adding children.
        tree.Root.CallDeferred(Node.MethodName.AddChild, layer);

        _gumpLayer = layer;
        _gumpLabel = label;
        _gumpNextMs = 0;
        UpdateGump(force: true);
        Print(world, "Procedural land shader: gump on.");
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

        long now = System.Environment.TickCount64;
        if (!force && now < _gumpNextMs)
        {
            return;
        }

        _gumpNextMs = now + 250;

        UltimaBatcher2D batcher = Batcher();
        bool meshHook = batcher != null &&
            ReferenceEquals(batcher.MeshMaterial, Material) &&
            batcher.LandMaterial == null;
        var text = new StringBuilder();
        text.Append("PROCEDURAL LAND ").Append(Enabled ? "[ON]" : "[OFF]").AppendLine();
        text.Append("mesh material: ").Append(Material != null ? "borrowed" : "none")
            .Append("    batcher: ").Append(batcher != null ? "live" : "missing")
            .Append("    hook: ")
            .Append(meshHook ? "attached" : "off")
            .AppendLine();
        text.Append("world_scale ").Append(WorldScale.ToString("0.####"))
            .Append(" m/tile    native 255").AppendLine();
        text.Append("debug ").Append(DebugMaterials ? "ON (flat red, stretched blue)"
            : "off").AppendLine();
        text.Append("transitions ").Append(TransitionsEnabled ? "ON" : "off")
            .Append(" band ").Append(TransitionBand.ToString("0.###"))
            .Append("  (loose hard-edged)").AppendLine();
        text.Append("exp ").Append(Exposure.ToString("0.###"))
            .Append("  light ").Append(LightEnergy.ToString("0.###"))
            .Append("  detail ").Append(Detail.ToString("0.###")).AppendLine();
        text.Append("normal ").Append(NormalStrength.ToString("0.###"))
            .Append("  moisture ").Append(MoistureBias.ToString("0.###")).AppendLine();
        text.Append("rough ").Append(RoughnessScale.ToString("0.###"))
            .Append("  spec ").Append(SpecularScale.ToString("0.###"))
            .Append("  height ").Append(HeightStrength.ToString("0.###"))
            .Append("  gamelight ").Append(GameLightMix.ToString("0.###")).AppendLine();
        text.Append("sunmoon ").Append(SunMoonBrightness.ToString("0.###"))
            .Append("  classic ").Append(ClassicLight.ToString("0.###"))
            .Append("  sunangle ").Append(SunAngleText()).AppendLine();
        text.Append("grass 0  dirt 1  sand 2  cobble 3  rock 5").AppendLine();
        text.Append("-uoplandshader off    (canvas world only)");
        _gumpLabel.Text = text.ToString();
    }

    // ---------------------------------------------------------------------
    // Output
    // ---------------------------------------------------------------------

    private static void Fail(World world, string message)
    {
        LastError = message;
        GD.PrintErr("[procedural-land] " + message);
        Print(world, "Procedural land shader: " + message);
    }

    private static void Print(World world, string message)
    {
        if (world != null)
        {
            GameActions.Print(world, message);
        }
        else
        {
            GD.Print("[procedural-land] " + message);
        }
    }
}
#endif
