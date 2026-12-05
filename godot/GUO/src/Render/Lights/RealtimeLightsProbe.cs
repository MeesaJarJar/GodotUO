// SPDX-License-Identifier: BSD-2-Clause
// GUO-owned (ADR-0039): the headless contract check for Realtime lights.
using System;
using System.Text.Json;
using Godot;
using GUO.Configuration;
using RD = Godot.RenderingDevice;

namespace GUO.Renderer.Lights;

/// <summary>
/// Checks the Realtime lights contract without game data: the option's
/// default and persistence, the ambient ramp, a wall blocking and a door not,
/// falloff, the reach cache and its invalidation, the roof dim, and (with a
/// local RenderingDevice) the GPU field's RGBA8 parity with the CPU field.
/// Prints "[Realtime lights] PASS" and exits 0, or the failed check and exits 1.
/// </summary>
public partial class RealtimeLightsProbe : Node
{
    public override void _Ready() => GetTree().Quit(Run() ? 0 : 1);

    internal static bool Run()
    {
        try
        {
            using (var parent = new Node())
            using (var target = new RealtimeLightTarget())
            {
                target.EnsureSize(parent, 4, 4);
                byte[] bytes = new byte[16];
                target.SetField(bytes, 2, 2, 0, 0, 1, 1, Colors.White);
                target.SetField(bytes, 2, 2, 3, 4, 1, 1, Colors.Black);
                Require(target.FieldUploads == 1, "Unchanged light bytes must skip upload even when origin/ambient changes");
                bytes[0] = 1;
                target.SetField(bytes, 2, 2, 3, 4, 1, 1, Colors.Black);
                Require(target.FieldUploads == 2, "Changed bytes in a reused buffer must upload");
                target.SetField(bytes, 1, 4, 3, 4, 1, 1, Colors.Black);
                Require(target.FieldUploads == 3, "Changed dimensions must recreate even with identical bytes");
                target.Teardown();
                target.EnsureSize(parent, 4, 4);
                target.SetField(bytes, 1, 4, 3, 4, 1, 1, Colors.Black);
                Require(target.FieldUploads == 4, "Recreated targets must upload their first frame");
            }
            var profile = JsonSerializer.Deserialize("{}", ProfileJsonContext.DefaultToUse.Profile);
            Require(!profile.RealtimeLights, "Existing profiles must default off");
            profile.RealtimeLights = true;
            var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(profile, ProfileJsonContext.DefaultToUse.Profile), ProfileJsonContext.DefaultToUse.Profile);
            Require(restored.RealtimeLights, "Realtime lights must persist");

            // Ambient ramp: white by day, the blue-grey floor at the darkest level, warmer in between.
            Color day = RealtimeLightField.AmbientFor(1f), night = RealtimeLightField.AmbientFor(0.0625f), dusk = RealtimeLightField.AmbientFor(0.5f);
            Require(day.R > 0.99f && day.G > 0.99f && day.B > 0.99f, "Full day must be white");
            Require(night.B > night.R && night.R < 0.0625f, "Night must be a dim blue floor");
            Require(dusk.R > dusk.B && dusk.R < day.R, "Dusk must sit between, warm");
            foreach (float level in new[] { 0.0625f, 0.1875f, 0.5f, 1f })
            {
                Color ambient = RealtimeLightField.AmbientFor(level);
                float luminance = ambient.R * 0.2126f + ambient.G * 0.7152f + ambient.B * 0.0722f;
                Require(Math.Abs(luminance - level) < 0.0001f, "Ambient must preserve classic night brightness");
            }

            // The generic API still supports a zero ambient multiplier; the
            // canvas daylight value's 0% is true 0, so the target can go black
            // by design. Lamps remain independent.
            var ambientField = new RealtimeLightField();
            ambientField.Begin(0, 0, 4, 4);
            ambientField.Compute(0.0625f,
                ReadOnlySpan<RealtimeLightField.Source>.Empty, 0f);
            Require(ambientField.Ambient.R == 0f && ambientField.Ambient.G == 0f
                && ambientField.Ambient.B == 0f,
                "Generic ambientBrightness=0 still blacks the field");
            ambientField.Compute(0.0625f,
                ReadOnlySpan<RealtimeLightField.Source>.Empty, 1f);
            Require(Math.Abs(ambientField.Ambient.R - night.R) < 0.0001f
                && Math.Abs(ambientField.Ambient.G - night.G) < 0.0001f
                && Math.Abs(ambientField.Ambient.B - night.B) < 0.0001f,
                "Canvas ambientBrightness=1 keeps the world ambient");

            // The classic canvas target's daylight multiplier: 0% is true 0,
            // 100% is unity, 200% is 2, and 200% is brighter than 100.
            float day0 = GUO.Game.Scenes.GameScene.ClassicDaylightMultiplier(0);
            float day100 = GUO.Game.Scenes.GameScene.ClassicDaylightMultiplier(100);
            float day200 = GUO.Game.Scenes.GameScene.ClassicDaylightMultiplier(200);
            Require(Math.Abs(day0) < 0.0001f,
                "Classic daylight 0% is true 0");
            Require(Math.Abs(day100 - 1f) < 0.0001f,
                "Classic daylight 100% is unity");
            Require(Math.Abs(day200 - 2f) < 0.0001f,
                "Classic daylight 200% is 2");
            Require(0.5f * day0 == 0f && 0.5f * day200 > 0.5f * day100,
                "Classic target ambient is black at 0% and brighter at 200%");

            // The realtime call path passes the same daylight value. Its 0%
            // ambient is true black; 200% is brighter than 100%.
            ambientField.Compute(0.0625f,
                ReadOnlySpan<RealtimeLightField.Source>.Empty, day0);
            float realtime0 = ambientField.Ambient.R;
            ambientField.Compute(0.0625f,
                ReadOnlySpan<RealtimeLightField.Source>.Empty, day100);
            float realtime100 = ambientField.Ambient.R;
            ambientField.Compute(0.0625f,
                ReadOnlySpan<RealtimeLightField.Source>.Empty, day200);
            float realtime200 = ambientField.Ambient.R;
            Require(realtime0 == 0f,
                "Realtime daylight 0% ambient is black");
            Require(Math.Abs(realtime100 - night.R) < 0.0001f,
                "Realtime daylight 100% equals the world ambient");
            Require(realtime200 > realtime100,
                "Realtime daylight 200% is brighter than 100%");

            // A retained target: a camera move updates only the item transform;
            // a world/grid/zoom change rebuilds. The field uploads when its
            // inputs change (sources/ambient/grid), never on a camera move.
            Require(!GUO.Game.Scenes.GameScene.RealtimeGeometryNeedsBuild(
                    drawn: true, worldChanged: false, gridChanged: false,
                    zoomChanged: false, targetMissing: false),
                "A camera move must not rebuild the retained geometry");
            Require(GUO.Game.Scenes.GameScene.RealtimeGeometryNeedsBuild(
                    drawn: true, worldChanged: true, gridChanged: false,
                    zoomChanged: false, targetMissing: false),
                "A world change rebuilds the geometry");
            Require(GUO.Game.Scenes.GameScene.RealtimeGeometryNeedsBuild(
                    drawn: true, worldChanged: false, gridChanged: true,
                    zoomChanged: false, targetMissing: false),
                "A grid change rebuilds the geometry");
            Require(GUO.Game.Scenes.GameScene.RealtimeGeometryNeedsBuild(
                    drawn: true, worldChanged: false, gridChanged: false,
                    zoomChanged: true, targetMissing: false),
                "A zoom change rebuilds the geometry");
            Require(GUO.Game.Scenes.GameScene.RealtimeGeometryNeedsBuild(
                    drawn: true, worldChanged: false, gridChanged: false,
                    zoomChanged: false, targetMissing: true),
                "A missing target rebuilds the geometry");
            Require(GUO.Game.Scenes.GameScene.RealtimeGeometryNeedsBuild(
                    drawn: false, worldChanged: false, gridChanged: false,
                    zoomChanged: false, targetMissing: false),
                "Undrawn geometry is built on the first frame");
            Require(GUO.Game.Scenes.GameScene.RealtimeFieldNeedsUpdate(
                    fieldChanged: true, geometryBuilt: false, throttled: false),
                "A changed field updates the same frame on desktop");
            Require(!GUO.Game.Scenes.GameScene.RealtimeFieldNeedsUpdate(
                    fieldChanged: false, geometryBuilt: false, throttled: false),
                "An unchanged field is reused exactly");
            Require(!GUO.Game.Scenes.GameScene.RealtimeFieldNeedsUpdate(
                    fieldChanged: true, geometryBuilt: false, throttled: true),
                "A throttled platform may defer a changed field");
            Require(GUO.Game.Scenes.GameScene.RealtimeFieldNeedsUpdate(
                    fieldChanged: false, geometryBuilt: true, throttled: true),
                "A geometry rebuild never waits for the field throttle");

            CheckRetainedTarget();

            // Tiledata rule.
            Require(RealtimeLightField.Blocks(true, true, false, false, 0), "A solid wall blocks");
            Require(!RealtimeLightField.Blocks(true, false, false, false, 0), "A walkable wall opening does not block");
            Require(RealtimeLightField.Blocks(false, true, false, false, 20), "A tall impassable static blocks");
            Require(!RealtimeLightField.Blocks(false, true, false, false, 2), "A low impassable static does not block");
            Require(!RealtimeLightField.Blocks(true, true, true, false, 20), "A door does not block");
            Require(!RealtimeLightField.Blocks(true, true, false, true, 20), "A window does not block");

            // Flat ground statics (cave/interior floors) are retained with the
            // rest of the geometry now: light reach no longer decides what is
            // in the target, so the field shader lights them per pixel.

            // A 32x32 grid at night with one light and a wall column at x = 20.
            var field = new RealtimeLightField();
            field.Begin(0, 0, 32, 32);
            for (int y = 0; y < 32; y++) field.AddBlocker(20, y, 20);
            var torch = new RealtimeLightField.Source(16, 16, 0, 6, Colors.White);
            field.Compute(0.0625f, new[] { torch });
            Require(field.LastComputed == 1 && field.CacheCount == 1, "One reach computed and cached");
            Color at = field.Cell(16, 16), near = field.Cell(18, 16), far = field.Cell(16, 23), behind = field.Cell(22, 16), beside = field.Cell(19, 16);
            Require(at.R >= near.R && near.R > night.R + 0.05f, "Light falls off with distance");
            Require(Math.Abs(far.R - night.R) < 0.02f, "Nothing past the radius");
            Require(behind.R < beside.R - 0.1f && Math.Abs(behind.R - night.R) < 0.03f, "A wall blocks the light behind it");
            Require(field.Cell(20, 16).R > night.R + 0.05f, "The wall's own tile takes light on the lit face");

            // Second frame, nothing moved: a cache hit.
            field.Begin(0, 0, 32, 32);
            for (int y = 0; y < 32; y++) field.AddBlocker(20, y, 20);
            field.Compute(0.0625f, new[] { torch });
            Require(field.LastComputed == 0, "Unchanged frame hits the cache");

            // A door opens in the wall (the blocker goes): recomputed, light passes.
            field.Begin(0, 0, 32, 32);
            for (int y = 0; y < 32; y++) if (y != 16) field.AddBlocker(20, y, 20);
            field.Compute(0.0625f, new[] { torch });
            Require(field.LastComputed == 1, "Changed blockers recompute the reach");
            Require(field.Cell(21, 16).R > night.R + 0.05f, "Light passes through the gap");

            // A moved light is a new reach; a light below the wall's clearance is blocked, one above is not.
            field.Begin(0, 0, 32, 32);
            for (int y = 0; y < 32; y++) field.AddBlocker(20, y, 20);
            var high = new RealtimeLightField.Source(16, 16, 18, 6, Colors.White);
            field.Compute(0.0625f, new[] { high });
            Require(field.Cell(21, 16).R > night.R + 0.05f, "A light above the wall top reaches over it");

            // Roof dim by day, none at night.
            field.Begin(0, 0, 8, 8);
            field.SetRoof(2, 2);
            field.Compute(1f, ReadOnlySpan<RealtimeLightField.Source>.Empty);
            Require(Math.Abs(field.Cell(2, 2).R - RealtimeLightField.RoofDaylight) < 0.01f && field.Cell(4, 4).R > 0.99f, "Roofed tiles dim by day");
            field.Compute(0.0625f, ReadOnlySpan<RealtimeLightField.Source>.Empty);
            Require(Math.Abs(field.Cell(2, 2).R - field.Cell(4, 4).R) < 0.01f, "Roofed tiles are not dimmer at night");

            // Cover: an upper floor at 20 covers what stands below it on that cell,
            // not a lamp standing on it (z == cover) nor the cell beside it; a
            // roof-flagged cover is told apart from a floor; a lamp on the upper
            // floor lights the floor (not "above the light"), while a floor over a
            // ground lamp is.
            field.Begin(0, 0, 8, 8);
            field.SetGround(3, 3, 0);
            field.SetRoof(3, 3, 20, roofFlag: false);
            field.SetRoof(5, 5, 24);
            Require(field.CoverZ(3, 3) == 20 && field.CoverZ(4, 3) == RealtimeLightField.NoBlock, "Cover is per cell at the floor's base Z");
            Require(!field.CoverIsRoofFlag(3, 3) && field.CoverIsRoofFlag(5, 5), "Floor cover and roof cover are told apart");
            Require(field.IsRoofed(3, 3), "An upper floor shades the cell under it like a roof");
            var upperLamp = new RealtimeLightField.Source(3, 3, 20, 3, Colors.White);
            field.Compute(0.0625f, new[] { upperLamp });
            Require(!field.IsAboveLight(3, 3, 20), "A floor with a lamp standing on it is lit by it");
            Require(!(20 < field.CoverZ(3, 3)), "A lamp standing on the floor is not under it");
            field.Begin(0, 0, 8, 8);
            field.SetGround(3, 3, 0);
            field.SetRoof(3, 3, 20, roofFlag: false);
            var groundLamp = new RealtimeLightField.Source(3, 3, 0, 3, Colors.White);
            field.Compute(0.0625f, new[] { groundLamp });
            Require(field.IsAboveLight(3, 3, 20), "A floor over a ground lamp is above the light");
            Require(0 < field.CoverZ(3, 3), "A ground lamp under the floor is covered");

            // Corners average their four cells.
            field.Begin(0, 0, 4, 4);
            field.Compute(1f, ReadOnlySpan<RealtimeLightField.Source>.Empty);
            Require(Math.Abs(field.Corner(2, 2).R - 1f) < 0.001f, "Corner of a flat field is the field");

            // A dim light saturates nothing, so the falloff itself is measurable.
            field.Begin(0, 0, 16, 16);
            field.Compute(0.0625f, new[] { new RealtimeLightField.Source(8, 8, 0, 6, new Color(0.3f, 0.3f, 0.3f)) });
            Require(field.Cell(8, 8).R > field.Cell(10, 8).R && field.Cell(10, 8).R > field.Cell(12, 8).R, "A dim light falls off cell by cell");

            // Brighter than white keeps its hue: an orange light at the source is orange, not yellow.
            field.Begin(0, 0, 8, 8);
            field.Compute(0.0625f, new[] { new RealtimeLightField.Source(4, 4, 0, 4, new Color(1f, 0.5f, 0f)) });
            Color hot = field.Cell(4, 4);
            Require(hot.R > 0.99f && hot.G < 0.75f && hot.G > hot.B, "A clipped cell is scaled by its brightest channel, hue kept");

            // A walking source moves its pool between tile completions. Its
            // quantized offset is part of the cache key now, so the reach map
            // is recomputed at the new sub-tile origin; crossing the seam does
            // not snap it.
            field.Begin(0, 0, 16, 16);
            var dim = new Color(0.3f, 0.2f, 0.1f);
            field.Compute(0.0625f, new[] { new RealtimeLightField.Source(8, 8, 0, 3, dim) });
            float before = field.Cell(10, 8).R;
            field.Compute(0.0625f, new[] { new RealtimeLightField.Source(8, 8, 0, 3, dim, 0.5f, 0f) });
            Require(field.LastComputed == 1 && field.Cell(10, 8).R > before + 0.02f, "Sub-tile motion moves the pool and rebuilds the reach");
            field.Compute(0.0625f, new[] { new RealtimeLightField.Source(8, 8, 0, 3, dim, 0.999f, 0f) });
            float seam = field.Cell(10, 8).R;
            field.Compute(0.0625f, new[] { new RealtimeLightField.Source(9, 8, 0, 3, dim) });
            Require(Math.Abs(field.Cell(10, 8).R - seam) < 0.001f, "Pool is continuous through a tile completion");
            Require(Math.Abs(field.Cell(13, 8).R - night.R) < 0.001f, "Local pool reaches ambient beyond its radius");

            // Falloff end points.
            Require(Math.Abs(RealtimeLightField.Falloff(0f, 5f) - 1f) < 0.001f && RealtimeLightField.Falloff(5f, 5f) < 0.001f, "Falloff is 1 at the source and 0 at the radius");

            CheckMovingSource(night);
            CheckReachCacheAging(night);
            CheckShadowSelection();
            CheckCursorPickStability();
            CheckCursorMotion();
            CheckWalls(night);
            CheckProfiles();
            CheckEffects(night);
            CheckGpuField();
            CheckDebug();

            GD.Print("[Realtime lights] PASS");
            return true;
        }
        catch (Exception e)
        {
            GD.PrintErr($"[Realtime lights] FAIL: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// A camera move must move the retained item without re-submitting the
    /// land/static arrays; the field still uploads; a structural change rebuilds.
    /// </summary>
    private static void CheckRetainedTarget()
    {
        using var parent = new Node();
        using var target = new RealtimeLightTarget();
        target.EnsureSize(parent, 64, 64);
        using Image image = Image.CreateEmpty(2, 2, false, Image.Format.Rgba8);
        using ImageTexture texture = ImageTexture.CreateFromImage(image);

        var viewA = new Transform2D(1f, 0f, 0f, 1f, 10f, 20f);
        var offsetA = new Vector2(100f, 200f);
        target.BeginGeometry(RealtimeLightTarget.AnchoredView(viewA, offsetA), Colors.White);
        byte[] bytes = new byte[16];
        target.SetField(bytes, 2, 2, 0, 0, 1, 1, Colors.White);
        target.AddLand(new Vector2(0, 0), new Vector2(22, 0), new Vector2(22, 22), new Vector2(0, 22),
            Colors.White, Colors.White, Colors.White, Colors.White);
        target.AddSprite(new Rect2(0, 0, 2, 2), texture, new Rect2(0, 0, 2, 2),
            Colors.White, Colors.White, Colors.White, Colors.White);
        target.End();

        int quads = target.LastQuads, sprites = target.LastSprites;
        int builds = target.GeometryBuilds, adds = target.GeometryAdds;
        Require(quads == 1 && sprites == 1 && adds >= 2, "A rebuilt target submits its land and sprite arrays");

        var viewB = new Transform2D(1f, 0f, 0f, 1f, 30f, 40f);
        var offsetB = new Vector2(140f, 170f);
        Transform2D anchoredB = RealtimeLightTarget.AnchoredView(viewB, offsetB);
        target.SetView(anchoredB, Colors.Black);
        Require(target.ViewTransform == anchoredB, "SetView applies the new camera transform");
        Require(target.LastQuads == quads && target.LastSprites == sprites,
            "A camera move leaves the retained quads and sprites alone");
        Require(target.GeometryBuilds == builds && target.GeometryAdds == adds,
            "A camera move submits no geometry (no CanvasItemAdd calls)");

        int uploads = target.FieldUploads;
        bytes[0] = 3;
        target.SetField(bytes, 2, 2, 0, 0, 1, 1, Colors.White);
        Require(target.FieldUploads == uploads + 1, "An idle frame still uploads its field texture");
        Require(target.GeometryBuilds == builds && target.GeometryAdds == adds,
            "An idle frame updates the field without rebuilding geometry");

        // The retained transform maps a world point exactly like the world
        // draw's view * (world - offset).
        var world = new Vector2(1234f, 5678f);
        Vector2 expected = viewB * (world - offsetB);
        Require((anchoredB * world).IsEqualApprox(expected),
            "The retained transform matches view * (world - offset)");

        target.BeginGeometry(anchoredB, Colors.White);
        target.AddLand(new Vector2(0, 0), new Vector2(22, 0), new Vector2(22, 22), new Vector2(0, 22),
            Colors.White, Colors.White, Colors.White, Colors.White);
        target.End();
        Require(target.GeometryBuilds == builds + 1 && target.GeometryAdds == adds + 1,
            "A structural change rebuilds and re-submits the geometry");

        // The commit point is End(): an abandoned rebuild leaves the last
        // complete build presented, so the light never blanks for a frame.
        int commits = target.GeometryBuilds, addsAfter = target.GeometryAdds;
        target.BeginGeometry(anchoredB, Colors.Black);
        target.AddLand(new Vector2(0, 0), new Vector2(22, 0), new Vector2(22, 22), new Vector2(0, 22),
            Colors.White, Colors.White, Colors.White, Colors.White);
        Require(target.Rebuilding, "A geometry rebuild stays pending until End");
        Require(target.GeometryBuilds == commits && target.GeometryAdds == addsAfter,
            "An abandoned rebuild commits nothing to the target");
        target.End();
        Require(!target.Rebuilding && target.GeometryBuilds == commits + 1,
            "End commits the pending rebuild");
    }

    /// <summary>
    /// A sub-tile source offset must recompute the reach and move the wall
    /// shadow; the cache key cannot reuse the old tile's map.
    /// </summary>
    private static void CheckMovingSource(Color night)
    {
        var field = new RealtimeLightField();
        field.Begin(0, 0, 16, 16);
        // Wall along X at y = 10.5 on tile (11,10), between source and target.
        field.AddEdge(11, 10, true, 0.5f, 20);

        var clear = new RealtimeLightField.Source(
            10, 9, 0, 4, Colors.White, 0f, 0.5f);
        field.Compute(0.0625f, new[] { clear });
        float clearR = field.FineAt(11.5f, 11.5f).R;

        // A 1/4-tile X move puts the ray through the wall; quantized to 2/8.
        var blocked = new RealtimeLightField.Source(
            10, 9, 0, 4, Colors.White, 0.25f, 0.5f);
        field.Compute(0.0625f, new[] { blocked });
        float blockedR = field.FineAt(11.5f, 11.5f).R;

        Require(field.LastComputed == 1,
            "A quantized sub-tile offset recomputes the reach");
        Require(clearR > night.R + 0.05f,
            "The clear ray lights the target cell");
        Require(blockedR < clearR - 0.05f,
            "A sub-tile offset changes the wall shadow");

        RealtimeLightEffects.SetCursor(10.5f, 10.25f, 0, 3, Colors.White);
        Require(Math.Abs(RealtimeLightEffects.CursorX - 10.5f) < 0.0001f
            && Math.Abs(RealtimeLightEffects.CursorY - 10.25f) < 0.0001f,
            "SetCursor keeps a fractional cursor position");
        RealtimeLightEffects.SetCursor(7f, 8f, 0, 3, Colors.White);
        Require(Math.Abs(RealtimeLightEffects.CursorX - 7f) < 0.0001f
            && Math.Abs(RealtimeLightEffects.CursorY - 8f) < 0.0001f,
            "SetCursor still accepts integer tiles");
        RealtimeLightEffects.ClearCursor();
    }

    /// <summary>
    /// A source that moves sub-tile (the cursor light, a carried lamp) leaves
    /// one reach-cache key per 1/8 tile. The cache must age those abandoned
    /// keys out, never clear itself: a clear recomputed every stationary lamp
    /// in one frame, which is the periodic 30 ms light hitch. The speed path
    /// (ADR-0048) never calls Prepare, so it had no aging at all.
    /// </summary>
    private static void CheckReachCacheAging(Color night)
    {
        var field = new RealtimeLightField();
        field.Begin(0, 0, 16, 16);
        var lampA = new RealtimeLightField.Source(3, 3, 0, 1, night);
        var lampB = new RealtimeLightField.Source(12, 12, 0, 1, night);

        int worst = 0;
        for (int frame = 0; frame < 520; frame++)
        {
            // One new sub-tile cursor key every frame, plus the two stationary
            // lamps: the cursor trail overflows the 512-entry cap many times.
            var cursor = new RealtimeLightField.Source(8, 8, 0, 1, night,
                frame * 0.125f, 0f);
            field.BeginSpeedReach();
            field.GetSpeedReach(in lampA);
            field.GetSpeedReach(in lampB);
            field.GetSpeedReach(in cursor);
            if (frame > 0) worst = Math.Max(worst, field.LastComputed);
        }

        Require(worst <= 1,
            $"Sub-tile cache churn never recomputes the stationary lamps (worst {worst} in a frame)");
        Require(field.SpeedCacheCount <= 512,
            $"The reach cache stays bounded ({field.SpeedCacheCount} entries)");

        // The canvas path ages the same way: its cue keys must not grow without
        // bound or make every lamp recompute together.
        field.Begin(0, 0, 16, 16);
        int worstCanvas = 0;
        for (int frame = 0; frame < 520; frame++)
        {
            var cursor = new RealtimeLightField.Source(8, 8, 0, 1, night,
                frame * 0.125f, 0f);
            field.Compute(0.0625f, new[] { lampA, lampB, cursor });
            if (frame > 0) worstCanvas = Math.Max(worstCanvas, field.LastComputed);
        }

        Require(worstCanvas <= 1,
            $"The canvas reach cache never recomputes the stationary lamps (worst {worstCanvas})");
        Require(field.CacheCount <= 512,
            $"The canvas reach cache stays bounded ({field.CacheCount} entries)");
    }

    /// <summary>
    /// The polar/structural lamp selection must be sticky: a marginal distance
    /// change cannot swap two near-equal lamps every frame, because the lamp
    /// that drops out loses its polar reach and structural certification for
    /// that frame (it flickers). A clearly closer lamp still wins. Matching is
    /// by lamp position, so a re-sorted source list cannot move the bonus.
    /// </summary>
    private static void CheckShadowSelection()
    {
        System.Numerics.Vector3 zero = System.Numerics.Vector3.Zero;
        Span<GUO.Renderer.SpeedMode.Shadows.ShadowLamp> lamps = stackalloc GUO.Renderer.SpeedMode.Shadows.ShadowLamp[3];
        lamps[0] = new(new System.Numerics.Vector3(10f, 0, 0), 4, 0);
        lamps[1] = new(new System.Numerics.Vector3(10.3f, 0, 0), 4, 1);
        lamps[2] = new(new System.Numerics.Vector3(10.6f, 0, 0), 4, 2);
        Span<int> first = stackalloc int[2];
        Require(GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(lamps, zero, 2, first) == 2
            && first[0] == 0 && first[1] == 1, "The two nearest lamps are selected");

        // Two stationary lamps on opposite sides. The viewer (or a mobile
        // observer) moving between them makes their distances cross: without
        // history the one slot flips.
        Span<GUO.Renderer.SpeedMode.Shadows.ShadowLamp> pair = stackalloc GUO.Renderer.SpeedMode.Shadows.ShadowLamp[2];
        pair[0] = new(new System.Numerics.Vector3(10f, 0, 0), 4, 0);
        pair[1] = new(new System.Numerics.Vector3(-10.3f, 0, 0), 4, 1);
        var nearA = new System.Numerics.Vector3(0f, 0, 0);      // A is nearer
        var between = new System.Numerics.Vector3(-0.5f, 0, 0); // B is now nearer
        var farB = new System.Numerics.Vector3(-9f, 0, 0);      // B is clearly nearer
        Span<int> slot = stackalloc int[1];
        Require(GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(pair, nearA, 1, slot) == 1 && slot[0] == 0,
            "One slot goes to the nearer lamp");
        GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(pair, between, 1, slot);
        Require(slot[0] == 1, "Without history a marginal viewer move swaps the slot");

        // The history is last frame's winning lamp position, so the bonus stays
        // with the same physical lamp even when the source list is re-sorted.
        Span<System.Numerics.Vector3> previous = stackalloc System.Numerics.Vector3[1];
        previous[0] = pair[0].Position;
        GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(pair, between, 1, slot,
            ReadOnlySpan<System.Numerics.Vector3>.Empty, previous);
        Require(slot[0] == 0, "A previous winner at a marginal distance keeps its place (no every-frame swap)");
        GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(pair, farB, 1, slot,
            ReadOnlySpan<System.Numerics.Vector3>.Empty, previous);
        Require(slot[0] == 1, "A clearly closer lamp still displaces the previous winner");

        // Equal relevance with one slot: the previously included lamp keeps it,
        // and the order is total (both span orders resolve to the same lamp).
        Span<GUO.Renderer.SpeedMode.Shadows.ShadowLamp> tie = stackalloc GUO.Renderer.SpeedMode.Shadows.ShadowLamp[2];
        tie[0] = new(new System.Numerics.Vector3(0, 10f, 0), 3, 0);
        tie[1] = new(new System.Numerics.Vector3(10f, 0, 0), 3, 1);
        Span<int> capOne = stackalloc int[1];
        Require(GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(tie, zero, 1, capOne) == 1,
            "One slot is filled");
        int withoutHistory = capOne[0];
        Span<System.Numerics.Vector3> onePrevious = stackalloc System.Numerics.Vector3[1];
        onePrevious[0] = tie[1 - withoutHistory].Position; // the one that just lost
        GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(tie, zero, 1, capOne,
            ReadOnlySpan<System.Numerics.Vector3>.Empty, onePrevious);
        Require(capOne[0] == 1 - withoutHistory,
            "With equal relevance the previously included lamp keeps the single slot");

        Span<int> a1 = stackalloc int[1], a2 = stackalloc int[1];
        GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(tie, zero, 1, a1);
        Span<GUO.Renderer.SpeedMode.Shadows.ShadowLamp> reversed = stackalloc GUO.Renderer.SpeedMode.Shadows.ShadowLamp[2];
        reversed[0] = tie[1]; reversed[1] = tie[0];
        GUO.Renderer.SpeedMode.Shadows.PolarShadowGeometry.Select(reversed, zero, 1, a2);
        Require(tie[a1[0]].Position == reversed[a2[0]].Position,
            "Equal-distance lamps resolve to the same lamp in either span order");
    }

    /// <summary>
    /// The pointer light must not follow a one-frame hover-pick flip: a raw
    /// A/B/A/B alternation for 100 frames must leave the accepted target (the
    /// player) still, so the source set does not churn; a target stable for
    /// three frames must move it exactly once. Identity is the object
    /// reference, and the frame number is explicit, so a second call in the
    /// same frame cannot shorten the count.
    /// </summary>
    private static void CheckCursorPickStability()
    {
        object player = new object(), lamp = new object(), mobile = new object();

        var pick = new RealtimeLightEffects.PickHysteresis();
        object accepted = player;
        int moves = 0, acceptedFrameMoves = 0;
        for (ulong frame = 1; frame <= 100; frame++)
        {
            object raw = frame % 2 == 0 ? player : lamp;
            if (pick.Accept(raw, frame))
            {
                acceptedFrameMoves++;
                if (!ReferenceEquals(raw, accepted)) { accepted = raw; moves++; }
            }
        }

        Require(acceptedFrameMoves == 0 && moves == 0,
            $"An alternating hover pick never moves the cursor light (100 frames, {moves} moves)");

        // A second call in the same frame must not shorten the count.
        pick.Reset();
        accepted = player;
        moves = 0;
        for (ulong frame = 1; frame <= 3; frame++)
        {
            if (pick.Accept(lamp, frame)) { if (!ReferenceEquals(lamp, accepted)) { accepted = lamp; moves++; } }
            if (pick.Accept(lamp, frame)) { if (!ReferenceEquals(lamp, accepted)) { accepted = lamp; moves++; } }
        }

        Require(moves == 1 && ReferenceEquals(accepted, lamp),
            "A target stable for three frames moves the light exactly once, even with two calls per frame");

        // Two different objects must never compare equal (no hash identity).
        var fresh = new RealtimeLightEffects.PickHysteresis();
        Require(!fresh.Accept(player, 10), "First sighting of a target does not win");
        Require(!fresh.Accept(mobile, 11), "A different object resets the count");
        Require(!fresh.Accept(mobile, 12), "Two frames is not enough");
        Require(fresh.Accept(mobile, 13), "The third consecutive frame wins");
    }

    /// <summary>
    /// The pointer light must not blink while the mouse moves. The hover pick is
    /// rebuilt only on a gathered frame (the render list is reused untouched
    /// while nothing structural moves), so most drawn frames report "no pick"
    /// even with the mouse over an object. A hundred frames of a cursor moving
    /// one sub-tile per frame, with only one gathered frame in three, must keep
    /// the cursor source present every frame, at its stable id, with no energy
    /// dip and no present/absent toggle. A fresh miss repeated three times
    /// (moving onto empty ground) still clears it.
    /// </summary>
    private static void CheckCursorMotion()
    {
        RealtimeLightEffects.Clear();
        RealtimeLightEffects.ClearCursor();
        object lamp = new object();
        var hold = new RealtimeLightEffects.CursorPickHold();
        var into = new RealtimeLightField.Source[4];

        int present = 0, toggles = 0, firstOn = 0;
        float floor = float.MaxValue;
        bool last = false;
        for (int frame = 1; frame <= 100; frame++)
        {
            // One gather per three drawn frames: the world is still, so the
            // render list (and with it the hover pick) is cached in between.
            bool pickFresh = frame % 3 == 0;
            hold.Update(pickFresh, pickFresh ? lamp : null, (ulong)frame, out _);

            bool on = hold.Target != null;
            if (on)
            {
                present++;
                if (firstOn == 0) firstOn = frame;
            }
            if (firstOn > 0 && frame > firstOn && on != last) toggles++;
            last = on;

            if (on)
            {
                // One sub-tile step per frame, as the mouse crosses the sprite.
                float x = 10f + frame * 0.125f;
                float y = 10f + frame * 0.125f;
                RealtimeLightEffects.SetCursor(x, y, 0, 3, Colors.White, LightCurve.E, 0.9f);
                int count = RealtimeLightEffects.Collect(1000u + (uint)frame, into, 0);
                Require(count == 1, $"frame {frame}: the cursor source is present");
                Require(into[0].Id == RealtimeLightEffects.CursorSourceId, $"frame {frame}: the cursor id is stable");
                Require(Math.Abs((into[0].X + into[0].OffsetX) - x) < 0.001f
                    && Math.Abs((into[0].Y + into[0].OffsetY) - y) < 0.001f,
                    $"frame {frame}: the cursor source follows the sub-tile position");
                floor = MathF.Min(floor, into[0].Energy);
            }
        }

        Require(firstOn > 0 && firstOn <= 7,
            $"The cursor is accepted within three gathered frames (first present on frame {firstOn})");
        Require(present == 100 - firstOn + 1,
            $"A moving cursor stays present every frame after the first accept ({present} of {100 - firstOn + 1})");
        Require(toggles == 0, $"A moving cursor never toggles present/absent ({toggles} toggles)");
        Require(floor >= 0.9f - 0.0001f, $"The cursor energy never dips after the first accept (min {floor:0.000})");

        // Two fresh misses are a flaky pick, not a mouse that left: keep it.
        Require(hold.Update(true, null, 101, out _) && hold.Update(true, null, 102, out _),
            "A held cursor survives two fresh misses");
        // The third fresh miss is empty ground: let it go.
        Require(!hold.Update(true, null, 103, out _),
            "Three fresh misses clear the held cursor");
        Require(hold.Target == null, "The cleared cursor holds nothing");

        // A hovered lamp is a different object: three gathers before it wins.
        Require(!hold.Update(true, lamp, 200, out bool won1) && !won1, "First sighting does not win");
        Require(!hold.Update(true, lamp, 201, out bool won2) && !won2, "Second sighting does not win");
        Require(hold.Update(true, lamp, 203, out bool won3) && won3,
            "The third gathered sighting wins (a cached frame in between does not count)");

        RealtimeLightEffects.ClearCursor();
        RealtimeLightEffects.Clear();
    }

    /// <summary>Wall lines, their two sides, shadows behind blockers, wall lamps and the per-pixel samples.</summary>
    private static void CheckWalls(Color night)
    {
        // Art classification: a "\" wall, a "/" wall, a "V" corner, and a blob that is no wall.
        Require(Wall(c => c - 10).Count == 1 && Wall(c => c - 10).First.AlongX, "A \\ silhouette is a wall along X");
        Require(Wall(c => 40 - c).Count == 1 && !Wall(c => 40 - c).First.AlongX, "A / silhouette is a wall along Y");
        WallFaces v = Wall(c => c < 22 ? c + 10 : 54 - c);
        Require(v.Count == 2 && v.First.AlongX && !v.Second.AlongX && v.First.To == v.Second.From, "A V silhouette is a corner: two faces split at a column");
        Require(Wall(c => (c * 7919) % 23 + 10).Count == 0, "A ragged silhouette is no wall plane");
        // Line placement: a "\" whose base runs through the tile's middle (box Y = X) is the line y + 0.5.
        WallFaces middle = Wall(c => c + 55);
        Require(middle.Count == 1 && Math.Abs(middle.First.Offset - 0.5f) < 0.05f, "A \\ base through the tile's middle is on its middle line");

        // A wall along X on y = 10.5 across the grid; a light 3 south of it.
        var field = new RealtimeLightField();
        field.Begin(0, 0, 32, 32);
        for (int x = 0; x < 32; x++) field.AddEdge(x, 10, true, 0.5f, 20);
        field.Compute(0.0625f, new[] { new RealtimeLightField.Source(16, 13, 0, 6, Colors.White) });
        Require(field.FineAt(16.5f, 10.85f).R > night.R + 0.1f, "The face toward the light is lit");
        Require(Math.Abs(field.FineAt(16.5f, 10.1f).R - night.R) < 0.03f, "The far side of the wall is dark");
        Require(Math.Abs(field.FineAt(16.5f, 8.5f).R - night.R) < 0.02f, "Nothing reaches past the wall");
        // The same wall lit from the north: its south face (the shown one) is dark.
        field.Compute(0.0625f, new[] { new RealtimeLightField.Source(16, 7, 0, 6, Colors.White) });
        Require(Math.Abs(field.FineAt(16.5f, 10.85f).R - night.R) < 0.03f && field.FineAt(16.5f, 10.1f).R > night.R + 0.1f, "A wall's faces take the light of their own side");
        // Per-pixel falloff along the face: brighter in front of the light than off to the side.
        field.Compute(0.0625f, new[] { new RealtimeLightField.Source(16, 13, 0, 6, new Color(0.3f, 0.3f, 0.3f)) });
        Require(field.FineAt(16.5f, 10.85f).R > field.FineAt(19.5f, 10.85f).R + 0.02f
            && field.FineAt(19.5f, 10.85f).R > field.FineAt(21.5f, 10.85f).R, "Light falls off along the face as it does on the ground");
        Require(field.FineAt(16.25f, 12f).R != field.FineAt(16.75f, 12f).R || field.FineScale > 1, "Samples finer than a tile");

        // A post (a whole-tile blocker) throws a shadow wedge behind it.
        field.Begin(0, 0, 32, 32);
        field.AddBlocker(16, 15, 20);
        field.Compute(0.0625f, new[] { new RealtimeLightField.Source(16, 13, 0, 6, Colors.White) });
        Require(Math.Abs(field.FineAt(16.5f, 17.5f).R - night.R) < 0.03f, "Behind a post is its shadow");
        Require(field.FineAt(18.5f, 15.5f).R > night.R + 0.1f, "Beside the post is lit");

        // A lamp on a wall's tile shines from the shown face, not from inside it.
        field.Begin(0, 0, 16, 16);
        field.AddEdge(5, 5, true, 0.5f, 20);
        Require(Math.Abs(field.LightOrigin(5, 5).Y - (5.5f + RealtimeLightField.WallLampStandoff)) < 0.001f
            && Math.Abs(field.LightOrigin(4, 5).Y - 5.5f) < 0.001f, "A wall lamp stands off its wall on the shown side");

        // The texture carries the samples: sqrt(v / 8) encoded, decoded c * c * 8.
        field.Begin(0, 0, 4, 4);
        field.Compute(1f, ReadOnlySpan<RealtimeLightField.Source>.Empty);
        var rgba = new byte[field.FineWidth * field.FineHeight * 4];
        field.FillTexture(rgba);
        float decoded = rgba[0] / 255f * (rgba[0] / 255f) * RealtimeLightField.TextureRange;
        Require(Math.Abs(decoded - 1f) < 0.03f && rgba[3] == 255, "The field texture decodes to the field");
    }

    /// <summary>
    /// ADR-0039 GPU field fixture: a small prepared field computed on a local
    /// RenderingDevice must match the CPU field's RGBA8 texture, and a null
    /// device must fail closed to the CPU path.
    /// </summary>
    private static void CheckGpuField()
    {
        // A wall, a warm light behind it and a second light on the open side:
        // the fixture exercises reach occlusion, two curves, falloff, energy
        // and a sub-tile offset.
        static RealtimeLightField Build(out RealtimeLightField.Source[] sources)
        {
            var field = new RealtimeLightField();
            field.Begin(0, 0, 16, 16);
            for (int y = 0; y < 16; y++) field.AddBlocker(8, y, 20);
            sources = new[]
            {
                new RealtimeLightField.Source(5, 6, 0, 5, new Color(1f, 0.72f, 0.38f), 0.25f, 0.125f),
                new RealtimeLightField.Source(12, 4, 10, 4, new Color(0.4f, 0.6f, 1f), curve: LightCurve.E, energy: 1.3f),
            };
            return field;
        }

        RealtimeLightField prepared = Build(out RealtimeLightField.Source[] sources);
        prepared.Prepare(0.0625f, sources);
        RealtimeLightFieldGpu.PendingFrame frame = RealtimeLightFieldGpu.PendingFrame.Capture(prepared);
        try
        {
            // The gump readout still works after a GPU-only Prepare.
            Require(prepared.Cell(5, 6).R > prepared.Cell(2, 2).R + 0.05f,
                "Cell readout rebuilds from the prepared maps");

            // No device: fail closed to the CPU field, never a blank texture.
            Require(!RealtimeLightFieldGpu.TryComputeOnDevice(null, frame, out _, out string reason)
                && !string.IsNullOrEmpty(reason), "GPU field falls back when the RenderingDevice is null");

            // Idle gate: unchanged inputs never submit or dispatch.
            Require(!RealtimeLightFieldGpu.ShouldDispatch(fieldChanged: false, failed: false)
                && RealtimeLightFieldGpu.ShouldDispatch(fieldChanged: true, failed: false)
                && !RealtimeLightFieldGpu.ShouldDispatch(fieldChanged: true, failed: true),
                "Idle frames do not dispatch and a failed GPU pass stays on the CPU");

            RD device = RenderingServer.CreateLocalRenderingDevice();
            if (device == null)
            {
                GD.Print("[Realtime lights] GPU field fixture skipped: no local RenderingDevice; CPU fallback checked");
                return;
            }

            try
            {
                Require(RealtimeLightFieldGpu.TryComputeOnDevice(device, frame, out byte[] gpu, out string error),
                    "GPU field computes: " + error);

                RealtimeLightField cpu = Build(out RealtimeLightField.Source[] cpuSources);
                cpu.Compute(0.0625f, cpuSources);
                var cpuBytes = new byte[cpu.FineWidth * cpu.FineHeight * 4];
                cpu.FillTexture(cpuBytes);
                Require(gpu.Length == cpuBytes.Length, "GPU and CPU fields have the same size");

                int maxDiff = 0, overTwo = 0;
                for (int i = 0; i < cpuBytes.Length; i++)
                {
                    int diff = Math.Abs(gpu[i] - cpuBytes[i]);
                    maxDiff = Math.Max(maxDiff, diff);
                    if (diff > 2) overTwo++;
                }

                Require(maxDiff <= 2 && overTwo == 0,
                    $"GPU field matches the CPU field (max channel diff {maxDiff})");
                GD.Print($"[Realtime lights] GPU field fixture: max channel diff {maxDiff}, over-2 {overTwo}");
                int f = cpu.FineScale, fw = cpu.FineWidth;
                int at = ((6 * f + f / 2) * fw + 5 * f + f / 2) * 4;
                float decoded = gpu[at] / 255f * (gpu[at] / 255f) * RealtimeLightField.TextureRange;
                Require(decoded > 0.2f && gpu[at + 3] == 255, "GPU field carries a lit sample and an opaque alpha");
            }
            finally
            {
                device.Free();
            }
        }
        finally
        {
            frame.Return();
        }
    }

    private static WallFaces Wall(Func<int, int> bottom) => WallFaces.Classify(Silhouette(44, 100, bottom), 44, 100);

    /// <summary>A 44-wide art whose column c is opaque from row 0 down to row bottom(c).</summary>
    private static uint[] Silhouette(int width, int height, Func<int, int> bottom)
    {
        var px = new uint[width * height];
        for (int c = 0; c < width; c++)
        {
            int b = Math.Clamp(bottom(c), 0, height - 1);
            for (int r = 0; r <= b; r++) px[r * width + c] = 0xFF808080;
        }
        return px;
    }

    /// <summary>The light profile file and the A..E curves.</summary>
    private static void CheckProfiles()
    {
        // Every curve: 1 at the source, 0 at the radius, never rising.
        foreach (LightCurve c in new[] { LightCurve.A, LightCurve.B, LightCurve.C, LightCurve.D, LightCurve.E })
        {
            Require(Math.Abs(RealtimeLightProfiles.Evaluate(c, 0f) - 1f) < 0.001f, $"Curve {c} is 1 at the source");
            Require(RealtimeLightProfiles.Evaluate(c, 1f) < 0.001f, $"Curve {c} is 0 at the radius");
            float last = 1f;
            for (int i = 1; i <= 20; i++)
            {
                float v = RealtimeLightProfiles.Evaluate(c, i / 20f);
                Require(v <= last + 0.0001f, $"Curve {c} never rises");
                last = v;
            }
        }

        Require(Math.Abs(RealtimeLightField.Falloff(2f, 5f, LightCurve.B) - RealtimeLightField.Falloff(2f, 5f)) < 0.0001f, "Curve B is the shipped falloff");
        Require(RealtimeLightProfiles.Evaluate(LightCurve.C, 0.5f) < RealtimeLightProfiles.Evaluate(LightCurve.D, 0.5f), "C has a hotter core than D");
        Require(Math.Abs(RealtimeLightProfiles.Evaluate(LightCurve.E, 0.5f) - 1f) < 0.001f, "E holds its plateau");

        // The built-in default overrides nothing.
        var builtIn = RealtimeLightProfiles.BuiltIn();
        LightProfile none = builtIn.Resolve(0x0A0F, 1);
        Require(none.Radius == 0 && none.RadiusScale == 0f && none.Color == null && none.Energy == 0f && none.Curve == null, "Built-in profile overrides nothing");

        // A file: default, light id, item, custom curve; item over light over default.
        var p = RealtimeLightProfiles.Parse(@"{
            // comments are allowed
            ""version"": 1,
            ""curves"": { ""ember"": [1, 0.4, 0.1, 0] },
            ""default"": { ""curve"": ""D"" },
            ""lights"": { ""2"": { ""radius"": 4, ""energy"": 1.5 } },
            ""items"": {
                ""0x0A0F"": { ""color"": ""#FF8000"", ""curve"": ""C"", ""note"": ""candle"" },
                ""2576"": { ""curve"": ""ember"", ""radiusScale"": 0.5 },
            }
        }");
        Require(p.ItemCount == 2 && p.LightCount == 1, "Profile file entries are read");
        LightProfile candle = p.Resolve(0x0A0F, 2);
        Require(candle.Curve == LightCurve.C && candle.Radius == 4 && Math.Abs(candle.Energy - 1.5f) < 0.001f, "Item entry lies over the light id entry");
        Require(candle.Color.HasValue && candle.Color.Value.R > 0.99f && Math.Abs(candle.Color.Value.G - 0.5f) < 0.01f, "Colour is #RRGGBB");
        Require(p.Resolve(0x1234, 9).Curve == LightCurve.D, "Unlisted lights take the file default");
        LightProfile ember = p.Resolve(2576, 9);
        Require(ember.Curve == LightCurve.Custom && Math.Abs(ember.RadiusScale - 0.5f) < 0.001f, "A named curve is a custom curve");
        float[] samples = p.CustomCurve(ember.CustomCurve);
        Require(samples != null && samples.Length == RealtimeLightProfiles.CurveSamples && samples[^1] == 0f, "Custom curves are resampled and end at 0");
        Require(Math.Abs(RealtimeLightProfiles.Evaluate(LightCurve.Custom, 1f / 3f, samples) - 0.4f) < 0.02f, "Custom curve passes its samples");

        // A broken or missing file is the built-in default, with the reason.
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "guo_light_profiles_probe");
        System.IO.Directory.CreateDirectory(dir);
        string bad = System.IO.Path.Combine(dir, "bad.json");
        System.IO.File.WriteAllText(bad, "{ \"items\": { \"0x10\": { \"curve\": \"Z\" } } }");
        var fallback = RealtimeLightProfiles.Load(bad);
        Require(fallback.Error != null && fallback.ItemCount == 0 && fallback.Source == "built-in", "A bad file falls back to the built-in default");
        var missing = RealtimeLightProfiles.Load(System.IO.Path.Combine(dir, "missing.json"));
        Require(missing.ItemCount == 0 && missing.Error != null, "A missing file falls back to the built-in default");
        Require(RealtimeLightProfiles.Load(bad).Resolve(0x10, 0).Curve == null, "Fallback keeps every offer as it was");

        // A profiled source shapes the field: E holds full strength further out than B.
        var field = new RealtimeLightField();
        var dim = new Color(0.3f, 0.3f, 0.3f);
        field.Begin(0, 0, 16, 16);
        field.Compute(0.0625f, new[] { new RealtimeLightField.Source(8, 8, 0, 6, dim) });
        float b = field.Cell(11, 8).R;
        field.Compute(0.0625f, new[] { new RealtimeLightField.Source(8, 8, 0, 6, dim, curve: LightCurve.E) });
        Require(field.LastComputed == 0 && field.Cell(11, 8).R > b + 0.02f, "A curve changes the pool, not the cached visibility");
        field.Compute(0.0625f, new[] { new RealtimeLightField.Source(8, 8, 0, 6, dim, energy: 1.1f) });
        Require(field.Cell(11, 8).R < b - 0.01f, "Energy scales the pool");
    }

    /// <summary>The spell-effect light hook.</summary>
    private static void CheckEffects(Color night)
    {
        RealtimeLightEffects.Clear();
        uint t = 1_000_000;
        int h = RealtimeLightEffects.Add(t, 8, 8, 0, 4, new Color(0.2f, 0.4f, 1f), 1000);
        Require(h > 0 && RealtimeLightEffects.Count == 1, "A temporary light is added");
        var into = new RealtimeLightField.Source[8];
        Require(RealtimeLightEffects.Collect(t + 100, into, 2) == 1 && into[2].X == 8 && into[2].Curve == LightCurve.E, "It is collected after the offers");
        Require(Math.Abs(into[2].Energy - RealtimeLightField.Energy * 0.1f) < 0.001f, "Fade-in is 10% at 100 ms");

        var field = new RealtimeLightField();
        field.Begin(0, 0, 16, 16);
        field.Compute(0.0625f, new ReadOnlySpan<RealtimeLightField.Source>(into, 2, 1));
        Color lit = field.Cell(9, 8);
        Require(lit.B > lit.R && lit.B > night.B + 0.1f, "A spell light tints the field in its colour");

        RealtimeLightEffects.Collect(t + 900, into, 0);
        Require(into[0].Energy < RealtimeLightField.Energy * 0.5f && into[0].Energy > 0f, "It fades over the end of its duration");
        Require(RealtimeLightEffects.Collect(t + 1000, into, 0) == 0 && RealtimeLightEffects.Count == 0, "It expires at its duration");

        int a = RealtimeLightEffects.Add(t, 1, 1, 0, 3, Colors.White, 5000);
        RealtimeLightEffects.Add(t, 2, 2, 0, 3, Colors.White, 5000, fadeOut: false);
        Require(RealtimeLightEffects.Remove(a) && !RealtimeLightEffects.Remove(a) && RealtimeLightEffects.Count == 1, "A handle puts its light out once");
        RealtimeLightEffects.Collect(t + 4999, into, 0);
        Require(Math.Abs(into[0].Energy - RealtimeLightField.Energy) < 0.001f, "No fade when asked for none");

        for (int i = 0; i < RealtimeLightEffects.MaxLights + 10; i++) RealtimeLightEffects.Add(t, i, 0, 0, 2, Colors.White, 5000);
        Require(RealtimeLightEffects.Count == RealtimeLightEffects.MaxLights, "The table is capped; the oldest go");
        Require(RealtimeLightEffects.Add(t, 0, 0, 0, 2, Colors.White, 0) == 0, "A zero duration adds nothing");
        RealtimeLightEffects.Clear();
        Require(RealtimeLightEffects.Count == 0, "Clear puts every light out");
    }

    /// <summary>The budget record, the dump and the pixel-to-tile readout.</summary>
    private static void CheckDebug()
    {
        RealtimeLightsDebug.Configure(false, null);
        Require(RealtimeLightsDebug.Record(new RealtimeLightsDebug.Budget(3, 1, 1, 0.1, 0.2, 0.3, 0.4)) == null, "Budget log is off without its flag");
        Require(RealtimeLightsDebug.Last.Lights == 3 && Math.Abs(RealtimeLightsDebug.Last.TotalMs - 1.0) < 1e-9, "The last budget is kept regardless");
        Require(!RealtimeLightsDebug.DumpDue(), "Dump is off without its flag");
        RealtimeLightsDebug.Configure(true, null);
        string line = RealtimeLightsDebug.Record(new RealtimeLightsDebug.Budget(5, 2, 1, 0.1, 0.2, 0.3, 0.4));
        Require(line != null && line.Contains("lights=5") && line.Contains("temp=2")
            && line.Contains("grid=0.100ms") && line.Contains("field=0.200ms")
            && line.Contains("geometry=0.300ms") && line.Contains("view=0.400ms")
            && line.Contains("total=1.000ms"), "Budget line carries count and each stage's real cost");
        RealtimeLightsDebug.Configure(false, null);

        // Pixel to tile: every tile's diamond centre maps back to the tile, at any Z.
        foreach (var (x, y, z) in new[] { (0, 0, 0), (1500, 1600, 0), (1500, 1600, 20), (3, 70, -5) })
        {
            float u = (x - y) * 22f, v = (x + y) * 22f - z * 4f;
            Require(RealtimeLightField.ScreenToTile(u, v, z) == (x, y), $"Pixel at tile {x},{y},{z} reads back");
            Require(RealtimeLightField.ScreenToTile(u + 20f, v, z) == (x, y) && RealtimeLightField.ScreenToTile(u, v + 10f, z) == (x, y), "Inside the diamond reads the tile");
            Require(RealtimeLightField.ScreenToTile(u + 22f, v + 23f, z) == (x + 1, y), "Past the lower-right edge is the next x");
        }

        // The ASCII dump: a lit room, a wall, the marked tile, a margin.
        var field = new RealtimeLightField();
        field.Begin(0, 0, 12, 6);
        for (int y = 0; y < 6; y++) field.AddBlocker(6, y, 20);
        field.SetRoof(2, 4, 20);
        var torch = new RealtimeLightField.Source(3, 2, 0, 3, Colors.White);
        field.Compute(0.0625f, new[] { torch });
        string dump = field.DumpAscii(new[] { torch }, (x, y) => x < 10, 1, 1);
        string[] rows = dump.Split('\n');
        Require(rows[0].StartsWith("# grid origin=0,0 size=12x6"), "Dump header names the grid");
        Require(rows.Length >= 9 && rows[2].Length == 12, "One row of 12 per tile row");
        Require(rows[2 + 2][3] == '*' && rows[2 + 1][1] == '@', "Source and mark are placed");
        Require(rows[2 + 0][6] == '#' && rows[2 + 4][2] == '^', "Walls and cover are drawn");
        Require(rows[2 + 0][10] == '.' && rows[2 + 0][11] == '.', "Cells outside the view are dots");
        Require(rows[2 + 2][4] > rows[2 + 2][8] || rows[2 + 2][8] == '0', "Lit cells read brighter than the far side of the wall");
        Require(dump.Contains("# light 3,2,0 r=3 curve=B"), "Dump lists its sources");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
