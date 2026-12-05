// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): SuperRes 4x lazy request queue.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace GUO.Renderer.SuperRes
{
    internal enum SrKind
    {
        Land,
        Static,
        Gump,
        Texmap,
        Animation,
    }

    internal readonly struct SrRequest
    {
        public readonly SrKind Kind;
        public readonly int Graphic;
        public readonly int Width;
        public readonly int Height;
        public readonly uint[] Pixels;
        /// <summary>For Animation frames: the full frame key (body/action/dir/frame)
        /// used as the cache key and file name. 0 means "use Graphic".</summary>
        public readonly ulong FrameKey;

        public SrRequest(SrKind kind, int graphic, int w, int h, uint[] pixels, ulong frameKey = 0)
        {
            Kind = kind;
            Graphic = graphic;
            Width = w;
            Height = h;
            Pixels = pixels;
            FrameKey = frameKey;
        }

        public string Key => FrameKey != 0 ? $"{Kind}/{FrameKey}" : $"{Kind}/{Graphic}";
    }

    internal static class SrRequestQueue
    {
        private static readonly ConcurrentQueue<SrRequest> Pending = new ConcurrentQueue<SrRequest>();
        private static readonly ConcurrentQueue<SrRequest> Completed = new ConcurrentQueue<SrRequest>();
        private static readonly HashSet<string> Queued = new HashSet<string>();
        private static readonly HashSet<string> Failed = new HashSet<string>();
        private static readonly object Sync = new object();

        private static int _totalCompleted;
        private static int _totalFailed;

        // Animation-frame specific counters.
        private static int _animEnqueued;
        private static int _animCompleted;
        private static int _animFailed;

        public static int PendingCount => Pending.Count;
        public static int CompletedCount => Completed.Count;
        public static int TotalCompleted => _totalCompleted;
        public static int TotalFailed => _totalFailed;

        public static int AnimPending => Math.Max(0, _animEnqueued - _animCompleted - _animFailed);
        public static int AnimCompleted => _animCompleted;
        public static int AnimFailed => _animFailed;

        // PORT DEVIATION (GUO): the dedupe key must include the frame key.
        // Animations are all enqueued with Graphic=0, so the old "Animation/0"
        // key admitted exactly one frame and then rejected every other frame
        // of every body for the rest of the session.
        private static string KeyOf(SrKind kind, int graphic, ulong frameKey) =>
            frameKey != 0 ? $"{kind}/{frameKey}" : $"{kind}/{graphic}";

        public static bool Enqueue(SrKind kind, int graphic, int w, int h, uint[] pixels, ulong frameKey = 0)
        {
            if (w <= 0 || h <= 0 || pixels == null || pixels.Length < w * h)
            {
                return false;
            }

            if (w > 1024 || h > 1024)
            {
                return false;
            }

            string key = KeyOf(kind, graphic, frameKey);
            lock (Sync)
            {
                if (Queued.Contains(key) || Failed.Contains(key))
                {
                    return false;
                }

                Queued.Add(key);
            }

            if (kind == SrKind.Animation)
            {
                Interlocked.Increment(ref _animEnqueued);
            }

            Pending.Enqueue(new SrRequest(kind, graphic, w, h, pixels, frameKey));
            return true;
        }

        public static bool TryDequeue(out SrRequest req)
        {
            return Pending.TryDequeue(out req);
        }

        public static void EnqueueCompleted(SrRequest req)
        {
            Interlocked.Increment(ref _totalCompleted);
            if (req.Kind == SrKind.Animation)
            {
                Interlocked.Increment(ref _animCompleted);
            }
            Completed.Enqueue(req);
        }

        public static bool TryDequeueCompleted(out SrRequest req)
        {
            return Completed.TryDequeue(out req);
        }

        public static void MarkFailed(SrRequest req)
        {
            Interlocked.Increment(ref _totalFailed);
            if (req.Kind == SrKind.Animation)
            {
                Interlocked.Increment(ref _animFailed);
            }
            lock (Sync)
            {
                Queued.Remove(req.Key);
                Failed.Add(req.Key);
            }
        }

        public static void MarkDone(SrRequest req)
        {
            lock (Sync)
            {
                Queued.Remove(req.Key);
            }
        }

        public static void Clear()
        {
            lock (Sync)
            {
                while (Pending.TryDequeue(out _)) { }
                while (Completed.TryDequeue(out _)) { }
                Queued.Clear();
                Failed.Clear();
            }
            Interlocked.Exchange(ref _totalCompleted, 0);
            Interlocked.Exchange(ref _totalFailed, 0);
            Interlocked.Exchange(ref _animEnqueued, 0);
            Interlocked.Exchange(ref _animCompleted, 0);
            Interlocked.Exchange(ref _animFailed, 0);
        }
    }
}
