// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): shared classification for openings that may pass
// light. Some wall pieces (arrow loops/slits) carry the Window flag but are
// solid for lighting; treating them as windows let lamps shine through castle
// walls.
using System;

namespace GUO.Renderer.Lights;

internal static class LightOpenings
{
    internal static bool IsArrowLoop(string name)
        => name != null && name.Contains("arrow", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLightWindow(bool isWindow, string name)
        => (isWindow || (name != null && name.Contains("window", StringComparison.OrdinalIgnoreCase)))
           && !IsArrowLoop(name);
}
