// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GUO.Assets;
using GUO.Comfy;
using GUO.Game.GameObjects;
using GUO.Game.Managers;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Renderer;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// MoGe sprite-to-PLY toggle: check the box to convert nearby statics
    /// to gaussian PLYs in the background (tools/moge/moge_to_ply.py),
    /// uncheck to stop. Opened with the "-moge" client command. Writes
    /// only under build/moge/; never touches the UO install.
    /// </summary>
    internal sealed class MogeGump : Gump
    {
        private const int W = 360;
        private const int H = 480;
        private const int MaxStatics = 10000;
        private const int TimeoutSeconds = 120;
        /// <summary>Admission cap: max live MoGe splats. Raised to 10000 so
        /// essentially every static can be converted without eviction.</summary>
        private const int MaxLiveMoge = 10000;
        /// <summary>Max bulk instances per graphic (preview + bulk).
        /// Raised to 1024 so entire streets of matching statics convert.</summary>
        private const int MaxBulkPerGraphic = 1024;
        /// <summary>Bulk radius: only instances within this many tiles
        /// (Chebyshev) of the anchor target count for bulk replace/nudge;
        /// the rest are logged as clipped. Auto scan uses the same radius
        /// around the player.</summary>
        private const int BulkRadiusTiles = 10;
        /// <summary>Continuous Auto: minimum seconds between rescans, so
        /// walking does not re-walk the map every frame.</summary>
        private const double AutoScanIntervalSec = 2.0;
        /// <summary>Continuous Auto: tiles the player must move before a
        /// rescan (a still player polls cheaply instead of scanning).</summary>
        private const int AutoScanMoveTiles = 3;
        /// <summary>Continuous Auto: rescan anyway after this long even
        /// while standing still (new objects can appear nearby).</summary>
        private const double AutoScanIdleSec = 30.0;
        private const string DefaultModel = "Ruicheng/moge-2-vits-normal";

        /// <summary>MoGe input floor: smaller sprites infer flat, so art is
        /// bilinear-upscaled (aspect kept) until both sides reach this.</summary>
        private const int MinSide = 256;

        /// <summary>Live overlay yaw for a converted static (placer default).</summary>
        private const float PlaceYaw = 180f;

        /// <summary>Fixed px/unit for every MoGe placement (the placer
        /// default). One scale for all graphics: predictable, no per-art
        /// fitting. Use Size (blob fattening) and Off X/Y to tune.</summary>
        private const float FallbackScale = 44f;

        private readonly Checkbox _toggle;
        private readonly Checkbox _pinkToggle;
        private readonly Checkbox _mogeToggle;
        /// <summary>Master MoGe visibility: when false all MoGe splats hide
        /// (AllowedToDraw=false) and their hidden originals restore visible.
        /// Static so reopening the gump keeps the session choice.</summary>
        private static bool _mogeMaster = true;
        private readonly Label _statusLabel;
        private readonly Label _queueLabel;
        private readonly DataBox _logBox;
        private readonly StbTextBox _offsetXBox;
        private readonly StbTextBox _offsetYBox;
        private readonly StbTextBox _maxGaussiansBox;
        private readonly StbTextBox _splatSizeBox;
        private readonly StbTextBox _opacityBox;
        private readonly Checkbox _opaqueToggle;
        private static float _offsetX;
        private static float _offsetY;
        /// <summary>User size multiplier for all MoGe gaussians (1 = exact
        /// art size). Fattens sparse clouds so they cover fully.</summary>
        private static float _splatSize = 1f;
        /// <summary>When true, gaussian alpha is lifted to at least
        /// <see cref="_minAlpha"/> so clouds read solid.</summary>
        private static bool _opaque;
        private static float _minAlpha = 0.9f;
        /// <summary>Per-PLY gaussian cap passed to the moge tool
        /// (--max-gaussians). Null/empty = omit the flag = tool default
        /// (raw, keep all). Set from the Max G textbox.</summary>
        private static long? _maxGaussians;
        private readonly ConcurrentQueue<string> _pending = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<PendingPlace> _placeQueue = new ConcurrentQueue<PendingPlace>();
        /// <summary>Parsed PLY gaussian sets cached by graphic, so we never
        /// re-parse the same PLY twice (skip rebake when nothing changed).</summary>
        private readonly Dictionary<ushort, SplatSet> _splatSetCache = new();
        // Last live placement: Offset Apply re-places this at the new
        // px,py (remove old key, place new) so the existing wall splat
        // visibly moves instead of staying stale.
        private ushort _lastGraphic;
        private int _lastTX, _lastTY, _lastTZ;
        private string _lastPly;
        private string _lastName;
        private string _lastKey;
        private float _lastScale;
        private GameObject _lastVictim;
        private bool _lastIsLand;
        private bool _lastIsMulti;
        private CancellationTokenSource _cts;
        private Task _worker;
        private DateTime? _retryAtUtc;
        private int _scanAttempts;
        /// <summary>True for the periodic continuous-Auto rescans: they stay
        /// silent when there is nothing new (no per-graphic/no-job spam).</summary>
        private bool _quietScan;
        /// <summary>Last scan wall-clock + player anchor, so continuous Auto
        /// only rescans after real movement (or an idle timeout).</summary>
        private DateTime _lastScanUtc = DateTime.MinValue;
        private int _scanPX = int.MinValue;
        private int _scanPY = int.MinValue;
        private int _logY;
        private volatile int _jobsTotal;
        private volatile int _jobsDone;
        private volatile int _jobsTried;
        private volatile string _activeGraphic = "-";

        /// <summary>Hot-pink debug tint: when on, MoGe gaussians all bake as
        /// (1.0, 0.1, 0.8). Raw LOD, scale and offsets are untouched.</summary>
        private bool _pink;

        /// <summary>Source PLY per moge chain name, so pink-off restores the
        /// original colours by re-parsing (no stale cache).</summary>
        private readonly Dictionary<string, string> _mogePlyByName = new(StringComparer.Ordinal);

        /// <summary>Insertion order of live MoGe keys for oldest-first
        /// eviction when <see cref="MaxLiveMoge"/> is hit. Reopened gumps
        /// start empty and fall back to farthest-from-player eviction.</summary>
        private readonly Queue<string> _mogeOrder = new Queue<string>();

        private sealed class MogeJob
        {
            public ushort Graphic;
            public byte[] Png;
            public int ArtW, ArtH;
            public int X, Y, Z;
            public GameObject Victim;
        }

        private sealed class PendingPlace
        {
            public ushort Graphic;
            public string Ply;
            public int ArtW, ArtH;
            public int X, Y, Z;
            public GameObject Victim;
        }

        private enum Buttons
        {
            Select,
            OffsetApply,
            ClearPlys,
            Close
        }

        public MogeGump(World world)
            : base(world, 120, 120)
        {
            CanMove = true;
            CanCloseWithRightClick = true;

            Add(new AlphaBlendControl(0.85f)
            {
                Width = W, Height = H, AcceptMouseInput = true, CanMove = true
            });

            Add(new Label("MoGe", true, 0x0481) { X = 12, Y = 8 });

            Add(new NiceButton(W - 30, 6, 22, 20, ButtonAction.Activate, "X")
            {
                ButtonParameter = (int)Buttons.Close,
                IsSelectable = false
            });

            _toggle = new Checkbox(0x00D2, 0x00D3, "Auto generate", 1, 0x0386, isunicode: true)
            {
                X = 12, Y = 36
            };
            _toggle.ValueChanged += (_, __) =>
            {
                if (_toggle.IsChecked)
                {
                    Start();
                }
                else
                {
                    Stop();
                }
            };
            Add(_toggle);

            _pinkToggle = new Checkbox(0x00D2, 0x00D3, "Toggle Pink", 1, 0x0386, isunicode: true)
            {
                X = 12, Y = 50
            };
            _pinkToggle.ValueChanged += (_, __) =>
            {
                _pink = _pinkToggle.IsChecked;
                ApplyPinkToLive();
            };
            Add(_pinkToggle);

            _mogeToggle = new Checkbox(0x00D2, 0x00D3, "Toggle Moge", 1, 0x0386, isunicode: true)
            {
                X = 12, Y = 64, IsChecked = _mogeMaster
            };
            _mogeToggle.ValueChanged += (_, __) =>
            {
                SetMogeMaster(_mogeToggle.IsChecked);
            };
            Add(_mogeToggle);

            Add(new NiceButton(180, 32, 120, 24, ButtonAction.Activate, "Select")
            {
                ButtonParameter = (int)Buttons.Select,
                IsSelectable = false
            });

            Add(new Label("Off X:", true, 0x0386) { X = 12, Y = 78 });
            _offsetXBox = new StbTextBox(1, 8, 60, true, FontStyle.None, 0x0021)
            {
                X = 62, Y = 76, Width = 60
            };
            _offsetXBox.SetText(_offsetX.ToString("0.##"));
            Add(_offsetXBox);

            Add(new Label("Y:", true, 0x0386) { X = 130, Y = 78 });
            _offsetYBox = new StbTextBox(1, 8, 60, true, FontStyle.None, 0x0021)
            {
                X = 152, Y = 76, Width = 60
            };
            _offsetYBox.SetText(_offsetY.ToString("0.##"));
            Add(_offsetYBox);

            Add(new NiceButton(220, 74, 120, 24, ButtonAction.Activate, "Apply")
            {
                ButtonParameter = (int)Buttons.OffsetApply,
                IsSelectable = false
            });

            Add(new Label("Max G:", true, 0x0386) { X = 12, Y = 102 });
            _maxGaussiansBox = new StbTextBox(1, 16, 100, true, FontStyle.None, 0x0021)
            {
                X = 62, Y = 100, Width = 100
            };
            _maxGaussiansBox.SetText(_maxGaussians?.ToString() ?? "");
            Add(_maxGaussiansBox);

            Add(new Label("Size:", true, 0x0386) { X = 12, Y = 126 });
            _splatSizeBox = new StbTextBox(1, 8, 60, true, FontStyle.None, 0x0021)
            {
                X = 52, Y = 124, Width = 48
            };
            _splatSizeBox.SetText(_splatSize.ToString("0.##"));
            Add(_splatSizeBox);

            _opaqueToggle = new Checkbox(0x00D2, 0x00D3, "Opaque", 1, 0x0386, isunicode: true)
            {
                X = 108, Y = 126, IsChecked = _opaque
            };
            _opaqueToggle.ValueChanged += (_, __) =>
            {
                _opaque = _opaqueToggle.IsChecked;
                ApplySizeAlphaToLive();
            };
            Add(_opaqueToggle);

            _opacityBox = new StbTextBox(1, 8, 60, true, FontStyle.None, 0x0021)
            {
                X = 195, Y = 124, Width = 45
            };
            _opacityBox.SetText(_minAlpha.ToString("0.##"));
            Add(_opacityBox);

            Add(new NiceButton(250, 122, 98, 22, ButtonAction.Activate, "Clear")
            {
                ButtonParameter = (int)Buttons.ClearPlys,
                IsSelectable = false
            });

            _statusLabel = new Label("Off.", true, 0x0021, W - 24) { X = 12, Y = 150 };
            Add(_statusLabel);

            _queueLabel = new Label("Queued: 0  Active: -  Done: 0/0", true, 0x0021, W - 24) { X = 12, Y = 164 };
            Add(_queueLabel);

            var scroll = new ScrollArea(12, 176, W - 24, H - 198, true)
            {
                AcceptMouseInput = true
            };
            Add(scroll);

            _logBox = new DataBox(0, 0, 1, 1)
            {
                WantUpdateSize = true
            };
            scroll.Add(_logBox);

            Width = W;
            Height = H;
            SetInScreen();
        }

        public override GumpType GumpType => GumpType.Moge;

        private void Log(string s)
        {
            _pending.Enqueue(s);
        }

        public override void Update()
        {
            base.Update();
            if (IsDisposed)
            {
                return;
            }

            while (_pending.TryDequeue(out string line))
            {
                _statusLabel.Text = line;
                var label = new Label(line, true, 0x0021, W - 48) { X = 4, Y = _logY };
                _logBox.Add(label);
                _logY += Math.Max(label.Height, 14) + 2;
                GameActions.Print(World, line);
            }

            while (_placeQueue.TryDequeue(out PendingPlace p))
            {
                PlaceConverted(p);
            }

            // Worker lifecycle: reclaim completed runs (observe faults,
            // dispose CTS, null) so a finished Auto run does not look
            // "already running" and Select/restart works.
            if (_worker != null && _worker.IsCompleted)
            {
                try
                {
                    _worker.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log("run ended: " + ex.GetType().Name + ": " + ex.Message);
                }

                _worker = null;
                try
                {
                    _cts?.Dispose();
                }
                catch
                {
                }

                _cts = null;
            }

            // Continuous Auto: Start() keeps the toggle checked and arms
            // _retryAtUtc after every run (and on failure / empty scans).
            // Rescan only once the player has moved a few tiles, or after an
            // idle timeout, so a stationary player does not re-walk the map.
            // Uncheck Auto cancels the retry (Stop).
            if (_toggle != null && _toggle.IsChecked
                && (_worker == null || _worker.IsCompleted)
                && _placeQueue.IsEmpty
                && _retryAtUtc.HasValue && DateTime.UtcNow >= _retryAtUtc.Value)
            {
                _retryAtUtc = null;
                double sinceScan = (DateTime.UtcNow - _lastScanUtc).TotalSeconds;
                int px = 0, py = 0;
                bool havePlayer = false;
                try
                {
                    if (World != null && World.Player != null)
                    {
                        px = World.Player.X;
                        py = World.Player.Y;
                        havePlayer = true;
                    }
                }
                catch
                {
                }

                bool firstScan = _scanPX == int.MinValue;
                bool moved = havePlayer && !firstScan
                    && TileDist(px, py, _scanPX, _scanPY) >= AutoScanMoveTiles;

                if (sinceScan < AutoScanIntervalSec)
                {
                    // Too soon after the last scan: keep checking shortly.
                    _retryAtUtc = DateTime.UtcNow.AddMilliseconds(500);
                }
                else if (firstScan || moved || sinceScan >= AutoScanIdleSec)
                {
                    Start(quiet: true);
                }
                else
                {
                    // Standing still: poll cheaply until the player moves.
                    _retryAtUtc = DateTime.UtcNow.AddSeconds(1);
                }
            }

            // Queue HUD: pending = jobs remaining + place queue.
            int placeCount = _placeQueue.Count;
            int totalSnap = _jobsTotal;
            int triedSnap = _jobsTried;
            int doneSnap = _jobsDone;
            int remaining = Math.Max(0, totalSnap - triedSnap);
            int queued = remaining + placeCount;
            string active = _activeGraphic ?? "-";
            string queueText = $"Queued: {queued}  Active: {active}  Done: {doneSnap}/{totalSnap}";
            if (_queueLabel != null && _queueLabel.Text != queueText)
            {
                _queueLabel.Text = queueText;
            }
        }

        private GameScene Scene => Client.Game.GetScene<GameScene>();

        // Hot-pink DC triplets for (1.0, 0.1, 0.8) via the SH_C0 diffuse
        // approximation (SplatBatcher: c = 0.5 + 0.2829 * dc), so the bake
        // lands on hot pink after its Clamp01.
        private const float PinkDc0 = 1.7674f;
        private const float PinkDc1 = -1.4139f;
        private const float PinkDc2 = 1.0604f;

        /// <summary>
        /// Overrides every gaussian's DC colour with hot pink in place.
        /// Scale, opacity, rotation and position are untouched, so raw LOD,
        /// footprint and offsets are unchanged; only the baked colour changes.
        /// </summary>
        private static void OverridePink(SplatSet set)
        {
            SplatGaussian[] g = set.Gaussians;
            for (int i = 0; i < g.Length; i++)
            {
                g[i].Dc0 = PinkDc0;
                g[i].Dc1 = PinkDc1;
                g[i].Dc2 = PinkDc2;
            }
        }

        /// <summary>
        /// Re-tints every live MoGe splat for the pink flag: pink-on applies
        /// <see cref="OverridePink"/> to each distinct lod0 chain, pink-off
        /// re-parses the recorded source PLY per chain name to restore the
        /// original colours. Every touched object drops its baked mesh so the
        /// next Draw re-runs BakeLevel with the new colours (colours live in
        /// the baked mesh, not in per-frame state).
        /// </summary>
        private void ApplyPinkToLive()
        {
            GameScene scene = Scene;
            if (scene == null)
            {
                Log(_pink ? "pink on (no scene)." : "pink off (no scene).");
                return;
            }

            int touched = 0;
            int restored = 0;
            var seen = new HashSet<SplatLodChain>();
            try
            {
                foreach (SplatObject so in scene.GetSplatObjectsSnapshot())
                {
                    SplatPlacement pl = so?.Placement;
                    if (pl?.Chain?.Levels == null || pl.Chain.Levels.Length == 0)
                    {
                        continue;
                    }

                    if (!SplatObject.IsMogeRaw(pl))
                    {
                        continue;
                    }

                    touched++;
                    SplatLodChain chain = pl.Chain;
                    bool firstChain = seen.Add(chain);
                    SplatSet lod0 = chain.Levels[0];
                    if (lod0 == null)
                    {
                        continue;
                    }

                    if (_pink)
                    {
                        if (firstChain)
                        {
                            OverridePink(lod0);
                        }
                    }
                    else if (firstChain)
                    {
                        // Restore original colours from the source PLY when
                        // known (covers chains placed while pink was on).
                        string key = pl.Name ?? "";
                        string chainName = null;
                        if (key.StartsWith("moge:", StringComparison.Ordinal))
                        {
                            // Live key shape: moge:{chain}:{x},{y},{z}.
                            string rest = key.Substring(5);
                            int cut = rest.LastIndexOf(':');
                            chainName = cut > 0 ? rest.Substring(0, cut) : rest;
                        }
                        else
                        {
                            chainName = key;
                        }

                        if (chainName != null
                            && _mogePlyByName.TryGetValue(chainName, out string ply)
                            && !string.IsNullOrEmpty(ply) && File.Exists(ply))
                        {
                            try
                            {
                                SplatSet fresh = SplatPlyParser.Parse(ply);
                                if (fresh.Gaussians.Length == lod0.Gaussians.Length)
                                {
                                    lod0.Gaussians = fresh.Gaussians;
                                    restored++;
                                }
                            }
                            catch
                            {
                            }
                        }
                    }

                    try
                    {
                        so.InvalidateBake();
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                Log("pink retint failed: " + ex.Message);
                return;
            }

            Log(_pink ? $"pink on ({touched} live moge splats)." : $"pink off ({touched} live, {restored} restored).");
        }

        /// <summary>
        /// Reads the Size textbox (0.25..4, default 1 = exact art size).
        /// </summary>
        private float CurrentSizeMult()
        {
            if (_splatSizeBox != null && float.TryParse(_splatSizeBox.Text, out float v))
            {
                return Math.Max(0.25f, Math.Min(4f, v));
            }

            return _splatSize;
        }

        /// <summary>
        /// Reads the effective min-alpha: Opaque toggle on ? opacity box
        /// (0..1) : 0 (no override).
        /// </summary>
        private float CurrentMinAlpha()
        {
            bool on = _opaqueToggle != null ? _opaqueToggle.IsChecked : _opaque;
            if (!on)
            {
                return 0f;
            }

            if (_opacityBox != null && float.TryParse(_opacityBox.Text, out float v))
            {
                return Math.Max(0f, Math.Min(1f, v));
            }

            return _minAlpha;
        }

        /// <summary>
        /// Applies the current Size / Opaque settings to every live MoGe
        /// splat in place (no re-place churn): updates SizeMult/MinAlpha and
        /// drops the baked mesh so the next Draw re-bakes with the new
        /// footprint and alpha floor.
        /// </summary>
        private void ApplySizeAlphaToLive()
        {
            GameScene scene = Scene;
            if (scene == null)
            {
                Log("size/alpha: no scene.");
                return;
            }

            if (_splatSizeBox != null && float.TryParse(_splatSizeBox.Text, out float sv))
            {
                _splatSize = Math.Max(0.25f, Math.Min(4f, sv));
                _splatSizeBox.SetText(_splatSize.ToString("0.##"));
            }

            if (_opacityBox != null && float.TryParse(_opacityBox.Text, out float ov))
            {
                _minAlpha = Math.Max(0f, Math.Min(1f, ov));
                _opacityBox.SetText(_minAlpha.ToString("0.##"));
            }

            _opaque = _opaqueToggle != null && _opaqueToggle.IsChecked;
            float minAlpha = _opaque ? _minAlpha : 0f;

            int touched = 0;
            try
            {
                foreach (SplatObject so in scene.GetSplatObjectsSnapshot())
                {
                    SplatPlacement pl = so?.Placement;
                    if (pl?.Chain?.Levels == null || pl.Chain.Levels.Length == 0)
                    {
                        continue;
                    }

                    if (!SplatObject.IsMogeRaw(pl))
                    {
                        continue;
                    }

                    pl.SizeMult = _splatSize;
                    pl.MinAlpha = minAlpha;
                    try
                    {
                        so.InvalidateBake();
                    }
                    catch
                    {
                    }

                    touched++;
                }
            }
            catch (Exception ex)
            {
                Log("size/alpha apply failed: " + ex.Message);
                return;
            }

            Log(_opaque
                ? $"size {_splatSize:0.##}x, opaque>={_minAlpha:0.##} ({touched} live moge splats)."
                : $"size {_splatSize:0.##}x, opacity natural ({touched} live moge splats).");
        }

        /// <summary>
        /// Master MoGe visibility: off hides every live MoGe splat
        /// (AllowedToDraw=false) and restores its hidden original
        /// (AllowedToDraw=true + chunk dirty so the baked mesh rebuilds
        /// with it); on shows MoGe again (AllowedToDraw=true) and re-hides
        /// the originals. New placements while off stay hidden via
        /// <see cref="PlaceConverted"/> checking <see cref="_mogeMaster"/>.
        /// </summary>
        private void SetMogeMaster(bool on)
        {
            _mogeMaster = on;
            GameScene scene = Scene;
            if (scene == null)
            {
                Log(on ? "moge on (no scene)." : "moge off (no scene).");
                return;
            }

            int splats = 0;
            int victims = 0;
            try
            {
                foreach (SplatObject so in scene.GetSplatObjectsSnapshot())
                {
                    SplatPlacement pl = so?.Placement;
                    if (pl?.Chain?.Levels == null || pl.Chain.Levels.Length == 0)
                    {
                        continue;
                    }

                    if (!SplatObject.IsMogeRaw(pl))
                    {
                        continue;
                    }

                    splats++;
                    if (!on)
                    {
                        so.AllowedToDraw = false;
                        GameObject v = so.Victim;
                        if (v != null && !v.IsDestroyed)
                        {
                            if (!v.AllowedToDraw)
                            {
                                v.AllowedToDraw = true;
                                DirtyAt(v.X, v.Y);
                                victims++;
                            }
                        }
                        else
                        {
                            ushort want = pl.VictimGraphic;
                            if (want != 0 && World.Map != null)
                            {
                                try
                                {
                                    for (GameObject o = World.Map.GetTile(pl.X, pl.Y, false); o != null; o = o.TNext)
                                    {
                                        if (o.IsDestroyed || o.AllowedToDraw || o.Graphic != want)
                                        {
                                            continue;
                                        }

                                        o.AllowedToDraw = true;
                                        DirtyAt(o.X, o.Y);
                                        so.Victim = o;
                                        victims++;
                                        break;
                                    }
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                    else
                    {
                        so.AllowedToDraw = true;
                        GameObject v = so.Victim;
                        if (v != null && !v.IsDestroyed)
                        {
                            if (v.AllowedToDraw)
                            {
                                v.AllowedToDraw = false;
                                DirtyAt(v.X, v.Y);
                                victims++;
                            }
                        }
                        else
                        {
                            ushort want = pl.VictimGraphic;
                            if (want != 0 && World.Map != null)
                            {
                                try
                                {
                                    for (GameObject o = World.Map.GetTile(pl.X, pl.Y, false); o != null; o = o.TNext)
                                    {
                                        if (o.IsDestroyed || !o.AllowedToDraw || o.Graphic != want)
                                        {
                                            continue;
                                        }

                                        if (ReferenceEquals(o, so))
                                        {
                                            continue;
                                        }

                                        o.AllowedToDraw = false;
                                        DirtyAt(o.X, o.Y);
                                        so.Victim = o;
                                        victims++;
                                        break;
                                    }
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("moge toggle failed: " + ex.Message);
                return;
            }

            Log(on ? $"moge on ({splats} moge splats, {victims} originals hidden)."
                : $"moge off ({splats} moge splats hidden, {victims} originals restored).");
        }

        private void DirtyAt(int x, int y)
        {
            try
            {
                World.Map.GetChunk(x, y, false)?.Mesh.IsDirty = true;
            }
            catch
            {
            }
        }

        private void HidePlacedSplat(string key)
        {
            try
            {
                GameScene scene = Scene;
                if (scene == null)
                {
                    return;
                }

                foreach (SplatObject so in scene.GetSplatObjectsSnapshot())
                {
                    if (so?.Placement?.Name == key)
                    {
                        so.AllowedToDraw = false;
                        break;
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>Live MoGe count on this facet (admission cap basis).</summary>
        private int CountLiveMoge(GameScene scene)
        {
            if (scene == null)
            {
                return 0;
            }

            int n = 0;
            try
            {
                int facet = World != null ? World.MapIndex : -1;
                foreach (SplatObject so in scene.GetSplatObjectsSnapshot())
                {
                    SplatPlacement pl = so?.Placement;
                    if (pl?.Chain?.Levels == null || pl.Chain.Levels.Length == 0)
                    {
                        continue;
                    }

                    if (facet >= 0 && pl.Facet != facet)
                    {
                        continue;
                    }

                    if (!SplatObject.IsMogeRaw(pl))
                    {
                        continue;
                    }

                    n++;
                }
            }
            catch
            {
            }

            return n;
        }

        private void TrackMogeKey(string key)
        {
            if (!string.IsNullOrEmpty(key))
            {
                _mogeOrder.Enqueue(key);
            }
        }

        /// <summary>Restore a live MoGe's hidden original, then drop the
        /// splat via RemoveSplat. Victim restore mirrors the master-off
        /// path (flag + chunk dirty), with a tile-scan fallback.</summary>
        private void RestoreAndRemove(GameScene scene, SplatObject so)
        {
            if (scene == null || so == null)
            {
                return;
            }

            try
            {
                string key = so.Placement?.Name;
                GameObject v = so.Victim;
                if (v != null && !v.IsDestroyed)
                {
                    if (!v.AllowedToDraw)
                    {
                        v.AllowedToDraw = true;
                        DirtyAt(v.X, v.Y);
                    }
                }
                else
                {
                    ushort want = so.Placement != null ? so.Placement.VictimGraphic : (ushort)0;
                    if (want != 0 && World.Map != null && so.Placement != null)
                    {
                        try
                        {
                            for (GameObject o = World.Map.GetTile(so.Placement.X, so.Placement.Y, false); o != null; o = o.TNext)
                            {
                                if (o.IsDestroyed || o.AllowedToDraw || o.Graphic != want)
                                {
                                    continue;
                                }

                                o.AllowedToDraw = true;
                                DirtyAt(o.X, o.Y);
                                so.Victim = o;
                                break;
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                if (!string.IsNullOrEmpty(key))
                {
                    scene.RemoveSplat(key);
                }
            }
            catch
            {
            }
        }

        /// <summary>Evict oldest (insertion order) then farthest-from-player
        /// live MoGe splats until <paramref name="want"/> more fit under
        /// <see cref="MaxLiveMoge"/>. Restores each original.</summary>
        private void EnsureLiveRoom(GameScene scene, int want, string context)
        {
            if (scene == null || want <= 0)
            {
                return;
            }

            int live = CountLiveMoge(scene);
            if (live + want <= MaxLiveMoge)
            {
                return;
            }

            int need = live + want - MaxLiveMoge;
            int evicted = 0;
            var liveByKey = new Dictionary<string, SplatObject>(StringComparer.Ordinal);
            try
            {
                foreach (SplatObject so in scene.GetSplatObjectsSnapshot())
                {
                    string k = so?.Placement?.Name;
                    if (!string.IsNullOrEmpty(k) && so.Placement != null && SplatObject.IsMogeRaw(so.Placement))
                    {
                        if (!liveByKey.ContainsKey(k))
                        {
                            liveByKey[k] = so;
                        }
                    }
                }
            }
            catch
            {
            }

            while (need > 0 && _mogeOrder.Count > 0)
            {
                string old = _mogeOrder.Dequeue();
                if (!liveByKey.TryGetValue(old, out SplatObject so) || so == null)
                {
                    continue;
                }

                RestoreAndRemove(scene, so);
                liveByKey.Remove(old);
                evicted++;
                need--;
            }

            if (need > 0 && liveByKey.Count > 0)
            {
                int pcx = 0, pcy = 0;
                bool hasP = false;
                try
                {
                    if (World != null && World.Player != null)
                    {
                        pcx = World.Player.X;
                        pcy = World.Player.Y;
                        hasP = true;
                    }
                }
                catch
                {
                }

                var rest = new List<SplatObject>(liveByKey.Values);
                rest.Sort((a, b) =>
                {
                    int da = hasP && a?.Placement != null
                        ? Math.Max(Math.Abs(a.Placement.X - pcx), Math.Abs(a.Placement.Y - pcy)) : 0;
                    int db = hasP && b?.Placement != null
                        ? Math.Max(Math.Abs(b.Placement.X - pcx), Math.Abs(b.Placement.Y - pcy)) : 0;
                    return db.CompareTo(da);
                });
                foreach (SplatObject so in rest)
                {
                    if (need <= 0)
                    {
                        break;
                    }

                    RestoreAndRemove(scene, so);
                    evicted++;
                    need--;
                }
            }

            if (evicted > 0)
            {
                Log($"moge cap: evicted {evicted} oldest/farthest ({context}), live now ~{Math.Max(0, live - evicted + want)}/{MaxLiveMoge}.");
            }
        }

        /// <summary>Pause Auto when the live cap is hit: uncheck (fires
        /// Stop via ValueChanged) and disarm retry so the worker drains.</summary>
        private void PauseAutoOnCap(string reason)
        {
            Log(reason);
            _retryAtUtc = null;
            try
            {
                if (_toggle != null && _toggle.IsChecked)
                {
                    _toggle.IsChecked = false;
                }
                else
                {
                    try
                    {
                        _cts?.Cancel();
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static int TileDist(int x0, int y0, int x1, int y1)
        {
            return Math.Max(Math.Abs(x0 - x1), Math.Abs(y0 - y1));
        }

        /// <summary>True when a live MoGe placement for this graphic already
        /// covers the given tile (within <paramref name="radius"/>). Used by
        /// continuous Auto to skip statics it has already converted.</summary>
        private static bool IsGraphicLiveNear(
            Dictionary<ushort, List<(int X, int Y)>> liveByGraphic,
            ushort graphic, int x, int y, int radius)
        {
            if (liveByGraphic == null
                || !liveByGraphic.TryGetValue(graphic, out var spots))
            {
                return false;
            }

            for (int i = 0; i < spots.Count; i++)
            {
                if (TileDist(x, y, spots[i].X, spots[i].Y) <= radius)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// UI thread: parse the converted PLY, register the chain and drop
        /// the live overlay on the victim's tile (hiding the original), so
        /// the world object shows the MoGe art. Best-effort stage save when
        /// GUO_SPLAT_STAGE points at a manifest.
        /// </summary>
        private void PlaceConverted(PendingPlace p)
        {
            if (IsDisposed || p == null || string.IsNullOrEmpty(p.Ply) || !File.Exists(p.Ply))
            {
                return;
            }

            string name = $"moge_{p.Graphic:X4}";
            SplatSet set0;
            // Skip rebake: if we already parsed this graphic's PLY, reuse it
            // instead of re-reading and re-parsing from disk.
            lock (_splatSetCache)
            {
                if (!_splatSetCache.TryGetValue(p.Graphic, out set0))
                {
                    try
                    {
                        set0 = SplatPlyParser.Parse(p.Ply);
                    }
                    catch (Exception ex)
                    {
                        Log($"0x{p.Graphic:X4}: unparsable PLY: {ex.Message}");
                        return;
                    }
                    _splatSetCache[p.Graphic] = set0;
                }
            }

            if (set0.Gaussians.Length == 0)
            {
                Log($"0x{p.Graphic:X4}: no gaussians in result.");
                return;
            }

            // Remember the source PLY per chain name so pink-off restores
            // original colours by re-parsing (placed-while-pink chains have
            // no in-memory original to restore from).
            _mogePlyByName[name] = p.Ply;
            if (_pink)
            {
                OverridePink(set0);
            }

            // Raw-only (approved): single-level chain with lod0 only. The tool
            // still writes _lod1/_lod2 beside the out PLY, but MoGe
            // placements never register them, so zoom cannot switch levels.
            var levels = new List<SplatSet> { set0 };

            var chain = new SplatLodChain
            {
                Levels = levels.ToArray(),
                BoundsMin = set0.BoundsMin,
                BoundsMax = set0.BoundsMax,
            };
            // Fixed scale for every placement (predictable, no per-art
            // fitting). Anchor aligns the PLY centroid with the sprite
            // center: sprite center in tile-relative pixels is (22, 44-H/2)
            // (View.DrawStatic: x -= W/2-22, y -= H-44); the centroid
            // projects through IsoPoint at yaw=180. Tune with Off X/Y.
            float placeScale = FallbackScale;
            float centX = (set0.BoundsMin.X + set0.BoundsMax.X) * 0.5f;
            float centY = (set0.BoundsMin.Y + set0.BoundsMax.Y) * 0.5f;
            float centZ = (set0.BoundsMin.Z + set0.BoundsMax.Z) * 0.5f;
            float screenCx = placeScale * (-centX + centZ); // IsoPoint, yaw=180
            float screenCy = placeScale * (-centX - centY - centZ);
            float offsetPxX = 22f - screenCx;     // sprite center X - centroid screen X
            float offsetPxY = (44f - p.ArtH * 0.5f) - screenCy; // sprite center Y - centroid screen Y
            float adx = (offsetPxX / 22f + offsetPxY / 22f) * 0.5f;
            float ady = (offsetPxY / 22f - offsetPxX / 22f) * 0.5f;
            _offsetX = Math.Max(-2f, Math.Min(2f, adx));
            _offsetY = Math.Max(-2f, Math.Min(2f, ady));

            try
            {
                _offsetXBox?.SetText(_offsetX.ToString("0.##"));
                _offsetYBox?.SetText(_offsetY.ToString("0.##"));
            }
            catch
            {
            }

            Log($"0x{p.Graphic:X4}: scale {placeScale:0.#}, offset {_offsetX:0.##},{_offsetY:0.##} ({set0.Gaussians.Length} gaussians, art {p.ArtW}x{p.ArtH}).");

            SplatStage.Register(name, chain, placeScale);
            GameScene scene = Scene;
            // Wall anchoring: base tile Z, never top. A tall Static's Z is
            // its ground anchor; TileData Height extends up from there
            // (View.DrawStatic draws upward via y -= h). The victim's live
            // Z is the base, so prefer it when alive. No bbox-center south
            // shift: SplatPlyParser.Normalize centers the model on the
            // origin and the mesh origin lands on the tile anchor
            // (RealScreenPosition), so place the exact victim tile with no
            // +1 Y nudge and no bounds-center offset.
            int baseZ = p.Z;
            if (p.Victim != null && !p.Victim.IsDestroyed)
            {
                baseZ = p.Victim.Z;
            }

            int px = p.X;
            int py = p.Y;
            string key = $"moge:{name}:{px},{py},{baseZ}";
            // Exact victim tile: no +1 Y nudge. The splat mesh origin lands
            // on the tile anchor (RealScreenPosition); the original sprite's
            // pixels sit offset from that anchor by art size (View.DrawStatic:
            // x -= w, y -= h), so a bbox-centered billboard reads slightly
            // south of short art until hidden below. Yaw 180 vs 0 only
            // mirrors E-W (same screen-Y); it is not the south shift.
            // Finite float offset (_offsetX/Y tiles, -2..2) rides the mesh
            // origin via SplatObject.GetRenderScreenPosition, never rounded,
            // so 0.25 steps visibly nudge the wall; key/stage stay on tile.
            // Defaults are the auto-anchor above (sprite center vs splat
            // center); Apply re-places with whatever the boxes hold.
            // FPS admission: make room for the preview (evict oldest/
            // farthest, restore originals). Preview itself is preserved.
            if (scene != null)
            {
                EnsureLiveRoom(scene, 1, $"0x{p.Graphic:X4} preview");
            }

            float sizeMult = CurrentSizeMult();
            float minAlpha = CurrentMinAlpha();
            if (scene == null || !scene.PlaceSplat(key, name, px, py, baseZ, placeScale, PlaceYaw, p.Victim, _offsetX, _offsetY, sizeMult, minAlpha))
            {
                Log($"0x{p.Graphic:X4}: place failed.");
                return;
            }

            _lastGraphic = p.Graphic;
            _lastTX = p.X;
            _lastTY = p.Y;
            _lastTZ = baseZ;
            _lastPly = p.Ply;
            _lastName = name;
            _lastKey = key;
            _lastScale = placeScale;
            _lastVictim = p.Victim;
            _lastIsLand = p.Victim is Land;
            _lastIsMulti = p.Victim != null && !(p.Victim is Land) && p.Victim is Multi;
            TrackMogeKey(key);

            if (p.Victim != null && !p.Victim.IsDestroyed)
            {
                // ChunkMesh bakes AllowedToDraw at build time only
                // (MarkDirtyIfNeeded fires on add/remove, never on a flag
                // flip), so hiding alone leaves the original in the baked
                // mesh. Dirty this tile's chunk so it rebuilds without the
                // victim; same path covers Static and Multi victims.
                // Master off: keep the original visible, hide the splat.
                if (_mogeMaster)
                {
                    p.Victim.AllowedToDraw = false;
                    try
                    {
                        World.Map.GetChunk(p.X, p.Y, false)?.Mesh.IsDirty = true;
                    }
                    catch
                    {
                    }
                }
                else
                {
                    HidePlacedSplat(key);
                }
            }
            else if (!_mogeMaster)
            {
                HidePlacedSplat(key);
            }

            // Bulk replace: same PLY chain for every world object with the
            // same ItemID/graphic and the same kind (Static vs Multi vs
            // Land), capped to MaxBulkPerGraphic nearest within
            // BulkRadiusTiles of the anchor target. Single-select stays the
            // preview (first placement above); this loop applies it nearby
            // at each object's own XYZ with the current float offsets and
            // per-graphic scale. FPS: bounds live/drawn (was 260+/graphic).
            int bulkPlaced = 0;
            int bulkClipped = 0;
            try
            {
                bool wantLand = _lastIsLand;
                bool wantMulti = _lastIsMulti;
                var seenKeys = new HashSet<string>(StringComparer.Ordinal) { key };
                var cands = new List<GameObject>();
                if (World.Map != null && scene != null)
                {
                    foreach (var chunk in World.Map.GetUsedChunks())
                    {
                        if (chunk == null)
                        {
                            continue;
                        }

                        for (int cx = 0; cx < 8; cx++)
                        {
                            for (int cy = 0; cy < 8; cy++)
                            {
                                for (GameObject o = chunk.GetHeadObject(cx, cy); o != null; o = o.TNext)
                                {
                                    if (o.IsDestroyed || o.Graphic != p.Graphic)
                                    {
                                        continue;
                                    }

                                    bool sameKind = wantLand ? o is Land
                                        : wantMulti ? o is Multi
                                        : o is Static;
                                    if (!sameKind || ReferenceEquals(o, p.Victim))
                                    {
                                        continue;
                                    }

                                    if (TileDist(o.X, o.Y, px, py) > BulkRadiusTiles)
                                    {
                                        bulkClipped++;
                                        continue;
                                    }

                                    int bz = o.Z;
                                    string k2 = $"moge:{name}:{o.X},{o.Y},{bz}";
                                    if (!seenKeys.Add(k2))
                                    {
                                        continue;
                                    }

                                    cands.Add(o);
                                }
                            }
                        }
                    }

                    cands.Sort((a, b) =>
                    {
                        int da = TileDist(a.X, a.Y, px, py);
                        int db = TileDist(b.X, b.Y, px, py);
                        return da.CompareTo(db);
                    });
                    if (cands.Count > MaxBulkPerGraphic - 1)
                    {
                        bulkClipped += cands.Count - (MaxBulkPerGraphic - 1);
                        cands.RemoveRange(MaxBulkPerGraphic - 1, cands.Count - (MaxBulkPerGraphic - 1));
                    }

                    if (cands.Count > 0)
                    {
                        EnsureLiveRoom(scene, cands.Count, $"0x{p.Graphic:X4} bulk");
                    }

                    for (int bi = 0; bi < cands.Count; bi++)
                    {
                        if (CountLiveMoge(scene) >= MaxLiveMoge)
                        {
                            bulkClipped += cands.Count - bi;
                            break;
                        }

                        GameObject o = cands[bi];
                        int bz = o.Z;
                        string k2 = $"moge:{name}:{o.X},{o.Y},{bz}";
                        if (scene.PlaceSplat(k2, name, o.X, o.Y, bz, placeScale, PlaceYaw, o, _offsetX, _offsetY, sizeMult, minAlpha))
                        {
                            TrackMogeKey(k2);
                            if (_mogeMaster)
                            {
                                o.AllowedToDraw = false;
                                try
                                {
                                    World.Map.GetChunk(o.X, o.Y, false)?.Mesh.IsDirty = true;
                                }
                                catch
                                {
                                }
                            }
                            else
                            {
                                HidePlacedSplat(k2);
                            }

                            bulkPlaced++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"0x{p.Graphic:X4}: bulk walk failed: {ex.Message}");
            }

            if (bulkClipped > 0)
            {
                Log($"0x{p.Graphic:X4}: bulk clipped {bulkClipped} beyond {MaxBulkPerGraphic}/graphic or {BulkRadiusTiles} tiles.");
            }

            if (scene != null && CountLiveMoge(scene) >= MaxLiveMoge && _toggle != null && _toggle.IsChecked)
            {
                PauseAutoOnCap($"0x{p.Graphic:X4}: live cap {MaxLiveMoge} hit,");
            }

            try
            {
                string dir = SplatStage.ResolveDir();
                string manifest = dir != null ? Path.Combine(dir, "splats.json") : null;
                if (manifest != null && File.Exists(manifest))
                {
                    // Raw-only stage save: lod0 bytes only (single-level chain).
                    var lods = new List<byte[]> { File.ReadAllBytes(p.Ply) };

                    SplatStage.SaveNewSplat(dir, name, lods, new SplatPlacement
                    {
                        Name = name,
                        Facet = World.MapIndex,
                        X = px,
                        Y = py,
                        Z = baseZ,
                        Scale = placeScale,
                        Yaw = PlaceYaw,
                        LockZ = true,
                        RawOnly = true,
                        OffsetX = _offsetX,
                        OffsetY = _offsetY,
                    }, "moge");
                }
            }
            catch (Exception ex)
            {
                Log($"0x{p.Graphic:X4}: stage save failed: {ex.Message}");
            }

            Log($"0x{p.Graphic:X4}: target {p.X},{p.Y},{baseZ} -> placed {px},{py},{baseZ} + offset {_offsetX:0.##},{_offsetY:0.##} tiles (scale {placeScale:0.#} x{sizeMult:0.##}, yaw {PlaceYaw}, minA {minAlpha:0.##}, {set0.Gaussians.Length} gaussians, {p.Ply}, art {p.ArtW}x{p.ArtH}).");
            Log($"0x{p.Graphic:X4}: {1 + bulkPlaced} instances replaced.");
        }

        /// <summary>
        /// Offset Apply: tile key stays on the victim tile; the float tile
        /// offset (_offsetX/Y, -2..2) moves the live mesh origin in place via
        /// SetSplatOffset (no remove/re-place churn), so 0.25 steps visibly
        /// nudge the wall. Falls back to PlaceSplat when the object is gone.
        /// Bulk-aware: after the preview instance, every other live
        /// moge instance of the same graphic/kind gets the same nudge.
        /// </summary>
        private void ReapplyLastOffset()
        {
            if (string.IsNullOrEmpty(_lastKey) || string.IsNullOrEmpty(_lastName))
            {
                return;
            }

            GameScene scene = Scene;
            if (scene == null)
            {
                return;
            }

            // Refresh base Z from the live victim when possible (tall wall
            // Static: base tile Z, not top; Height extends up from there).
            int baseZ = _lastTZ;
            if (_lastVictim != null && !_lastVictim.IsDestroyed)
            {
                baseZ = _lastVictim.Z;
                _lastTZ = baseZ;
            }

            int px = _lastTX;
            int py = _lastTY;
            string newKey = $"moge:{_lastName}:{px},{py},{baseZ}";
            string oldKey = _lastKey;
            if (!string.Equals(oldKey, newKey, StringComparison.Ordinal))
            {
                scene.RemoveSplat(oldKey);
            }

            // Same tile: nudge the live mesh origin, no churn. New key
            // (should not happen: tile is fixed): place with float offset.
            // Re-place path keeps the per-graphic scale (_lastScale).
            // Size/alpha ride along on both paths.
            float sizeMult = CurrentSizeMult();
            float minAlpha = CurrentMinAlpha();
            if (string.Equals(oldKey, newKey, StringComparison.Ordinal)
                && scene.SetSplatOffset(newKey, _offsetX, _offsetY))
            {
                scene.SetSplatSizeAlpha(newKey, sizeMult, minAlpha);
            }
            else if (!scene.PlaceSplat(newKey, _lastName, px, py, baseZ, _lastScale > 0f ? _lastScale : FallbackScale, PlaceYaw, _lastVictim, _offsetX, _offsetY, sizeMult, minAlpha))
            {
                Log($"0x{_lastGraphic:X4}: re-place failed.");
                return;
            }

            if (!_mogeMaster)
            {
                HidePlacedSplat(newKey);
            }

            _lastKey = newKey;
            if (_lastVictim != null && !_lastVictim.IsDestroyed)
            {
                if (_mogeMaster)
                {
                    _lastVictim.AllowedToDraw = false;
                    try
                    {
                        World.Map.GetChunk(_lastTX, _lastTY, false)?.Mesh.IsDirty = true;
                    }
                    catch
                    {
                    }
                }
            }

            // Bulk offsets: nudge every other live moge instance of the
            // same graphic/kind (same deterministic keys as PlaceConverted),
            // capped like bulk replace: nearest within BulkRadiusTiles, up
            // to MaxBulkPerGraphic. Missing placements only re-place when
            // the live cap allows; existing nudges always apply.
            int bulkTouched = 0;
            int bulkOffsetClipped = 0;
            try
            {
                if (World.Map != null)
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal) { newKey };
                    var cands = new List<GameObject>();
                    foreach (var chunk in World.Map.GetUsedChunks())
                    {
                        if (chunk == null)
                        {
                            continue;
                        }

                        for (int cx = 0; cx < 8; cx++)
                        {
                            for (int cy = 0; cy < 8; cy++)
                            {
                                for (GameObject o = chunk.GetHeadObject(cx, cy); o != null; o = o.TNext)
                                {
                                    if (o.IsDestroyed || o.Graphic != _lastGraphic)
                                    {
                                        continue;
                                    }

                                    bool sameKind = _lastIsLand ? o is Land
                                        : _lastIsMulti ? o is Multi
                                        : o is Static;
                                    if (!sameKind || ReferenceEquals(o, _lastVictim))
                                    {
                                        continue;
                                    }

                                    if (TileDist(o.X, o.Y, px, py) > BulkRadiusTiles)
                                    {
                                        bulkOffsetClipped++;
                                        continue;
                                    }

                                    int bz = o.Z;
                                    string k2 = $"moge:{_lastName}:{o.X},{o.Y},{bz}";
                                    if (!seen.Add(k2))
                                    {
                                        continue;
                                    }

                                    cands.Add(o);
                                }
                            }
                        }
                    }

                    cands.Sort((a, b) => TileDist(a.X, a.Y, px, py).CompareTo(TileDist(b.X, b.Y, px, py)));
                    if (cands.Count > MaxBulkPerGraphic - 1)
                    {
                        bulkOffsetClipped += cands.Count - (MaxBulkPerGraphic - 1);
                        cands.RemoveRange(MaxBulkPerGraphic - 1, cands.Count - (MaxBulkPerGraphic - 1));
                    }

                    foreach (GameObject o in cands)
                    {
                        int bz = o.Z;
                        string k2 = $"moge:{_lastName}:{o.X},{o.Y},{bz}";
                        if (scene.SetSplatOffset(k2, _offsetX, _offsetY))
                        {
                            scene.SetSplatSizeAlpha(k2, sizeMult, minAlpha);
                            bulkTouched++;
                        }
                        else if (CountLiveMoge(scene) >= MaxLiveMoge)
                        {
                            bulkOffsetClipped++;
                        }
                        else if (scene.PlaceSplat(k2, _lastName, o.X, o.Y, bz, _lastScale > 0f ? _lastScale : FallbackScale, PlaceYaw, o, _offsetX, _offsetY, sizeMult, minAlpha))
                        {
                            TrackMogeKey(k2);
                            if (_mogeMaster)
                            {
                                o.AllowedToDraw = false;
                                try
                                {
                                    World.Map.GetChunk(o.X, o.Y, false)?.Mesh.IsDirty = true;
                                }
                                catch
                                {
                                }
                            }
                            else
                            {
                                HidePlacedSplat(k2);
                            }

                            bulkTouched++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"0x{_lastGraphic:X4}: bulk offset failed: {ex.Message}");
            }

            Log($"0x{_lastGraphic:X4}: target {_lastTX},{_lastTY},{baseZ} -> placed {px},{py},{baseZ} + offset {_offsetX:0.##},{_offsetY:0.##} tiles (scale {_lastScale:0.#}, yaw {PlaceYaw}, {_lastPly}).");
            if (bulkTouched > 0)
            {
                Log($"0x{_lastGraphic:X4}: offsets applied to {1 + bulkTouched} instances.");
            }

            if (bulkOffsetClipped > 0)
            {
                Log($"0x{_lastGraphic:X4}: offsets clipped {bulkOffsetClipped} beyond {MaxBulkPerGraphic}/graphic or {BulkRadiusTiles} tiles.");
            }
        }

        /// <summary>
        /// Bilinear upscale (aspect kept) until both sides reach MinSide;
        /// already-large art passes through untouched. Main thread: builds
        /// Godot Images, like ComfyClient.ExtractArtShot.
        /// </summary>
        private static byte[] UpscaleToMinSide(byte[] png, int w, int h, out int nw, out int nh)
        {
            nw = w;
            nh = h;
            if (png == null || png.Length == 0 || w <= 0 || h <= 0)
            {
                return png;
            }

            if (w >= MinSide && h >= MinSide)
            {
                return png;
            }

            double k = Math.Max((double)MinSide / w, (double)MinSide / h);
            nw = Math.Max(MinSide, (int)Math.Round(w * k));
            nh = Math.Max(MinSide, (int)Math.Round(h * k));
            try
            {
                using (var image = new Godot.Image())
                {
                    if (image.LoadPngFromBuffer(png) != Godot.Error.Ok)
                    {
                        nw = w;
                        nh = h;
                        return png;
                    }

                    image.Resize(nw, nh, Godot.Image.Interpolation.Bilinear);
                    byte[] up = image.SavePngToBuffer();
                    if (up != null && up.Length > 0)
                    {
                        return up;
                    }
                }
            }
            catch
            {
            }

            nw = w;
            nh = h;
            return png;
        }

        public override void OnButtonClick(int buttonID)
        {
            if (buttonID == (int)Buttons.Select)
            {
                if (World.TargetManager.IsTargeting)
                {
                    World.TargetManager.CancelTarget();
                }

                World.TargetManager.SetTargeting(
                    (GameObject obj) =>
                    {
                        if (obj == null)
                        {
                            return;
                        }

                        bool isLand = obj is Land;
                        if (!(obj is Static) && !(obj is Multi))
                        {
                            Log("moge select: not a static or multi.");
                            return;
                        }

                        ushort graphic = obj.Graphic;
                        ComfyClient.ArtShot shot;
                        try
                        {
                            shot = ComfyClient.ExtractArtShot(graphic, isLand);
                        }
                        catch (Exception ex)
                        {
                            Log($"0x{graphic:X4}: artwork unreadable: {ex.Message}");
                            return;
                        }

                        if (shot == null || shot.Png == null || shot.Png.Length == 0)
                        {
                            Log($"0x{graphic:X4}: no artwork pixels.");
                            return;
                        }

                        byte[] up = shot.Png; // No upscaling - run MoGe on original input dimensions
                        Log($"0x{graphic:X4}: art {shot.Width}x{shot.Height} (original size, no upscale).");
                        GameActions.Print(World,
                            $"Moge selected: 0x{graphic:X4} at {obj.X}, {obj.Y}, {obj.Z} ({shot.Width}x{shot.Height})");
                        if (_worker != null && !_worker.IsCompleted)
                        {
                            Log("already running.");
                            return;
                        }

                        var job = new MogeJob
                        {
                            Graphic = graphic,
                            Png = up,
                            ArtW = shot.Width,
                            ArtH = shot.Height,
                            X = obj.X,
                            Y = obj.Y,
                            Z = obj.Z,
                            Victim = obj,
                        };
                        _jobsTotal = 1;
                        _jobsDone = 0;
                        _jobsTried = 0;
                        _activeGraphic = $"0x{graphic:X4}";
                        Log($"queued 1 job: 0x{graphic:X4} (pending={1 + _placeQueue.Count}).");
                        _cts = new CancellationTokenSource();
                        CancellationToken ct = _cts.Token;
                        _worker = Task.Run(() => RunAll(new List<MogeJob> { job }, ct), ct);
                    },
                    (uint)CursorTarget.CallbackTarget,
                    TargetType.Neutral);
                Log("click a static/multi/land...");
                return;
            }

            if (buttonID == (int)Buttons.OffsetApply)
            {
                if (_offsetXBox != null && float.TryParse(_offsetXBox.Text, out float ox))
                {
                    _offsetX = Math.Max(-2f, Math.Min(2f, ox));
                }

                if (_offsetYBox != null && float.TryParse(_offsetYBox.Text, out float oy))
                {
                    _offsetY = Math.Max(-2f, Math.Min(2f, oy));
                }

                if (_splatSizeBox != null && float.TryParse(_splatSizeBox.Text, out float sv))
                {
                    _splatSize = Math.Max(0.25f, Math.Min(4f, sv));
                }

                if (_opacityBox != null && float.TryParse(_opacityBox.Text, out float ov))
                {
                    _minAlpha = Math.Max(0f, Math.Min(1f, ov));
                }

                _opaque = _opaqueToggle != null && _opaqueToggle.IsChecked;
                _offsetXBox?.SetText(_offsetX.ToString("0.##"));
                _offsetYBox?.SetText(_offsetY.ToString("0.##"));
                _splatSizeBox?.SetText(_splatSize.ToString("0.##"));
                _opacityBox?.SetText(_minAlpha.ToString("0.##"));
                Log($"moge offsets {_offsetX:0.##},{_offsetY:0.##} size {_splatSize:0.##}x" +
                    (_opaque ? $" opaque>={_minAlpha:0.##}." : " opacity natural."));
                ApplySizeAlphaToLive();
                ReapplyLastOffset();
                return;
            }

            if (buttonID == (int)Buttons.ClearPlys)
            {
                ClearPlyCache();
                return;
            }

            if (buttonID == (int)Buttons.Close)
            {
                try
                {
                    _cts?.Cancel();
                }
                catch
                {
                }

                Dispose();
            }
        }

        /// <summary>
        /// Deletes generated MoGe artifacts so the next run regenerates
        /// fresh: *.ply beside the stage dir plus tmp/ input PNGs and batch
        /// lists. Only touches build/moge/ output — never source, models, or
        /// the UO install. Also drops the in-memory parsed-set cache.
        /// </summary>
        private void ClearPlyCache()
        {
            int removed = 0;
            try
            {
                string stage = StageDir();
                foreach (string ply in Directory.GetFiles(stage, "moge_*.ply"))
                {
                    try
                    {
                        File.Delete(ply);
                        removed++;
                    }
                    catch
                    {
                    }
                }

                string tmp = Path.Combine(stage, "tmp");
                if (Directory.Exists(tmp))
                {
                    foreach (string f in Directory.GetFiles(tmp))
                    {
                        try
                        {
                            File.Delete(f);
                            removed++;
                        }
                        catch
                        {
                        }
                    }
                }

                lock (_splatSetCache)
                {
                    _splatSetCache.Clear();
                }
            }
            catch (Exception ex)
            {
                Log("clear PLYs failed: " + ex.Message);
                return;
            }

            Log($"cleared {removed} cached PLY/tmp files from build/moge/.");
        }

        public override void Dispose()
        {
            _retryAtUtc = null;
            try
            {
                _cts?.Cancel();
            }
            catch
            {
            }

            base.Dispose();
        }

        private void Start(bool quiet = false)
        {
            _quietScan = quiet;
            if (_worker != null && !_worker.IsCompleted)
            {
                Log("already running.");
                return;
            }

            // Reclaim a finished run (lifecycle): observe, dispose CTS,
            // null so restart works. Normally Update() already did this.
            if (_worker != null && _worker.IsCompleted)
            {
                try
                {
                    _worker.GetAwaiter().GetResult();
                }
                catch
                {
                }

                _worker = null;
                try
                {
                    _cts?.Dispose();
                }
                catch
                {
                }

                _cts = null;
            }

            // Snapshot on the UI thread: art extraction builds Godot
            // Images, which stay off worker threads.
            // Broadened to Static|Multi|Land like Select (was Static-only);
            // Land art needs isLand=true (art index graphic vs 0x4000+graphic).
            // seen counts successes only; tried dedups attempts so a failed
            // graphic does not consume a seen slot nor spam per instance.
            // FPS admission: refuse to start when the live cap is already
            // hit (pause Auto instead of growing live/drawn further).
            try
            {
                GameScene liveScene = Scene;
                if (liveScene != null && CountLiveMoge(liveScene) >= MaxLiveMoge)
                {
                    PauseAutoOnCap($"scan: live cap {MaxLiveMoge} hit,");
                    return;
                }
            }
            catch
            {
            }

            int anchorX = 0, anchorY = 0;
            bool hasAnchor = false;
            try
            {
                if (World != null && World.Player != null)
                {
                    anchorX = World.Player.X;
                    anchorY = World.Player.Y;
                    hasAnchor = true;
                }
            }
            catch
            {
            }

            // Record the scan anchor/time up front so continuous Auto can
            // tell movement from idling even when this scan finds nothing.
            _lastScanUtc = DateTime.UtcNow;
            _scanPX = hasAnchor ? anchorX : int.MinValue;
            _scanPY = hasAnchor ? anchorY : int.MinValue;

            // Graphics already converted near the player: skip them so the
            // periodic rescan only queues genuinely new statics. Keyed by
            // graphic (live placements are sparse), distance-checked against
            // each candidate object.
            var liveByGraphic = new Dictionary<ushort, List<(int X, int Y)>>();
            try
            {
                GameScene liveScene = Scene;
                if (liveScene != null)
                {
                    int facet = World != null ? World.MapIndex : -1;
                    foreach (SplatObject so in liveScene.GetSplatObjectsSnapshot())
                    {
                        SplatPlacement pl = so?.Placement;
                        if (pl == null || pl.VictimGraphic == 0
                            || !SplatObject.IsMogeRaw(pl))
                        {
                            continue;
                        }

                        if (facet >= 0 && pl.Facet != facet)
                        {
                            continue;
                        }

                        if (!liveByGraphic.TryGetValue(pl.VictimGraphic, out var spots))
                        {
                            spots = new List<(int X, int Y)>();
                            liveByGraphic[pl.VictimGraphic] = spots;
                        }

                        spots.Add((pl.X, pl.Y));
                    }
                }
            }
            catch
            {
            }

            var seen = new HashSet<ushort>();
            var tried = new HashSet<ushort>();
            var jobs = new List<MogeJob>();
            int chunks = 0;
            int skippedFar = 0;
            int skippedLive = 0;
            try
            {
                foreach (var chunk in World.Map.GetUsedChunks())
                {
                    if (chunk == null)
                    {
                        continue;
                    }

                    chunks++;

                    for (int x = 0; x < 8 && jobs.Count < MaxStatics; x++)
                    {
                        for (int y = 0; y < 8 && jobs.Count < MaxStatics; y++)
                        {
                            for (GameObject o = chunk.GetHeadObject(x, y); o != null; o = o.TNext)
                            {
                                if (o == null || o.IsDestroyed)
                                {
                                    continue;
                                }

                                bool isLand = o is Land;
                                if (!(o is Static) && !(o is Multi))
                                {
                                    continue;
                                }

                                // FPS: Auto only converts near the player so
                                // each bulk stays a local cluster (Select
                                // anchors on its target instead).
                                if (hasAnchor && TileDist(o.X, o.Y, anchorX, anchorY) > BulkRadiusTiles)
                                {
                                    skippedFar++;
                                    continue;
                                }

                                ushort graphic = o.Graphic;
                                // Already converted near this spot: nothing
                                // new for Auto to do here.
                                if (IsGraphicLiveNear(liveByGraphic, graphic, o.X, o.Y, BulkRadiusTiles))
                                {
                                    skippedLive++;
                                    continue;
                                }

                                if (!tried.Add(graphic))
                                {
                                    continue;
                                }

                                try
                                {
                                    ComfyClient.ArtShot shot = ComfyClient.ExtractArtShot(graphic, isLand);
                                    if (shot != null && shot.Png != null && shot.Png.Length > 0)
                                    {
                                        byte[] up = shot.Png; // No upscaling - run MoGe on original input dimensions
                                        if (!quiet)
                                        {
                                            Log($"0x{graphic:X4}: art {shot.Width}x{shot.Height} (original size, no upscale).");
                                        }
                                        jobs.Add(new MogeJob
                                        {
                                            Graphic = graphic,
                                            Png = up,
                                            ArtW = shot.Width,
                                            ArtH = shot.Height,
                                            X = o.X,
                                            Y = o.Y,
                                            Z = o.Z,
                                            Victim = o,
                                        });
                                        seen.Add(graphic);
                                    }
                                    else
                                    {
                                        if (!quiet)
                                        {
                                            Log($"0x{graphic:X4}: no artwork pixels (land={isLand}).");
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    if (!quiet)
                                    {
                                        Log($"0x{graphic:X4}: artwork unreadable (land={isLand}): {ex.GetType().Name}: {ex.Message}");
                                    }
                                }

                                if (jobs.Count >= MaxStatics)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Keep Auto checked and retry on the next Update instead of
                // instantly unchecking; uncheck Auto to stop retrying.
                _scanAttempts++;
                _retryAtUtc = DateTime.UtcNow.AddSeconds(5);
                Log("scan failed: " + ex.GetType().Name + ": " + ex.Message
                    + $" (chunks={chunks}, attempt {_scanAttempts}, retry in 5s; uncheck Auto to stop).");
                return;
            }

            if (jobs.Count == 0)
            {
                // Keep toggle on with retry (map may not be ready yet, and
                // continuous Auto keeps polling for new statics as the player
                // walks). Quiet rescans stay silent when nothing is new.
                _scanAttempts++;
                _retryAtUtc = DateTime.UtcNow.AddSeconds(quiet ? AutoScanIntervalSec : 5);
                if (!quiet)
                {
                    if (chunks == 0)
                    {
                        Log($"scan: no used chunks yet (map not ready, attempt {_scanAttempts}, retry in 5s; uncheck Auto to stop).");
                    }
                    else
                    {
                        Log($"no convertible statics/multis/land found (chunks={chunks}, {tried.Count} unique seen, attempt {_scanAttempts}, retry in 5s; uncheck Auto to stop).");
                    }
                }

                return;
            }

            _scanAttempts = 0;
            // Keep the periodic rescan armed: Update() fires it once the
            // player has moved (or after the idle timeout) so Auto keeps
            // converting new statics instead of stopping after one pass.
            _retryAtUtc = DateTime.UtcNow.AddSeconds(AutoScanIntervalSec);
            Log(quiet
                ? $"auto: queued {jobs.Count} new ({seen.Count} graphics, {skippedLive} already live)."
                : $"found {seen.Count} unique statics/multis/land, converting {jobs.Count} (chunks={chunks}).");
            if (skippedFar > 0 && !quiet)
            {
                Log($"scan: clipped {skippedFar} beyond {BulkRadiusTiles} tiles from player.");
            }
            _jobsTotal = jobs.Count;
            _jobsDone = 0;
            _jobsTried = 0;
            _activeGraphic = "-";
            if (!quiet)
            {
                Log($"queued {jobs.Count} jobs (pending={jobs.Count + _placeQueue.Count}).");
            }
            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;
            _worker = Task.Run(() => RunAll(jobs, ct), ct);
        }

        private void Stop()
        {
            // User unchecked: cancel retry + worker. Completed runs are
            // reclaimed here; running runs finish cancellation and are
            // nulled/disposed on the next Update (worker lifecycle).
            _retryAtUtc = null;
            try
            {
                _cts?.Cancel();
            }
            catch
            {
            }

            if (_worker != null && _worker.IsCompleted)
            {
                try
                {
                    _worker.GetAwaiter().GetResult();
                }
                catch
                {
                }

                _worker = null;
                try
                {
                    _cts?.Dispose();
                }
                catch
                {
                }

                _cts = null;
            }

            Log("stopped.");
        }

        private void RunAll(List<MogeJob> jobs, CancellationToken ct)
        {
            _jobsTotal = jobs.Count;
            _jobsDone = 0;
            _jobsTried = 0;
            _activeGraphic = "-";

            // Pre-flight cache check: reuse existing PLYs, only batch the rest.
            var uncached = new List<MogeJob>();
            foreach (var job in jobs)
            {
                string outPly = Path.Combine(StageDir(), $"moge_0x{job.Graphic:X4}.ply");
                if (File.Exists(outPly) && new FileInfo(outPly).Length > 0)
                {
                    if (!_quietScan)
                    {
                        Log($"0x{job.Graphic:X4}: cached PLY ({new FileInfo(outPly).Length / 1024} KiB).");
                    }
                    _placeQueue.Enqueue(new PendingPlace
                    {
                        Graphic = job.Graphic,
                        Ply = outPly,
                        ArtW = job.ArtW,
                        ArtH = job.ArtH,
                        X = job.X,
                        Y = job.Y,
                        Z = job.Z,
                        Victim = job.Victim,
                    });
                }
                else
                {
                    uncached.Add(job);
                }
            }

            // Cached jobs count as done up front so the HUD stays in job units.
            _jobsDone = jobs.Count - uncached.Count;
            _jobsTried = jobs.Count - uncached.Count;

            if (uncached.Count == 0)
            {
                if (!_quietScan)
                {
                    Log($"done: {jobs.Count}/{jobs.Count} PLYs (all cached).");
                }
                return;
            }

            // Split uncached jobs into batches for multi-image subprocess calls.
            const int BatchSize = 8;
            var batches = uncached
                .Select((j, i) => new { Job = j, Index = i })
                .GroupBy(x => x.Index / BatchSize)
                .Select(g => g.Select(x => x.Job).ToList())
                .ToList();

            int done = _jobsDone;
            int tried = _jobsTried;
            object counterLock = new();
            try
            {
                Parallel.ForEach(batches, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = ct,
                }, batch =>
                {
                    ct.ThrowIfCancellationRequested();
                    // Counters stay in job units (not batches) so the HUD
                    // Queued/Done math lines up with the job total.
                    lock (counterLock) { _activeGraphic = $"batch 0x{batch[0].Graphic:X4}+{batch.Count - 1}"; }
                    try
                    {
                        ConvertBatch(batch, ct);
                        lock (counterLock)
                        {
                            done += batch.Count;
                            tried += batch.Count;
                            _jobsDone = done;
                            _jobsTried = tried;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // Log batch failure; individual jobs inside are already
                        // logged by ConvertBatch if they produced partial output.
                        lock (counterLock)
                        {
                            tried += batch.Count;
                            _jobsTried = tried;
                        }
                        Log($"batch of {batch.Count}: {ex.Message}");
                    }
                });

                Log($"done: {done}/{uncached.Count} PLYs (+{_jobsTotal - uncached.Count} cached).");
            }
            catch (OperationCanceledException)
            {
                _jobsTried = _jobsTotal;
                Log("stopped.");
            }
            finally
            {
                _activeGraphic = "-";
            }
        }

        /// <summary>
        /// Runs moge_to_ply.py once with --batch-file for a batch of images.
        /// Model loads once per subprocess; every image in the batch gets its
        /// own PLY. Saves the GPU/CPU reload cost of one subprocess per image.
        /// </summary>
        private void ConvertBatch(List<MogeJob> jobs, CancellationToken ct)
        {
            string tool = ToolPath();
            if (tool == null)
            {
                throw new InvalidOperationException("no moge tool (GUO_MOGE_TOOL)");
            }

            string python = Environment.GetEnvironmentVariable("GUO_PYTHON");
            if (string.IsNullOrWhiteSpace(python))
            {
                python = "python";
            }

            string model = Environment.GetEnvironmentVariable("GUO_MOGE_MODEL");
            if (string.IsNullOrWhiteSpace(model))
            {
                model = DefaultModel;
            }

            long? maxGaussians = null;
            if (_maxGaussiansBox != null && !string.IsNullOrWhiteSpace(_maxGaussiansBox.Text)
                && long.TryParse(_maxGaussiansBox.Text.Trim(), out long mg))
            {
                maxGaussians = mg;
            }

            string stage = StageDir();
            string tmp = Path.Combine(stage, "tmp");
            Directory.CreateDirectory(tmp);

            // Write batch file: one input PNG path per line.
            string batchFile = Path.Combine(tmp, $"batch_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.txt");
            var batchLines = new List<string>(jobs.Count);
            foreach (var job in jobs)
            {
                string inPng = Path.Combine(tmp, $"moge_0x{job.Graphic:X4}.png");
                File.WriteAllBytes(inPng, job.Png);
                batchLines.Add(inPng);
            }
            File.WriteAllLines(batchFile, batchLines);

            string args = $"\"{tool}\" --batch-file \"{batchFile}\" --batch-out \"{stage}\" " +
                          $"--mask-background --model \"{model}\" --size 256 --resolution-level 9" +
                          (maxGaussians.HasValue ? $" --max-gaussians {maxGaussians.Value}" : "") +
                          $" --profile large" +
                          $" --timeout {TimeoutSeconds}";
            Log($"batch of {jobs.Count}: running moge (256/9){ (maxGaussians.HasValue ? $" max-gaussians={maxGaussians.Value}" : " raw (keep all)")}...");
            var psi = new ProcessStartInfo(python, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using (Process proc = Process.Start(psi))
            {
                if (proc == null)
                {
                    throw new InvalidOperationException("could not start python (GUO_PYTHON)");
                }

                // Async drains on BOTH streams: sequential ReadToEnd deadlocks
                // when a cold torch/CUDA child fills the stderr pipe while we
                // block on stdout (4 parallel first-loads guarantee it).
                var stdout = new System.Text.StringBuilder();
                var stderr = new System.Text.StringBuilder();
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                DateTime deadline = DateTime.UtcNow.AddSeconds(TimeoutSeconds * jobs.Count + 60);
                while (!proc.WaitForExit(500))
                {
                    if (ct.IsCancellationRequested)
                    {
                        Kill(proc);
                        ct.ThrowIfCancellationRequested();
                    }

                    if (DateTime.UtcNow > deadline)
                    {
                        Kill(proc);
                        throw new TimeoutException($"moge batch timed out");
                    }
                }

                proc.WaitForExit();
                string outText = stdout.ToString();
                string errText = stderr.ToString();
                if (proc.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"moge batch exit {proc.ExitCode}: {Short(errText.Length > 0 ? errText : outText, 2000)}");
                }

                // Log per-image lines from stdout.
                foreach (string raw in outText.Replace("\r", "\n").Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.Contains("[moge]") && line.Contains("/") && line.Contains("count="))
                    {
                        Log(line);
                    }
                }

                // Enqueue every PLY that was produced.
                int enqueued = 0;
                foreach (var job in jobs)
                {
                    string outPly = Path.Combine(stage, $"moge_0x{job.Graphic:X4}.ply");
                    if (File.Exists(outPly) && new FileInfo(outPly).Length > 0)
                    {
                        _placeQueue.Enqueue(new PendingPlace
                        {
                            Graphic = job.Graphic,
                            Ply = outPly,
                            ArtW = job.ArtW,
                            ArtH = job.ArtH,
                            X = job.X,
                            Y = job.Y,
                            Z = job.Z,
                            Victim = job.Victim,
                        });
                        enqueued++;
                    }
                    else
                    {
                        Log($"0x{job.Graphic:X4}: batch produced no PLY.");
                    }
                }

                Log($"batch done: {enqueued}/{jobs.Count} PLYs written.");
            }
        }

        private static string StageDir()
        {
            string root = FindRepoRoot();
            string dir = root != null
                ? Path.Combine(root, "build", "moge")
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GUO", "moge");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string ToolPath()
        {
            string tool = Environment.GetEnvironmentVariable("GUO_MOGE_TOOL");
            if (!string.IsNullOrWhiteSpace(tool))
            {
                return tool;
            }

            string root = FindRepoRoot();
            if (root != null)
            {
                string guess = Path.Combine(root, "tools", "moge", "moge_to_ply.py");
                if (File.Exists(guess))
                {
                    return guess;
                }
            }

            return null;
        }

        private static string FindRepoRoot()
        {
            string[] bases = { AppDomain.CurrentDomain.BaseDirectory, Environment.CurrentDirectory };
            foreach (string b in bases)
            {
                try
                {
                    var dir = new DirectoryInfo(b);
                    for (int i = 0; i < 10 && dir != null; i++, dir = dir.Parent)
                    {
                        if (File.Exists(Path.Combine(dir.FullName, "tools", "moge", "moge_to_ply.py")))
                        {
                            return dir.FullName;
                        }
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private static void Kill(Process proc)
        {
            try
            {
                proc.Kill();
            }
            catch
            {
            }
        }

        private static string Short(string s, int max = 200)
        {
            if (string.IsNullOrEmpty(s))
            {
                return "";
            }

            s = s.Trim();
            return s.Length <= max ? s : s.Substring(0, max);
        }
    }
}
