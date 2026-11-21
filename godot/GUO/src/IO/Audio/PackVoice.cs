// SPDX-License-Identifier: BSD-2-Clause
using System;
using Godot;
using GUO.Configuration;

namespace GUO.IO.Audio;

/// <summary>Scene-thread recorded clip playback. Missing lines remain silent; never synthesize.</summary>
internal static class PackVoice
{
    // PORT DEVIATION (GUO): a small pool, so recorded NPC lines layer like the
    // synthesised ones instead of cutting each other off.
    private const int MaxVoices = 6;

    private sealed class Slot
    {
        public AudioStreamPlayer Player;
        public long StartedMs;
    }

    private static readonly System.Collections.Generic.List<Slot> _pool = new();
    public static int Played { get; private set; }
    internal static AudioStreamWav Stream(byte[] pcm) => new() {
        Data = pcm, Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = 22050, Stereo = false };

    public static bool Speak(string name, ushort body, string text, int distance, float pan = 0f)
    {
        var profile = ProfileManager.CurrentProfile;
        if (profile?.ContentAudioEnabled != true || !profile.EnableSound || distance >= 24) return false;
        var content = Client.Game?.UO?.FileManager?.Content?.Audio;
        if (content == null || !content.TryVoice(name, body, text, out var pcm)) return false;

        Slot slot = null, oldest = null;
        foreach (Slot candidate in _pool)
        {
            if (candidate.Player == null || !GodotObject.IsInstanceValid(candidate.Player))
            {
                candidate.Player = null;
                continue;
            }

            if (!candidate.Player.Playing && slot == null) slot = candidate;
            else if (oldest == null || candidate.StartedMs < oldest.StartedMs) oldest = candidate;
        }

        if (slot == null && _pool.Count < MaxVoices)
        {
            AudioStreamPlayer created = AudioHost.CreatePlayer();
            if (created != null)
            {
                slot = new Slot { Player = created };
                _pool.Add(slot);
            }
        }

        if (slot == null) slot = oldest;
        if (slot == null) return true; // A match must not fall through to generation.

        slot.StartedMs = System.Environment.TickCount64;
        var previous = slot.Player.Stream;
        slot.Player.Stream = VoiceManager.StreamFor(pcm, pan);
        previous?.Dispose();
        float volume = Math.Clamp(profile.SoundVolume / 250f, 0f, 1f) * VoiceManager.VolumeFor(distance)
                       * (profile.VoiceVolume * 0.01f);
        slot.Player.VolumeDb = volume <= 0 ? -80f : 20f * MathF.Log10(volume);
        slot.Player.Play();
        Played++;
        return true;
    }

    public static void Update(Game.World world)
    {
        if (world?.InGame == true && ProfileManager.CurrentProfile?.ContentAudioEnabled == true
            && ProfileManager.CurrentProfile.EnableSound) return;
        foreach (Slot slot in _pool)
        {
            if (slot.Player == null || !GodotObject.IsInstanceValid(slot.Player)) continue;
            slot.Player.Stop();
            var stream = slot.Player.Stream;
            slot.Player.Stream = null;
            stream?.Dispose();
        }
    }
}
