// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned, shared desktop/touch/controller surface (ADR-uoplus-settings).
// Task 1136: one gump class, focused by GuoSection. Each section builds, applies
// and resets only its own controls; GuoSection.All is every section (legacy UO+).
using System;
using System.Collections.Generic;
using GUO.Configuration;
using GUO.Game.Managers;
using GUO.Game.UI.Controls;

namespace GUO.Game.UI.Gumps;

internal sealed class UoPlusOptionsGump : Gump
{
    private readonly Profile _profile;
    private readonly GuoSection _section;
    private readonly bool _lighting, _weather, _worldSection;
    private Checkbox _speedMode; // PORT DEVIATION (GUO): ADR-0048
    private HSliderBar _speedNightFloor,_speedSoften;
    // PORT DEVIATION (GUO): light shaping (range/brightness, sun/moon).
    private HSliderBar _speedLightRange,_speedLightBrightness,_speedAmbientBrightness,_speedLightEnergy;
    // PORT DEVIATION (GUO): one simulated day drives the sun; the manual sun
    // and Sun / moon brightness sliders are overrides ignored while this is on.
    private HSliderBar _speedTimeOfDay;
    private Checkbox _speedTimeOfDayAuto;
    // PORT DEVIATION (GUO): parallel Atmosphere layer.
    private Checkbox _atmoEnabled,_atmoShafts;
    private HSliderBar _atmoMoteDensity,_atmoMoteLightCatch,_atmoMoteSize,_atmoMoteSizeMax,_atmoMoteDrift,_atmoParticleCap;
    private Combobox _atmoFogLayers;
    private HSliderBar _atmoFogDensity,_atmoFogDistance,_atmoMistDensity,_atmoMistHeight,_atmoShaftStrength,_atmoShaftLength,_atmoShaftDecay,_atmoWind;
    private Checkbox _realtimeLights;
#if GUO_LABS
    private Checkbox _localClock;
    private HSliderBar _localClockHour;
#endif
    // PORT DEVIATION (GUO): ADR-0048; staged shadow/window children.
    private Combobox _speedLampShadows;
    private Checkbox _speedSunShadows,_speedWindowLight;
    // PORT DEVIATION (GUO): normal-facing and ambient occlusion (speed mode).
    private Checkbox _speedNormalMaps,_speedAo,_cursorLight;
    private HSliderBar _cursorLightHeight;
    private Checkbox _sunAngleOverride;
    private HSliderBar _sunAzimuth,_sunAltitude,_lightShafts;    private HSliderBar _speedShadowSoftness;
    private HSliderBar _speedSpecular,_speedGloss,_speedFloorNormals,_speedArtBump,_canvasArtNormals,_gumpRelief;
    private Label _normalStatus;
    // PORT DEVIATION (GUO): ADR-0048 weather sub-options.
    private Checkbox _speedWeather,_speedReflections,_speedFog;
    private HSliderBar _speedHaze,_speedWind;
    private readonly Dictionary<UoPlusFeature, (Checkbox Toggle, HSliderBar Density)> _rows = new();
    private HSliderBar _cap;
    private Checkbox _overview;
    private Combobox _overviewStyle;
    private Combobox _touchUi;
    private bool _defaultsStaged;
    private Action _refreshDependents = () => { };
#if GUO_LABS
    private StbTextBox _tiles;
    private Checkbox _cobblestone;
    private Label _error;
#endif

    internal static void Open(World world) => Open(world, GuoSection.All);

    internal static void Open(World world, GuoSection section)
    {
        UIManager.GetGump<UoPlusOptionsGump>()?.Dispose();
        UIManager.Add(new UoPlusOptionsGump(world, ProfileManager.CurrentProfile, section));
    }

    private static string TitleOf(GuoSection section) => section switch
    {
        GuoSection.Lighting => "GUO: Lighting and shadows",
        GuoSection.Weather => "GUO: Weather and ambience",
        GuoSection.World => "GUO: World map",
        _ => "GUO",
    };

    internal UoPlusOptionsGump(World world, Profile profile, GuoSection section = GuoSection.All) : base(world, 0, 0)
    {
        _profile = profile ?? new Profile();
        _section = section;
        _lighting = section is GuoSection.All or GuoSection.Lighting;
        _weather = section is GuoSection.All or GuoSection.Weather;
        _worldSection = section is GuoSection.All or GuoSection.World;
        Width = System.Math.Clamp(Client.Game.ClientBounds.Width - 16, 320, 580);
        Height = System.Math.Min(480, System.Math.Max(320, Client.Game.ClientBounds.Height - 16));
        X = System.Math.Max(0, (Client.Game.ClientBounds.Width - Width) / 2);
        Y = System.Math.Max(0, (Client.Game.ClientBounds.Height - Height) / 2);
        CanMove = true; CanCloseWithEsc = CanCloseWithRightClick = true;
        AcceptMouseInput = true; WantUpdateSize = false;
        Add(new AlphaBlendControl(0.95f) { Width = Width, Height = Height });
        Add(new Label(TitleOf(section), true, 0xFFFF, font: 1) { X = 18, Y = 12 });
        if (_worldSection)
            Add(new Label("Reopen inventory after applying Touch UI.", true, 0xFFFF, Width - 36, font: 1) { X = 18, Y = 38 });
        var area = new ScrollArea(16, 66, Width - 32, Height - 130, true);
        Add(area);
        int y = 0;
        if (_lighting) BuildLighting(area, ref y);
        if (_weather) BuildWeather(area, ref y);
        if (_worldSection) BuildWorld(area, ref y);
        _refreshDependents();
        AddButton(1, 18, "Cancel"); AddButton(2, 154, "Apply");
        AddButton(3, 290, "Defaults"); AddButton(4, 426, "Okay");
    }

    // Weather-only panels follow the saved parent; panels that own the parent follow its staged state.
    private bool EnhancedStaged => _speedMode != null
        ? _speedMode.IsEnabled && _speedMode.IsChecked
        : Renderer.SpeedMode.SpeedModeDebug.Supported && _profile.LightingSpeedMode;

