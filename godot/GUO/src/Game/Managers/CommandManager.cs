// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using GUO.Configuration;
using GUO.Game.GameObjects;
using GUO.Game.Scenes;
using GUO.Game.UI.Gumps;
using GUO.Input;
using GUO.Resources;
using GUO.Utility.Logging;

namespace GUO.Game.Managers
{
    internal sealed class CommandManager
    {
        private readonly Dictionary<string, Action<string[]>> _commands = new Dictionary<string, Action<string[]>>();
        private readonly World _world;
        private static FpsGump _fpsGump;
        private static LightStatsGump _lightStatsGump;

        public CommandManager(World world)
        {
            _world = world;
        }

        public void Initialize()
        {
            // PORT DEVIATION (GUO): opt-in Labs share one registration seam; absent from normal/export builds.
#if GUO_LABS
            GUO.Labs.LabsRegistration.Register(_world, command: Register);
#endif
            // PORT DEVIATION (GUO): explicit local UI authoring capture/apply, preserving live control behavior.
            // PORT DEVIATION (GUO): ADR-0046 diagnostic view, mode remains opt-in.
            Register("speedmode", args => {
                if (args.Length == 1 && args[0] == "gbuf")
                    Renderer.SpeedMode.SpeedModeDebug.GBuffer = !Renderer.SpeedMode.SpeedModeDebug.GBuffer;
                else GameActions.Print(_world, "speedmode gbuf: toggle surface classes (enable Lighting speed mode first).");
            });

            // PORT DEVIATION (GUO): realtime lighting toggle (ADR-0039 / ADR-0048).
            // Classic realtime lights (RealtimeLights) and the enhanced speed-mode
            // lighting (LightingSpeedMode) are both off by default; this flips the
            // classic one and rebuilds the world. Enhanced lighting is toggled in
            // Options -> GUO -> Lighting.
            Register("lights", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                profile.RealtimeLights = !profile.RealtimeLights;
                if (profile.RealtimeLights) profile.LightingSpeedMode = false;
                ThemeManager.Reapply(_world);
                GameActions.Print(_world, $"Realtime lights: {(profile.RealtimeLights ? "on (classic)" : "off")}.");
            });

            // PORT DEVIATION (GUO): enhanced (speed-mode) lighting toggle.
            Register("speedlighting", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                profile.LightingSpeedMode = !profile.LightingSpeedMode;
                if (profile.LightingSpeedMode) profile.RealtimeLights = false;
                ThemeManager.Reapply(_world);
                GameActions.Print(_world, $"Enhanced lighting: {(profile.LightingSpeedMode ? "on" : "off")}.");
            });

