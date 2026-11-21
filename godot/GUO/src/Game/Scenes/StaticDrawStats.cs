// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): diagnostic histogram for which static graphics the
// sorted pass draws. Enabled with -staticcounts; zero cost when off.
using System.Collections.Generic;

namespace GUO.Game.Scenes;

internal static class StaticDrawStats
{
    internal static bool Enabled;

    private sealed class Bucket
    {
        public int Count;
        public long LatestTick;
    }

    private static readonly Dictionary<ushort, Bucket> _counts = new();
    internal static long Total;

    internal static void Count(ushort graphic, uint tick)
    {
        if (_counts.TryGetValue(graphic, out Bucket bucket))
        {
            bucket.Count++;
            bucket.LatestTick = tick;
        }
        else
        {
            _counts[graphic] = new Bucket { Count = 1, LatestTick = tick };
        }
        Total++;
    }

    internal readonly struct Entry
    {
        public readonly ushort Graphic;
        public readonly int Count;
        public Entry(ushort graphic, int count) { Graphic = graphic; Count = count; }
    }

    internal static List<Entry> Top(int n)
    {
        var list = new List<Entry>(_counts.Count);
        foreach (KeyValuePair<ushort, Bucket> pair in _counts)
            list.Add(new Entry(pair.Key, pair.Value.Count));
        list.Sort(static (a, b) => b.Count != a.Count ? b.Count.CompareTo(a.Count) : a.Graphic.CompareTo(b.Graphic));
        if (list.Count > n) list.RemoveRange(n, list.Count - n);
        return list;
    }

    internal static void Reset()
    {
        _counts.Clear();
        Total = 0;
    }
}