    private static string NormalStatusText()
    {
        int cached = Renderer.Normals.NormalWorker.CachedCount();
        int pending = Renderer.Normals.NormalWorker.PendingCount;
        int done = Renderer.Normals.NormalWorker.CompletedCount;
        int failed = Renderer.Normals.NormalWorker.FailedCount;
        return $"Normal maps: {cached} cached, {pending} queued, {done} baked this session"
            + (failed > 0 ? $", {failed} failed" : "")
            + ((pending > 0 || done == 0) ? " (MoGe generates them while you play)." : ".");
    }

    private static string[] LampShadowOptions()
    {
        var values = new string[101];
        for (int i = 0; i <= 100; i++) values[i] = i.ToString();
        return values;
    }

    private int QualityPresetIndex()
    {
        // Infer from the current sub-options so opening the panel shows a
        // sensible label rather than resetting anything.
        if (_profile.SpeedModeAmbientOcclusion && _profile.SpeedModeLampShadows >= 10) return 3; // Ultra
        if (_profile.SpeedModeAmbientOcclusion) return 2; // High
        if (_profile.SpeedModeSoften >= 2) return 1; // Medium
        return 0; // Low
    }

    private void ApplyQualityPreset(int index)
    {
        if (_speedMode == null) return;
        switch (index)
        {
            case 0: // Low
                _speedMode.IsChecked = true;
                _speedSoften.Value = 0;
                _speedLampShadows.SelectedIndex = 2;
                _speedSunShadows.IsChecked = false;
                _speedWindowLight.IsChecked = false;
                if (_speedAo != null) _speedAo.IsChecked = false;
                if (_speedNormalMaps != null) _speedNormalMaps.IsChecked = false;
                break;
            case 1: // Medium
                _speedMode.IsChecked = true;
                _speedSoften.Value = 2;
                _speedLampShadows.SelectedIndex = 4;
                _speedSunShadows.IsChecked = true;
                _speedWindowLight.IsChecked = true;
                if (_speedAo != null) _speedAo.IsChecked = false;
                if (_speedNormalMaps != null) _speedNormalMaps.IsChecked = true;
                break;
            case 2: // High
                _speedMode.IsChecked = true;
                _speedSoften.Value = 3;
                _speedLampShadows.SelectedIndex = 6;
                _speedSunShadows.IsChecked = true;
                _speedWindowLight.IsChecked = true;
                if (_speedAo != null) _speedAo.IsChecked = true;
                if (_speedNormalMaps != null) _speedNormalMaps.IsChecked = true;
                break;
            default: // Ultra
                _speedMode.IsChecked = true;
                _speedSoften.Value = 5;
                _speedLampShadows.SelectedIndex = 10;
                _speedSunShadows.IsChecked = true;
                _speedWindowLight.IsChecked = true;
                if (_speedAo != null) _speedAo.IsChecked = true;
                if (_speedNormalMaps != null) _speedNormalMaps.IsChecked = true;
                break;
        }
        _refreshDependents();
    }

    private void AddFeatureRows(ScrollArea area, ref int y, UoPlusFeature mask)
    {
        foreach (var feature in UoPlusOptions.Features)
        {
            if ((feature.Id & mask) == 0) continue;
            bool available = feature.Available;
            var toggle = new Checkbox(0xD2, 0xD3, feature.Name, 1, 0xFFFF)
            {
                X = 4, Y = y, IsChecked = available && UoPlusOptions.Requested(_profile, feature.Id),
                IsEnabled = available
            };
            area.Add(toggle);
            area.Add(new Label(feature.Hint, true, available ? (ushort)0x0386 : (ushort)0x0021, Width - 70, 1)
                { X = 4, Y = y + 24 });
            area.Add(new Label("Density (%)", true, 0xFFFF, font: 1) { X = 4, Y = y + 46 });
            var density = new HSliderBar(128, y + 46, Width - 210, 0, 100, UoPlusOptions.Density(_profile, feature.Id),
                HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF) { IsEnabled = available };
            area.Add(density);
            _rows[feature.Id] = (toggle, density);
            y += 80;
        }
    }

    private Combobox _quality;

