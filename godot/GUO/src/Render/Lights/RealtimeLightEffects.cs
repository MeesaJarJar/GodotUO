// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned (ADR-0039): temporary lights for spell effects, under the Realtime lights option.

using System;
using Godot;

namespace GUO.Renderer.Lights
{
    /// <summary>
    /// The spell-effect light hook: a coloured light at a world position for a
    /// while. The Realtime lights field adds every live one to the frame's
    /// sources, through the same walls and roofs as any other light. With the
    /// option off nothing reads them; they expire on their own.
    /// </summary>
    /// <remarks>
    /// Game-loop thread only, as the rest of the scene. A full table drops the
    /// oldest light. Time is the client's <c>Time.Ticks</c> (milliseconds).
    /// </remarks>
    internal static class RealtimeLightEffects
    {
        /// <summary>Most live temporary lights.</summary>
        public const int MaxLights = 64;

        /// <summary>UO+ spell bursts admitted at once (and thus per frame).</summary>
        public const int MaxSpellLights = 16;

        /// <summary>World offers plus temporary sources may never exceed the classic cap.</summary>
        public const int FrameLightCap = GUO.Assets.LightsLoader.MAX_LIGHTS_DATA_INDEX_COUNT;

        /// <summary>
        /// The pointer light's source id. Fixed: it is one logical light whose
        /// position changes, never a new light per tile.
        /// </summary>
        internal const uint CursorSourceId = 0xFFFFFFFEu;

        /// <summary>Longest a temporary light may last, ms.</summary>
        public const uint MaxDurationMs = 60_000;

        /// <summary>Share of the duration, at its end, over which the light fades out.</summary>
        public const float FadeShare = 0.3f;

        private struct Entry
        {
            public int Handle;
            public int X, Y, Z, Radius;
            // Sub-tile offset: the pointer light moves continuously instead of
            // stepping a whole tile at a time. Reach and cache stay tile-keyed.
            public float OffsetX, OffsetY;
            public Color Color;
            public float Energy;
            public LightCurve Curve;
            public bool Fade;
            public bool Spell;
            public uint Start, End;
        }

        private static readonly Entry[] _entries = new Entry[MaxLights];
        private static int _count;
        private static int _nextHandle = 1;

        // PORT DEVIATION (GUO): one persistent pointer light, replaced in place
        // each frame. Adding temporary lights made it fade in and out
        // repeatedly, which read as flicker.
        private static Entry _cursor;
        private static bool _cursorOn;

        /// <summary>
        /// Frame-based hysteresis for the pointer's hover pick. <c>SelectedObject</c>
        /// is rebuilt from what was drawn under the mouse every frame; an animated
        /// sprite's alpha or a depth tie can flip it frame to frame. The cursor
        /// light then jumps between two tiles, and the lamp it lands on gains and
        /// loses a pool every other frame: a lamp that flickers.
        ///
        /// A candidate must be the same target for <c>frames</c> consecutive
        /// frames before it wins. Identity is the object reference, never a hash:
        /// two different objects cannot compare equal. The frame number is
        /// explicit, so a second call in the same frame (two draw paths, a
        /// rebuild) cannot shorten the count; and the answer is identical for
        /// every call in a frame.
        /// </summary>
        internal struct PickHysteresis
        {
            private object _candidate;
            private ulong _firstFrame;
            private bool _has;

            internal object Candidate => _candidate;

            /// <summary>True on the frame the candidate becomes <c>frames</c> frames old.</summary>
            internal bool Accept(object candidate, ulong frame, int frames = 3)
            {
                if (!_has || !ReferenceEquals(candidate, _candidate))
                {
                    _candidate = candidate;
                    _firstFrame = frame;
                    _has = true;
                }

                return frame >= _firstFrame && frame - _firstFrame + 1 >= (ulong)Math.Max(1, frames);
            }

            internal void Reset()
            {
                _candidate = null;
                _firstFrame = 0;
                _has = false;
            }
        }

        /// <summary>
        /// The pointer light's held hover target, fed once per frame. The hover
        /// pick (<c>SelectedObject</c>) is rebuilt only when the render list is
        /// gathered: the gather is cached while nothing structural moves, and
        /// the world draw clears the pick every frame. So on most frames the
        /// pick is not "nothing under the mouse", it is "not asked". Feeding
        /// those frames as a null pick dropped the light for a frame and put it
        /// back on the next gather — the flicker on every mouse move.
        ///
        /// A frame is <c>fresh</c> only when the pick was actually rebuilt. A
        /// fresh null must repeat <c>misses</c> times before the target is let
        /// go (moving onto empty ground still clears it, ~60 ms later); a fresh
        /// sighting is subject to the same <see cref="PickHysteresis"/> as
        /// before. A frame that is not fresh changes nothing at all.
        /// </summary>
        internal struct CursorPickHold
        {
            private PickHysteresis _pick;
            private object _target;
            private int _miss;

