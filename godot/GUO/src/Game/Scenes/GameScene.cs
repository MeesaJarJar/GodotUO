// SPDX-License-Identifier: BSD-2-Clause

using GUO.Assets;
using GUO.Configuration;
using GUO.Game.Data;
using GUO.Game.GameObjects;
using GUO.Game.Managers;
using GUO.Game.UI.Gumps;
using GUO.Input;
using GUO.Network;
using GUO.Renderer;
using GUO.Resources;
using GUO.Utility;
using GUO.Utility.Logging;
using GUO.Compat;
using Color = GUO.Compat.Color;
using Godot;
using GUO.Platform.Sdl;
using System;
using System.Collections.Generic;
using System.Net.Sockets;

namespace GUO.Game.Scenes
{
    internal partial class GameScene : Scene
    {
        // PORT DEVIATION (GUO): staff lighting lab, once per session.
        private static bool _lightingLabAutoOpened;

        private static readonly Func<BlendState> _darknessBlend = new(() =>
        {
            return new BlendState
            {
                ColorSourceBlend = Blend.Zero,
                ColorDestinationBlend = Blend.SourceColor,
                ColorBlendFunction = BlendFunction.Add
            };
        });

        private static readonly Func<BlendState> _altLightsBlend = new(() =>
        {
            return new BlendState
            {
                ColorSourceBlend = Blend.DestinationColor,
                ColorDestinationBlend = Blend.One,
                ColorBlendFunction = BlendFunction.Add
            };
        });

        private const float MAX_LAYER_DEPTH = 0x8000;
        private uint _time_cleanup = Time.Ticks + 5000;
        private bool _alphaChanged;
        private long _alphaTimer;
        private bool _forceStopScene;
        private HealthLinesManager _healthLinesManager;

        private Point _lastSelectedMultiPositionInHouseCustomization;
        private int _lightCount;
        private readonly LightData[] _lights = new LightData[
            LightsLoader.MAX_LIGHTS_DATA_INDEX_COUNT
        ];
        private Item _multi;
        private Rectangle _rectangleObj = Rectangle.Empty,
            _rectanglePlayer;
        private long _timePing;

        private uint _timeToPlaceMultiInHouseCustomization;
        private readonly UseItemQueue _useItemQueue;
        private bool _useObjectHandles;
        private AnimatedStaticsManager _animatedStaticsManager;

        private readonly World _world;

        // Track the previously highlighted mesh sprite so we can restore its hue
        private GameObject _prevMeshHighlight;

        public GameScene(World world)
        {
            _world = world;
            _useItemQueue = new UseItemQueue(world);
        }

        public bool UpdateDrawPosition { get; set; }
        public bool DisconnectionRequested { get; set; }
        public bool UseLights =>
            ProfileManager.CurrentProfile != null
            && ProfileManager.CurrentProfile.UseCustomLightLevel
                ? _world.Light.Personal < _world.Light.Overall
                : _world.Light.RealPersonal < _world.Light.RealOverall;
        public bool UseAltLights =>
            ProfileManager.CurrentProfile != null
            && ProfileManager.CurrentProfile.UseAlternativeLights;

        public void DoubleClickDelayed(uint serial)
        {
            _useItemQueue.Add(serial);
        }

        public override void Load()
        {
            base.Load();

            // PORT DEVIATION (GUO): a new world starts a fresh load-time
            // warmup: the chunk-mesh budget and the sprite-pipeline warm.
            _warmupFrames = WarmupFrames;
            _warmupBuildFrames = _warmupStagedChunks = 0;
            _warmupDeferred = false;
            _warmupReportPending = false;
            _warmupProbeAt = 0;
            _shaderWarmDone = false;

            Client.Game.Window.AllowUserResizing = true;

            // PORT DEVIATION (GUO): --zoom-max=N lets the camera zoom out past
            // upstream's 2.5 (DepthWorldProbe.ZoomMax); off unless given.
            // The player option is the sole runtime gate; legacy launch flags
            // must not silently enable an experimental player feature.
            Camera.SetZoomRange(Camera.ZoomMin, 2.5f, Camera.ZoomStep);

            Camera.Zoom = ProfileManager.CurrentProfile.DefaultScale;
            Camera.Bounds.X = Math.Max(0, ProfileManager.CurrentProfile.GameWindowPosition.X);
            Camera.Bounds.Y = Math.Max(0, ProfileManager.CurrentProfile.GameWindowPosition.Y);
            Camera.Bounds.Width = Math.Max(0, ProfileManager.CurrentProfile.GameWindowSize.X);
            Camera.Bounds.Height = Math.Max(0, ProfileManager.CurrentProfile.GameWindowSize.Y);

            Client.Game.UO.GameCursor.ItemHold.Clear();

            _world.Macros.Clear();
            _world.Macros.Load();
            _animatedStaticsManager = new AnimatedStaticsManager();
            _animatedStaticsManager.Initialize();
            _world.InfoBars.Load();
            _healthLinesManager = new HealthLinesManager(_world);

            _world.CommandManager.Initialize();
            // PORT DEVIATION (GUO): the -translate command.
            _world.CommandManager.Register("translate", args => Localization.JournalTranslationCommand.Run(_world, args));
            // PORT DEVIATION (GUO): the -water command opens the live Water panel (owner request 2026-11-21).
            _world.CommandManager.Register("water", _ => GUO.Game.UI.Gumps.WaterQuickGump.Toggle(_world));

            WorldViewportGump viewport = new WorldViewportGump(_world, this);
            UIManager.Add(viewport, false);

            if (!ProfileManager.CurrentProfile.TopbarGumpIsDisabled)
            {
                TopBarGump.Create(_world);
            }

            NetClient.Socket.Disconnected += SocketOnDisconnected;
            _world.MessageManager.MessageReceived += ChatOnMessageReceived;
            UIManager.ContainerScale = ProfileManager.CurrentProfile.ContainersScale / 100f;
            Data.MovementSpeed.FastRotation = ProfileManager.CurrentProfile.FastRotation;

            // PORT DEVIATION (GUO): SDL_SetWindowMinimumSize takes the window
            // handle; Godot's DisplayServer already knows which window.
            Godot.DisplayServer.WindowSetMinSize(new Godot.Vector2I(
                Client.Game.ScaleWithDpi(640), Client.Game.ScaleWithDpi(480)));

            // PORT DEVIATION (GUO): a size from the command line wins; see
            // GameController.PinnedWindowSize.
            if (Client.Game.SetPinnedWindowSize())
            {
            }
            else if (ProfileManager.CurrentProfile.WindowBorderless)
            {
                Client.Game.SetWindowBorderless(true);
            }
            else if (Settings.GlobalSettings.IsWindowMaximized)
            {
                Client.Game.MaximizeWindow();
            }
            else if (Settings.GlobalSettings.WindowSize.HasValue)
            {
                int w = Settings.GlobalSettings.WindowSize.Value.X;
                int h = Settings.GlobalSettings.WindowSize.Value.Y;

                w = Math.Max(Client.Game.ScaleWithDpi(640), w);
                h = Math.Max(Client.Game.ScaleWithDpi(480), h);

                Client.Game.SetWindowSize(w, h);
            }

            // Full-size also applies when login did not change the OS window
            // dimensions, so there was no resize notification to fill it.
            if (ProfileManager.CurrentProfile.GameWindowFullSize)
            {
                viewport.ResizeGameWindow(new Point(Client.Game.Window.ClientBounds.Width, Client.Game.Window.ClientBounds.Height));
                viewport.SetGameWindowPosition(new Point(-WorldViewportGump.BORDER_WIDTH, -WorldViewportGump.BORDER_WIDTH));
            }

            Plugin.OnConnected();
        }

        private void ChatOnMessageReceived(object sender, MessageEventArgs e)
        {
            if (e.Type == MessageType.Command)
            {
                return;
            }

            string name;
            string text;

            ushort hue = e.Hue;

            switch (e.Type)
            {
                case MessageType.Regular:
                case MessageType.Limit3Spell:

                    if (e.Parent == null || !SerialHelper.IsValid(e.Parent.Serial))
                    {
                        name = ResGeneral.System;
                    }
                    else
                    {
                        name = e.Name;
                    }

                    text = e.Text;

                    break;

                case MessageType.System:
                case MessageType.GmChat:
                    name =
                        string.IsNullOrEmpty(e.Name)
                        || string.Equals(
                            e.Name,
                            "system",
                            StringComparison.InvariantCultureIgnoreCase
                        )
                            ? ResGeneral.System
                            : e.Name;

                    text = e.Text;

                    break;

                case MessageType.Emote:
                    name = e.Name;
                    text = $"{e.Text}";

                    if (e.Hue == 0)
                    {
                        hue = ProfileManager.CurrentProfile.EmoteHue;
                    }

                    break;

                case MessageType.Label:

                    if (e.Parent == null || !SerialHelper.IsValid(e.Parent.Serial))
                    {
                        name = string.Empty;
                    }
                    else if (string.IsNullOrEmpty(e.Name))
                    {
                        name = ResGeneral.YouSee;
                    }
                    else
                    {
                        name = e.Name;
                    }

                    text = e.Text;

                    break;

                case MessageType.Spell:
                    name = e.Name;
                    text = e.Text;

                    break;

                case MessageType.Party:
                    text = e.Text;
                    name = string.Format(ResGeneral.Party0, e.Name);
                    hue = ProfileManager.CurrentProfile.PartyMessageHue;

                    break;

                case MessageType.Alliance:
                    text = e.Text;
                    name = string.Format(ResGeneral.Alliance0, e.Name);
                    hue = ProfileManager.CurrentProfile.AllyMessageHue;

                    break;

                case MessageType.Guild:
                    text = e.Text;
                    name = string.Format(ResGeneral.Guild0, e.Name);
                    hue = ProfileManager.CurrentProfile.GuildMessageHue;

                    break;

                default:
                    text = e.Text;
                    name = e.Name;
                    hue = e.Hue;

                    Log.Warn($"Unhandled text type {e.Type}  -  text: '{e.Text}'");

                    break;
            }

            if (!string.IsNullOrEmpty(text))
            {
                // PORT DEVIATION (GUO): public mobile speech only. Private channels, labels,
                // system/cliloc text, spells and commands never reach the provider.
                bool translate = Localization.JournalTranslationPolicy.CanTranslate(e.Type, text,
                    e.TranslationEligible, e.Parent is Mobile, _world.IgnoreManager.IgnoredCharsList.Contains(name));
                _world.Journal.Add(text, hue, name, e.Parent?.Serial, e.TextType, e.IsUnicode, e.Type, translate);
            }
        }

