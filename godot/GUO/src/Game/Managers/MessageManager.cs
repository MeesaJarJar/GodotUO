// SPDX-License-Identifier: BSD-2-Clause

using GUO.Assets;
using GUO.Configuration;
using GUO.Game.Data;
using GUO.Game.GameObjects;
using GUO.Game.UI.Controls;
using GUO.Game.UI.Gumps;
using GUO.Network;
using GUO.Utility;
using System;
using System.Collections.Generic;

namespace GUO.Game.Managers
{
    //enum MessageFont : byte
    //{
    //    INVALID = 0xFF,
    //    Bold = 0,
    //    Shadow = 1,
    //    BoldShadow = 2,
    //    Normal = 3,
    //    Gothic = 4,
    //    Italic = 5,
    //    SmallDark = 6,
    //    Colorful = 7,
    //    Rune = 8,
    //    SmallLight = 9
    //}

    internal enum AffixType : byte
    {
        Append = 0x00,
        Prepend = 0x01,
        System = 0x02,
        None = 0xFF
    }


    internal sealed class MessageManager
    {
        private readonly World _world;

        // PORT DEVIATION (GUO): the last lines a mobile said, for the popup
        // menu's History view. Bounded per mobile and by mobile count.
        private const int HistoryPerMobile = 24;
        private readonly Dictionary<uint, Queue<string>> _recentSpeech = new();

        public string[] GetRecentSpeech(uint serial)
        {
            lock (_recentSpeech)
            {
                return _recentSpeech.TryGetValue(serial, out Queue<string> lines) ? lines.ToArray() : Array.Empty<string>();
            }
        }

