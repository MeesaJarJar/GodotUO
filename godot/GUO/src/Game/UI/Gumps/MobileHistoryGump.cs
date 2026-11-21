// SPDX-License-Identifier: BSD-2-Clause

using System;
using GUO.Compat;
using GUO.Game.UI.Controls;
using GUO.Input;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): what a mobile has said lately. Opened by hovering
    /// the popup menu's History entry, placed beside the pointer on the side
    /// with room. It never accepts the mouse, so the menu keeps the hover.
    /// </summary>
    internal sealed class MobileHistoryGump : Gump
    {
        public MobileHistoryGump(World world, uint serial, string name)
            : base(world, 0, 0)
        {
            CanMove = false;
            CanCloseWithRightClick = false;
            AcceptMouseInput = false;

            string[] lines = world.MessageManager.GetRecentSpeech(serial);
            const int width = 340;
            const int lineHeight = 18;
            int height = 34 + Math.Max(1, lines.Length) * lineHeight;

            Add(new AlphaBlendControl(0.85f)
            {
                Width = width, Height = height, AcceptMouseInput = false, CanMove = false
            });
            Add(new Label($"History: {name}", true, 0x0481) { X = 10, Y = 8 });

            int y = 30;
            if (lines.Length == 0)
            {
                Add(new Label("(nothing heard yet)", true, 0x0386, width - 20, 1) { X = 10, Y = y });
            }

            foreach (string line in lines)
            {
                string text = line.Length > 56 ? line[..56] + "..." : line;
                Add(new Label(text, true, 0x0021, width - 20, 1) { X = 10, Y = y });
                y += lineHeight;
            }

            Width = width;
            Height = height;

            Point mouse = Mouse.Position;
            int screenWidth = 1280;
            try
            {
                screenWidth = (int)Client.Game.Scene.Camera.Bounds.Width;
            }
            catch
            {
            }

            X = mouse.X + 24 + width > screenWidth ? mouse.X - width - 24 : mouse.X + 24;
            Y = mouse.Y;
            SetInScreen();
        }
    }
}