        public override void Unload()
        {
            Client.Game.RetireSpeedScene(); // PORT DEVIATION (GUO): cancel departed frame publication first.
            ReleaseSpeedWeather(); // PORT DEVIATION (GUO): ADR-0048 lifetime.
            _overview?.Dispose(); _overview = null; _wasOverview = false; // PORT DEVIATION (GUO): ADR-0045
            ResetAmbientParticles(); // PORT DEVIATION (GUO): ADR-0042 resource lifetime
            ReleaseSpeedClouds(); // PORT DEVIATION (GUO): free above-cloud material and canvas item
            DisposeSpeedShadows(); // PORT DEVIATION (GUO): adapter queues idempotent render-thread release
            // PORT DEVIATION (GUO): ADR-0039 GPU field leaves its FramePreDraw subscription with the scene.
            _rtGpuField?.Dispose(); _rtGpuField = null; _rtGpuTried = false; _rtFieldValid = false;
            GpuWorld.Destroy(); // PORT DEVIATION (GUO): --gpu-world's pass goes with the scene (ADR-0007)
            IO.Audio.ZoneAudio.Music.Reset();
            IO.Audio.ZoneAudio.Sfx.Reset();
            IO.Audio.PackVoice.Update(null);
            if (IsDestroyed)
            {
                return;
            }

            _renderLists.ReleaseTerrain(); // PORT DEVIATION (GUO): release cached terrain meshes with their scene.

            ProfileManager.CurrentProfile.GameWindowPosition = new Point(
                Camera.Bounds.X,
                Camera.Bounds.Y
            );
            ProfileManager.CurrentProfile.GameWindowSize = new Point(
                Camera.Bounds.Width,
                Camera.Bounds.Height
            );
            ProfileManager.CurrentProfile.DefaultScale = Camera.Zoom;

            Client.Game.Audio?.StopMusic();
            Client.Game.Audio?.StopSounds();

            Client.Game.SetWindowTitle(string.Empty);
            Client.Game.UO.GameCursor.ItemHold.Clear();

            try
            {
                Plugin.OnDisconnected();
            }
            catch { }

            _world.TargetManager.Reset();

            // special case for wmap. this allow us to save settings
            UIManager.GetGump<WorldMapGump>()?.SaveSettings();

            ProfileManager.CurrentProfile?.Save(_world, ProfileManager.ProfilePath);

            _world.Macros.Save();
            _world.Macros.Clear();
            _world.InfoBars.Save();
            ProfileManager.UnLoadProfile();

            StaticFilters.CleanCaveTextures();
            StaticFilters.CleanTreeTextures();

            NetClient.Socket.Disconnected -= SocketOnDisconnected;
            NetClient.Socket.Disconnect();

            _world.CommandManager.UnRegisterAll();
            _world.Weather.Reset();
            UIManager.Clear();
            _world.Clear();
            _world.ChatManager.Clear();
            _world.DelayedObjectClickManager.Clear();

            _useItemQueue?.Clear();
            _world.MessageManager.MessageReceived -= ChatOnMessageReceived;

            // PORT DEVIATION (GUO): a pinned size is not saved back.
            if (!GameController.PinnedWindowSize.HasValue)
            {
                Settings.GlobalSettings.WindowSize = new Point(
                    Client.Game.ClientBounds.Width,
                    Client.Game.ClientBounds.Height
                );

                Settings.GlobalSettings.IsWindowMaximized = Client.Game.IsWindowMaximized();
            }

            Client.Game.SetWindowBorderless(false);

            base.Unload();
        }

        private void SocketOnDisconnected(object sender, SocketError e)
        {
            if (Settings.GlobalSettings.Reconnect)
            {
                _forceStopScene = true;
            }
            else
            {
                UIManager.Add(
                    new MessageBoxGump(
                        _world,
                        200,
                        200,
                        // PORT DEVIATION (GUO): say so in plain words when the server refused the client version.
                        GUO.Network.ServerIdentity.OnDisconnect(
                            string.Format(
                                ResGeneral.ConnectionLost0,
                                StringHelper.AddSpaceBeforeCapital(e.ToString())
                            )
                        ),
                        s =>
                        {
                            if (s)
                            {
                                Client.Game.SetScene(new LoginScene(_world));
                            }
                        }
                    )
                );
            }
        }

        public void RequestQuitGame()
        {
            // PORT DEVIATION (GUO): the Thor saw this question appear with no
            // tap on LOG OUT (playability pass 2, bug 3); name the caller.
            if (GUO.Input.Touch.TouchInput.Enabled)
            {
                Log.Warn($"quit prompt requested by:{System.Environment.NewLine}{System.Environment.StackTrace}");
            }

            UIManager.Add(
                new QuestionGump(
                    _world,
                    ResGeneral.QuitPrompt,
                    s =>
                    {
                        if (s)
                        {
                            if (
                                (
                                    _world.ClientFeatures.Flags
                                    & CharacterListFlags.CLF_OWERWRITE_CONFIGURATION_BUTTON
                                ) != 0
                            )
                            {
                                DisconnectionRequested = true;
                                NetClient.Socket.Send_LogoutNotification();
                            }
                            else
                            {
                                NetClient.Socket.Disconnect();
                                Client.Game.SetScene(new LoginScene(_world));
                            }
                        }
                    }
                )
            );
        }