            // PORT DEVIATION (GUO): speed-mode sub-option toggles (need enhanced lighting).
            Register("normalmaps", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                profile.SpeedModeNormalMaps = !profile.SpeedModeNormalMaps;
                Client.Game.UO.Arts.RefreshAllNormals();
                ThemeManager.Reapply(_world);
                GameActions.Print(_world, $"Normal-map facing: {(profile.SpeedModeNormalMaps ? "on" : "off")} (needs enhanced lighting).");
            });
            // PORT DEVIATION (GUO): normal-map bake status (MoGe while playing).
            Register("normals", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                int cached = Renderer.Normals.NormalWorker.CachedCount();
                int pending = Renderer.Normals.NormalWorker.PendingCount;
                int done = Renderer.Normals.NormalWorker.CompletedCount;
                int failed = Renderer.Normals.NormalWorker.FailedCount;
                GameActions.Print(_world,
                    $"Normal maps: {cached} cached, {pending} queued, {done} baked this session, {failed} failed. " +
                    "Toggle in Options > GUO > Lighting and shadows (needs enhanced lighting).");
                try
                {
                    GUO.Utility.Logging.Log.Warn(
                        $"[Normals] state: speedSupported={GUO.Renderer.SpeedMode.SpeedModeDebug.Supported} " +
                        $"speedActive={GUO.Renderer.SpeedMode.SpeedModeDebug.Active} " +
                        $"reason={GUO.Renderer.SpeedMode.SpeedModeDebug.UnavailableReason ?? "none"} " +
                        $"normalMaps={profile.SpeedModeNormalMaps}");
                }
                catch
                {
                }
            });
            // PORT DEVIATION (GUO): static relief strength for the speed-mode
            // art-normal path (ADR-0048). 1 is the baked slope, 3 the default;
            // sweep 1..8 to pick the look. Session only, never saved.
            Register("normalstrength", s =>
            {
                if (s != null && s.Length > 0
                    && float.TryParse(s[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float value))
                {
                    float clamped = Math.Clamp(value,
                        GUO.Renderer.DepthWorld.OrderedWorldDevice.MinNormalStrength,
                        GUO.Renderer.DepthWorld.OrderedWorldDevice.MaxNormalStrength);
                    GUO.Renderer.DepthWorld.OrderedWorldDevice.NormalStrength = clamped;
                    GameActions.Print(_world,
                        $"Normal strength: {clamped:0.##} (0 = class facing, 1 = baked slope, " +
                        $"default {GUO.Renderer.DepthWorld.OrderedWorldDevice.DefaultNormalStrength:0.##}; " +
                        "needs enhanced lighting and normal-map facing).");
                }
                else
                {
                    GameActions.Print(_world,
                        $"Normal strength: {GUO.Renderer.DepthWorld.OrderedWorldDevice.NormalStrength:0.##}. " +
                        "Use -normalstrength 3 (0.." +
                        $"{GUO.Renderer.DepthWorld.OrderedWorldDevice.MaxNormalStrength:0}; 0 turns it off).");
                }
            });
            // PORT DEVIATION (GUO): Stage 1 parallax occlusion on statics.
            // 0 is off; the default when the flag is given is 0.35. Session
            // only, and ignored unless normal-map facing is on.
            Register("parallax", s =>
            {
                if (s != null && s.Length > 0
                    && float.TryParse(s[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float value))
                {
                    float clamped = Math.Clamp(value, 0f, 1f);
                    GUO.Renderer.DepthWorld.OrderedWorldDevice.ParallaxDepth = clamped;
                    GameActions.Print(_world,
                        $"Parallax: {clamped:0.##} (0 off; 0.2-0.5 sensible; " +
                        "needs enhanced lighting and normal-map facing).");
                }
                else
                {
                    GameActions.Print(_world,
                        $"Parallax: {GUO.Renderer.DepthWorld.OrderedWorldDevice.ParallaxDepth:0.##}. " +
                        "Use -parallax 0.35 (0..1; 0 turns it off).");
                }
            });
            // PORT DEVIATION (GUO): Stage 1 displacement mapping on statics.
            // 0 is off; 1 extrudes a full-height texel by ~10 screen pixels.
            // Session only, and ignored unless normal-map facing is on.
            Register("displacement", s =>
            {
                if (s != null && s.Length > 0
                    && float.TryParse(s[0], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float value))
                {
                    float clamped = Math.Clamp(value, 0f,
                        GUO.Renderer.DepthWorld.OrderedWorldDevice.MaxDisplacementScale);
                    GUO.Renderer.DepthWorld.OrderedWorldDevice.DisplacementScale = clamped;
                    GameActions.Print(_world,
                        $"Displacement: {clamped:0.##} (0 off; 1 = ~10 px at full height; " +
                        "needs enhanced lighting and normal-map facing).");
                }
                else
                {
                    GameActions.Print(_world,
                        $"Displacement: {GUO.Renderer.DepthWorld.OrderedWorldDevice.DisplacementScale:0.##}. " +
                        "Use -displacement 1 (0..2; 0 turns it off).");
                }
            });
            // PORT DEVIATION (GUO): staff lighting lab gump.
            Register("lightlab", _ =>
            {
                UIManager.Add(new LightingLabGump(_world));
                GameActions.Print(_world, "Lighting lab opened.");
            });
            // PORT DEVIATION (GUO): staff normal-bake gump.
            Register("normalsgump", _ =>
            {
                UIManager.Add(new NormalsGump(_world));
                GameActions.Print(_world, "Normals gump opened.");
            });
            // PORT DEVIATION (GUO): quick light-range setter for testing.
            Register("lightrange", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                if (s != null && s.Length > 0 && int.TryParse(s[0], out int pct))
                {
                    profile.SpeedModeLightRange = pct;
                    ThemeManager.Reapply(_world);
                    GameActions.Print(_world, $"Light range: {profile.SpeedModeLightRange}%.");
                }
                else
                {
                    GameActions.Print(_world, $"Light range: {profile.SpeedModeLightRange}%. Use -lightrange 2000.");
                }
            });
            Register("ao", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                profile.SpeedModeAmbientOcclusion = !profile.SpeedModeAmbientOcclusion;
                ThemeManager.Reapply(_world);
                GameActions.Print(_world, $"Ambient occlusion: {(profile.SpeedModeAmbientOcclusion ? "on" : "off")} (needs enhanced lighting).");
            });
            // PORT DEVIATION (GUO): live toggles for the two speed-lighting
            // options whose effect is only visible near a window or at night,
            // so they can be A/B'd without editing the profile and restarting.
            Register("shafts", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                profile.AtmoShaftsEnabled = !profile.AtmoShaftsEnabled;
                GameActions.Print(_world, $"Window god rays: {(profile.AtmoShaftsEnabled ? "on" : "off")}.");
            });
            Register("windowlight", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                profile.SpeedModeWindowLight = !profile.SpeedModeWindowLight;
                GameActions.Print(_world, $"Window light: {(profile.SpeedModeWindowLight ? "on" : "off")}.");
            });
            // PORT DEVIATION (GUO): frame cap for diagnosing `out` (present/sync vs work).
            Register("fpscap", args =>
            {
                int cap = 0;
                if (args != null && args.Length > 0 && int.TryParse(args[0], out int parsed))
                    cap = Math.Clamp(parsed, 0, 250);
                Godot.Engine.MaxFps = cap;
                var vsync = Godot.DisplayServer.WindowGetVsyncMode();
                GameActions.Print(_world, $"Frame cap: {(cap == 0 ? "off" : cap.ToString())} (vsync {vsync}).");
            });
            // PORT DEVIATION (GUO): diagnostic probe — can many quads sample a
            // Texture2DArray by per-vertex layer as one canvas draw command?
            // Console lines are prefixed [batchprobe].
            Register("batchprobe", s =>
            {
                GUO.Renderer.BatchProbe.Toggle(_world);
                GameActions.Print(_world, $"Batch probe: {(GUO.Renderer.BatchProbe.Enabled ? "on" : "off")} (console [batchprobe]).");
            });
            // PORT DEVIATION (GUO): Stage A of the layered-atlas rework. The
            // runs --batched-world gathers go out as one ArrayMesh each instead
            // of one triangle array; same quads, same order, same texture.
            Register("meshbatch", s =>
            {
                GUO.Renderer.UltimaBatcher2D.MeshBatchWorld = !GUO.Renderer.UltimaBatcher2D.MeshBatchWorld;
                GameActions.Print(_world,
                    $"Mesh batch: {(GUO.Renderer.UltimaBatcher2D.MeshBatchWorld ? "on" : "off")} (batched sprite runs as canvas meshes).");
            });
            // PORT DEVIATION (GUO): Stage B of the layered-atlas rework. The
            // run's pages are the layers of one Texture2DArray, so a texture
            // change no longer ends a run. Implies -meshbatch; turning it off
            // leaves -meshbatch as it is.
            Register("meshbatch-array", s =>
            {
                GUO.Renderer.UltimaBatcher2D.MeshBatchArray = !GUO.Renderer.UltimaBatcher2D.MeshBatchArray;
                if (GUO.Renderer.UltimaBatcher2D.MeshBatchArray)
                {
                    GUO.Renderer.UltimaBatcher2D.MeshBatchWorld = true;
                }

                GameActions.Print(_world,
                    $"Mesh batch array: {(GUO.Renderer.UltimaBatcher2D.MeshBatchArray ? "on" : "off")} (sprite runs draw every atlas page from one texture array).");
            });
            Register("gumpcapture", _ => GUO.UI.Authoring.GumpCapture.SaveOpen(_world));
            Register("gumpapply", args => GUO.UI.Authoring.GumpCapture.ApplyFile(_world, args));
            Register("gumpopen", args => Input.Touch.Modern.ModernAuthoredGump.PreviewFile(_world, args));
            // PORT DEVIATION (GUO): native scripting panel; no external assistant.
            Register("scripts", s => Input.Touch.Modern.ModernScripts.Show(_world));
            Register("stopscript", s => _world.StopScripts());
            // PORT DEVIATION (GUO): ADR-0050 retains manual tools; generation is editor-only.
            // In-game splat placer (staged splats, live
            // preview + manifest save). Upstream has no generated content.
            Register("splat", s => UIManager.Add(new UI.Gumps.SplatPlacerGump(_world)));
            // PORT DEVIATION (GUO): ADR-0051 retains manual voice mappings; no synthesis.
            // Upstream mobiles are silent data.
            Register("voice", s => UIManager.Add(new UI.Gumps.VoiceGump(_world)));
            // PORT DEVIATION (GUO): live monitor — who spoke, in which voice,
            // from how far, at what volume, cache or fresh synthesis.
            Register("voices", s => UIManager.Add(new UI.Gumps.VoiceMonitorGump(_world)));
            Register("voicemon", s => UIManager.Add(new UI.Gumps.VoiceMonitorGump(_world)));
            Register("chunkdebug", s =>
            {
                GUO.Game.Map.ChunkMesh.LogInstanceReasons = !GUO.Game.Map.ChunkMesh.LogInstanceReasons;
                GameActions.Print(_world,
                    $"Chunk instance log {(GUO.Game.Map.ChunkMesh.LogInstanceReasons ? "on" : "off")}: "
                    + GUO.Game.Map.ChunkMesh.InstanceSummary());
            });
            // PORT DEVIATION (GUO): where the frame's main-thread time goes.
            Register("profile", s =>
            {
                var existing = UIManager.GetGump<FrameProfileGump>();
                if (existing != null)
                {
                    existing.Dispose();
                }
                else
                {
                    UIManager.Add(new FrameProfileGump(_world));
                }
            });
            // PORT DEVIATION (GUO): paperdoll -> MoGe splat pipeline (capture,
            // hash, background conversion). The preview render is separate.
            Register("paperdoll3d", s =>
            {
                var gump = UIManager.GetGump<UI.Gumps.PaperDollGump>(_world.Player?.Serial);
                if (gump == null)
                {
                    GameActions.Print(_world, "Paperdoll 3D: open your paperdoll first.");
                    return;
                }

                bool ready = UI.Gumps.PaperdollSplat.Ensure(_world, gump);
                GameActions.Print(_world, $"Paperdoll 3D: {UI.Gumps.PaperdollSplat.Status} ({(ready ? "cached" : "generating")})");
                GameActions.Print(_world, $"Paperdoll 3D preview: {gump.SplatInfo()}");
            });
            // PORT DEVIATION (GUO): ambient music zones (generated tracks,
            // tile rects, round-robin). Upstream music is data indices.
            Register("audiozones", s => UIManager.Add(new UI.Gumps.MusicZoneGump(_world)));
            Register("musiczone", s => UIManager.Add(new UI.Gumps.MusicZoneGump(_world)));
            Register("sfxzone", s => UIManager.Add(new UI.Gumps.MusicZoneGump(_world, true)));
            // PORT DEVIATION (GUO): terrain layers (ComfyUI underlays and
            // overlays) are read at boot; this re-reads layers.json live so
            // the Layers dock's edits show without restarting the client.
            Register("relayers", s =>
            {
                GameScene scene = Client.Game.GetScene<GameScene>();
                if (scene != null)
                {
                    scene.ReloadTerrainLayers();
                    GameActions.Print(_world, "Terrain layers reloaded.");
                }
            });
            Register
            (
                "info",
                s =>
                {
                    if (_world.TargetManager.IsTargeting)
                    {
                        _world.TargetManager.CancelTarget();
                    }

                    _world.TargetManager.SetTargeting(CursorTarget.SetTargetClientSide, CursorType.Target, TargetType.Neutral);
                }
            );

            Register
            (
                "datetime",
                s =>
                {
                    if (_world.Player != null)
                    {
                        GameActions.Print(_world, string.Format(ResGeneral.CurrentDateTimeNowIs0, DateTime.Now));
                    }
                }
            );

            Register
            (
                "hue",
                s =>
                {
                    if (_world.TargetManager.IsTargeting)
                    {
                        _world.TargetManager.CancelTarget();
                    }

                    _world.TargetManager.SetTargeting(CursorTarget.HueCommandTarget, CursorType.Target, TargetType.Neutral);
                }
            );


            Register
            (
                "debug",
                s =>
                {
                    CUOEnviroment.Debug = !CUOEnviroment.Debug;

                }
            );

            // PORT DEVIATION (GUO): in-game MoGe sprite->splat generator
            // (tools/moge). Upstream has no generated content. TOOLS only: the
            // generator talks to ComfyUI through ComfyClient, which is an
            // editor-side type, so a player export has nothing to draw here.