    private void BuildLighting(ScrollArea area, ref int y)
    {
        // PORT DEVIATION (GUO): one-click quality presets (staged controls only;
        // Apply still writes the profile, so the user can tweak afterwards).
        area.Add(new Label("Quality preset", true, 0xFFFF, font: 1) { X = 4, Y = y }); y += 24;
        _quality = new Combobox(4, y, Width - 100,
            new[] { "Low", "Medium", "High", "Ultra" }, QualityPresetIndex(), font: 1);
        area.Add(_quality); y += 42;
        _quality.OnOptionSelected += (_, index) => ApplyQualityPreset(index);
        // PORT DEVIATION (GUO): ADR-0048; same profile field as Classic Options.
        _speedMode = new Checkbox(0xD2, 0xD3, "Lighting speed mode (GPU per-pixel lights)", 1, 0xFFFF)
            { X=4, Y=y, IsChecked=_profile.LightingSpeedMode, IsEnabled=Renderer.SpeedMode.SpeedModeDebug.Supported };
        area.Add(_speedMode); y += 30;
#if GUO_LABS
        _localClock=new Checkbox(0xD2,0xD3,"Local test time (ignore shard clock)",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.LocalLightingTestTime };
        area.Add(_localClock); y+=30;
        var clockLabel=new Label($"Local lighting time: {_profile.LocalLightingTestHour:00}:00",true,0xFFFF,font:1) { X=4,Y=y };
        area.Add(clockLabel);
        _localClockHour=new HSliderBar(4,y+22,Width-110,0,23,_profile.LocalLightingTestHour,HSliderBarStyle.MetalWidgetRecessedBar,true,1,0xFFFF);
        _localClockHour.ValueChanged+=(_,_)=>clockLabel.Text=$"Local lighting time: {_localClockHour.Value:00}:00";
        area.Add(_localClockHour);y+=54;
        area.Add(new Label("Apply freezes this hour; Live clock adds scrubbing and cycling.",true,0x0386,Width-70,1) { X=4,Y=y });y+=40;
        area.Add(new NiceButton(4,y,Width-100,32,ButtonAction.Activate,"Open live clock (applies settings)",font:1)
            { ButtonParameter=5,IsSelectable=false });y+=42;
#endif
        if (!Renderer.SpeedMode.SpeedModeDebug.Supported) {
            // PORT DEVIATION (GUO): a browser cannot run the Depth World, but it
            // does run the classic realtime lights (ADR-0039); when those are on
            // the sliders below drive them, so say so instead of "unavailable".
            string note = _profile.RealtimeLights
                ? "Enhanced lighting needs the Depth World. These settings drive the classic realtime lights instead."
                : Renderer.SpeedMode.SpeedModeDebug.UnavailableReason;
            area.Add(new Label(note, true, 0x0386, Width-70, 1) { X=4, Y=y }); y += 40;
        }
        area.Add(new Label("Night floor (%)",true,0xFFFF,font:1) { X=4,Y=y });
        _speedNightFloor=new HSliderBar(4,y+22,Width-110,0,100,System.Math.Clamp(_profile.SpeedModeNightFloor,0,100),
            HSliderBarStyle.MetalWidgetRecessedBar,true,1,0xFFFF);
        area.Add(_speedNightFloor); y+=54;
        area.Add(new Label("Soften (approximate), steps",true,0xFFFF,font:1) { X=4,Y=y });
        _speedSoften=new HSliderBar(4,y+22,Width-110,0,10,System.Math.Clamp(_profile.SpeedModeSoften,0,10),
            HSliderBarStyle.MetalWidgetRecessedBar,true,1,0xFFFF);
        area.Add(_speedSoften); y+=54;
        // PORT DEVIATION (GUO): player light shaping.
        area.Add(new Label("Light range (%)",true,0xFFFF,font:1) { X=4,Y=y });
        _speedLightRange=new HSliderBar(4,y+22,Width-110,25,2000,System.Math.Clamp(_profile.SpeedModeLightRange,25,2000),
            HSliderBarStyle.MetalWidgetRecessedBar,true,5,0xFFFF);
        area.Add(_speedLightRange); y+=54;
        area.Add(new Label("Light brightness (%)",true,0xFFFF,font:1) { X=4,Y=y });
        _speedLightBrightness=new HSliderBar(4,y+22,Width-110,25,200,System.Math.Clamp(_profile.SpeedModeLightBrightness,25,200),
            HSliderBarStyle.MetalWidgetRecessedBar,true,1,0xFFFF);
        area.Add(_speedLightBrightness); y+=54;
        // PORT DEVIATION (GUO): raw light energy (a candle's baked energy is
        // ~0.05, so brightness alone cannot add punch).
        area.Add(new Label("Light energy (%)",true,0xFFFF,font:1) { X=4,Y=y });
        _speedLightEnergy=new HSliderBar(4,y+22,Width-110,25,1000,System.Math.Clamp(_profile.SpeedModeLightEnergy,25,1000),
            HSliderBarStyle.MetalWidgetRecessedBar,true,5,0xFFFF);
        area.Add(_speedLightEnergy); y+=54;
        var ambientLabel = new Label("Sun / moon brightness (%)", true, 0xFFFF, font: 1) { X = 4, Y = y };
        area.Add(ambientLabel);
        _speedAmbientBrightness=new HSliderBar(4,y+22,Width-110,0,200,System.Math.Clamp(_profile.SpeedModeAmbientBrightness,0,200),
            HSliderBarStyle.MetalWidgetRecessedBar,true,1,0xFFFF);
        area.Add(_speedAmbientBrightness); y+=54;
        // PORT DEVIATION (GUO): the simulated day. It derives the sun angle,
        // shadow length/strength, ambient brightness and warm/cool tint; the
        // Sun / moon brightness and pinned angle sliders are then overrides.
        _speedTimeOfDayAuto = new Checkbox(0xD2, 0xD3, "Time of day drives the sun", 1, 0xFFFF)
            { X = 4, Y = y, IsChecked = _profile.SpeedModeTimeOfDayAuto };
        area.Add(_speedTimeOfDayAuto);
        _speedTimeOfDayAuto.ValueChanged += (_, _) =>
        {
            _profile.SpeedModeTimeOfDayAuto = _speedTimeOfDayAuto.IsChecked;
            _refreshDependents();
        };
        y += 30;
        var timeLabel = new Label($"Time of day: {_profile.SpeedModeTimeOfDay:00.00}",
            true, 0xFFFF, font: 1) { X = 4, Y = y };
        area.Add(timeLabel);
        y += 24;
        _speedTimeOfDay = new HSliderBar(4, y, Width - 110, 0, 24,
            System.Math.Clamp((int)System.Math.Round(_profile.SpeedModeTimeOfDay), 0, 24),
            HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        _speedTimeOfDay.ValueChanged += (_, _) =>
            timeLabel.Text = $"Time of day: {_speedTimeOfDay.Value:00}:00";
        area.Add(_speedTimeOfDay);
        y += 54;

        // --- Atmosphere (parallel layer; full customization). ---------------
        area.Add(new Label("- Atmosphere -", true, 0xFFFF, font: 1) { X = 4, Y = y }); y += 28;
        _atmoEnabled = new Checkbox(0xD2, 0xD3, "Atmosphere effects", 1, 0xFFFF)
            { X = 4, Y = y, IsChecked = _profile.AtmosphereEnabled };
        area.Add(_atmoEnabled); y += 30;
        void Slider(string label, int min, int max, int value, out HSliderBar bar, ref int yy)
        {
            area.Add(new Label(label, true, 0xFFFF, font: 1) { X = 4, Y = yy });
            bar = new HSliderBar(4, yy + 22, Width - 110, min, max, System.Math.Clamp(value, min, max),
                HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
            area.Add(bar); yy += 54;
        }
        Slider("Mote density (%, up to 100x)", 0, 10000, _profile.AtmoMoteDensity, out _atmoMoteDensity, ref y);
        Slider("Atmosphere particle budget", 0, 32768, _profile.AtmoParticleCap, out _atmoParticleCap, ref y);
        Slider("Mote light-catch (%)", 0, 200, _profile.AtmoMoteLightCatch, out _atmoMoteLightCatch, ref y);
        Slider("Mote size min (%)", 25, 300, _profile.AtmoMoteSizeMin, out _atmoMoteSize, ref y);
        Slider("Mote size max (%)", 25, 300, _profile.AtmoMoteSizeMax, out _atmoMoteSizeMax, ref y);
        Slider("Mote drift (%)", 0, 200, _profile.AtmoMoteDrift, out _atmoMoteDrift, ref y);
        area.Add(new Label("Fog layers", true, 0xFFFF, font: 1) { X = 4, Y = y }); y += 24;
        _atmoFogLayers = new Combobox(4, y, Width - 100, new[] { "0", "1", "2", "3" },
            System.Math.Clamp(_profile.AtmoFogLayers, 0, 3), font: 1);
        area.Add(_atmoFogLayers); y += 42;
        Slider("Fog density (%)", 0, 100, _profile.AtmoFogDensity, out _atmoFogDensity, ref y);
        Slider("Fog distance (%)", 25, 300, _profile.AtmoFogDistance, out _atmoFogDistance, ref y);
        Slider("Ground mist density (%)", 0, 100, _profile.AtmoGroundMistDensity, out _atmoMistDensity, ref y);
        Slider("Ground mist height (%)", 0, 100, _profile.AtmoGroundMistHeight, out _atmoMistHeight, ref y);
        _atmoShafts = new Checkbox(0xD2, 0xD3, "Sun god rays (through windows)", 1, 0xFFFF)
            { X = 4, Y = y, IsChecked = _profile.AtmoShaftsEnabled };
        area.Add(_atmoShafts); y += 30;
        Slider("Light shaft strength (%)", 0, 200, _profile.AtmoShaftStrength, out _atmoShaftStrength, ref y);
        Slider("Light shaft length (%)", 25, 400, _profile.AtmoShaftLength, out _atmoShaftLength, ref y);
        Slider("Light shaft decay (%)", 0, 200, _profile.AtmoShaftDecay, out _atmoShaftDecay, ref y);
        Slider("Atmosphere wind (%)", -100, 100, _profile.AtmoWind, out _atmoWind, ref y);
        // PORT DEVIATION (GUO): ADR-0048; preserve existing night/soften controls.
        area.Add(new Label("Lamp shadows (lights)",true,0xFFFF,font:1) { X=4,Y=y }); y+=24;
        _speedLampShadows=new Combobox(4,y,Width-100,
            LampShadowOptions(),System.Math.Clamp(_profile.SpeedModeLampShadows,0,100),font:1);
        area.Add(_speedLampShadows); y+=42;
        area.Add(new Label("Shadow softness (%)",true,0xFFFF,font:1) { X=4,Y=y }); y+=24;
        _speedShadowSoftness=new HSliderBar(4,y,Width-110,0,300,
            System.Math.Clamp(_profile.SpeedModeShadowSoftness,0,300),HSliderBarStyle.MetalWidgetRecessedBar,true,5,0xFFFF);
        area.Add(_speedShadowSoftness); y+=54;
        _speedSunShadows=new Checkbox(0xD2,0xD3,"Sun and moon shadows",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SpeedModeSunShadows };
        area.Add(_speedSunShadows); y+=30;
        _speedWindowLight=new Checkbox(0xD2,0xD3,"Window light by day",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SpeedModeWindowLight };
        area.Add(_speedWindowLight); y+=30;
        // PORT DEVIATION (GUO): pin the sun angle instead of following the shard
        // clock, and give every lamp visible light shafts.
        _sunAngleOverride=new Checkbox(0xD2,0xD3,"Pin sun angle",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SunAngleOverride };
        area.Add(_sunAngleOverride); y+=30;
        area.Add(new Label("Sun direction (deg)",true,0xFFFF,font:1) { X=4,Y=y }); y+=24;
        _sunAzimuth=new HSliderBar(4,y,Width-110,0,359,
            System.Math.Clamp(_profile.SunAzimuth,0,359),HSliderBarStyle.MetalWidgetRecessedBar,true,5,0xFFFF);
        area.Add(_sunAzimuth); y+=44;
        area.Add(new Label("Sun height (deg)",true,0xFFFF,font:1) { X=4,Y=y }); y+=24;
        _sunAltitude=new HSliderBar(4,y,Width-110,1,90,
            System.Math.Clamp(_profile.SunAltitude,1,90),HSliderBarStyle.MetalWidgetRecessedBar,true,5,0xFFFF);
        area.Add(_sunAltitude); y+=44;
        area.Add(new Label("Light rays (%)",true,0xFFFF,font:1) { X=4,Y=y }); y+=24;
        _lightShafts=new HSliderBar(4,y,Width-110,0,100,
            System.Math.Clamp(_profile.LightShafts,0,100),HSliderBarStyle.MetalWidgetRecessedBar,true,5,0xFFFF);
        area.Add(_lightShafts); y+=44;
        // PORT DEVIATION (GUO): normal-based facing and screen-space AO.
        _speedNormalMaps=new Checkbox(0xD2,0xD3,"Normal-map facing (depth)",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SpeedModeNormalMaps };
        area.Add(_speedNormalMaps); y+=30;
        _speedAo=new Checkbox(0xD2,0xD3,"Ambient occlusion",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SpeedModeAmbientOcclusion };
        area.Add(_speedAo); y+=30;
        // PORT DEVIATION (GUO): subtle pointer light, world reacts to the mouse.
        _cursorLight=new Checkbox(0xD2,0xD3,"Cursor light",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.CursorLight };
        area.Add(_cursorLight); y+=30;
        // PORT DEVIATION (GUO): how high the pointer light sits above the ground.
        area.Add(new Label("Cursor light height (Z)", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _cursorLightHeight = new HSliderBar(4, y + 22, Width - 110, 0, 64,
            System.Math.Clamp(_profile.CursorLightHeight, 0, 64), HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_cursorLightHeight); y += 54;
        // PORT DEVIATION (GUO): gump art relief, lit by the cursor light.
        area.Add(new Label("Gump relief (%)", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _gumpRelief = new HSliderBar(4, y + 22, Width - 110, 0, 100,
            System.Math.Clamp(_profile.GumpRelief, 0, 100), HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_gumpRelief); y += 54;
        // PORT DEVIATION (GUO): specular and floor relief; 0 on either keeps
        // the old diffuse-only/flat-floor pass.
        area.Add(new Label("Specular highlights (%)", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _speedSpecular = new HSliderBar(4, y + 22, Width - 110, 0, 200,
            System.Math.Clamp(_profile.SpeedModeSpecular, 0, 200), HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_speedSpecular); y += 54;
        area.Add(new Label("Specular gloss", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _speedGloss = new HSliderBar(4, y + 22, Width - 110, 1, 100,
            System.Math.Clamp(_profile.SpeedModeGloss, 1, 100), HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_speedGloss); y += 54;
        area.Add(new Label("Floor normal relief (%)", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _speedFloorNormals = new HSliderBar(4, y + 22, Width - 110, 0, 100,
            System.Math.Clamp(_profile.SpeedModeFloorNormalStrength, 0, 100), HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_speedFloorNormals); y += 54;
        // PORT DEVIATION (GUO): bump derived from the art's own luminance, so
        // relief shows on sprites with no MoGe bake. 0 keeps the old normal.
        area.Add(new Label("Art-derived bump (%)", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _speedArtBump = new HSliderBar(4, y + 22, Width - 110, 0, 100,
            System.Math.Clamp(_profile.SpeedModeArtBump, 0, 100), HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_speedArtBump); y += 54;
        // PORT DEVIATION (GUO): the same idea on the canvas sprite path (web and
        // Compatibility), which has no surface pass to bake a normal into.
        area.Add(new Label("Canvas art normals (%)", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _canvasArtNormals = new HSliderBar(4, y + 22, Width - 110, 0, 100,
            System.Math.Clamp(_profile.CanvasArtNormals, 0, 100), HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_canvasArtNormals); y += 54;
        _normalStatus = new Label(NormalStatusText(), true, 0x0386, Width - 70, 2) { X = 4, Y = y };
        area.Add(_normalStatus);
        y += Math.Max(_normalStatus.Height, 30) + 6;
        // PORT DEVIATION (GUO): live apply. Moving any lighting slider commits
        // it at once; the Apply button is only needed for the other sections.
        AutoApplySliders(area);
        // Classic shadows stay a native UO option; this is only their effective status.
        string shadows = GuoEffectPolicy.ClassicShadowsStatus(_profile);
        if (!string.IsNullOrEmpty(shadows))
        {
            var status = new Label(shadows, true, 0x0386, Width - 70, 1) { X = 4, Y = y };
            area.Add(status); y += status.Height + 12;
        }
        // PORT DEVIATION (GUO): moved here from Classic/Modern Options; same Profile.RealtimeLights.
        _realtimeLights = new Checkbox(0xD2, 0xD3, "Classic realtime lights (CPU)", 1, 0xFFFF)
            { X = 4, Y = y, IsChecked = _profile.RealtimeLights };
        area.Add(_realtimeLights);
        area.Add(new Label("Used only when enhanced lighting is off or unavailable.", true, 0x0386, Width - 70, 1) { X = 4, Y = y + 24 });
        // PORT DEVIATION (GUO): ticking the box enables the lighting sliders at
        // once (they used to wait for Apply, and were speed-mode gated).
        _realtimeLights.ValueChanged += (_, _) => _refreshDependents();
        y += 54;
        AddFeatureRows(area, ref y, GuoOptions.LightingFeatures);
        void SpeedControls() {
            // PORT DEVIATION (GUO): the classic realtime lights run this same
            // detail set on platforms without the Depth World (the web).
            bool classic = _realtimeLights != null && _realtimeLights.IsChecked;
            bool enabled=(_speedMode.IsEnabled && _speedMode.IsChecked) || classic;
            // The UO+ daylight slider also drives canvas daylight: the classic
            // target and the classic realtime target. It is enabled whenever
            // enhanced lighting is not staged; the realtime-only controls keep
            // their existing speed/classic gating.
            bool classicCanvas = !EnhancedStaged;
            bool ambientEnabled = enabled || classicCanvas;
            bool timeOfDayUi = !System.OperatingSystem.IsBrowser();
            bool auto = timeOfDayUi && _speedTimeOfDayAuto != null && _speedTimeOfDayAuto.IsChecked;
            ambientLabel.Text = auto
                ? "Sun / moon brightness (time of day)"
                : (classicCanvas
                    ? "Canvas daylight brightness (%)"
                    : "Sun / moon brightness (%)");
            _speedNightFloor.IsEnabled=_speedSoften.IsEnabled=enabled;
            _speedLightRange.IsEnabled=_speedLightBrightness.IsEnabled=enabled;
            _speedAmbientBrightness.IsEnabled=ambientEnabled && !auto;
            if(_speedTimeOfDay!=null) _speedTimeOfDay.IsEnabled=ambientEnabled && timeOfDayUi;
            if(_speedTimeOfDayAuto!=null) _speedTimeOfDayAuto.IsEnabled=ambientEnabled && timeOfDayUi;
            // The manual sun angle is a true override only when the simulated
            // day is off; otherwise the cycle owns direction, height and tint.
            if(_sunAngleOverride!=null) _sunAngleOverride.IsEnabled=enabled && !auto;
            if(_sunAzimuth!=null) _sunAzimuth.IsEnabled=enabled && !auto && _sunAngleOverride.IsChecked;
            if(_sunAltitude!=null) _sunAltitude.IsEnabled=enabled && !auto && _sunAngleOverride.IsChecked;
            if(_speedLightEnergy!=null) _speedLightEnergy.IsEnabled=enabled;
#if GUO_LABS
            _localClock.IsEnabled=enabled;
            _localClockHour.IsEnabled=enabled&&_localClock.IsChecked;
#endif
            _speedLampShadows.IsEnabled=_speedSunShadows.IsEnabled=_speedWindowLight.IsEnabled=enabled;
            if(_speedShadowSoftness!=null) _speedShadowSoftness.IsEnabled=enabled;
            if(_speedNormalMaps!=null) _speedNormalMaps.IsEnabled=enabled;
            if(_speedAo!=null) _speedAo.IsEnabled=enabled;
            if(_cursorLight!=null) _cursorLight.IsEnabled=enabled;
        if(_cursorLightHeight!=null) _cursorLightHeight.IsEnabled=enabled;
            if(_gumpRelief!=null) _gumpRelief.IsEnabled=enabled;
            if(_speedSpecular!=null) _speedSpecular.IsEnabled=enabled;
            if(_speedGloss!=null) _speedGloss.IsEnabled=enabled;
            if(_speedFloorNormals!=null) _speedFloorNormals.IsEnabled=enabled;
            if(_speedArtBump!=null) _speedArtBump.IsEnabled=enabled;
        if(_canvasArtNormals!=null) _canvasArtNormals.IsEnabled=enabled;
            if(_normalStatus!=null) _normalStatus.Text=NormalStatusText();
        }
#if GUO_LABS
        _localClock.ValueChanged+=(_,_)=>_refreshDependents();
#endif
        _speedMode.ValueChanged+=(_,_)=>_refreshDependents();
        var previous = _refreshDependents;
        _refreshDependents = () => { previous(); SpeedControls(); };
    }

    private void BuildWeather(ScrollArea area, ref int y)
    {
        if (_speedMode == null)
        {
            string note = Renderer.SpeedMode.SpeedModeDebug.Supported
                ? "Rain, reflections, fog, haze and wind need enhanced lighting (GUO: Lighting and shadows)."
                : "These need enhanced lighting, which is unavailable: " + Renderer.SpeedMode.SpeedModeDebug.UnavailableReason;
            var label = new Label(note, true, 0x0386, Width - 70, 1) { X = 4, Y = y };
            area.Add(label); y += label.Height + 12;
        }
        _speedWeather = new Checkbox(0xD2,0xD3,"Rain, puddles and wet ground",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SpeedModeWeather };
        area.Add(_speedWeather); y+=30;
        _speedReflections = new Checkbox(0xD2,0xD3,"Reflections (approximate)",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SpeedModeReflections };
        area.Add(_speedReflections); y+=30;
        _speedFog = new Checkbox(0xD2,0xD3,"Weather fog",1,0xFFFF)
            { X=4,Y=y,IsChecked=_profile.SpeedModeFog };
        area.Add(_speedFog); y+=30;
        area.Add(new Label("Morning haze (%)",true,0xFFFF,font:1) { X=4,Y=y });
        _speedHaze = new HSliderBar(4,y+22,Width-110,0,100,_profile.SpeedModeMorningHaze,
            HSliderBarStyle.MetalWidgetRecessedBar,true,1,0xFFFF);
        area.Add(_speedHaze); y+=54;
        area.Add(new Label("Lighting water wind (%)",true,0xFFFF,font:1) { X=4,Y=y });
        _speedWind = new HSliderBar(4,y+22,Width-110,0,100,(int)System.MathF.Round(_profile.WindStrength*100),
            HSliderBarStyle.MetalWidgetRecessedBar,true,1,0xFFFF);
        area.Add(_speedWind); y+=54;
        void WeatherControls() {
            bool enabled=EnhancedStaged;
            _speedWeather.IsEnabled=_speedReflections.IsEnabled=_speedFog.IsEnabled=enabled;
            _speedWind.IsEnabled=enabled;
            _speedHaze.IsEnabled=enabled && _speedFog.IsChecked;
        }
        _speedFog.ValueChanged+=(_,_)=>_refreshDependents();
        var previous = _refreshDependents;
        _refreshDependents = () => { previous(); WeatherControls(); };
        AddFeatureRows(area, ref y, GuoOptions.WeatherFeatures);
        area.Add(new Label("Ambient particles per frame (shared cap)", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _cap = new HSliderBar(4, y + 26, Width - 110, 0, 512, System.Math.Clamp(_profile.AmbientParticleCap, 0, 512),
            HSliderBarStyle.MetalWidgetRecessedBar, true, 1, 0xFFFF);
        area.Add(_cap);
        y += 66;
#if GUO_LABS
        var settings = Labs.Weather.WeatherLab.For(World).Settings;
        _cobblestone = new Checkbox(0xD2, 0xD3, "Puddles: include ground named cobblestone", 1, 0xFFFF)
            { X = 4, Y = y, IsChecked = settings.Cobblestone };
        area.Add(_cobblestone);
        area.Add(new Label("Puddle ground IDs (comma separated, decimal or 0x hex)", true, 0xFFFF, font: 1) { X = 4, Y = y + 28 });
        area.Add(new AlphaBlendControl(0.5f) { X = 4, Y = y + 52, Width = 490, Height = 26 });
        _tiles = new StbTextBox(1, 1024, 490, true, hue: 0xFFFF) { X = 4, Y = y + 52, Width = 490, Height = 26 };
        _tiles.SetText(string.Join(",", settings.PuddleTiles));
        area.Add(_tiles);
        _error = new Label("", true, 0x0021, 490, 1) { X = 4, Y = y + 82 };
        area.Add(_error);
        y += 112;
#endif
    }

    private void BuildWorld(ScrollArea area, ref int y)
    {
        area.Add(new Label("Touch UI", true, 0xFFFF, font: 1) { X = 4, Y = y });
        _touchUi = new Combobox(100, y, Width - 154, new[] { "Automatic (touch pointer)", "On", "Off" },
            _profile.TouchUi.HasValue ? (_profile.TouchUi.Value ? 1 : 2) : 0);
        area.Add(_touchUi);
        y += 50;
        _overview = new Checkbox(0xD2, 0xD3, "Experimental zoom + world map", 1, 0xFFFF)
            { X = 4, Y = y, IsChecked = _profile.ExperimentalWorldOverview };
        area.Add(_overview);
        y += 30;
        area.Add(new Label("Ctrl + wheel: native to 5x, then cached map.", true, 0x0386, Width - 70, 1) { X = 4, Y = y });
        y += 30;
        _overviewStyle = new Combobox(4, y, Width - 100,
            new[] { "Natural map", "Parchment", "Relief edges", "Moonlight" },
            System.Math.Clamp(_profile.WorldOverviewStyle, 0, 3), font: 1)
            { IsEnabled = _overview.IsChecked };
        _overview.ValueChanged += (_, _) => _overviewStyle.IsEnabled = _overview.IsChecked;
        area.Add(_overviewStyle);
        y += 42;
        AddFeatureRows(area, ref y, GuoOptions.WorldFeatures);
    }

    private void AddButton(int id, int x, string text) => Add(new NiceButton(18 + (id - 1) * ((Width - 36) / 4), Height - 50, (Width - 36) / 4 - 6, 44,
        ButtonAction.Activate, text, font: 1) { ButtonParameter = id, IsSelectable = false });

    internal bool ApplyChanges(bool save = true)
    {
#if GUO_LABS
        if (_weather)
        {
            if (!Labs.Weather.WeatherLab.TryTiles(_tiles.Text, out var tiles))
            {
                _error.Text = "Use ground IDs from 0 to 16383; no changes applied.";
                return false;
            }
            var settings = Labs.Weather.WeatherLab.For(World).Settings;
            settings.PuddleTiles.Clear();
            foreach (ushort id in tiles) settings.PuddleTiles.Add(id);
            settings.Cobblestone = _cobblestone.IsChecked;
            _error.Text = "";
        }
#endif
        // A staged Defaults resets this section only, never its neighbours.
        if (_defaultsStaged) GuoOptions.ResetSection(_profile, _section);
        if (_lighting)
        {
            _profile.LightingSpeedMode = _speedMode.IsChecked;
            _profile.RealtimeLights = _realtimeLights.IsChecked;
#if GUO_LABS
            if(_defaultsStaged) {
                _profile.LocalLightingTestAuto=false;_profile.LocalLightingTestSpeed=60;
                Labs.LightingClock.LightingTestClock.Seek(_profile,_localClockHour.Value*60);
            }
            _profile.LocalLightingTestTime=_localClock.IsChecked;
            if(_profile.LocalLightingTestHour!=_localClockHour.Value)
                Labs.LightingClock.LightingTestClock.Seek(_profile,_localClockHour.Value*60);
#endif
            _profile.SpeedModeNightFloor=_speedNightFloor.Value;
            _profile.SpeedModeSoften=_speedSoften.Value;
            _profile.SpeedModeLightRange=_speedLightRange.Value;
            _profile.SpeedModeLightBrightness=_speedLightBrightness.Value;
            _profile.SpeedModeLightEnergy=_speedLightEnergy.Value;
            _profile.SpeedModeAmbientBrightness=_speedAmbientBrightness.Value;
            if (_speedTimeOfDay != null)
            {
                _profile.SpeedModeTimeOfDay = _speedTimeOfDay.Value;
                _profile.SpeedModeTimeOfDayAuto = _speedTimeOfDayAuto.IsChecked;
            }
            if (_atmoEnabled != null)
            {
                _profile.AtmosphereEnabled = _atmoEnabled.IsChecked;
                _profile.AtmoMoteDensity = _atmoMoteDensity.Value;
                _profile.AtmoParticleCap = _atmoParticleCap.Value;
                _profile.AtmoMoteLightCatch = _atmoMoteLightCatch.Value;
                _profile.AtmoMoteSizeMin = _atmoMoteSize.Value;
                _profile.AtmoMoteSizeMax = _atmoMoteSizeMax.Value;
                _profile.AtmoMoteDrift = _atmoMoteDrift.Value;
                _profile.AtmoFogLayers = _atmoFogLayers.SelectedIndex;
                _profile.AtmoFogDensity = _atmoFogDensity.Value;
                _profile.AtmoFogDistance = _atmoFogDistance.Value;
                _profile.AtmoGroundMistDensity = _atmoMistDensity.Value;
                _profile.AtmoGroundMistHeight = _atmoMistHeight.Value;
                _profile.AtmoShaftsEnabled = _atmoShafts.IsChecked;
                _profile.AtmoShaftStrength = _atmoShaftStrength.Value;
                _profile.AtmoShaftLength = _atmoShaftLength.Value;
                _profile.AtmoShaftDecay = _atmoShaftDecay.Value;
                _profile.AtmoWind = _atmoWind.Value;
            }
            // PORT DEVIATION (GUO): ADR-0048; parent off leaves these inert.
            _profile.SpeedModeLampShadows=_speedLampShadows.SelectedIndex;
            _profile.SpeedModeShadowSoftness=_speedShadowSoftness.Value;
            _profile.SunAngleOverride=_sunAngleOverride.IsChecked;
            _profile.SunAzimuth=_sunAzimuth.Value;
            _profile.SunAltitude=_sunAltitude.Value;
            _profile.LightShafts=_lightShafts.Value;
            _profile.SpeedModeSunShadows=_speedSunShadows.IsChecked;
            _profile.SpeedModeWindowLight=_speedWindowLight.IsChecked;
            _profile.SpeedModeNormalMaps=_speedNormalMaps.IsChecked;
            _profile.SpeedModeAmbientOcclusion=_speedAo.IsChecked;
            _profile.CursorLight=_cursorLight.IsChecked;
        _profile.CursorLightHeight=(int)_cursorLightHeight.Value;
            _profile.GumpRelief=_gumpRelief.Value;
            _profile.SpeedModeSpecular=_speedSpecular.Value;
            _profile.SpeedModeGloss=_speedGloss.Value;
            _profile.SpeedModeFloorNormalStrength=_speedFloorNormals.Value;
            _profile.SpeedModeArtBump=_speedArtBump.Value;
        _profile.CanvasArtNormals=_canvasArtNormals.Value;
        }
        if (_weather)
        {
            _profile.SpeedModeWeather=_speedWeather.IsChecked;
            _profile.SpeedModeReflections=_speedReflections.IsChecked;
            _profile.SpeedModeFog=_speedFog.IsChecked;
            _profile.SpeedModeMorningHaze=_speedHaze.Value;
            _profile.WindStrength=_speedWind.Value/100f;
            _profile.AmbientParticleCap = _cap.Value;
        }
        if (_worldSection)
        {
            _profile.ExperimentalWorldOverview = _overview.IsChecked;
            _profile.WorldOverviewStyle = System.Math.Clamp(_overviewStyle.SelectedIndex, 0, 3);
            _profile.TouchUi = _touchUi.SelectedIndex == 0 ? null : _touchUi.SelectedIndex == 1;
            if (_defaultsStaged) { _profile.ShardWaterStyle = ""; }
        }
        // Feature rows exist only for this section's features.
        foreach (var (id, row) in _rows) UoPlusOptions.Set(_profile, id, row.Toggle.IsChecked, row.Density.Value);
        _defaultsStaged = false;
        if (save && World.InGame) _profile.Save(World, ProfileManager.ProfilePath);
        GuoOptions.RaiseApplied(_section);
        return true;
    }

    internal void RestoreDefaults()
    {
        _defaultsStaged = true;
        if (_lighting)
        {
            _speedMode.IsChecked = false;
            _realtimeLights.IsChecked = false;
#if GUO_LABS
            _localClock.IsChecked=false;_localClockHour.Value=12;
#endif
            _speedNightFloor.Value=_speedSoften.Value=3;
            _speedLightRange.Value=_speedLightBrightness.Value=_speedAmbientBrightness.Value=100;
            _speedLightEnergy.Value=100;
            if (_speedTimeOfDay != null) _speedTimeOfDay.Value = 12;
            if (_speedTimeOfDayAuto != null) _speedTimeOfDayAuto.IsChecked = true;
            if (_atmoEnabled != null)
            {
                _atmoEnabled.IsChecked = false;
                _atmoMoteDensity.Value = 0; _atmoMoteLightCatch.Value = 100;
                _atmoParticleCap.Value = 512;
                _atmoMoteSize.Value = 60; _atmoMoteSizeMax.Value = 140; _atmoMoteDrift.Value = 100;
                _atmoFogLayers.SelectedIndex = 0; _atmoFogDensity.Value = 0; _atmoFogDistance.Value = 100;
                _atmoMistDensity.Value = 0; _atmoMistHeight.Value = 50;
                _atmoShafts.IsChecked = true; _atmoShaftStrength.Value = 100;
                _atmoShaftLength.Value = 100; _atmoShaftDecay.Value = 100; _atmoWind.Value = 30;
            }
            _speedLampShadows.SelectedIndex=6;
            _speedShadowSoftness.Value=100;
            _speedSunShadows.IsChecked=_speedWindowLight.IsChecked=true;
            _speedNormalMaps.IsChecked=_speedAo.IsChecked=false;
            _speedSpecular.Value=100; _speedGloss.Value=40; _speedFloorNormals.Value=0; _speedArtBump.Value=0; _canvasArtNormals.Value=0;
        }
        if (_weather)
        {
            _speedWeather.IsChecked=_speedReflections.IsChecked=_speedFog.IsChecked=true;
            _speedHaze.Value=_speedWind.Value=0;
            _cap.Value = 128;
#if GUO_LABS
            _cobblestone.IsChecked = true; _tiles.SetText(""); _error.Text = "";
#endif
        }
        if (_worldSection)
        {
            _touchUi.SelectedIndex = 0;
            _overview.IsChecked = false;
            _overviewStyle.SelectedIndex = 0;
            _overviewStyle.IsEnabled = false;
        }
        foreach (var row in _rows.Values) { row.Toggle.IsChecked = false; row.Density.Value = 50; }
        _refreshDependents();
    }

    public override void OnButtonClick(int buttonID)
    {
        switch (buttonID)
        {
#if GUO_LABS
            case 5:
                if(_lighting && ApplyChanges()) {
                    Dispose();
                    UIManager.GetGump<Labs.LightingClock.LiveLightingClockGump>()?.Dispose();
                    UIManager.Add(new Labs.LightingClock.LiveLightingClockGump(World,_profile));
                }
                break;
#endif
            case 1: Dispose(); break;
            case 2: ApplyChanges(); break;
            case 3: RestoreDefaults(); break;
            case 4: if (ApplyChanges()) Dispose(); break;
        }
    }

    // PORT DEVIATION (GUO): live apply for the lighting page. Sliders commit
    // from their own event; checkboxes and comboboxes have no event, so a
    // cheap 200 ms signature poll catches those too.
    private ulong _lastLiveApplyMs;
    private ulong _lastPollMs;
    private string _lastPollSignature = "";

    public override void Update()
    {
        base.Update();
        if (!_lighting || _defaultsStaged || IsDisposed)
        {
            return;
        }

        ulong now = Godot.Time.GetTicksMsec();
        if (now - _lastPollMs < 200)
        {
            return;
        }

        _lastPollMs = now;
        string signature = ControlSignature(this);
        if (signature == _lastPollSignature)
        {
            return;
        }

        _lastPollSignature = signature;
        LiveApply();
    }

    private static string ControlSignature(Control parent)
    {
        var text = new System.Text.StringBuilder(64);
        foreach (Control child in parent.Children)
        {
            switch (child)
            {
                case Checkbox box: text.Append(box.IsChecked ? '1' : '0'); break;
                case Combobox combo: text.Append(combo.SelectedIndex).Append(','); break;
            }

            text.Append(ControlSignature(child));
        }

        return text.ToString();
    }

    private void AutoApplySliders(Control parent)
    {
        foreach (Control child in parent.Children)
        {
            if (child is HSliderBar slider)
            {
                slider.ValueChanged += (_, _) => LiveApply();
            }

            AutoApplySliders(child);
        }
    }

    private void LiveApply()
    {
        if (_defaultsStaged || IsDisposed)
        {
            return;
        }

        ulong now = Godot.Time.GetTicksMsec();
        bool save = now - _lastLiveApplyMs > 500;
        if (save)
        {
            _lastLiveApplyMs = now;
        }

        ApplyChanges(save);
    }
}
