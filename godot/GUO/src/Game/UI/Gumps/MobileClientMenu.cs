// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using GUO.Game.GameObjects;
using GUO.Game.Managers;
using GUO.Game.UI.Controls;
using GUO.IO.Audio;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): the client half of the mobile/item popup menu.
    /// Everything here is local: clipboard, inspector, voice casting, journal,
    /// ignore list and direct actions. Nothing is sent as a shard menu choice.
    /// </summary>
    internal static class MobileClientMenu
    {
        public static void Show(World world, uint serial)
        {
            Entity entity = world.Get(serial);

            if (entity == null)
            {
                return;
            }

            var root = new List<ContextMenuItemEntry>();

            // --- Info -----------------------------------------------------
            var info = new ContextMenuItemEntry("Info");
            info.Add(new ContextMenuItemEntry("Copy serial", () => Copy(serial.ToString("X8"))));
            info.Add(new ContextMenuItemEntry("Copy name", () => Copy(entity.Name ?? "")));
            info.Add(new ContextMenuItemEntry("Copy graphic / hue / Z",
                () => Copy($"0x{entity.Graphic:X4} hue 0x{entity.Hue:X4} z {entity.Z}")));
            if (entity is Item itemAmount)
            {
                info.Add(new ContextMenuItemEntry("Copy amount", () => Copy(itemAmount.Amount.ToString())));
            }
            info.Add(new ContextMenuItemEntry("Copy coordinates",
                () => Copy($"{entity.X}, {entity.Y}, {entity.Z}")));
            info.Add(new ContextMenuItemEntry("Copy properties", () => Copy(
                $"{entity.Name} graphic 0x{entity.Graphic:X4} hue 0x{entity.Hue:X4} "
                + $"x {entity.X} y {entity.Y} z {entity.Z}"
                + (entity is Item item ? $" amount {item.Amount}" : ""))));
            info.Add(new ContextMenuItemEntry("Distance", () =>
            {
                Entity player = world.Player;
                int distance = player == null ? 0 : Math.Max(Math.Abs(entity.X - player.X), Math.Abs(entity.Y - player.Y));
                GameActions.Print(world, $"{entity.Name}: {distance} tile(s) away");
            }));
            info.Add(new ContextMenuItemEntry("Inspect", () => UIManager.Add(new InspectorGump(world, entity))));
            root.Add(info);

            // --- Voice (mobiles only) ------------------------------------
            if (entity is Mobile mobile)
            {
                var voice = new ContextMenuItemEntry("Voice");

                var assign = new ContextMenuItemEntry("Assign");
                List<string> enrolled = VoiceManager.EnrolledVoices();
                if (enrolled.Count == 0)
                {
                    assign.Add(new ContextMenuItemEntry("(no enrolled voices)"));
                }
                foreach (string name in enrolled)
                {
                    string chosen = name;
                    assign.Add(new ContextMenuItemEntry(name, () =>
                    {
                        if (VoiceManager.AssignVoice(serial, chosen))
                        {
                            GameActions.Print(world, $"Voice: {entity.Name} -> '{chosen}'");
                        }
                    }));
                }
                voice.Add(assign);

                voice.Add(new ContextMenuItemEntry("Design now", () =>
                {
                    string kind = VoiceManager.SexKind(mobile.Graphic);
                    VoiceManager.DesignVoice((int)serial, mobile.Name, mobile.Graphic,
                        kind.Length > 0 ? kind : "mobile");
                    GameActions.Print(world, $"Voice: designing for {mobile.Name}...");
                }));

                voice.Add(new ContextMenuItemEntry("Test", () =>
                {
                    string resolved = VoiceManager.ResolveRule(serial, mobile.Name, mobile.Graphic, skipBodyRules: true)
                                      ?? VoiceManager.DefaultVoice();
                    if (string.IsNullOrWhiteSpace(resolved))
                    {
                        GameActions.Print(world, "Voice: no voice assigned.");
                        return;
                    }

                    VoiceManager.Speak("Greetings, traveler.", 0, resolved,
                        VoiceManager.StableSeed(serial), mobile.Name, 0f, serial);
                }));

                bool muted = VoiceManager.IsMuted(serial);
                voice.Add(new ContextMenuItemEntry(muted ? "Unmute this mobile" : "Mute this mobile", () =>
                {
                    VoiceManager.Mute(serial, !VoiceManager.IsMuted(serial));
                    GameActions.Print(world, $"Voice: {entity.Name} {(VoiceManager.IsMuted(serial) ? "muted" : "unmuted")}.");
                }));

                var volume = new ContextMenuItemEntry("Volume");
                foreach (int percent in new[] { 0, 50, 100, 150, 200 })
                {
                    int chosen = percent;
                    volume.Add(new ContextMenuItemEntry($"{percent}%",
                        () => VoiceManager.SetMobileVolume(serial, chosen),
                        true, VoiceManager.MobileVolume(serial) == percent));
                }
                voice.Add(volume);

                root.Add(voice);
            }

            // --- Map ------------------------------------------------------
            var map = new ContextMenuItemEntry("Map");
            map.Add(new ContextMenuItemEntry("Copy coordinates",
                () => Copy($"{entity.X}, {entity.Y}, {entity.Z}")));
            map.Add(new ContextMenuItemEntry("Mark on world map", () =>
            {
                WorldMapGump.AddUserMarker(world, entity.X, entity.Y, entity.Name ?? "Marker");
                UIManager.GetGump<WorldMapGump>()?.Dispose();
                UIManager.Add(new WorldMapGump(world));
                GameActions.Print(world, $"Marked {entity.Name} at {entity.X},{entity.Y} on the world map.");
            }));
            root.Add(map);

            // --- Journal --------------------------------------------------
            var journal = new ContextMenuItemEntry("Journal");
            journal.Add(new ContextMenuItemEntry("History...", () =>
                UIManager.Add(new MobileHistoryGump(world, serial, entity.Name ?? "mobile"))));
            journal.Add(new ContextMenuItemEntry("Copy last lines", () =>
                Copy(string.Join(Environment.NewLine, world.MessageManager.GetRecentSpeech(serial)))));
            root.Add(journal);

            // --- Social ---------------------------------------------------
            var social = new ContextMenuItemEntry("Social");
            if (entity is Mobile)
            {
                social.Add(new ContextMenuItemEntry("Whisper...", () =>
                {
                    string name = entity.Name ?? "";
                    UIManager.SystemChat?.TextBoxControl?.SetText($";{name} ");
                }));
                social.Add(new ContextMenuItemEntry("Ignore", () =>
                {
                    world.IgnoreManager.AddIgnoredTarget(entity);
                    world.IgnoreManager.SaveIgnoreList();
                    GameActions.Print(world, $"{entity.Name} ignored.");
                }));
                social.Add(new ContextMenuItemEntry("Unignore", () =>
                {
                    world.IgnoreManager.RemoveIgnoredTarget(entity.Name ?? "");
                    world.IgnoreManager.SaveIgnoreList();
                    GameActions.Print(world, $"{entity.Name} unignored.");
                }));
            }
            root.Add(social);

            // --- Actions --------------------------------------------------
            var actions = new ContextMenuItemEntry("Actions");
            if (entity is Mobile mob)
            {
                if (serial != world.Player?.Serial)
                {
                    actions.Add(new ContextMenuItemEntry("Open paperdoll",
                        () => GameActions.OpenPaperdoll(world, serial)));
                    actions.Add(new ContextMenuItemEntry("Attack", () => GameActions.Attack(world, serial)));
                }

                actions.Add(new ContextMenuItemEntry("Set last target", () =>
                {
                    world.TargetManager.LastTargetInfo.SetEntity(serial);
                    GameActions.Print(world, $"Last target: {entity.Name}");
                }));
                actions.Add(new ContextMenuItemEntry("Set last attack", () =>
                {
                    world.TargetManager.LastAttack = serial;
                    GameActions.Print(world, $"Last attack: {entity.Name}");
                }));
                actions.Add(new ContextMenuItemEntry("Follow", () =>
                {
                    Client.Game.GetScene<GUO.Game.Scenes.GameScene>()?.Follow(entity);
                    GameActions.Print(world, $"Following {entity.Name}. Alt+click another mobile to change.");
                }));

                var pets = new ContextMenuItemEntry("Pet commands");
                foreach (string command in new[] { "all follow me", "all stay", "all guard me", "all stop", "all kill" })
                {
                    string words = command;
                    pets.Add(new ContextMenuItemEntry(command, () => GameActions.Say(words)));
                }
                actions.Add(pets);
            }
            else
            {
                actions.Add(new ContextMenuItemEntry("Use / open", () => GameActions.DoubleClick(world, serial)));
                actions.Add(new ContextMenuItemEntry("Move to backpack", () =>
                {
                    ushort amount = entity is Item item ? item.Amount : (ushort)1;
                    GameActions.GrabItem(world, serial, amount);
                }));
            }

            if (actions.Items.Count > 0)
            {
                root.Add(actions);
            }

            // PORT DEVIATION (GUO): capture the viewport and hand over the path.
            root.Add(new ContextMenuItemEntry("Screenshot", () => Screenshot(world)));

            UIManager.ShowContextMenu(new ContextMenuShowMenu(world, root));
        }

        private static void Copy(string text)
        {
            try
            {
                Godot.DisplayServer.ClipboardSet(text ?? "");
            }
            catch
            {
            }
        }

        // PORT DEVIATION (GUO): save the current viewport and copy its path.
        private static void Screenshot(World world)
        {
            try
            {
                if (Godot.DisplayServer.GetName() == "headless")
                {
                    return;
                }

                var tree = Godot.Engine.GetMainLoop() as Godot.SceneTree;
                Godot.Image image = tree?.Root?.GetTexture()?.GetImage();
                if (image == null)
                {
                    GameActions.Print(world, "Screenshot: no viewport image.");
                    return;
                }

                string dir = System.IO.Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
                    "GUO", "screenshots");
                System.IO.Directory.CreateDirectory(dir);
                string path = System.IO.Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");
                image.SavePng(path);
                image.Dispose();
                Godot.DisplayServer.ClipboardSet(path);
                GameActions.Print(world, $"Screenshot saved and path copied: {path}");
            }
            catch (Exception e)
            {
                GameActions.Print(world, $"Screenshot failed: {e.Message}");
            }
        }
    }
}
