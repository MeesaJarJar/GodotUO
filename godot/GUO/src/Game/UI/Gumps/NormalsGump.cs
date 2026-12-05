// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using GUO.Configuration;
using GUO.Game.Managers;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Input.Touch;
using GUO.Renderer.Normals;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): staff tool for the lazy MoGe normal bakes. Shows
    /// the worker's live counts, what is queued and what failed (with a short
    /// reason), and offers bake/retry/refresh/clear plus a green overlay over
    /// the statics that already have a baked normal. -normalsgump opens it for
    /// any account; staff sessions auto-open it beside the lighting lab.
    /// </summary>
    internal sealed class NormalsGump : Gump
    {
        private const int W = 600;
        private const int H = 430;
        private const int QueuedShown = 20;
        private const int FailedShown = 6;

        private enum Buttons
        {
            BakeVisible = 1,
            RetryFailed = 2,
            Refresh = 3,
            ClearCache = 4,
            Overlay = 5,
            Close = 6,
        }

        private readonly Label _counts;
        private readonly Label _state;
        private readonly Label _queued;
        private readonly Label _failed;
        private readonly Label _status;
        private readonly NiceButton _overlayButton;

        private DateTime _nextRefreshUtc = DateTime.MinValue;
        private bool _overlayWasOn;
        private int _overlayDrawn = -1;

        public NormalsGump(World world) : base(world, 0, 0)
        {
            CanMove = true;
            AcceptMouseInput = true;
            CanCloseWithEsc = true;
            CanCloseWithRightClick = true;
            Width = W;
            Height = H;
            X = 620;
            Y = 60;

            Add(new AlphaBlendControl(0.95f) { Width = W, Height = H });
            Add(new Label("Normals (staff)", true, 0x03b2, W - 20, 1) { X = 12, Y = 8 });

            _counts = new Label(string.Empty, true, 0xFFFF, W - 24, 1) { X = 12, Y = 34 };
            Add(_counts);
            _state = new Label(string.Empty, true, 0xFFFF, W - 24, 1) { X = 12, Y = 56 };
            Add(_state);
            _queued = new Label(string.Empty, true, 0xFFFF, W - 24, 1) { X = 12, Y = 86 };
            Add(_queued);
            _failed = new Label(string.Empty, true, 0xFFFF, W - 24, 1) { X = 12, Y = 176 };
            Add(_failed);
            _status = new Label(string.Empty, true, 0x0386, W - 24, 1) { X = 12, Y = 280 };
            Add(_status);

            Add(new NiceButton(12, 330, 180, 28, ButtonAction.Activate, "Bake visible", 0)
            {
                ButtonParameter = (int)Buttons.BakeVisible,
                IsSelectable = false,
                // PORT DEVIATION (GUO): the generator is a Python tool; a browser
                // cannot run it, so the button would only queue jobs that fail.
                IsEnabled = NormalWorker.Available,
            });
            Add(new NiceButton(200, 330, 180, 28, ButtonAction.Activate, "Retry failed", 0)
            {
                ButtonParameter = (int)Buttons.RetryFailed,
                IsSelectable = false,
            });
            Add(new NiceButton(388, 330, 100, 28, ButtonAction.Activate, "Refresh", 0)
            {
                ButtonParameter = (int)Buttons.Refresh,
                IsSelectable = false,
            });
            Add(new NiceButton(496, 330, 92, 28, ButtonAction.Activate, "Close", 0)
            {
                ButtonParameter = (int)Buttons.Close,
                IsSelectable = false,
            });

            Add(new NiceButton(12, 370, 180, 28, ButtonAction.Activate, "Clear cache", 0)
            {
                ButtonParameter = (int)Buttons.ClearCache,
                IsSelectable = false,
            });
            _overlayButton = new NiceButton(200, 370, 180, 28, ButtonAction.Activate, "Overlay: off", 0)
            {
                ButtonParameter = (int)Buttons.Overlay,
                IsSelectable = false,
            };
            Add(_overlayButton);

            NormalOverlay.Track = true;
            GumpPresentation.Clamp(this);
            Refresh();
        }

        public override void Update()
        {
            base.Update();
            if (IsDisposed)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (now < _nextRefreshUtc)
            {
                return;
            }

            _nextRefreshUtc = now.AddSeconds(1);
            Refresh();
        }

        private void Refresh()
        {
            int cached = NormalWorker.CachedCount();
            int pending = NormalWorker.PendingCount;
            int done = NormalWorker.CompletedCount;
            int failed = NormalWorker.FailedCount;
            int accepted = NormalWorker.AcceptedCount;
            Profile profile = ProfileManager.CurrentProfile;
            bool maps = profile?.SpeedModeNormalMaps == true;

            // Overlay set: the loader's baked statics (no disk walk per frame).
            var bakedIds = new List<int>();
            try
            {
                foreach (int id in Client.Game.UO.FileManager.Arts.NormalStaticIds)
                {
                    bakedIds.Add(id);
                }
            }
            catch
            {
            }

            NormalOverlay.SetBaked(bakedIds);
            int pages = 0;
            try
            {
                pages = Client.Game.UO.Arts.NormalAtlasPageCount;
            }
            catch
            {
            }

            _counts.Text =
                $"cached {cached} | pending {pending} | accepted {accepted} | done {done} | failed {failed}";
            _state.Text =
                $"normal maps {(maps ? "ON" : "off")} | normal atlas {pages} page(s) | "
                + $"baked statics {NormalOverlay.BakedCount} | overlay {(NormalOverlay.Enabled ? "on" : "off")}";
            _overlayButton.TextLabel.Text = NormalOverlay.Enabled ? "Overlay: on" : "Overlay: off";

            var queued = NormalWorker.PendingJobs();
            _queued.Text = BuildQueued(queued);
            var failedJobs = NormalWorker.FailedJobs();
            _failed.Text = BuildFailed(failedJobs);

            _status.Text = !NormalWorker.Available
                ? "No normal generator in a browser: the canvas shader derives relief (Options > Lighting, Canvas art normals)."
                : NormalOverlay.Enabled
                    ? $"green = baked normal; drawn {NormalOverlay.DrawnLastFrame} static(s) last frame."
                    : "Overlay off. Bake visible asks for the statics drawn last frame.";

            // Change-only overlay trace, once per state/count change.
            if (NormalOverlay.Enabled)
            {
                int drawn = NormalOverlay.DrawnLastFrame;
                if (!_overlayWasOn || drawn != _overlayDrawn)
                {
                    _overlayWasOn = true;
                    _overlayDrawn = drawn;
                    Godot.GD.Print($"[normals] overlay=on drawn={drawn}");
                }
            }
            else if (_overlayWasOn)
            {
                _overlayWasOn = false;
                _overlayDrawn = -1;
                Godot.GD.Print("[normals] overlay=off");
            }
        }

        private static string BuildQueued(List<(bool IsLand, ushort Graphic)> queued)
        {
            if (queued.Count == 0)
            {
                return "Queued: (none)";
            }

            var text = new System.Text.StringBuilder("Queued: ");
            int shown = Math.Min(queued.Count, QueuedShown);
            for (int i = 0; i < shown; i++)
            {
                if (i > 0)
                {
                    text.Append(", ");
                }

                text.Append(queued[i].IsLand ? "L" : "S")
                    .Append("0x")
                    .Append(queued[i].Graphic.ToString("X4"));
            }

            if (queued.Count > shown)
            {
                text.Append(" (+").Append(queued.Count - shown).Append(" more)");
            }

            return text.ToString();
        }

        private static string BuildFailed(List<(bool IsLand, ushort Graphic, string Reason)> failed)
        {
            if (failed.Count == 0)
            {
                return "Failed: (none)";
            }

            var text = new System.Text.StringBuilder("Failed: ");
            int shown = Math.Min(failed.Count, FailedShown);
            for (int i = 0; i < shown; i++)
            {
                if (i > 0)
                {
                    text.Append("; ");
                }

                text.Append(failed[i].IsLand ? "L" : "S")
                    .Append("0x")
                    .Append(failed[i].Graphic.ToString("X4"))
                    .Append(" ")
                    .Append(failed[i].Reason);
            }

            if (failed.Count > shown)
            {
                text.Append(" (+").Append(failed.Count - shown).Append(" more)");
            }

            return text.ToString();
        }

        public override void OnButtonClick(int buttonID)
        {
            switch ((Buttons)buttonID)
            {
                case Buttons.BakeVisible:
                    BakeVisible();
                    break;
                case Buttons.RetryFailed:
                    RetryFailed();
                    break;
                case Buttons.Refresh:
                    Refresh();
                    break;
                case Buttons.ClearCache:
                    ClearCache();
                    break;
                case Buttons.Overlay:
                    ToggleOverlay();
                    break;
                case Buttons.Close:
                    Dispose();
                    break;
            }
        }

        private void BakeVisible()
        {
            var arts = Client.Game.UO.Arts;
            int enqueued = 0;
            int drawn = 0;
            foreach (ushort graphic in NormalOverlay.LastDrawnGraphics)
            {
                drawn++;
                if (arts.NormalBaked(graphic))
                {
                    continue;
                }

                try
                {
                    if (arts.EnsureNormalFor(graphic))
                    {
                        enqueued++;
                    }
                }
                catch
                {
                }
            }

            Godot.GD.Print($"[normals] bake visible enqueued={enqueued}");
            GameActions.Print(World,
                $"Normals: bake visible enqueued {enqueued} of {drawn} drawn static(s).");
            Refresh();
        }

        private void RetryFailed()
        {
            int retried = NormalWorker.RetryFailed();
            Godot.GD.Print($"[normals] retry failed requeued={retried}");
            GameActions.Print(World, $"Normals: retry failed requeued {retried} job(s).");
            Refresh();
        }

        private void ClearCache()
        {
            // Only the statics this gump lists (queued + failed); never a
            // blanket delete of the Normals folder.
            var listed = new List<ushort>();
            var seen = new HashSet<ushort>();
            foreach (var job in NormalWorker.PendingJobs())
            {
                if (!job.IsLand && seen.Add(job.Graphic))
                {
                    listed.Add(job.Graphic);
                }
            }

            foreach (var job in NormalWorker.FailedJobs())
            {
                if (!job.IsLand && seen.Add(job.Graphic))
                {
                    listed.Add(job.Graphic);
                }
            }

            int removed = NormalWorker.ClearCached(listed);
            var arts = Client.Game.UO.Arts;
            foreach (ushort graphic in listed)
            {
                try
                {
                    arts.ForgetNormalQueued(graphic);
                    arts.RefreshNormal(false, graphic);
                }
                catch
                {
                }
            }

            try
            {
                // The loader's normal index must drop the deleted paths, or a
                // re-request sees the stale entry and skips the bake.
                Client.Game.UO.FileManager.Arts.RescanOverrides();
            }
            catch
            {
            }

            GameActions.Print(World,
                $"Normals: cleared {removed} cached PNG(s) for {listed.Count} listed static(s); "
                + "they re-bake on the next request.");
            Godot.GD.Print($"[normals] clear cache removed={removed} listed={listed.Count}");
            Refresh();
        }

        private void ToggleOverlay()
        {
            NormalOverlay.Enabled = !NormalOverlay.Enabled;
            NormalOverlay.Track = true;
            GameActions.Print(World, NormalOverlay.Enabled
                ? "Normals overlay on: baked statics tinted green."
                : "Normals overlay off.");
            Refresh();
        }

        public override void Dispose()
        {
            // A debug tint must not outlive its gump.
            NormalOverlay.Track = false;
            NormalOverlay.Enabled = false;
            base.Dispose();
        }
    }
}
