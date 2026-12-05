// SPDX-License-Identifier: BSD-2-Clause
// GUO (ours): a light radius must not toggle between two values frame to
// frame. The computed radius can flip (a light-art texture loading, a profile
// row resolving differently) and radius is part of the source identity, so a
// 3<->5 flip tears the light down and rebuilds it every frame — the visible
// flicker at two lamps. A new value must hold for three frames before it
// replaces the shown one; a strict alternation can never switch.
using System.Collections.Generic;

namespace GUO.Game.Scenes
{
    internal sealed class RadiusHold
    {
        private struct Entry
        {
            public int Shown;
            public int Candidate;
            public int Frames;
        }

        private readonly Dictionary<uint, Entry> _entries = new();

        public int Resolve(uint key, int candidate, ulong frame)
        {
            if (!_entries.TryGetValue(key, out Entry entry))
            {
                entry = new Entry { Shown = candidate, Candidate = candidate, Frames = 0 };
                _entries[key] = entry;
                return candidate;
            }

            if (candidate == entry.Shown)
            {
                entry.Candidate = entry.Shown;
                entry.Frames = 0;
                _entries[key] = entry;
                return entry.Shown;
            }

            if (candidate == entry.Candidate)
            {
                entry.Frames++;
            }
            else
            {
                entry.Candidate = candidate;
                entry.Frames = 1;
            }

            if (entry.Frames >= 3)
            {
                entry.Shown = candidate;
                entry.Frames = 0;
            }

            _entries[key] = entry;
            return entry.Shown;
        }

        /// <summary>Forget entries whose light left the scene, so the map cannot grow forever.</summary>
        public void Trim(HashSet<uint> live)
        {
            if (_entries.Count <= live.Count + 32)
            {
                return;
            }

            var stale = new List<uint>();
            foreach (uint key in _entries.Keys)
            {
                if (!live.Contains(key))
                {
                    stale.Add(key);
                }
            }

            foreach (uint key in stale)
            {
                _entries.Remove(key);
            }
        }
    }
}
