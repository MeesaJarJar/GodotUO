// SPDX-License-Identifier: BSD-2-Clause

using GUO.Game.Data;
using GUO.Game.GameObjects;
using GUO.Game.Managers;
using GUO.Game.UI.Controls;
using GUO.Input;
using GUO.Assets;
using GUO.Utility;
using GUO.Compat;
namespace GUO.Game.UI.Gumps
{
    internal class PopupMenuGump : Gump
    {
        private ushort _selectedItem;
        private readonly PopupMenuData _data;
        // PORT DEVIATION (GUO): client-side entries (0 = shard entry).
        private int _clientAction;
        private MobileHistoryGump _history;

        public PopupMenuGump(World world, PopupMenuData data) : base(world, 0, 0)
        {
            CanMove = false;
            CanCloseWithRightClick = true;
            _data = data;

            ResizePic pic = new ResizePic(0x0A3C)
            {
                Alpha = 0.75f
            };

            Add(pic);
            int offsetY = 10;
            bool arrowAdded = false;
            int width = 0, height = 20;

            for (int i = 0; i < data.Items.Length; i++)
            {
                ref PopupMenuItem item = ref data.Items[i];

                string text = Client.Game.UO.FileManager.Clilocs.GetString(item.Cliloc);

                ushort hue = item.Hue;

                if (item.ReplacedHue != 0)
                {
                    uint h = (HuesHelper.Color16To32(item.ReplacedHue) << 8) | 0xFF;

                    Client.Game.UO.FileManager.Fonts.SetUseHTML(true, h);
                }

                Label label = new Label(text, true, hue, font: 1)
                {
                    X = 10,
                    Y = offsetY
                };

                Client.Game.UO.FileManager.Fonts.SetUseHTML(false);

                HitBox box = new HitBox(10, offsetY, label.Width, label.Height)
                {
                    Tag = item.Index
                };

                box.MouseEnter += (sender, e) =>
                {
                    _selectedItem = (ushort)(sender as HitBox).Tag;
                };

                Add(box);
                Add(label);

                if ((item.Flags & 0x02) != 0 && !arrowAdded)
                {
                    arrowAdded = true;

                    // TODO: wat?
                    Add
                    (
                        new Button(0, 0x15E6, 0x15E2, 0x15E2)
                        {
                            X = 20,
                            Y = offsetY
                        }
                    );

                    height += 20;
                }

                offsetY += label.Height;

                if (!arrowAdded)
                {
                    height += label.Height;

                    if (width < label.Width)
                    {
                        width = label.Width;
                    }
                }
            }

            width += 20;

            // PORT DEVIATION (GUO): our own entries after the shard's menu.
            {
                Label historyLabel = new Label("History", true, 0x0481, font: 1)
                {
                    X = 10,
                    Y = offsetY
                };
                HitBox historyBox = new HitBox(10, offsetY, historyLabel.Width, historyLabel.Height)
                {
                    Tag = -1
                };
                historyBox.MouseEnter += (_, _) =>
                {
                    _clientAction = 1;
                    ShowHistory();
                };
                historyBox.MouseExit += (_, _) =>
                {
                    _clientAction = 0;
                    HideHistory();
                };
                Add(historyBox);
                Add(historyLabel);
                offsetY += historyLabel.Height;
                height += historyLabel.Height;

                if (width < historyLabel.Width + 20)
                {
                    width = historyLabel.Width + 20;
                }
            }

            // PORT DEVIATION (GUO): the client submenu entry.
            {
                Label clientLabel = new Label("Client...", true, 0x0481, font: 1)
                {
                    X = 10,
                    Y = offsetY
                };
                HitBox clientBox = new HitBox(10, offsetY, clientLabel.Width, clientLabel.Height)
                {
                    Tag = -2
                };
                clientBox.MouseEnter += (_, _) => _clientAction = 2;
                clientBox.MouseExit += (_, _) => _clientAction = 0;
                Add(clientBox);
                Add(clientLabel);
                offsetY += clientLabel.Height;
                height += clientLabel.Height;

                if (width < clientLabel.Width + 20)
                {
                    width = clientLabel.Width + 20;
                }
            }

            // PORT DEVIATION (GUO): shard admin commands.
            {
                Label adminLabel = new Label("Admin...", true, 0x0021, font: 1)
                {
                    X = 10,
                    Y = offsetY
                };
                HitBox adminBox = new HitBox(10, offsetY, adminLabel.Width, adminLabel.Height)
                {
                    Tag = -3
                };
                adminBox.MouseEnter += (_, _) => _clientAction = 3;
                adminBox.MouseExit += (_, _) => _clientAction = 0;
                Add(adminBox);
                Add(adminLabel);
                offsetY += adminLabel.Height;
                height += adminLabel.Height;

                if (width < adminLabel.Width + 20)
                {
                    width = adminLabel.Width + 20;
                }
            }

            if (height <= 10 || width <= 20)
            {
                Dispose();
            }
            else
            {
                pic.Width = width;
                pic.Height = height;

                foreach (HitBox box in FindControls<HitBox>())
                {
                    box.Width = width - 20;
                }
            }
        }

        private void ShowHistory()
        {
            HideHistory();
            Mobile mob = World.Mobiles.Get(_data.Serial);
            _history = new MobileHistoryGump(World, _data.Serial, mob?.Name ?? "mobile");
            UIManager.Add(_history);
        }

        private void HideHistory()
        {
            if (_history != null && !_history.IsDisposed)
            {
                _history.Dispose();
            }

            _history = null;
        }

        public override void Dispose()
        {
            HideHistory();
            base.Dispose();
        }

        protected override void OnMouseUp(int x, int y, MouseButtonType button)
        {
            if (button == MouseButtonType.Left)
            {
                if (_clientAction == 2)
                {
                    uint serial = _data.Serial;
                    Dispose();
                    MobileClientMenu.Show(World, serial);
                    return;
                }

                if (_clientAction == 3)
                {
                    uint serial = _data.Serial;
                    Dispose();
                    AdminMenu.Show(World, serial);
                    return;
                }

                if (_clientAction == 0)
                {
                    GameActions.ResponsePopupMenu(_data.Serial, _selectedItem);
                }

                Dispose();
            }
        }
    }
}