            internal object Target => _target;

            /// <summary>
            /// One frame. <paramref name="fresh"/> is true when the hover pick
            /// was rebuilt this frame. True when a target is held; <paramref
            /// name="accepted"/> is true on the frame a new one wins.
            /// </summary>
            internal bool Update(bool fresh, object hovered, ulong frame, out bool accepted,
                int frames = 3, int misses = 3)
            {
                accepted = false;
                if (!fresh) return _target != null; // Cached render list: no new answer.

                if (hovered != null)
                {
                    _miss = 0;
                    accepted = _pick.Accept(hovered, frame, frames);
                    if (accepted) _target = hovered;
                }
                else if (++_miss >= Math.Max(1, misses))
                {
                    _pick.Reset();
                    _target = null;
                    _miss = 0;
                }

                return _target != null;
            }

            internal void Reset()
            {
                _pick.Reset();
                _target = null;
                _miss = 0;
            }
        }

        public static void SetCursor(float x, float y, int z, int radius, Color color,
            LightCurve curve = LightCurve.E, float energy = RealtimeLightField.Energy)
        {
            // PORT DEVIATION (GUO): tile plus fraction, so the pool follows the
            // pointer smoothly instead of snapping one tile at a time.
            int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
            _cursor = new Entry
            {
                X = ix, Y = iy, Z = z, Radius = radius, Color = color,
                OffsetX = x - ix, OffsetY = y - iy,
                Curve = curve, Energy = energy, Start = 0, End = uint.MaxValue
            };
            _cursorOn = true;
        }

        public static void ClearCursor() => _cursorOn = false;

        // PORT DEVIATION (GUO): -lightstats readout for the pointer light.
        internal static bool CursorOn => _cursorOn;
        internal static float CursorX => _cursor.X + _cursor.OffsetX;
        internal static float CursorY => _cursor.Y + _cursor.OffsetY;
        internal static int CursorRadius => _cursor.Radius;

        /// <summary>Live temporary lights (expired ones are dropped when the field reads them).</summary>
        public static int Count => _count;

        /// <summary>
        /// Light (x, y, z) for <paramref name="durationMs"/> from now. Returns a
        /// handle for <see cref="Remove"/>. Radius is in tiles (1..8), clamped.
        /// </summary>
        public static int Add(int x, int y, int z, int radius, Color color, uint durationMs,
            LightCurve curve = LightCurve.E, float energy = RealtimeLightField.Energy, bool fadeOut = true)
            => Add(GUO.Time.Ticks, x, y, z, radius, color, durationMs, curve, energy, fadeOut);

        /// <summary><see cref="Add(int,int,int,int,Color,uint,LightCurve,float,bool)"/> at an explicit time (probes).</summary>
        public static int Add(uint now, int x, int y, int z, int radius, Color color, uint durationMs,
            LightCurve curve = LightCurve.E, float energy = RealtimeLightField.Energy, bool fadeOut = true)
        {
            if (durationMs == 0) return 0;
            durationMs = Math.Min(durationMs, MaxDurationMs);
            Prune(now);

            if (_count == MaxLights)
            {
                // Drop the oldest.
                Array.Copy(_entries, 1, _entries, 0, MaxLights - 1);
                _count--;
            }

            int handle = _nextHandle++;
            if (_nextHandle == int.MaxValue) _nextHandle = 1;

            _entries[_count++] = new Entry
            {
                Handle = handle,
                X = x,
                Y = y,
                Z = z,
                Radius = Math.Clamp(radius, 1, RealtimeLightField.MaxRadius),
                Color = color,
                Energy = Math.Clamp(energy, 0f, 8f),
                Curve = curve == LightCurve.Custom ? LightCurve.E : curve,
                Fade = fadeOut,
                Start = now,
                End = now + durationMs,
            };
            return handle;
        }

