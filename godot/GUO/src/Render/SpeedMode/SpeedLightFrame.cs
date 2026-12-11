// SPDX-License-Identifier: BSD-2-Clause
using Godot;
using GUO.Renderer.Lights;
using GUO.Renderer.SpeedMode.PhysicalWorld;

namespace GUO.Renderer.SpeedMode;

// Reused only after the Depth World ticket retires (same-thread admission).
internal sealed class SpeedLightFrame
{
    internal struct Entry
    {
        internal RealtimeLightField.Source Source;
        internal RealtimeLightField.SpeedReach Reach;
        internal Vector2 PixelCentre;
        internal float PixelRadius, Flicker;
        internal int ShadowRow;
        // PORT DEVIATION (GUO): this light's own 3D depth atlas.
        internal Rid LampDepth3d,LampParams3d;
    }
    internal readonly Entry[] Lights=new Entry[RealtimeLightEffects.FrameLightCap];
    internal int Count, Soften;
    internal Vector3 Ambient;
    internal float RoofShare;
    // Once-resolved artistic shadow strength; it is not solar irradiance.
    internal float SunShadowStrength;
#if GUO_LABS
    internal Vector4 LightingStudy;
#endif
#if DEBUG
    internal int AmbientProbeTerm;
#endif
    internal Vector2I Origin,TargetSize;
    // Borrowed RD views; default means no contribution from that optional pass.
    // PORT DEVIATION (GUO): volumetric sun shafts. The march runs in tile space,
    // so this is the unit 3D direction toward the sun; colour is the sun tint.
    internal Vector3 SunDirection3;
    internal Vector3 SunColour = Vector3.One;
    // PORT DEVIATION (GUO): the viewer's tile for the wall-between side test.
    internal Vector2 ViewerTile;
    // PORT DEVIATION (GUO): the god-ray occluder only. Surface lighting never
    // samples it; every surface shadow is the structural 3D depth.
    internal Rid SunMask;
    internal Rid StructuralSunDepth,StructuralSunParameters;
    // PORT DEVIATION (GUO): one 3D lamp depth atlas per shadow-casting light.
    // The count is the full offer cap (100), not 8. Each atlas is cached; the
    // shadow pass refreshes the nearest lamps every frame and the rest on a
    // round-robin budget, so 100 shadows do not mean 100 full depth passes per
    // frame or 100 full-resolution atlases.
    internal const int Max3dLamps=100;
    internal readonly Rid[] Lamp3dDepth=new Rid[Max3dLamps];
    internal readonly Rid[] Lamp3dParameters=new Rid[Max3dLamps];
    internal int Lamp3dCount;
    internal Rid ReceiverSurface;
    internal PhysicalWorldSnapshot PhysicalWorld;
    internal Texture2D PhysicalShelter;
    internal bool WeatherShelterEnabled;
    internal float ShadowSoftnessTenths=3;
    // PORT DEVIATION (GUO): specular controls and floor-normal relief. Zero
    // specular and zero relief reproduce the old diffuse-only/flat-floor pass.
    internal float Specular, Gloss=40, FloorNormalRelief=1f;
    internal System.Action<RenderingDevice,SpeedLightFrame> RenderInputs;
    internal System.Action ReleaseInputs;
    // Additive window patches run after the lamp list and before soften.
    internal System.Action<RenderingDevice,Rid,Rid,Rid,Vector2I,Vector2I> RenderPatches;
    internal UltimaBatcher2D Batcher;
    internal System.Action<UltimaBatcher2D,Texture2D,Vector4,Vector3> BindLightTarget;
    internal System.Action<UltimaBatcher2D> ClearLightTarget;
    internal static long GridTicks,ReachTicks;
    // Perf probe only: the reach stage split into its three parts (per-light reach, light inputs, shadow inputs).
    internal static long ReachLoopTicks,LightInputTicks,ShadowInputTicks;
    // Shadow inputs split again: wall grid, physical world capture, window scan, static shadows, mobile shadows.
    internal static long ShadowGridTicks,ShadowPhysicalTicks,ShadowWindowTicks,ShadowStaticTicks,ShadowMobileTicks;
}
