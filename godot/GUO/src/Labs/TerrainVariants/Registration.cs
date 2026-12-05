// SPDX-License-Identifier: BSD-2-Clause
#if GUO_LABS
namespace GUO.Labs;

internal static partial class LabsRegistration
{
    static partial void RegisterTerrainVariants(Context context)
    {
        context.Command("uopterrain", args => TerrainVariants.Command(context.World, args));
        context.Option("Neural terrain variants", () => TerrainVariants.Command(context.World,
            new[] { "uopterrain" }));
    }
}
#endif
