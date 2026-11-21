// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using GUO.Game.GameObjects;
using GUO.Game.UI.Controls;
using GUO.Game.Managers;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): shard admin commands in the popup menu. Everything
    /// here is a plain "[command" said in chat, which the shard's command system
    /// intercepts; the client never needs to know the shard's command table.
    /// </summary>
    internal static class AdminMenu
    {
        public static void Show(World world, uint serial)
        {
            Entity entity = world.Get(serial);
            if (entity == null)
            {
                return;
            }

            var root = new List<ContextMenuItemEntry>();

            // --- Inspect --------------------------------------------------
            var inspect = new ContextMenuItemEntry("Inspect");
            inspect.Add(new ContextMenuItemEntry("Props", () => Run($"[props {serial:X8}")));
            inspect.Add(new ContextMenuItemEntry("Get", () => Run($"[get {serial:X8}")));
            inspect.Add(new ContextMenuItemEntry("Where", () => Run("[where")));
            inspect.Add(new ContextMenuItemEntry("Who", () => Run("[who")));
            inspect.Add(new ContextMenuItemEntry("Time", () => Run("[time")));
            root.Add(inspect);

            // --- Modify ---------------------------------------------------
            var modify = new ContextMenuItemEntry("Modify");
            modify.Add(new ContextMenuItemEntry("Set property...", () => Prompt(world,
                "Property and value (e.g. Name Bob)", value => Run($"[set {serial:X8} {value}"))));
            modify.Add(new ContextMenuItemEntry("Hue...", () => Prompt(world,
                "Hue", value => Run($"[hue {serial:X8} {value}"))));
            if (entity is Item)
            {
                modify.Add(new ContextMenuItemEntry("Amount...", () => Prompt(world,
                    "Amount", value => Run($"[amount {serial:X8} {value}"))));
            }
            modify.Add(new ContextMenuItemEntry("Move to me", () => Run($"[move {serial:X8}")));
            modify.Add(new ContextMenuItemEntry("Clone here", () => Run($"[add {entity.Graphic}")));
            modify.Add(new ContextMenuItemEntry("Delete...", () => Prompt(world,
                $"Type DELETE to remove {entity.Name}", value =>
                {
                    if (string.Equals(value.Trim(), "DELETE", StringComparison.OrdinalIgnoreCase))
                    {
                        Run($"[delete {serial:X8}");
                    }
                })));
            root.Add(modify);

            // --- Character ------------------------------------------------
            if (entity is Mobile)
            {
                var character = new ContextMenuItemEntry("Character");
                character.Add(new ContextMenuItemEntry("Heal", () => Run($"[heal {serial:X8}")));
                character.Add(new ContextMenuItemEntry("Resurrect", () => Run($"[res {serial:X8}")));
                character.Add(new ContextMenuItemEntry("Mana", () => Run($"[mana {serial:X8}")));
                character.Add(new ContextMenuItemEntry("Stam", () => Run($"[stam {serial:X8}")));
                character.Add(new ContextMenuItemEntry("Invulnerable", () => Run($"[invul {serial:X8}")));
                character.Add(new ContextMenuItemEntry("Hidden", () => Run($"[hide {serial:X8}")));
                character.Add(new ContextMenuItemEntry("Freeze", () => Run($"[freeze {serial:X8}")));
                character.Add(new ContextMenuItemEntry("Mute", () => Run($"[mute {serial:X8}")));
                root.Add(character);

                var punish = new ContextMenuItemEntry("Punish");
                punish.Add(new ContextMenuItemEntry("Jail", () => Run($"[jail {serial:X8}")));
                punish.Add(new ContextMenuItemEntry("Kick", () => Run($"[kick {serial:X8}")));
                punish.Add(new ContextMenuItemEntry("Ban", () => Run($"[ban {serial:X8}")));
                root.Add(punish);
            }

            // --- World ----------------------------------------------------
            var shard = new ContextMenuItemEntry("World");
            shard.Add(new ContextMenuItemEntry("Save", () => Run("[save")));
            shard.Add(new ContextMenuItemEntry("Broadcast...", () => Prompt(world,
                "Message", value => Run($"[broadcast {value}"))));
            shard.Add(new ContextMenuItemEntry("Add by ID...", () => Prompt(world,
                "Graphic id (decimal or 0x hex)", value => Run($"[add {value}"))));
            shard.Add(new ContextMenuItemEntry("Open command help", () => Run("[help")));
            root.Add(shard);

            // --- Free text ------------------------------------------------
            root.Add(new ContextMenuItemEntry("Type command...", () => Prompt(world,
                "Command without the leading [", value => Run("[" + value.TrimStart('[')))));

            UIManager.ShowContextMenu(new ContextMenuShowMenu(world, root));
        }

        private static void Run(string command)
        {
            GameActions.Say(command);
        }

        private static void Prompt(World world, string message, Action<string> action)
        {
            var dialog = new EntryDialog(world, 300, 120, message, action)
            {
                CanCloseWithRightClick = true
            };
            UIManager.Add(dialog);
        }
    }
}
