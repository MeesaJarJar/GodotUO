// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
namespace GUO.Labs;

internal static partial class LabsRegistration
{
    static partial void RegisterProceduralTerrain(Context context)
    {
        context.Command("uoplandshader",
            args => ProceduralTerrain.ProceduralTerrainLab.Command(context.World, args));
        context.Option("Procedural terrain shader", () =>
            ProceduralTerrain.ProceduralTerrainLab.Command(context.World,
                new[] { "uoplandshader" }));
    }
}
#endif