        private void RecordSpeech(uint serial, string line)
        {
            if (serial == 0 || string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            lock (_recentSpeech)
            {
                if (!_recentSpeech.TryGetValue(serial, out Queue<string> lines))
                {
                    if (_recentSpeech.Count >= 512)
                    {
                        return;
                    }

                    lines = new Queue<string>();
                    _recentSpeech[serial] = lines;
                }

                lines.Enqueue(line);
                while (lines.Count > HistoryPerMobile)
                {
                    lines.Dequeue();
                }
            }
        }

        public event EventHandler<PromptData> ServerPromptChanged;

        public MessageManager(World world) => _world = world;


        private PromptData _promptData;

        public PromptData PromptData
        {
            get => _promptData;
            set
            {
                _promptData = value;
                ServerPromptChanged?.Invoke(this, value);
            }
        }

        public event EventHandler<MessageEventArgs> MessageReceived;

        public event EventHandler<MessageEventArgs> LocalizedMessageReceived;

        public void CancelServerPrompt()
        {
            SendServerPromptResponse(string.Empty);
        }

        public void SendServerPromptResponse(string text)
        {
            if (PromptData.Prompt == ConsolePrompt.ASCII)
            {
                NetClient.Socket.Send_ASCIIPromptResponse(_world, text, text.Length < 1);
            }
            else if (PromptData.Prompt == ConsolePrompt.Unicode)
            {
                NetClient.Socket.Send_UnicodePromptResponse(_world, text, Settings.GlobalSettings.Language, text.Length < 1);
            }

            PromptData = default;
        }

        public void HandleMessage
        (
            Entity parent,
            string text,
            string name,
            ushort hue,
            MessageType type,
            byte font,
            TextType textType,
            bool unicode = false,
            string lang = null,
            bool translationEligible = false // // PORT DEVIATION (GUO): passed through to MessageEventArgs
        )
        {
            // PORT DEVIATION (GUO): the quiet perf fixture (--perf-quiet,
            // GUO.Host.PerfFixture) drops every message for its captures.
            if (string.IsNullOrEmpty(text) || GUO.Host.PerfFixture.Quiet)
            {
                return;
            }

            Profile currentProfile = ProfileManager.CurrentProfile;
            // PORT DEVIATION (GUO): the incantation a Spell message carries, so
            // the voice layer speaks the words rather than a formatted line.
            string spellWords = null;

            if (currentProfile != null && currentProfile.OverrideAllFonts)
            {
                font = currentProfile.ChatFont;
                unicode = currentProfile.OverrideAllFontsIsUnicode;
            }

            switch (type)
            {
                case MessageType.Command:
                case MessageType.Encoded:
                case MessageType.System:
                case MessageType.Party:
                    if (!currentProfile.OverheadPartyMessages)
                        break;

                    if (parent == null) //No parent entity, need to check party members by name
                    {
                        foreach (PartyMember member in _world.Party.Members)
                            if (member != null)
                                if (member.Name == name) //Name matches message from server
                                {
                                    Mobile m = _world.Mobiles.Get(member.Serial);
                                    if (m != null) //Mobile exists
                                    {
                                        parent = m;
                                        break;
                                    }
                                }
                    }

                    if (type != MessageType.Spell && parent != null && _world.IgnoreManager.IgnoredCharsList.Contains(parent.Name))
                        break;

                    //Add null check in case parent was not found above.
                    parent?.AddMessage(CreateMessage
                    (
                        text,
                        hue,
                        font,
                        unicode,
                        type,
                        textType
                    ));
                    break;

                case MessageType.Guild:
                    if (currentProfile.IgnoreGuildMessages) return;
                    break;

                case MessageType.Alliance:
                    if (currentProfile.IgnoreAllianceMessages) return;
                    break;

                case MessageType.Spell:
                {
                    //server hue color per default
                    if (!string.IsNullOrEmpty(text) && SpellDefinition.WordToTargettype.TryGetValue(text, out SpellDefinition spell))
                    {
                        spellWords = spell.PowerWords;
                        if (currentProfile != null && currentProfile.EnabledSpellFormat && !string.IsNullOrWhiteSpace(currentProfile.SpellDisplayFormat))
                        {
                            ValueStringBuilder sb = new ValueStringBuilder(currentProfile.SpellDisplayFormat.AsSpan());
                            {
                                sb.Replace("{power}".AsSpan(), spell.PowerWords.AsSpan());
                                sb.Replace("{spell}".AsSpan(), spell.Name.AsSpan());

                                text = sb.ToString().Trim();
                            }
                            sb.Dispose();
                        }

                        //server hue color per default if not enabled
                        if (currentProfile != null && currentProfile.EnabledSpellHue)
                        {
                            if (spell.TargetType == TargetType.Beneficial)
                            {
                                hue = currentProfile.BeneficHue;
                            }
                            else if (spell.TargetType == TargetType.Harmful)
                            {
                                hue = currentProfile.HarmfulHue;
                            }
                            else
                            {
                                hue = currentProfile.NeutralHue;
                            }
                        }
                    }

                    goto case MessageType.Label;
                }

                default:
                case MessageType.Focus:
                case MessageType.Whisper:
                case MessageType.Yell:
                case MessageType.Regular:
                case MessageType.Label:
                case MessageType.Limit3Spell:

                    if (parent == null)
                    {
                        break;
                    }

                    // If person who send that message is in ignores list - but filter out Spell Text
                    if (_world.IgnoreManager.IgnoredCharsList.Contains(parent.Name) && type != MessageType.Spell)
                        break;

                    TextObject msg = CreateMessage
                    (
                        text,
                        hue,
                        font,
                        unicode,
                        type,
                        textType
                    );

                    msg.Owner = parent;

                    if (parent is Item it && !it.OnGround)
                    {
                        msg.X = _world.DelayedObjectClickManager.X;
                        msg.Y = _world.DelayedObjectClickManager.Y;
                        msg.IsTextGump = true;
                        bool found = false;

                        for (LinkedListNode<UI.Gumps.Gump> gump = UIManager.Gumps.Last; gump != null; gump = gump.Previous)
                        {
                            Control g = gump.Value;

                            if (!g.IsDisposed)
                            {
                                switch (g)
                                {
                                    case PaperDollGump paperDoll when g.LocalSerial == it.Container:
                                        paperDoll.AddText(msg);
                                        found = true;

                                        break;

                                    case ContainerGump container when g.LocalSerial == it.Container:
                                        container.AddText(msg);
                                        found = true;

                                        break;

                                    case TradingGump trade when trade.ID1 == it.Container || trade.ID2 == it.Container:
                                        trade.AddText(msg);
                                        found = true;

                                        break;
                                }
                            }

                            if (found)
                            {
                                break;
                            }
                        }
                    }

                    parent.AddMessage(msg);

                    break;
            }

            // PORT DEVIATION (GUO): remember what each mobile said for the
            // popup menu's History view (speech and spell incantations).
            if (parent is Mobile historian
                && type is MessageType.Regular or MessageType.Whisper or MessageType.Yell
                    or MessageType.Emote or MessageType.Spell)
            {
                RecordSpeech(historian.Serial,
                    type == MessageType.Spell && !string.IsNullOrWhiteSpace(spellWords) ? spellWords : text);
            }

            // PORT DEVIATION (GUO): recorded pack speech first, then the mapped
            // voice through the TTS driver. A recorded clip wins outright; only
            // an NPC that no pack covers and that has a voices.json rule (or the
            // default voice) is synthesised. The player's own lines echo through
            // GameActions.Say instead, so they are never double-spoken here.
            bool isSpell = type == MessageType.Spell;
            if (parent is Mobile mob
                && !_world.IgnoreManager.IgnoredCharsList.Contains(mob.Name)
                && (isSpell || type is MessageType.Regular or MessageType.Whisper
                    or MessageType.Yell or MessageType.Emote))
            {
                string voiceText = isSpell && !string.IsNullOrWhiteSpace(spellWords) ? spellWords : text;
                if (ReferenceEquals(mob, _world.Player))
                {
                    // The player's own incantation: their chat already goes
                    // through GameActions.Say, so only spells are spoken here.
                    if (isSpell)
                    {
                        GUO.IO.Audio.VoiceManager.SpeakOwn(voiceText);
                    }
                }
                else
                {
                Entity listener = _world.Player;
                int distance = listener == null ? 20 : System.Math.Max(System.Math.Abs(mob.X - listener.X), System.Math.Abs(mob.Y - listener.Y));
                // PORT DEVIATION (GUO): positional pan. Isometric screen X is
                // (worldX - worldY), so the speaker's side is that difference;
                // ten tiles off centre is hard left/right.
                float pan = listener == null ? 0f
                    : System.Math.Clamp((mob.X - listener.X - (mob.Y - listener.Y)) / 10f, -1f, 1f);
                if (!GUO.IO.Audio.PackVoice.Speak(mob.Name, mob.Graphic, voiceText, distance, pan))
                {
                    // Only an explicitly cast NPC speaks: an Assign/Design rule,
                    // or the player's chosen default. The wider bank pick is
                    // deliberately not used here, or every ambient line on the
                    // shard would queue synthesis.
                    string voice = GUO.IO.Audio.VoiceManager.ResolveRule(mob.Serial, mob.Name, mob.Graphic, skipBodyRules: true)
                                   ?? GUO.IO.Audio.VoiceManager.ExplicitDefaultVoice();
                    if (!string.IsNullOrWhiteSpace(voice))
                    {
                        GUO.IO.Audio.VoiceManager.SpeakMob(voiceText, distance, voice, mob.Serial, mob.Name, pan);
                    }
                    else
                    {
                        // No cast voice yet: design one from the NPC's sex so the
                        // next line speaks without anyone opening the gump.
                        GUO.IO.Audio.VoiceManager.AutoDesign(mob.Serial, mob.Name, mob.Graphic);
                    }
                }
                }
            }

            MessageReceived.Raise
            (
                new MessageEventArgs
                (
                    parent,
                    text,
                    name,
                    hue,
                    type,
                    font,
                    textType,
                    unicode,
                    lang,
                    translationEligible
                ),
                parent
            );
        }

        public void OnLocalizedMessage(Entity entity, MessageEventArgs args)
        {
            LocalizedMessageReceived.Raise(args, entity);
        }

        public TextObject CreateMessage
        (
            string msg,
            ushort hue,
            byte font,
            bool isunicode,
            MessageType type,
            TextType textType
        )
        {
            if (ProfileManager.CurrentProfile != null && ProfileManager.CurrentProfile.OverrideAllFonts)
            {
                font = ProfileManager.CurrentProfile.ChatFont;
                isunicode = ProfileManager.CurrentProfile.OverrideAllFontsIsUnicode;
            }

            int width = isunicode ? Client.Game.UO.FileManager.Fonts.GetWidthUnicode(font, msg) : Client.Game.UO.FileManager.Fonts.GetWidthASCII(font, msg);

            if (width > 200)
            {
                width = isunicode ?
                    Client.Game.UO.FileManager.Fonts.GetWidthExUnicode
                    (
                        font,
                        msg,
                        200,
                        TEXT_ALIGN_TYPE.TS_LEFT,
                        (ushort) FontStyle.BlackBorder
                    ) :
                    Client.Game.UO.FileManager.Fonts.GetWidthExASCII
                    (
                        font,
                        msg,
                        200,
                        TEXT_ALIGN_TYPE.TS_LEFT,
                        (ushort) FontStyle.BlackBorder
                    );
            }
            else
            {
                width = 0;
            }


            ushort fixedColor = (ushort)(hue & 0x3FFF);

            if (fixedColor != 0)
            {
                if (fixedColor >= 0x0BB8)
                {
                    fixedColor = 1;
                }

                fixedColor |= (ushort)(hue & 0xC000);
            }
            else
            {
                fixedColor = (ushort)(hue & 0x8000);
            }


            TextObject textObject = TextObject.Create(_world);
            textObject.Alpha = 0xFF;
            textObject.Type = type;
            textObject.Hue = fixedColor;

            if (!isunicode && textType == TextType.OBJECT)
            {
                fixedColor = 0x7FFF;
            }

            textObject.RenderedText = RenderedText.Create
            (
                msg,
                fixedColor,
                font,
                isunicode,
                FontStyle.BlackBorder,
                TEXT_ALIGN_TYPE.TS_LEFT,
                width,
                30,
                false,
                false,
                textType == TextType.OBJECT
            );

            textObject.Time = CalculateTimeToLive(textObject.RenderedText);
            textObject.RenderedText.Hue = textObject.Hue;

            return textObject;
        }

        private static long CalculateTimeToLive(RenderedText rtext)
        {
            Profile currentProfile = ProfileManager.CurrentProfile;

            if (currentProfile == null)
            {
                return 0;
            }

            long timeToLive;

            if (currentProfile.ScaleSpeechDelay)
            {
                int delay = currentProfile.SpeechDelay;

                if (delay < 10)
                {
                    delay = 10;
                }

                timeToLive = (long) (4000 * rtext.LinesCount * delay / 100.0f);
            }
            else
            {
                long delay = (5497558140000 * currentProfile.SpeechDelay) >> 32 >> 5;

                timeToLive = (delay >> 31) + delay;
            }

            timeToLive += Time.Ticks;

            return timeToLive;
        }
    }
}
