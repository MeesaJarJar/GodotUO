// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace GUO.Configuration
{
    /// <summary>
    /// PORT DEVIATION (GUO): change-only diagnostic for the lighting profile
    /// fields. A gump that writes the profile without the player asking (or a
    /// reload) used to be invisible: the lighting just changed. One line per
    /// real transition, naming the first caller outside this class and the
    /// Profile property itself, so the writer is named instead of guessed:
    ///
    ///   [profile] speed_mode_time_of_day: 13.4 -> 13 at UoPlusOptionsGump.ApplyChanges
    ///
    /// Cheap by construction: nothing is built unless the value differs.
    /// </summary>
    internal static class ProfileChangeLog
    {
        [ThreadStatic]
        private static bool _busy;

        internal static void Changed<T>(string field, T oldValue, T newValue)
        {
            if (_busy)
            {
                return;
            }

            _busy = true;
            try
            {
                string at;
                try
                {
                    at = Caller();
                }
                catch
                {
                    at = "unknown";
                }

                Godot.GD.Print($"[profile] {field}: {oldValue} -> {newValue} at {at}");
            }
            catch
            {
                // Diagnostics must never break a profile write.
            }
            finally
            {
                _busy = false;
            }
        }

        private static string Caller()
        {
            // 2 = skip Caller + Changed; and skip the Profile property setter
            // frames below, so the first frame shown is the writer.
            var trace = new StackTrace(2, true);
            for (int i = 0; i < trace.FrameCount; i++)
            {
                StackFrame frame = trace.GetFrame(i);
                MethodBase method = frame?.GetMethod();
                Type type = method?.DeclaringType;
                if (method == null || type == typeof(ProfileChangeLog) || type == typeof(Profile))
                {
                    continue;
                }

                string file = frame.GetFileName();
                int line = frame.GetFileLineNumber();
                string where = !string.IsNullOrEmpty(file) && line > 0
                    ? $" ({Path.GetFileName(file)}:{line})"
                    : "";

                return $"{type.Name}.{method.Name}{where}";
            }

            return "unknown";
        }
    }
}
