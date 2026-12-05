// SPDX-License-Identifier: BSD-2-Clause
// GUO (ours): receives the shard's TTS clips (0xBF 0x70), reassembles the
// chunks and plays them through VoiceManager with the same distance curve as
// every other voice. The shard is the only generator; this works on the web.
using System;
using System.Collections.Generic;
using GUO.Game;
using GUO.Game.GameObjects;
using GUO.IO;

namespace GUO.IO.Audio
{
    internal static class GuoTtsClient
    {
        private sealed class Part
        {
            public byte[][] Chunks;
            public int Got;
        }

        private static readonly Dictionary<string, Part> Pending = new();

        internal static void Handle(World world, ref StackDataReader p)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();

            // ushort serial, 16-byte hash, byte chunks, byte index, ushort length
            if (p.Remaining < 22)
            {
                return;
            }

            uint serial = p.ReadUInt32BE();
            byte[] hash = p.ReadArray(16);
            int chunks = p.ReadUInt8();
            int index = p.ReadUInt8();
            int length = p.ReadUInt16BE();

            if (chunks <= 0 || index >= chunks || length < 0 || length > p.Remaining)
            {
                return;
            }

            byte[] data = p.ReadArray(length);
            string key = Convert.ToHexString(hash);

            if (Pending.Count > 16)
            {
                Pending.Clear();
            }

            if (!Pending.TryGetValue(key, out Part part))
            {
                part = new Part { Chunks = new byte[chunks][] };
                Pending[key] = part;
            }

            if (part.Chunks.Length != chunks || part.Chunks[index] != null)
            {
                return;
            }

            part.Chunks[index] = data;
            part.Got++;

            if (part.Got < chunks)
            {
                return;
            }

            Pending.Remove(key);

            int total = 0;
            foreach (byte[] chunk in part.Chunks)
            {
                if (chunk == null)
                {
                    return;
                }

                total += chunk.Length;
            }

            var clip = new byte[total];
            int offset = 0;
            foreach (byte[] chunk in part.Chunks)
            {
                Buffer.BlockCopy(chunk, 0, clip, offset, chunk.Length);
                offset += chunk.Length;
            }

            int distance = 20;
            float pan = 0f;
            var listener = world.Player;

            if (listener != null && world.Get(serial) is Mobile mob)
            {
                distance = Math.Max(Math.Abs(mob.X - listener.X), Math.Abs(mob.Y - listener.Y));
                pan = Math.Clamp((mob.X - listener.X - (mob.Y - listener.Y)) / 10f, -1f, 1f);
            }

            Godot.GD.Print($"[GUO] tts: clip {clip.Length} bytes from {serial:X}, {distance} tiles");
            GUO.Utility.FrameWatch.Clip();
            GUO.Utility.FrameWatch.Note($"tts {clip.Length / 1024}KB from {serial:X} in {clock.ElapsedMilliseconds}ms ({chunks} chunks)");
            VoiceManager.PlayServerClip(clip, distance, pan, serial);
        }
    }
}
