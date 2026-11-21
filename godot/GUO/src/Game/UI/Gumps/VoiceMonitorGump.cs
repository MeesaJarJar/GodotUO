// SPDX-License-Identifier: BSD-2-Clause

using GUO.Configuration;
using GUO.Game.Managers;
using GUO.Game.UI.Controls;
using GUO.IO.Audio;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// Live voice monitor: what is being spoken right now, in which voice,
    /// from how far, at what volume, and whether it came from the audio cache
    /// or a fresh synthesis. Opened with the "-voices" client command.
    /// </summary>
    internal sealed class VoiceMonitorGump : Gump
    {
        private const int W = 560;
        private const int H = 380;
        private const int ROWS = 10;

        private readonly Label[] _rows = new Label[ROWS];
        private readonly Label _status;
        private readonly Label _queue;
        private ulong _nextRefresh;

        public VoiceMonitorGump(World world)
            : base(world, 240, 120)
        {
            CanMove = true;
            CanCloseWithRightClick = true;

            Add(new AlphaBlendControl(0.85f)
            {
                Width = W, Height = H, AcceptMouseInput = true, CanMove = true
            });

            Add(new Label("Voice monitor", true, 0x0481) { X = 12, Y = 8 });
            Add(new NiceButton(W - 30, 6, 22, 20, ButtonAction.Activate, "X")
            {
                ButtonParameter = 0,
                IsSelectable = false
            });

            _status = new Label("", true, 0x0386, W - 24, 1) { X = 12, Y = 32 };
            Add(_status);
            _queue = new Label("", true, 0x0386, W - 24, 1) { X = 12, Y = 50 };
            Add(_queue);

            int y = 74;
            Add(new Label("time | speaker | voice | distance, volume | source | line", true, 0x0481, W - 24, 1)
            {
                X = 12, Y = y
            });
            y += 18;
            for (int i = 0; i < ROWS; i++)
            {
                _rows[i] = new Label("", true, 0x0021, W - 24, 1) { X = 12, Y = y };
                Add(_rows[i]);
                y += 22;
            }

            Width = W;
            Height = H;
            SetInScreen();
            Refresh(force: true);
        }

        public override void Update()
        {
            base.Update();
            if (IsDisposed)
            {
                return;
            }

            Refresh(force: false);
        }

        private void Refresh(bool force)
        {
            ulong now = Godot.Time.GetTicksMsec();
            if (!force && now < _nextRefresh)
            {
                return;
            }

            _nextRefresh = now + 250;

            var profile = ProfileManager.CurrentProfile;
            float volume = profile?.VoiceVolume ?? 100;
            (int self, int npc, int design) = VoiceManager.Pending();
            _status.Text = $"Status: {VoiceManager.Status}";
            _queue.Text = $"Queue: own {self}, npc {npc}, design {design} | volume {volume:0}% | "
                          + $"cache {VoiceManager.Recent().Length} recent";

            VoiceManager.VoiceEvent[] events = VoiceManager.Recent();
            int at = events.Length - 1;
            for (int i = 0; i < ROWS; i++, at--)
            {
                if (at < 0)
                {
                    _rows[i].Text = "";
                    continue;
                }

                VoiceManager.VoiceEvent e = events[at];
                string text = e.Text.Length > 34 ? e.Text[..34] + "..." : e.Text;
                _rows[i].Text =
                    $"{e.AtUtc.ToLocalTime():HH:mm:ss} | {Cut(e.Speaker, 16)} | {Cut(e.Voice, 16)} | "
                    + $"{e.Distance}t {e.Volume * 100f:0}% | {(e.Cached ? "cache" : "gen")} | \"{text}\"";
            }
        }

        private static string Cut(string value, int max) =>
            string.IsNullOrEmpty(value) ? "-" : value.Length <= max ? value : value[..max];

        public override void OnButtonClick(int buttonID) => Dispose();
    }
}