#if TOOLS
            Register("moge", s => UIManager.Add(new MogeGump(_world)));
#endif

            // PORT DEVIATION (GUO): offline pre-baked DLSS5 static-art override
            // toggle; off is byte-identical native for A/B proof (chat command,
            // no Options checkbox). Mirrors the EnhancedHD toggle's rebuild.
            Register("dlss", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null)
                {
                    return;
                }

                profile.DlssBake = !profile.DlssBake;
                Client.Game.UO.FileManager?.Arts?.RescanOverrides();
                Client.Game.UO.Arts.RefreshAllDlss();
                ThemeManager.Reapply(_world);
                GameActions.Print(_world, $"DLSS bake: {(profile.DlssBake ? "on" : "off")}.");
            });

            // PORT DEVIATION (GUO): SuperRes 4x runtime upscale toggle.
            Register("sr4x", s =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null) return;
                profile.JarJarSuperRes = !profile.JarJarSuperRes;
                Client.Game.UO.Arts.RefreshAllSR();
                try { Client.Game.UO.Texmaps.RefreshAllSR(); } catch { }
                ThemeManager.Reapply(_world);
                GameActions.Print(_world, $"SuperRes 4x: {(profile.JarJarSuperRes ? "on" : "off")}.");
            });

            // PORT DEVIATION (GUO): SuperRes 4x generation stats overlay.
            Register("sr4xstats", s =>
            {
                var existing = UIManager.GetGump<Sr4xGump>();
                if (existing != null)
                {
                    existing.Dispose();
                }
                else
                {
                    UIManager.Add(new Sr4xGump(_world, 100, 100));
                }
            });

            // PORT DEVIATION (GUO): per-body SuperRes frame audit. A frame key
            // is id | frame<<16 | (action|dir<<8)<<32, so the low 16 bits are
            // the animation body; the cached PNG names are those keys.
            Register("sr4xanim", s =>
            {
                int body = _world.Player?.Graphic ?? 0;
                if (s.Length > 1 && int.TryParse(s[1], out int asked))
                {
                    body = asked;
                }

                string dir = System.IO.Path.Combine(GUO.Assets.ArtLoader.OverrideDir(), "SR4x", "Animations");
                if (!System.IO.Directory.Exists(dir))
                {
                    GameActions.Print(_world, $"SR4x animations: no cache at {dir}");
                    return;
                }

                var perAction = new System.Collections.Generic.Dictionary<int, (int frames, System.Collections.Generic.HashSet<int> dirs)>();
                int total = 0;
                foreach (string file in System.IO.Directory.EnumerateFiles(dir, "*.png"))
                {
                    if (!ulong.TryParse(System.IO.Path.GetFileNameWithoutExtension(file), out ulong key))
                    {
                        continue;
                    }

                    if ((int)(key & 0xFFFF) != body)
                    {
                        continue;
                    }

                    int action = (int)((key >> 32) & 0xFF);
                    int direction = (int)((key >> 40) & 0xFF);
                    total++;
                    perAction.TryGetValue(action, out var entry);
                    entry.dirs ??= new System.Collections.Generic.HashSet<int>();
                    entry.dirs.Add(direction);
                    perAction[action] = (entry.frames + 1, entry.dirs);
                }

                GameActions.Print(_world, $"SR4x animations for body {body}: {total} frames cached");
                foreach (var pair in perAction)
                {
                    GameActions.Print(_world, $"  action {pair.Key}: {pair.Value.frames} frames over {pair.Value.dirs.Count} direction(s)");
                }
            });

            // PORT DEVIATION (GUO): live FPS/draw/object/splat overlay.
            Register("fps", s =>
            {
                if (_fpsGump != null && !_fpsGump.IsDisposed)
                {
                    _fpsGump.Dispose();
                    _fpsGump = null;
                }
                else
                {
                    _fpsGump = new FpsGump(_world, 100, 100);
                    UIManager.Add(_fpsGump);
                }
            });

            // PORT DEVIATION (GUO): live light-effects diagnostics overlay; the
            // hud stats include the statics histogram.
            Register("lightstats", s =>
            {
                if (_lightStatsGump != null && !_lightStatsGump.IsDisposed)
                {
                    _lightStatsGump.Dispose();
                    _lightStatsGump = null;
                }
                else
                {
                    _lightStatsGump = new LightStatsGump(_world, 100, 140);
                    UIManager.Add(_lightStatsGump);
                }
            });

            // PORT DEVIATION (GUO): season lock — override the shard's season.
            Register("season", args =>
            {
                Profile profile = ProfileManager.CurrentProfile;
                if (profile == null)
                {
                    return;
                }

                // NOTE: the chat dispatcher passes the full split line including
                // the command word itself (Execute(tt[0], tt)), so args[0] is
                // "season" and the first real argument is args[1].
                if (args.Length <= 1)
                {
                    string locked = profile.SeasonLockEnabled ? ((Season)profile.SeasonLockSeason).ToString() : "off";
                    GameActions.Print(_world, $"Season: {_world.Season} (lock {locked}). Usage: -season summer|spring|fall|winter|desolation|off");
                    return;
                }

                string want = args[1].ToLower();
                if (want == "off" || want == "unlock")
                {
                    profile.SeasonLockEnabled = false;
                    _world.ChangeSeason(_world.OldSeason, _world.OldMusicIndex);
                    GameActions.Print(_world, $"Season lock off (server: {_world.Season}).");
                    return;
                }

                Season[] seasons = { Season.Spring, Season.Summer, Season.Fall, Season.Winter, Season.Desolation };
                foreach (Season ssn in seasons)
                {
                    if (ssn.ToString().Equals(want, StringComparison.OrdinalIgnoreCase))
                    {
                        profile.SeasonLockEnabled = true;
                        profile.SeasonLockSeason = (int)ssn;
                        _world.ChangeSeason(ssn, _world.OldMusicIndex);
                        GameActions.Print(_world, $"Season locked: {ssn}.");
                        return;
                    }
                }

                GameActions.Print(_world, "Usage: -season summer|spring|fall|winter|desolation|off");
            });
        }


        public void Register(string name, Action<string[]> callback)
        {
            name = name.ToLower();

            if (!_commands.ContainsKey(name))
            {
                _commands.Add(name, callback);
            }
            else
            {
                Log.Error($"Attempted to register command: '{name}' twice.");
            }
        }

        public void UnRegister(string name)
        {
            name = name.ToLower();

            if (_commands.ContainsKey(name))
            {
                _commands.Remove(name);
            }
        }

        public void UnRegisterAll()
        {
            _commands.Clear();
        }

        public void Execute(string name, params string[] args)
        {
            name = name.ToLower();

            if (_commands.TryGetValue(name, out Action<string[]> action))
            {
                action.Invoke(args);
            }
            else
            {
                Log.Warn($"Command: '{name}' not exists");
            }
        }

        public void OnHueTarget(Entity entity)
        {
            if (entity != null)
            {
                _world.TargetManager.Target(entity);
                Mouse.LastLeftButtonClickTime = 0;
                GameActions.Print(_world, string.Format(ResGeneral.ItemID0Hue1, entity.Graphic, entity.Hue));
            }
            else
            {
                Mouse.LastLeftButtonClickTime = 0;
            }
        }
    }
}