        /// <summary>Put a light out early. False when it had already gone.</summary>
        public static bool Remove(int handle)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_entries[i].Handle != handle) continue;
                Array.Copy(_entries, i + 1, _entries, i, _count - i - 1);
                _count--;
                return true;
            }

            return false;
        }

        /// <summary>Put every temporary light out (a map change, a logout).</summary>
        public static void Clear() => _count = 0;

        /// <summary>
        /// A bounded UO+ spell burst; for example AddSpell(now, x, y, z, 3, Colors.Orange, 600).
        /// At saturation the oldest spell burst goes, preserving non-spell hooks.
        /// </summary>
        internal static int AddSpell(uint now, int x, int y, int z, int radius, Color color,
            uint durationMs, LightCurve curve = LightCurve.E, int spellBudget = MaxSpellLights)
        {
            spellBudget = Math.Clamp(spellBudget, 0, MaxSpellLights);
            if (durationMs == 0 || spellBudget == 0) return 0;
            Prune(now);
            int count = 0, oldest = 0;
            for (int i = 0; i < _count; i++)
            {
                if (!_entries[i].Spell) continue;
                if (count++ == 0) oldest = _entries[i].Handle;
            }
            // A density reduction may leave several previously admitted bursts.
            while (count >= spellBudget || _count == MaxLights)
            {
                if (count == 0) return 0; // Generic hooks already own every slot.
                Remove(oldest);
                count--;
                for (int i = 0; i < _count; i++)
                    if (_entries[i].Spell) { oldest = _entries[i].Handle; break; }
            }
            int handle = Add(now, x, y, z, radius, color, durationMs, curve);
            _entries[_count - 1].Spell = true;
            return handle;
        }

        /// <summary>Clear only UO+ bursts on disabling, map change or logout.</summary>
        internal static void ClearSpells()
        {
            int w = 0;
            for (int i = 0; i < _count; i++)
            {
                if (_entries[i].Spell) continue;
                _entries[w++] = _entries[i];
            }
            _count = w;
        }

        /// <summary>Apply a lower density immediately, retaining the newest spell bursts.</summary>
        internal static void LimitSpells(int budget)
        {
            budget = Math.Clamp(budget, 0, MaxSpellLights);
            int retained = 0;
            for (int i = _count - 1; i >= 0; i--)
                if (_entries[i].Spell && ++retained > budget) Remove(_entries[i].Handle);
        }

        /// <summary>
        /// The live lights as field sources into <paramref name="into"/>, from
        /// <paramref name="start"/>; returns how many were written. Expired ones go.
        /// </summary>
        internal static int Collect(uint now, RealtimeLightField.Source[] into, int start, bool includeSpells = true)
        {
            Prune(now);
            if (!includeSpells) ClearSpells();
            int n = 0;
            int end = Math.Min(into.Length, FrameLightCap);
            for (int i = 0; i < _count && start + n < end; i++)
            {
                ref Entry e = ref _entries[i];
                float energy = e.Energy * Strength(in e, now);
                if (energy <= 0f) continue;
                float fadeIn = Math.Clamp((now - e.Start) / 1000f, 0f, 1f);
                into[start + n++] = new RealtimeLightField.Source(e.X, e.Y, e.Z, e.Radius, e.Color, curve: e.Curve,
                    energy: energy * fadeIn, id: (uint)e.Handle);
            }

            if (_cursorOn && start + n < end)
            {
                // PORT DEVIATION (GUO): the pointer light is the only light whose
                // tile changes continuously, and every new tile allocates a new
                // reach texture. Sweeping the mouse across the screen built dozens
                // of them per second (and hit the 512-entry cache flush), which is
                // why moving the pointer alone halved the frame rate. The reach key
                // is snapped to a 2-tile block; the fractional remainder rides in
                // the offsets, so the pool still follows the cursor exactly.
                float fx = _cursor.X + _cursor.OffsetX;
                float fy = _cursor.Y + _cursor.OffsetY;
                int sx = (int)MathF.Floor(fx * 0.5f) * 2;
                int sy = (int)MathF.Floor(fy * 0.5f) * 2;
                into[start + n++] = new RealtimeLightField.Source(sx, sy, _cursor.Z,
                    _cursor.Radius, _cursor.Color, fx - sx, fy - sy,
                    curve: _cursor.Curve, energy: _cursor.Energy, id: CursorSourceId);
            }

            return n;
        }

        private static float Strength(in Entry e, uint now)
        {
            if (!e.Fade) return 1f;
            float total = e.End - e.Start;
            float left = (int)(e.End - now);
            float fade = total * FadeShare;
            return fade <= 0f ? 1f : Math.Clamp(left / fade, 0f, 1f);
        }

        private static void Prune(uint now)
        {
            int w = 0;
            for (int i = 0; i < _count; i++)
            {
                // Wrap-safe: expired when End is at or before now.
                if ((int)(_entries[i].End - now) <= 0) continue;
                if (w != i) _entries[w] = _entries[i];
                w++;
            }

            _count = w;
        }
    }
}