        public void AddLight(GameObject obj, GameObject lightObject, int x, int y)
        {
#if DEBUG
            ObserveAttributionLight(obj,"addlight-entry");
#endif
            if (
                _lightCount >= LightsLoader.MAX_LIGHTS_DATA_INDEX_COUNT
                || !UseLights && !UseAltLights && !UseSpeedLights // PORT DEVIATION (GUO): ADR-0048 lights by day too
                || obj == null
            )
            {
#if DEBUG
                ObserveAttributionLight(obj,"addlight-capacity-mode-null-reject");
#endif
                return;
            }

            // PORT DEVIATION (GUO): "Window light by day" off also suppresses the
            // shard's classic window lamps (a light offer standing on a window
            // tile), so the checkbox means what it says. Other lamps are kept.
            if (Configuration.ProfileManager.CurrentProfile?.SpeedModeWindowLight == false && lightObject != null)
            {
                try
                {
                    var windows = Renderer.SpeedMode.WindowLight.WindowLightTable.BuiltIn;
                    ref var statics = ref Client.Game.UO.FileManager.TileData.StaticData;
                    static bool IsWindowName(ref StaticTiles data)
                        => data.Name != null && data.Name.Contains("window", StringComparison.OrdinalIgnoreCase);
                    // The light offer itself, or any object on its tile, whose art
                    // is a window (by the built-in table or the tiledata name).
                    if (windows.ContainsKey(lightObject.Graphic)) return;
                    if (lightObject is Static or Multi && lightObject.Graphic < statics.Length
                        && IsWindowName(ref statics[lightObject.Graphic])) return;
                    // PORT DEVIATION (GUO): this scan is for a lamp placed on a
                    // window tile, never for a mobile's carried light. A player
                    // standing beside a window wall has window statics on its
                    // tile, and the scan was suppressing the torch entirely
                    // (frame offers=0 one step from the window).
                    if (obj is not Mobile && lightObject is not Mobile)
                    {
                        GameObject ownerTile = _world.Map.GetTile(obj.X, obj.Y);
                        for (GameObject o = ownerTile; o != null; o = o.TNext)
                        {
                            if (o is Static or Multi && o.Graphic < statics.Length
                                && (windows.ContainsKey(o.Graphic) || IsWindowName(ref statics[o.Graphic])))
                            {
                                return;
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            bool canBeAdded = true;
            // PORT DEVIATION (GUO): the "under a neighbouring wall" rule belongs to
            // lights standing on the ground. A torch in a mobile's hand is not
            // under the wall beside it; testing the +1/+1 tile suppressed the held
            // light whenever a wall stood to the east (frame offers=0).
            if (obj is not Mobile && lightObject is not Mobile)
            {
            int testX = obj.X + 1;
            int testY = obj.Y + 1;

            GameObject tile = _world.Map.GetTile(testX, testY);

            if (tile != null)
            {
                sbyte z5 = (sbyte)(obj.Z + 5);

                for (GameObject o = tile; o != null; o = o.TNext)
                {
                    if (
                        (!(o is Static s) || s.ItemData.IsTransparent)
                            && (!(o is Multi m) || m.ItemData.IsTransparent)
                        || !o.AllowedToDraw
                    )
                    {
                        continue;
                    }

                    if (o.Z < _maxZ && o.Z >= z5)
                    {
#if DEBUG
                        ObserveAttributionLight(obj,"addlight-neighbour-reject",o);
#endif
                        canBeAdded = false;

                        break;
                    }
                }
            }
            }

            if (canBeAdded)
            {
                ref LightData light = ref _lights[_lightCount];

                ushort graphic = lightObject.Graphic;

                if (
                    graphic >= 0x3E02 && graphic <= 0x3E0B
                    || graphic >= 0x3914 && graphic <= 0x3929
                    || graphic == 0x0B1D
                )
                {
                    light.ID = 2;
                }
                else
                {
                    if (obj == lightObject && obj is Item item)
                    {
                        light.ID = item.LightID;
                    }
                    else if (lightObject is Item it)
                    {
                        light.ID = (byte)it.ItemData.LightIndex;

                        if (obj is Mobile mob)
                        {
                            switch (mob.Direction)
                            {
                                case Direction.Right:
                                    y += 33;
                                    x += 22;

                                    break;

                                case Direction.Left:
                                    y += 33;
                                    x -= 22;

                                    break;

                                case Direction.East:
                                    x += 22;
                                    y += 55;

                                    break;

                                case Direction.Down:
                                    y += 55;

                                    break;

                                case Direction.South:
                                    x -= 22;
                                    y += 55;

                                    break;
                            }
                        }
                    }
                    else if (obj is Mobile _)
                    {
                        light.ID = 1;
                    }
                    else
                    {
                        ref StaticTiles data = ref Client.Game.UO.FileManager.TileData.StaticData[obj.Graphic];
                        light.ID = data.Layer;
                    }
                }

                light.Color = 0;
                light.IsHue = false;

                if (ProfileManager.CurrentProfile.UseColoredLights)
                {
                    if (light.ID > 200)
                    {
                        light.Color = (ushort)(light.ID - 200);
                        light.ID = 1;
                    }

                    if (LightColors.GetHue(graphic, out ushort color, out bool ishue))
                    {
                        light.Color = color;
                        light.IsHue = ishue;
                    }
                }

                if (light.ID >= LightsLoader.MAX_LIGHTS_DATA_INDEX_COUNT)
                {
#if DEBUG
                    ObserveAttributionLight(obj,"addlight-id-reject",lightId:light.ID);
#endif
                    return;
                }

                if (light.Color != 0)
                {
                    light.Color++;
                }

                light.DrawX = x;
                light.DrawY = y;
                RecordRealtimeLight(obj, graphic, ref light); // PORT DEVIATION (GUO): ADR-0048 keeps the tile
                _lightCount++;
#if DEBUG
                ObserveAttributionLight(obj,"addlight-accepted",lightId:light.ID);
#endif
            }
        }

        private int _screenOffsetX, _screenOffsetY;
        private bool _screenOffsetValid;
        private bool _screenDeltaValid;
        private int _screenDeltaX, _screenDeltaY;

        private bool _gatherValid;
        private long _gatherSignature;
        // PORT DEVIATION (GUO): the process frame of the last gather that
        // actually rebuilt the render list. The hover pick is only rebuilt
        // then (FillGameObjectList reuses the list untouched otherwise), so
        // consumers of SelectedObject.Object must tell "not asked this frame"
        // from "nothing under the mouse".
        private ulong _gatherFrame;

        // PORT DEVIATION (GUO): the browser's first world frame built every
        // visible chunk in one gather (~1 s). For the first gathers after
        // entering the world at most WarmupChunkBuilds dirty chunk meshes are
        // built per gather; the rest stay dirty and build on later gathers. A
        // chunk edit during normal play (warmup over) rebuilds at once.
        private const int WarmupFrames = 120;
        private const int WarmupChunkBuilds = 3;
        private int _warmupFrames;
        private int _warmupBuildsThisGather;
        private int _warmupBuildFrames;
        private int _warmupStagedChunks;
        private bool _warmupDeferred;
        private bool _warmupReportPending;
        private long _warmupProbeAt;

        // PORT DEVIATION (GUO): the sprite pipelines are warmed on the first
        // world draw of this scene, not on every one.
        private bool _shaderWarmDone;

        // PORT DEVIATION (GUO): a still scene does not need the 14 ms walk.
        // Statics and land never move; mobiles and items are the only things
        // whose screen positions or admission can change without the camera,
        // and there are tens of them, not thousands. Hash those plus the
        // camera zoom and the profile flags that gate admission; when the hash
        // matches the frame that built the lists, reuse them untouched.
        private long GatherSignature()
        {
            long h = 1469598103934665603L;
            var mobs = _world.Mobiles;
            h = (h ^ mobs.Count) * 1099511628211L;
            foreach (Mobile m in mobs.Values)
            {
                h = (h ^ m.X) * 1099511628211L;
                h = (h ^ m.Y) * 1099511628211L;
                h = (h ^ m.Z) * 1099511628211L;
                h = (h ^ (long)(m.Offset.X * 16)) * 1099511628211L;
                h = (h ^ (long)(m.Offset.Y * 16)) * 1099511628211L;
                h = (h ^ (long)(m.Offset.Z * 16)) * 1099511628211L;
            }

            var items = _world.Items;
            h = (h ^ items.Count) * 1099511628211L;
            foreach (Item it in items.Values)
            {
                h = (h ^ it.X) * 1099511628211L;
                h = (h ^ it.Y) * 1099511628211L;
                h = (h ^ it.Z) * 1099511628211L;
            }

            h = (h ^ (long)(Camera.Zoom * 100)) * 1099511628211L;
            var pf = ProfileManager.CurrentProfile;
            h = (h ^ (pf?.UseCircleOfTransparency == true ? 1 : 0)) * 1099511628211L;
            h = (h ^ (long)((pf?.CircleOfTransparencyRadius ?? 0) * 10)) * 1099511628211L;
            h = (h ^ (pf?.TreeToStumps == true ? 1 : 0)) * 1099511628211L;
            h = (h ^ (pf?.HideVegetation == true ? 1 : 0)) * 1099511628211L;
            return h;
        }

        private void FillGameObjectList()
        {
            bool alphaDue = _alphaTimer < Time.Ticks;
            // PORT DEVIATION (GUO): -profile. A deferred chunk build must be
            // picked up by the next gather even when nothing else changed.
            // The realtime light paths build their offers during the walk
            // (drawn objects/statics), so a skipped gather also drops those
            // offers and the source count flips frame to frame (the 37<->41
            // light churn). Do not reuse the lists while either light path is
            // active; the walk is what keeps its source set stable.
            bool lightsNeedGather = UseSpeedLights || UseRealtimeLights;
            if (_gatherValid && _world.InGame && !UpdateDrawPosition && !_forcePositions && !alphaDue
                && !_warmupDeferred && !lightsNeedGather && GatherSignature() == _gatherSignature)
            {
                return;
            }

            long g0 = System.Diagnostics.Stopwatch.GetTimestamp();
            FillGameObjectListCore();
            double gatherMs = System.Diagnostics.Stopwatch.GetElapsedTime(g0).TotalMilliseconds;
            if (gatherMs > 100)
            {
                GUO.Utility.FrameWatch.Note($"gather {gatherMs:0}ms");
            }

            _gatherSignature = GatherSignature();
            _gatherValid = _world.InGame;

            // PORT DEVIATION (GUO): load-time budget accounting; see
            // FillGameObjectListCore.
            if (_warmupFrames > 0)
            {
                if (_warmupBuildsThisGather > 0)
                {
                    _warmupBuildFrames++;
                }

                _warmupStagedChunks += _warmupBuildsThisGather;
                _warmupFrames--;

                // Done when this gather had nothing left to defer, or when the
                // frames are up.
                if (!_warmupDeferred || _warmupFrames == 0)
                {
                    _warmupFrames = 0;
                    _warmupDeferred = false;
                    _warmupReportPending = true;
                    Godot.GD.Print($"[GUO] warmup done: buildFrames={_warmupBuildFrames} "
                        + $"stagedChunks={_warmupStagedChunks}");
                }
            }
        }

        private void FillGameObjectListCore()
        {
            _gatherFrame = Engine.GetProcessFrames();
            _renderLists.Clear();
            _visibleChunks.Clear();
            _meshChunks.Clear(); // PORT DEVIATION (GUO): ADR-0044
            GatherDirtyChunks = 0; // PORT DEVIATION (GUO): census
            // PORT DEVIATION (GUO): per-gather chunk build budget; see the
            // WarmupChunkBuilds fields.
            _warmupBuildsThisGather = 0;
            _warmupDeferred = false;
            GUO.Game.Map.ChunkMesh.GatherCalls++; // walks per frame (see GameScene.Update)
            GatherSeen = 0;
            // PORT DEVIATION (GUO): -profile split of GatherSeen, same frame.
            GatherSeenLand = GatherSeenStatic = GatherSeenMulti = GatherSeenOther = 0;
            GatherMoved = GatherInMesh = 0;
            // PORT DEVIATION (GUO): -profile split of the Statics stage, the
            // per-static admission in the gather (season/alpha/tail), so the
            // 8 ms row names its own parts.
            StaticsHeadMs = StaticsAlphaMs = StaticsTailMs = 0;
            StaticsCotMs = StaticsHueMs = StaticsAppendMs = 0;
            GatherCullX = GatherCullY = GatherCullZ = GatherCullAlpha = GatherCullOther = 0;
            GatherPass = 0;
            GatherPosMs = GatherWalkMs = 0;
            // PORT DEVIATION (GUO): -profile split of the Gather stage, same frame.
            GatherLookupMs = GatherReuseMs = GatherBeginMs = GatherEndMs = 0;
            GatherZScanMs = GatherMeshResetMs = GatherPostMs = GatherRestMs = GatherLoopMs = 0;
            GatherChunks = GatherChunksSkipCleared = GatherChunksSkipMask = 0;
            GatherChunksSkipOffScreen = GatherChunksWalked = GatherZScanObjects = 0;
            // PORT DEVIATION (GUO): perf, the roof-receiver refresh phase.
            _roofRefreshPhase = (byte)((_roofRefreshPhase + 1) & 3);
            RenderLists.ChunksSkipped = 0; // PORT DEVIATION (GUO): perf probe count
            TileChainsSkipped = 0; // PORT DEVIATION (GUO): perf, review item B at tile level

            _foliageCount = 0;

            if (!_world.InGame)
            {
                return;
            }

            _alphaChanged = _alphaTimer < Time.Ticks;

            if (_alphaChanged)
            {
                _alphaTimer = Time.Ticks + Constants.ALPHA_TIME;
            }

            if (ProfileManager.CurrentProfile.UseCircleOfTransparency)
            {
                float r = ProfileManager.CurrentProfile.CircleOfTransparencyRadius;
                _cotRadiusSq = r * r;
                _cotPlayerScreenPos = _world.Player.GetScreenPosition();
                _cotGradientMode = ProfileManager.CurrentProfile.CircleOfTransparencyType == 1;
            }
            else
            {
                _cotRadiusSq = 0;
                _cotGradientMode = false;
            }

            FoliageIndex++;

            if (FoliageIndex >= 100)
            {
                FoliageIndex = 1;
            }

            GetViewPort();
            BeginGpuFrame(); // PORT DEVIATION (GUO): --gpu-world (ADR-0007)

            // PORT DEVIATION (GUO): camera-only frames shift cached screen
            // positions by the offset delta instead of recomputing the
            // projection for every object (the moving-scene Gather cost).
            int camX = _offset.X;
            int camY = _offset.Y;
            if (_screenOffsetValid)
            {
                _screenDeltaX = _screenOffsetX - camX;
                _screenDeltaY = _screenOffsetY - camY;
                _screenDeltaValid = true;
            }
            else
            {
                _screenDeltaValid = false;
            }

            _screenOffsetX = camX;
            _screenOffsetY = camY;
            _screenOffsetValid = true;

            var ctrlShiftHeld = Keyboard.Ctrl && Keyboard.Shift;
            var useObjectHandles = _world.NameOverHeadManager.IsToggled || ctrlShiftHeld;
            if (useObjectHandles != _useObjectHandles)
            {
                _useObjectHandles = useObjectHandles;
                if (_useObjectHandles)
                {
                    _world.NameOverHeadManager.Open();
                    if (_world.NameOverHeadManager.IsToggled && !ctrlShiftHeld)
                    {
                        _world.NameOverHeadManager.SetMenuVisible(false);
                    }
                }
                else
                {
                    _world.NameOverHeadManager.Close();
                }
            }
            else if (_useObjectHandles && _world.NameOverHeadManager.IsToggled)
            {
                _world.NameOverHeadManager.SetMenuVisible(ctrlShiftHeld);
            }

            _rectanglePlayer.X = (int)(
                _world.Player.RealScreenPosition.X
                - _world.Player.FrameInfo.X
                + 22
                + _world.Player.Offset.X
            );
            _rectanglePlayer.Y = (int)(
                _world.Player.RealScreenPosition.Y
                - _world.Player.FrameInfo.Y
                + 22
                + (_world.Player.Offset.Y - _world.Player.Offset.Z)
            );
            _rectanglePlayer.Width = _world.Player.FrameInfo.Width;
            _rectanglePlayer.Height = _world.Player.FrameInfo.Height;

            int minX = _minTile.X;
            int minY = _minTile.Y;
            int maxX = _maxTile.X;
            int maxY = _maxTile.Y;
            Map.Map map = _world.Map;
            bool use_handles = _useObjectHandles;
            (var minChunkX, var minChunkY) = (minX >> 3, minY >> 3);
            (var maxChunkX, var maxChunkY) = (maxX >> 3, maxY >> 3);

            // PORT DEVIATION (GUO): stage timers for the perf probe (PERF-03);
            // one branch each while it is not measuring.
            long stageAt = PerfStages.Now();

            // PORT DEVIATION (GUO): shared hue/CoT inputs are constant during
            // this synchronous gather; object-dependent decisions stay live.
            GatherInputs gatherInputs = CaptureGatherInputs();

            // PORT DEVIATION (GUO): -profile split of Gather; one clock read a
            // block, none while the profile gump is closed.
            long loopAt = SplitAt();
            long zScanBase = ChunkZScanObjects;
            for (var chunkX = minChunkX; chunkX <= maxChunkX; chunkX++)
            {
                for (var chunkY = minChunkY; chunkY <= maxChunkY; chunkY++)
                {
                    // PORT DEVIATION (GUO): -profile split of Gather; the loop
                    // itself, then each block of the chunk's work.
                    GatherChunks++;
                    long splitAt = SplitAt();
                    var chunk = map.GetChunk2(chunkX, chunkY, true);
                    if (chunk == null || chunk.IsDestroyed)
                    {
                        SplitAdd(splitAt, ref GatherLookupMs);
                        continue;
                    }

                    // PORT DEVIATION (GUO): --gpu-world (ADR-0007). A chunk built
                    // for the other path, or for a pass that is gone, rebuilds.
                    if (chunk.Mesh.Instanced != GpuWorld.Building || chunk.Mesh.InstancesStale)
                    {
                        chunk.Mesh.IsDirty = true;
                        GUO.Game.Map.ChunkMesh.StaleDirty++; // PORT DEVIATION (GUO): churn diagnosis
                    }
                    SplitAdd(splitAt, ref GatherLookupMs); // PORT DEVIATION (GUO): -profile

                    // Build chunk mesh if dirty
                    bool built = false; // PORT DEVIATION (GUO): ChunkReuse
                    if (chunk.Mesh.IsDirty)
                    {
                        GatherDirtyChunks++; // PORT DEVIATION (GUO): census
                        // PORT DEVIATION (GUO): load-time budget. The chunk is
                        // left dirty (never marked clean), so a later gather
                        // builds it; whatever mesh it has keeps drawing until
                        // then (empty on the first load).
                        if (_warmupFrames > 0 && _warmupBuildsThisGather >= WarmupChunkBuilds)
                        {
                            _warmupDeferred = true;
                        }
                        else
                        {
                            _warmupBuildsThisGather++;
                            built = true;
                            stageAt = PerfStages.Add(PerfStages.Stage.Gather, stageAt);
                            try
                            {
                                chunk.Mesh.Build(chunk, _world);
                            }
                            catch (System.Exception buildError)
                            {
                                // PORT DEVIATION (GUO): a build that throws leaves the
                                // chunk dirty for ever (the flag is cleared inside
                                // Build), which rebuilds it every frame. Name it once.
                                GUO.Game.Map.ChunkMesh.BuildFailures++;
                                if (GUO.Game.Map.ChunkMesh.BuildFailures <= 5)
                                {
                                    Godot.GD.PrintErr(
                                        $"[GUO build] chunk {chunk.X},{chunk.Y} failed: {buildError}");
                                }
                            }
                            if (chunk.Mesh.IsDirty)
                            {
                                // A silent early return looks exactly like a failure.
                                GUO.Game.Map.ChunkMesh.BuildStillDirty++;
                                if (GUO.Game.Map.ChunkMesh.BuildStillDirty <= 5)
                                {
                                    Godot.GD.PrintErr(
                                        $"[GUO build] chunk {chunk.X},{chunk.Y} still dirty after Build()");
                                }
                            }
                            stageAt = PerfStages.Add(PerfStages.Stage.MeshBuild, stageAt);
                        }
                    }

                    // PORT DEVIATION (GUO): ADR-0049. Neighbouring live roof
                    // edits can change a resident receiver without changing its
                    // native colour mesh. Refresh before resident admission.
                    // PORT DEVIATION (GUO): perf. The check re-derives surface
                    // data for every cached roof of every chunk, and it was the
                    // frame's largest single block (~1.5 ms over ~300 chunks).
                    // Roof edits are human-paced, so refresh each chunk on one
                    // of four phases: a change lands within four frames, which
                    // is invisible, and the cost per frame falls fourfold.
                    splitAt = SplitAt();
                    if (UseSpeedLights && ((chunk.X + chunk.Y) & 3) == _roofRefreshPhase)
                    {
                        chunk.Mesh.RefreshPhysicalRoofReceivers();
                    }

                    if (chunk.Mesh.Instanced)
                    {
                        chunk.Mesh.Instances.Show(); // PORT DEVIATION (GUO): --gpu-world
                        GpuWorld.InstancesShown++;
                    }
                    SplitAdd(splitAt, ref GatherPostMs); // PORT DEVIATION (GUO): -profile

                    // PORT DEVIATION (GUO): ADR-0044, an unchanged chunk keeps its last walk.
                    // PORT DEVIATION (GUO): ADR-0044. An off-screen chunk's walk
                    // is skipped below after a reset; one already reset and
                    // unchanged has nothing to clear, so it skips that too.
                    splitAt = SplitAt();
                    if (SkipClearedOffScreen(chunk, built))
                    {
#if DEBUG
                        ObserveAttributionChunk(chunk,null,built,"offscreen-retained-skip");
#endif
                        _visibleChunks.Add(chunk);
                        SplitAdd(splitAt, ref GatherLookupMs);
                        continue;
                    }
                    SplitAdd(splitAt, ref GatherLookupMs);

                    // Only the tiles in walkMask are walked; null walks the chunk whole.
                    splitAt = SplitAt();
                    ulong? walkMask = ReusableTiles(chunk, gatherInputs, built);
                    SplitAdd(splitAt, ref GatherReuseMs); // PORT DEVIATION (GUO): -profile
#if DEBUG
                    ObserveAttributionChunk(chunk,walkMask,built);
#endif
                    if (walkMask == 0 && !VerifyChunkReuse)
                    {
                        GatherChunksSkipMask++;
                        _visibleChunks.Add(chunk);
                        _meshChunks.Add(chunk);
                        continue;
                    }
                    bool verifyReuse = walkMask != null && VerifyChunkReuse;
                    int landStamp = chunk.Mesh.Land.ContentStamp, staticStamp = chunk.Mesh.Statics.ContentStamp;

                    splitAt = SplitAt();
                    if (walkMask is ulong partial)
                    {
                        ClearTileVisibility(chunk, partial);
                    }
                    else
                    {
                        // Reset visibility and alpha for this frame
                        chunk.Mesh.Land.ResetVisibility();
                        chunk.Mesh.Land.ResetAlpha();
                        chunk.Mesh.Statics.ResetVisibility();
                        chunk.Mesh.Statics.ResetAlpha();
                    }
                    SplitAdd(splitAt, ref GatherMeshResetMs); // PORT DEVIATION (GUO): -profile

                    _visibleChunks.Add(chunk);
                    _meshChunks.Add(chunk);

                    // PORT DEVIATION (GUO): perf, review item B (2026-10-24).
                    // Upstream walks every object of every chunk in the tile
                    // window, a square about four times the screen's diamond,
                    // and each one rejects itself on its screen anchor. A chunk
                    // whose anchors cannot reach the screen at any Z skips the
                    // walk: no object in it would pass its own test. Its mesh is
                    // still built, reset and listed above, as upstream leaves it.
                    // Upstream refreshes the rejected objects' screen positions
                    // when the view moves; a chunk skipped in such a frame is
                    // marked and refreshes them on its next visit, before any of
                    // them can be drawn. Off-screen alpha fades and name handles
                    // start at that visit instead, at least ~500 world px from
                    // the edge, where a fade (about 220 ms) cannot be seen.
                    splitAt = SplitAt();
                    if (RenderLists.SkipOffScreenChunks && ChunkOffScreen(chunk.X, chunk.Y))
                    {
                        if (UpdateDrawPosition)
                        {
                            chunk.ScreenPositionsStale = true;
                        }

                        MarkOffScreenCleared(chunk, walkMask == null); // PORT DEVIATION (GUO): ADR-0044

                        RenderLists.ChunksSkipped++;
                        GatherChunksSkipOffScreen++;
                        SplitAdd(splitAt, ref GatherLookupMs);
                        continue;
                    }
                    SplitAdd(splitAt, ref GatherLookupMs);

                    GatherChunksWalked++;
                    _forcePositions = chunk.ScreenPositionsStale;
                    bool chunkForce = _forcePositions; // PORT DEVIATION (GUO): ChunkReuse verify
                    chunk.ScreenPositionsStale = false;
                    // PORT DEVIATION (GUO): ChunkReuse; WalkChunkTiles is upstream's tile loop.
#if DEBUG
                    ObserveAttributionChunk(chunk,walkMask,built,"walk-begin");
#endif
                    splitAt = SplitAt();
                    BeginChunkWalk(chunk, walkMask);
                    SplitAdd(splitAt, ref GatherBeginMs);
                    WalkChunkTiles(chunk, use_handles, gatherInputs, walkMask);
                    splitAt = SplitAt();
                    EndChunkWalk(chunk, gatherInputs, landStamp, staticStamp, built, walkMask);
                    SplitAdd(splitAt, ref GatherEndMs);
                    if (verifyReuse)
                    {
                        // The reused result against a whole walk (lights and queues doubled; verify only).
                        KeepVisibility(chunk);
                        chunk.Mesh.Land.ResetVisibility();
                        chunk.Mesh.Statics.ResetVisibility();
                        BeginChunkWalk(chunk, null);
                        _forcePositions = chunkForce;
                        WalkChunkTiles(chunk, use_handles, gatherInputs, null);
                        EndChunkWalk(chunk, gatherInputs, landStamp, staticStamp, built, null);
                        CompareVisibility(chunk);
                    }
                }
            }

            // PORT DEVIATION (GUO): -profile split of Gather. The split blocks
            // above are the loop's; whatever is left (the list adds, the skip
            // bookkeeping) is the rest. WidenZ nested in EndChunkWalk is not
            // taken out of any total.
            GatherLoopMs = SplitElapsed(loopAt);
            if (loopAt != 0)
            {
                GatherZScanObjects = ChunkZScanObjects - zScanBase;
                GatherRestMs = Math.Max(0, GatherLoopMs
                    - (GatherLookupMs + GatherReuseMs + GatherBeginMs + GatherWalkMs
                       + GatherEndMs + GatherMeshResetMs + GatherPostMs));
            }

            _forcePositions = false;
            _renderLists.GroundHint = null;
            stageAt = PerfStages.Add(PerfStages.Stage.Gather, stageAt);

            if (_alphaChanged)
            {
                for (int i = 0; i < _foliageCount; i++)
                {
                    GameObject f = _foliages[i];

                    if (f.FoliageIndex == FoliageIndex)
                    {
                        CalculateAlpha(ref f.AlphaHue, Constants.FOLIAGE_ALPHA);
                    }
                    else if (f.Z < _maxZ)
                    {
                        CalculateAlpha(ref f.AlphaHue, 0xFF);
                    }
                }
            }

            UpdateTextServerEntities(_world.Mobiles.Values, true);
            UpdateTextServerEntities(_world.Items.Values, false);
            PerfStages.Add(PerfStages.Stage.GatherTail, stageAt);

            UpdateDrawPosition = false;
        }

        // PORT DEVIATION (GUO): the chunk being walked was skipped while the
        // view moved; AddTileToRenderList refreshes every position it visits.
        private bool _forcePositions;

        /// <summary>
        /// PORT DEVIATION (GUO): true when no object of chunk (cx, cy) can pass
        /// the tile walk's screen tests: its anchor (UpdateRealScreenPosition)
        /// is outside [_minPixel, _maxPixel] for every tile of the chunk and
        /// every Z an object or a stretched land's MinZ can have.
        /// </summary>
        private bool ChunkOffScreen(int cx, int cy)
        {
            int x0 = cx << 3, y0 = cy << 3;
            int minX = (x0 - (y0 + 7)) * 22 - _offset.X - 22;
            int maxX = (x0 + 7 - y0) * 22 - _offset.X - 22;
            int minY = (x0 + y0) * 22 - (sbyte.MaxValue << 2) - _offset.Y - 22;
            int maxY = (x0 + y0 + 14) * 22 - (sbyte.MinValue << 2) - _offset.Y - 22;

            return maxX < _minPixel.X || minX > _maxPixel.X || maxY < _minPixel.Y || minY > _maxPixel.Y;
        }

        private void UpdateTextServerEntities<T>(IEnumerable<T> entities, bool force)
            where T : Entity
        {
            foreach (T e in entities)
            {
                if (
                    e.TextContainer != null
                    && !e.TextContainer.IsEmpty
                    && (force || e.Graphic == 0x2006)
                )
                {
                    e.UpdateRealScreenPosition(_offset.X, _offset.Y);
                }
            }
        }

        // PORT DEVIATION (GUO): the client has no per-player access-level
        // field (the shard never sends one), so staff auto-open is keyed on
        // the profile account name. -lightlab opens it for any account.
        private void MaybeOpenLightingLab()
        {
            if (_lightingLabAutoOpened || !_world.InGame || _world.Player == null)
            {
                return;
            }

            string user = ProfileManager.CurrentProfile?.Username ?? string.Empty;
            bool staff = user.StartsWith("admin", StringComparison.OrdinalIgnoreCase)
                || user.StartsWith("owner", StringComparison.OrdinalIgnoreCase)
                || user.StartsWith("gm", StringComparison.OrdinalIgnoreCase)
                || user.StartsWith("developer", StringComparison.OrdinalIgnoreCase);
            _world.Player.AccessLevel = staff ? 2 : 0;
            if (!_world.Player.IsGameMaster)
            {
                return;
            }

            _lightingLabAutoOpened = true;
            UIManager.Add(new LightingLabGump(_world));

            // PORT DEVIATION (GUO): the normal-bake staff tool rides the same
            // staff gate, once per session.
            if (UIManager.GetGump<NormalsGump>() == null)
            {
                UIManager.Add(new NormalsGump(_world));
            }

            // PORT DEVIATION (GUO): staff sessions also start with the three
            // diagnostics the owner always opens by hand: -fps, -lightstats
            // and -profile. Same gumps the commands create, no duplicates.
            if (UIManager.GetGump<FpsGump>() == null)
            {
                UIManager.Add(new FpsGump(_world, 100, 100));
            }

            if (UIManager.GetGump<LightStatsGump>() == null)
            {
                UIManager.Add(new LightStatsGump(_world, 100, 140));
            }

            if (UIManager.GetGump<FrameProfileGump>() == null)
            {
                UIManager.Add(new FrameProfileGump(_world));
            }

            GameActions.Print(_world,
                "Lighting lab, Normals and diagnostics opened (staff). Use -lightlab, -normalsgump, -fps, -lightstats, -profile to toggle.");
        }

        public override void Update()
        {
            GUO.Utility.FrameWatch.Tick();

            // PORT DEVIATION (GUO): report the first frame after the chunk
            // warmup ended. One frame here is Update to the next Update.
            if (_warmupReportPending)
            {
                _warmupReportPending = false;
                _warmupProbeAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            else if (_warmupProbeAt != 0)
            {
                double firstFrameMs = System.Diagnostics.Stopwatch.GetElapsedTime(_warmupProbeAt)
                    .TotalMilliseconds;
                _warmupProbeAt = 0;
                Godot.GD.Print($"[GUO] warmup first frame: {firstFrameMs:0}ms");
            }

            Profile currentProfile = ProfileManager.CurrentProfile;

            SelectedObject.TranslatedMousePositionByViewport = Camera.MouseToWorldPosition();

            base.Update();

#if GUO_LABS
            // PORT DEVIATION (GUO): opt-in L4 neural terrain variants decode
            // completed tile downloads on the main thread and dirty the chunks
            // they land in. Off by default; absent from normal/export builds.
            GUO.Labs.TerrainVariants.Pump(_world);
            // PORT DEVIATION (GUO): opt-in L4 procedural land reattaches its
            // material after a batcher recreation and refreshes its gump.
            GUO.Labs.ProceduralTerrain.ProceduralTerrainLab.Pump(_world);
#endif

            if (_time_cleanup < Time.Ticks)
            {
                _world.Map?.ClearUnusedBlocks();
                _time_cleanup = Time.Ticks + 500;
            }

            PacketHandlers.SendMegaClilocRequests(_world);

            if (_forceStopScene)
            {
                LoginScene loginScene = new LoginScene(_world);
                Client.Game.SetScene(loginScene);
                loginScene.Reconnect = true;

                return;
            }

            if (!_world.InGame)
            {
                return;
            }

            MaybeOpenLightingLab();

            if (Time.Ticks > _timePing)
            {
                NetClient.Socket.Statistics.SendPing();
                _timePing = (long)Time.Ticks + 1000;
            }

            _world.Update();
            // PORT DEVIATION (GUO): generated ambient music zones tick here.
            IO.Audio.MusicZones.Update(_world);
            IO.Audio.SfxZones.Update(_world);
            IO.Audio.PackVoice.Update(_world);
            _animatedStaticsManager.Process();
            _world.BoatMovingManager.Update();
            _world.Player.Pathfinder.ProcessAutoWalk();
            _world.DelayedObjectClickManager.Update();

            if (!MoveCharacterByMouseInput() && !currentProfile.DisableArrowBtn)
            {
                Direction dir = DirectionHelper.DirectionFromKeyboardArrows(
                    _flags[0],
                    _flags[2],
                    _flags[1],
                    _flags[3]
                );

                if (_world.InGame && !_world.Player.Pathfinder.AutoWalking && dir != Direction.NONE)
                {
                    _world.Player.Walk(dir, currentProfile.AlwaysRun);
                }
            }

            if (
                _followingMode && SerialHelper.IsMobile(_followingTarget) && !_world.Player.Pathfinder.AutoWalking
            )
            {
                Mobile follow = _world.Mobiles.Get(_followingTarget);

                if (follow != null)
                {
                    int distance = follow.Distance;

                    if (distance > _world.ClientViewRange)
                    {
                        StopFollowing();
                    }
                    else if (distance > 3)
                    {
                        _world.Player.Pathfinder.WalkTo(follow.X, follow.Y, follow.Z, 1);
                    }
                }
                else
                {
                    StopFollowing();
                }
            }

            _world.Macros.Update();

            if (
                (currentProfile.CorpseOpenOptions == 1 || currentProfile.CorpseOpenOptions == 3)
                    && _world.TargetManager.IsTargeting
                || (currentProfile.CorpseOpenOptions == 2 || currentProfile.CorpseOpenOptions == 3)
                    && _world.Player.IsHidden
            )
            {
                _useItemQueue.ClearCorpses();
            }

            _useItemQueue.Update();

            if (!UIManager.IsMouseOverWorld)
            {
                SelectedObject.Object = null;
            }

            if (
                _world.TargetManager.IsTargeting
                && _world.TargetManager.TargetingState == CursorTarget.MultiPlacement
                && _world.CustomHouseManager == null
                && _world.TargetManager.MultiTargetInfo != null
            )
            {
                if (_multi == null)
                {
                    _multi = Item.Create(_world, 0);
                    _multi.Graphic = _world.TargetManager.MultiTargetInfo.Model;
                    _multi.Hue = _world.TargetManager.MultiTargetInfo.Hue;
                    _multi.IsMulti = true;
                }

                if (SelectedObject.Object is GameObject gobj)
                {
                    ushort x,
                        y;
                    sbyte z;

                    int cellX = gobj.X % 8;
                    int cellY = gobj.Y % 8;

                    GameObject o = _world.Map.GetChunk(gobj.X, gobj.Y)?.Tiles[cellX, cellY];

                    if (o != null)
                    {
                        x = o.X;
                        y = o.Y;
                        z = o.Z;
                    }
                    else
                    {
                        x = gobj.X;
                        y = gobj.Y;
                        z = gobj.Z;
                    }

                    _world.Map.GetMapZ(x, y, out sbyte groundZ, out sbyte _);

                    if (gobj is Static st && st.ItemData.IsWet)
                    {
                        groundZ = gobj.Z;
                    }

                    x = (ushort)(x - _world.TargetManager.MultiTargetInfo.XOff);
                    y = (ushort)(y - _world.TargetManager.MultiTargetInfo.YOff);
                    z = (sbyte)(groundZ - _world.TargetManager.MultiTargetInfo.ZOff);

                    _multi.SetInWorldTile(x, y, z);
                    _multi.CheckGraphicChange();

                    _world.HouseManager.TryGetHouse(_multi.Serial, out House house);

                    foreach (Multi s in house.Components)
                    {
                        s.IsHousePreview = true;
                        s.SetInWorldTile(
                            (ushort)(_multi.X + s.MultiOffsetX),
                            (ushort)(_multi.Y + s.MultiOffsetY),
                            (sbyte)(_multi.Z + s.MultiOffsetZ)
                        );
                    }
                }
            }
            else if (_multi != null)
            {
                _world.HouseManager.RemoveMultiTargetHouse();
                _multi.Destroy();
                _multi = null;
            }

            if (_isMouseLeftDown && !Client.Game.UO.GameCursor.ItemHold.Enabled)
            {
                if (
                    _world.CustomHouseManager != null
                    && _world.CustomHouseManager.SelectedGraphic != 0
                    && !_world.CustomHouseManager.SeekTile
                    && !_world.CustomHouseManager.Erasing
                    && Time.Ticks > _timeToPlaceMultiInHouseCustomization
                )
                {
                    if (
                        SelectedObject.Object is GameObject obj
                        && (
                            obj.X != _lastSelectedMultiPositionInHouseCustomization.X
                            || obj.Y != _lastSelectedMultiPositionInHouseCustomization.Y
                        )
                    )
                    {
                        _world.CustomHouseManager.OnTargetWorld(obj);
                        _timeToPlaceMultiInHouseCustomization = Time.Ticks + 50;
                        _lastSelectedMultiPositionInHouseCustomization.X = obj.X;
                        _lastSelectedMultiPositionInHouseCustomization.Y = obj.Y;
                    }
                }
                else if (Time.Ticks - _holdMouse2secOverItemTime >= 1000)
                {
                    if (SelectedObject.Object is Item it && GameActions.PickUp(_world, it.Serial, 0, 0))
                    {
                        _isMouseLeftDown = false;
                        _holdMouse2secOverItemTime = 0;
                    }
                }
            }
        }

        public override bool Draw(UltimaBatcher2D batcher, RenderTargets renderTargets)
        {
            ResetSpeedWeatherFrame(); // PORT DEVIATION (GUO): retire before early return.
            ResetSpeedClouds(); // PORT DEVIATION (GUO): no stale clouds on early return.
            _speedCloudPublication = renderTargets;
            _speedCloudFrame = renderTargets.CloudFrame;
            if (!_world.InGame)
            {
                return false;
            }

            if (CheckDeathScreen(batcher))
            {
                return true;
            }

            // PORT DEVIATION (GUO): durable light trace. Change-only lines plus a
            // one-second summary in the client log, so a lamp flicker names its
            // own cause (owner texture, source churn, ambient, reach, shadows).
            GUO.Renderer.Lights.LightFrameTrace.BeginFrame();

            // PORT DEVIATION (GUO): explicit extended zoom reaches the full current facet.
            EnsureOverviewZoomRange();
            // PORT DEVIATION (GUO): explicit extended zoom uses bounded overview tiles.
            if (OverviewActive)
            {
                DrawOverview(batcher, renderTargets);
                return base.Draw(batcher, renderTargets);
            }
            LeaveOverview();

            // PORT DEVIATION (GUO): upstream saves the device viewport, sets
            // it to the camera's rectangle around the world draw, and restores
            // it. There is nothing to set: the world is drawn into a render
            // target that IS the camera's rectangle -- RenderTargets sizes it
            // from the same numbers -- and RenderTargets.Draw places it on
            // screen afterwards. Camera.GetViewportRect() is what the saved
            // value would have been set to, and nothing else reads it.
            Transform2D matrix = Camera.ViewTransform;
            // PORT DEVIATION (GUO): match IsometricWorld.fx's clip-space
            // (-0.5 / width, +0.5 / height) offset: -0.25 target pixels on
            // each Godot screen axis, independent of zoom. Apply to both the
            // world and its light target; Camera/picking retain upstream math.
            // Without this offset, nearest sampling exposes atlas-edge seams.
            matrix.Origin -= new Vector2(0.25f, 0.25f);

            bool can_draw_lights = false;

            can_draw_lights = PrepareLightsRendering(batcher, ref matrix, renderTargets);

            // PORT DEVIATION (GUO): start this world draw's offer collection.
            // Classic preparation above must consume the preceding draw first.
            // Also discard sources left by a failed draw before its consumers.
            _lightCount = 0;
            _rtSourceCount = 0;
            long d0 = OperatingSystem.IsBrowser()
                ? System.Diagnostics.Stopwatch.GetTimestamp()
                : 0;
            DrawWorld(batcher, ref matrix, renderTargets);
            if (d0 != 0)
            {
                double drawMs = System.Diagnostics.Stopwatch.GetElapsedTime(d0).TotalMilliseconds;
                if (drawMs > 100)
                {
                    GUO.Utility.FrameWatch.Note($"world draw {drawMs:0}ms");
                }
            }

            // PORT DEVIATION (GUO): Realtime lights (ADR-0039) consume this
            // frame's offers after the world draw; nothing when the option is off.
            // Exactly one cursor-light update per frame, before either light
            // path collects its sources (the hover pick is this frame's).
            UpdateRealtimeCursorLight();
            DrawRealtimeLights(renderTargets, ref matrix);
            // PORT DEVIATION (GUO): ADR-0048 queues this frame's bounded GPU lights.
            DrawSpeedLights(batcher,renderTargets,ref matrix);

            // PORT DEVIATION (GUO): name the presented light for this frame, then
            // roll the trace. Exactly one of the two paths above may own it.
            {
                var lightOwner = renderTargets.LightOverride;
                GUO.Renderer.Lights.LightOwner owner = GUO.Renderer.Lights.LightOwner.None;
                long token = 0;
                if (lightOwner != null)
                {
                    if (ReferenceEquals(lightOwner, RealtimeLightTexture))
                    {
                        owner = GUO.Renderer.Lights.LightOwner.Canvas; token = (long)lightOwner.GetInstanceId();
                    }
                    else if (ReferenceEquals(lightOwner, _speedLightOverride))
                    {
                        owner = GUO.Renderer.Lights.LightOwner.Speed; token = (long)lightOwner.GetRid().Id;
                    }
                    else
                    {
                        owner = GUO.Renderer.Lights.LightOwner.Other; token = (long)lightOwner.GetInstanceId();
                    }
                }

                GUO.Renderer.Lights.LightFrameTrace.Owner(owner, token,
                    renderTargets.SpeedLightBlend != null,
                    GUO.Renderer.DepthWorld.OrderedWorldCapture.LastFrameLit);
                GUO.Renderer.Lights.LightFrameTrace.EndFrame();
            }

            return base.Draw(batcher, renderTargets);
        }

        private void DrawWorld(UltimaBatcher2D batcher, ref Transform2D matrix, RenderTargets renderTargets)
        {
            // PORT DEVIATION (GUO): start the staff Normals overlay frame (which
            // statics drew, and how many were tinted last frame).
            GUO.Renderer.Normals.NormalOverlay.BeginFrame();

            batcher.SetRenderTarget(renderTargets.WorldRenderTarget);

            // PORT DEVIATION (GUO): warm the sprite pipelines on the first
            // world draw of this scene, before the world uses them. The
            // browser paid for that compile inside "world draw"; one
            // transparent 1x1 quad per sprite material on this canvas makes it
            // happen first. The items are hidden and freed two frames later.
            if (!_shaderWarmDone)
            {
                _shaderWarmDone = true;
                batcher.WarmSpriteShaders();
            }

            SelectedObject.Object = null;
            Profiler.EnterContext(Profiler.ProfilerContext.RENDER_FRAME_WORLD_PREPARE);
            PrepareGpuWorld(batcher, matrix, renderTargets); // PORT DEVIATION (GUO): --gpu-world (ADR-0007)
            // PORT DEVIATION (GUO): admit before static gather suppression.
            DepthWorldProbe.FrameAdmitted = batcher.CanAdmitDepthWorld(
                _splatObjects.Count == 0 && (_terrainLayers == null || _terrainLayers.Count == 0)
                && !ProfileManager.CurrentProfile.EnhancedHD);
            // PORT DEVIATION (GUO): ADR-0044 water: styled water is admitted and
            // drawn by the Depth World's water programs (OrderedWorldWater).
            FillGameObjectList();

            // PORT DEVIATION (GUO): while the pad's interact radar is up, the
            // thing it has chosen is what the world highlights, as if the
            // mouse were over it (Input.Gamepad.PadRadar); upstream has no pad.
            if (GUO.Input.Gamepad.PadRadar.Highlight is BaseGameObject padChoice)
            {
                SelectedObject.Object = padChoice;
            }

            // PORT DEVIATION (GUO): upstream highlights the selected object by
            // drawing it again on top with the highlight hue. A meshed object
            // (ADR-0004) is not drawn one by one, so its hue is written into
            // the chunk mesh's vertices instead and restored the next frame.
            //
            // Restore previous highlight's original hue before applying new one
            if (_prevMeshHighlight != null
                && _prevMeshHighlight.InChunkMesh
                && _prevMeshHighlight.MeshSpriteIndex >= 0)
            {
                var prevChunk = _world.Map.GetChunk(_prevMeshHighlight.X, _prevMeshHighlight.Y);
                if (prevChunk?.Mesh != null)
                {
                    if (_prevMeshHighlight.IsDestroyed)
                    {
                        // Its sprite index may already belong to something
                        // else, so do not write through it: rebuild the mesh,
                        // which writes every sprite's own hue.
                        prevChunk.Mesh.IsDirty = true;
                    }
                    else if (_prevMeshHighlight is not Land && prevChunk.Mesh.Instanced)
                    {
                        // PORT DEVIATION (GUO): --gpu-world keeps the static's hue in its instance.
                        ApplyInstanceHue(_prevMeshHighlight, prevChunk.Mesh, ref GUO.Game.Map.ChunkMesh.ItemDataOf(_prevMeshHighlight));
                    }
                    else
                    {
                        var prevLayer = _prevMeshHighlight is Land ? prevChunk.Mesh.Land : prevChunk.Mesh.Statics;
                        ApplyMeshHue(_prevMeshHighlight, prevLayer);
                    }
                }
            }
            _prevMeshHighlight = null;

            // Apply highlight hue to mesh vertex for selected meshed object
            // (instead of redrawing it on top, which breaks z-order for overlapping objects)
            if (ProfileManager.CurrentProfile.HighlightGameObjects
                && SelectedObject.Object is GameObject selObj
                && selObj.InChunkMesh && selObj.MeshSpriteIndex >= 0)
            {
                var chunk = _world.Map.GetChunk(selObj.X, selObj.Y);
                if (chunk?.Mesh != null)
                {
                    var layer = selObj is Land ? chunk.Mesh.Land : chunk.Mesh.Statics;
                    float shaderType = selObj is Land land && land.IsStretched
                        ? ShaderHueTranslator.SHADER_LAND_HUED
                        : ShaderHueTranslator.SHADER_HUED;
                    if (selObj is not Land && chunk.Mesh.Instanced)
                    {
                        // PORT DEVIATION (GUO): --gpu-world keeps the static's hue in its instance.
                        chunk.Mesh.Instances.SetHue(
                            selObj.MeshSpriteIndex,
                            Constants.HIGHLIGHT_CURRENT_OBJECT_HUE - 1,
                            shaderType
                        );
                    }
                    else
                    layer.SetHue(
                        selObj.MeshSpriteIndex,
                        Constants.HIGHLIGHT_CURRENT_OBJECT_HUE - 1,
                        shaderType
                    );
                    _prevMeshHighlight = selObj;
                }
            }

            Profiler.ExitContext(Profiler.ProfilerContext.RENDER_FRAME_WORLD_PREPARE);
            Profiler.EnterContext(Profiler.ProfilerContext.RENDER_FRAME_WORLD);
            batcher.SetSampler(SamplerState.PointClamp);

            batcher.Begin(matrix);
            batcher.SetBrightlight(ProfileManager.CurrentProfile.TerrainShadowsLevel * 0.1f);
            // PORT DEVIATION (GUO): art-derived normals for the canvas path
            // (web and Compatibility). Off at 0, which is upstream's shading.
            GUO.Renderer.Normals.ArtNormals.Push(batcher, ProfileManager.CurrentProfile);

            if (ProfileManager.CurrentProfile.UseCircleOfTransparency
                && ProfileManager.CurrentProfile.CircleOfTransparencyType != 1) // gradient mode uses CPU alpha, not shader
            {
                batcher.SetCircleOfTransparencyRadius(
                    (float)ProfileManager.CurrentProfile.CircleOfTransparencyRadius / Camera.Zoom
                );
                // PORT DEVIATION (GUO): upstream's shader measures from the
                // middle of the world render target through clip space; the
                // Godot shader measures from a uniform, so the middle is
                // handed over here, in the target's own pixels.
                var worldSize = renderTargets.GameWorldSceneAfterDPI;
                batcher.CircleOfTransparencyCenter = new Vector2(worldSize.Width * 0.5f, worldSize.Height * 0.5f);
            }
            else
            {
                batcher.SetCircleOfTransparencyRadius(0f);
            }

            // GUO: SetStencil is a no-op on the canvas batcher; draw order does
            // the depth work (ADR-0002). The call is kept to match upstream.
            // https://shawnhargreaves.com/blog/depth-sorting-alpha-blended-objects.html
            batcher.SetStencil(DepthStencilState.Default);

            // PORT DEVIATION (GUO): staged gaussian splats (ComfyUI multis),
            // queued in GameScene.Splats.cs so they sort, occlude and pick
            // with everything else. Nothing without GUO_SPLAT_STAGE.
            QueueStagedSplats();

            // PORT DEVIATION (GUO): generated terrain layers (ComfyUI
            // underlays/overlays). Overlays join the sorted stream at their
            // centre depth; underlays draw here, below even the land.
            QueueTerrainLayers();
#if GUO_LABS
            // PORT DEVIATION (GUO): owner-requested UO+ weather; absent from exports.
            QueueWeatherLab();
#endif
            DrawUnderlays(batcher);

            // PORT DEVIATION (GUO): ADR-0044 production depth backend; complete canvas replay.
            // PORT DEVIATION (GUO): ADR-0048 origin belongs to the captured frame.
            if (Renderer.SpeedMode.SpeedModeDebug.Active)
                batcher.OrderedSurfaceOrigin=SpeedModeCameraOrigin();
            // PORT DEVIATION (GUO): splat placements no longer disqualify the
            // ordered world. Splat meshes are deferred until the world (and its
            // speed-light pass) has presented (UltimaBatcher2D.DrawSplatMesh),
            // so placing or hiding MoGe does not change the lighting model.
            bool orderedWorld = (!DepthWorldProbe.Enabled || DepthWorldProbe.FrameAdmitted)
                && (_terrainLayers == null || _terrainLayers.Count == 0);
            batcher.BeginOrderedWorld(orderedWorld);
            _renderLists.FinishDepthWorldAdmission(batcher, _meshChunks, _maxGroundZ);
            RenderedObjectsCount = _renderLists.DrawRenderLists(
                batcher,
                _maxGroundZ,
                _meshChunks, // PORT DEVIATION (GUO): ADR-0044, _visibleChunks less the cleared off-screen ones
                _offset.X,
                _offset.Y
            );

            // Change-only proof line: the enhanced path is kept with splats
            // present (they draw after the presenter); it is lost only for the
            // reasons that always lost it (terrain layers, HD, no device).
            GUO.Renderer.Lights.LightFrameTrace.Note("splat-gate",
                $"splats={_splatObjects.Count} ordered-world={(orderedWorld ? "on" : "off")}"
                + (orderedWorld
                    ? $", splats drawn post-world ({batcher.DeferredSplats}); speed lights kept"
                    : ", speed lights off this frame (classic canvas lights)")
                + " at GameScene.DrawWorld");

            batcher.EndOrderedWorld();
            RedrawWorldOnCanvas(batcher); // PORT DEVIATION (GUO): --gpu-world (GPU-03)

            if (
                _multi != null
                && _world.TargetManager.IsTargeting
                && _world.TargetManager.TargetingState == CursorTarget.MultiPlacement
            )
            {
                _multi.Draw(
                    batcher,
                    _multi.RealScreenPosition.X,
                    _multi.RealScreenPosition.Y,
                    _multi.CalculateDepthZ()
                );
            }

            // draw weather
            DrawAmbientParticles(batcher); // PORT DEVIATION (GUO): UO+ opt-in, ADR-0042
            DrawAtmosphere(batcher); // PORT DEVIATION (GUO): parallel Atmosphere layer
            DrawSpeedClouds(batcher, false); // PORT DEVIATION (GUO): experimental above-cloud view
            DrawSpeedWeather(batcher, renderTargets, matrix, MAX_LAYER_DEPTH - 1); // PORT DEVIATION (GUO): ADR-0048

            DrawSelection(batcher, MAX_LAYER_DEPTH);

            batcher.SetSampler(null);
            batcher.SetStencil(null);
            // PORT DEVIATION (GUO): upstream clears the radius here, and an
            // XNA effect parameter only reaches the draws after it. A Godot
            // material parameter has one value per frame, read when the frame
            // renders, so clearing it here cleared it for the world drawn
            // above too, and the circle never showed. Nothing outside the
            // world sets the circle bit, so leaving the radius set is safe;
            // the branch above clears it when the circle is off.
            batcher.End();

            int flushes = batcher.FlushesDone;
            int switches = batcher.TextureSwitches;
            batcher.SetRenderTarget(null);
            Profiler.ExitContext(Profiler.ProfilerContext.RENDER_FRAME_WORLD);
        }

        /// <summary>
        /// The UO+ Sun/moon slider as a canvas daylight multiplier:
        /// 100% = 1, 0% = 0 (true dark), 200% = 2. Realtime lights and the
        /// Depth World use the same slider on their own ambient paths.
        /// </summary>
        internal static float ClassicDaylightMultiplier(int percent) =>
            Math.Clamp(percent * 0.01f, 0f, 2f);

        private bool PrepareLightsRendering(UltimaBatcher2D batcher, ref Transform2D matrix, RenderTargets renderTargets)
        {
            InitializeRenderTargets(renderTargets);

            PrepareSpellLights(); // PORT DEVIATION (GUO): ADR-0039 spell bursts follow their option

            if (
                !UseLights && !UseAltLights
                || _world.Player.IsDead && ProfileManager.CurrentProfile.EnableBlackWhiteEffect
            )
            {
                batcher.SetRenderTarget(renderTargets.LightRenderTarget);
                batcher.Clear(new Godot.Color(0, 0, 0, 0));
                batcher.SetRenderTarget(null);

                return false;
            }

            batcher.SetRenderTarget(renderTargets.LightRenderTarget);
            batcher.Clear(Godot.Colors.Black);

            if (!UseAltLights)
            {
                // UO+ Sun/moon brightness drives the classic canvas daylight
                // ambient clear. It scales no additive lamp sprite, and does
                // not edit World.Light or the ClassicUO light-level override.
                // 0% is true 0 (black ambient); 100% is unity, 200% is 2.
                int ambientPercent = System.OperatingSystem.IsBrowser()
                    ? (ProfileManager.CurrentProfile?.SpeedModeAmbientBrightness ?? 100)
                    : GUO.Renderer.SpeedMode.Shadows.SunCycle.AmbientPercent(
                        ProfileManager.CurrentProfile);
                float daylight = ClassicDaylightMultiplier(ambientPercent);
                float lightColor = _world.Light.IsometricLevel;

                if (ProfileManager.CurrentProfile.UseDarkNights)
                {
                    lightColor -= 0.04f;
                }

                lightColor = Math.Max(0f, lightColor * daylight);
                batcher.Clear(
                    new Godot.Color(lightColor, lightColor, lightColor, 1)
                );
            }

            batcher.Begin(matrix);
            batcher.SetBlendState(BlendState.Additive);

            Vector3 hue = Vector3.Zero;

            hue.Z = 1f;

            for (int i = 0; i < _lightCount; i++)
            {
                ref LightData l = ref _lights[i];
                ref readonly var lightInfo = ref Client.Game.UO.Lights.GetLight(l.ID);

                if (lightInfo.Texture == null)
                {
                    continue;
                }

                hue.X = l.Color;
                hue.Y =
                    hue.X > 1.0f
                        ? l.IsHue
                            ? ShaderHueTranslator.SHADER_HUED
                            : ShaderHueTranslator.SHADER_LIGHTS
                        : ShaderHueTranslator.SHADER_NONE;

                batcher.Draw(
                    lightInfo.Texture,
                    new Vector2(
                        l.DrawX - lightInfo.UV.Width * 0.5f,
                        l.DrawY - lightInfo.UV.Height * 0.5f
                    ),
                    lightInfo.UV,
                    hue,
                    0f
                );
            }

            _lightCount = 0;

            batcher.SetBlendState(null);
            batcher.End();

            batcher.SetRenderTarget(null);

            return true;
        }

        private void InitializeRenderTargets(RenderTargets renderTargets)
        {
            renderTargets.SetLightsConfiguration(
                UseAltLights ? _altLightsBlend : (UseLights ? _darknessBlend : () => null),
                () =>
                {
                    Vector3 v = Vector3.Zero;
                    v.Z = UseAltLights ? 0.5f : 1f;
                    return v;
                }
            );
        }

        public override void DrawUI(UltimaBatcher2D batcher)
        {
            // PORT DEVIATION (GUO): no hidden world labels/health targets in overview.
            if (OverviewActive) { SelectedObject.Object = null; return; }
            _healthLinesManager.Draw(batcher, 0f);

            if (!UIManager.IsMouseOverWorld)
            {
                SelectedObject.Object = null;
            }

            _world.WorldTextManager.ProcessWorldText(true);
            _world.WorldTextManager.Draw(batcher, Camera.Bounds.X, Camera.Bounds.Y, 0);
        }

        public void DrawSelection(UltimaBatcher2D batcher, float layerDepth)
        {
            if (_isSelectionActive)
            {
                Vector3 selectionHue = new()
                {
                    Z = 0.7f
                };

                Point upperLeftInWorld = Camera.ScreenToWorld(new Point(
                    Math.Min(_selectionStart.X, Mouse.Position.X) - Camera.Bounds.X,
                    Math.Min(_selectionStart.Y, Mouse.Position.Y) - Camera.Bounds.Y
                ));

                Point lowerRightInWorld = Camera.ScreenToWorld(new Point(
                    Math.Max(_selectionStart.X, Mouse.Position.X) - Camera.Bounds.X,
                    Math.Max(_selectionStart.Y, Mouse.Position.Y) - Camera.Bounds.Y
                ));

                Rectangle selectionRect = new Rectangle(
                    upperLeftInWorld.X,
                    upperLeftInWorld.Y,
                    lowerRightInWorld.X - upperLeftInWorld.X,
                    lowerRightInWorld.Y - upperLeftInWorld.Y
                );

                batcher.Draw(
                    SolidColorTextureCache.GetTexture(Color.Black),
                    selectionRect,
                    selectionHue,
                    layerDepth
                );

                selectionHue.Z = 0.3f;

                batcher.DrawRectangle(
                    SolidColorTextureCache.GetTexture(Color.DeepSkyBlue),
                    selectionRect.X,
                    selectionRect.Y,
                    selectionRect.Width,
                    selectionRect.Height,
                    selectionHue,
                    layerDepth
                );
            }
        }

        private static readonly RenderedText _youAreDeadText = RenderedText.Create(
            ResGeneral.YouAreDead,
            0xFFFF,
            3,
            false,
            FontStyle.BlackBorder,
            TEXT_ALIGN_TYPE.TS_LEFT
        );

        private bool CheckDeathScreen(UltimaBatcher2D batcher)
        {
            if (
                ProfileManager.CurrentProfile != null
                && ProfileManager.CurrentProfile.EnableDeathScreen
            )
            {
                if (_world.InGame)
                {
                    if (_world.Player.IsDead && _world.Player.DeathScreenTimer > Time.Ticks)
                    {
                        batcher.Begin();
                        _youAreDeadText.Draw(
                            batcher,
                            Camera.Bounds.X + (Camera.Bounds.Width / 2 - _youAreDeadText.Width / 2),
                            Camera.Bounds.Bottom / 2,
                            0f
                        );
                        batcher.End();

                        return true;
                    }
                }
            }

            return false;
        }

        private void StopFollowing()
        {
            if (_followingMode)
            {
                _followingMode = false;
                _followingTarget = 0;
                _world.Player.Pathfinder.StopAutoWalk();

                _world.MessageManager.HandleMessage(
                    _world.Player,
                    ResGeneral.StoppedFollowing,
                    string.Empty,
                    0,
                    MessageType.Regular,
                    3,
                    TextType.CLIENT
                );
            }
        }

        private struct LightData
        {
            public byte ID;
            public ushort Color;
            public bool IsHue;
            public int DrawX,
                DrawY;
        }
    }
}
