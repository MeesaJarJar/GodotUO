// SPDX-License-Identifier: BSD-2-Clause
namespace GUO.Host;

using System.Threading.Tasks;
using Godot;
using GUO.Renderer;

public partial class BatcherProbe
{
    /// <summary>
    /// A chunk layer can be disposed after its mesh command was retained. The
    /// next frame must not submit the freed RID: the mesh wrapper is kept alive
    /// for two frames with its surfaces cleared, and every CanvasMesh caller
    /// skips a wrapper that is no longer live.
    /// </summary>
    private async Task VerifyStaleMeshGuard(UltimaBatcher2D batcher, SubViewport viewport)
    {
        bool oldRetain = UltimaBatcher2D.RetainCanvas;
        using var image = Image.CreateEmpty(2, 2, false, Image.Format.Rgba8);
        image.Fill(Colors.White);
        using var texture = ImageTexture.CreateFromImage(image);
        var layer = new MeshLayer();
        ArrayMesh firstRun = null;

        try
        {
            UltimaBatcher2D.RetainCanvas = true;
            FillMeshLayer(layer, texture, 0, 0);

            long beforeSubmit = RetainedCanvasCommands.Submitted;
            batcher.BeginFrame();
            batcher.Begin();
            batcher.DrawMeshLayer(layer);
            batcher.End();
            firstRun = layer.GetRunMesh(0);
            CheckThat("stale mesh fixture drew through the retained stream",
                RetainedCanvasCommands.Submitted > beforeSubmit
                && layer.VisibleRunCount > 0
                && firstRun != null && firstRun.GetRid().IsValid,
                "retained mesh accepted");

            layer.Reset();
            layer.Dispose();
            CheckThat("disposed chunk mesh keeps a live RID for the retained frame",
                firstRun != null && GodotObject.IsInstanceValid(firstRun)
                && firstRun.GetRid().IsValid,
                "surfaces cleared, wrapper retired");

            // The unload frame: the old item is cleared or hidden, not drawn
            // with the now-empty mesh.
            batcher.BeginFrame();
            batcher.Begin();
            batcher.End();
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            // Retire delay: two BeginFrames plus process frames.
            for (int i = 0; i < 3; i++)
            {
                batcher.BeginFrame();
                batcher.Begin();
                batcher.End();
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }

            CheckThat("retired chunk mesh RID is released after the grace frames",
                firstRun == null || !GodotObject.IsInstanceValid(firstRun),
                "wrapper disposed after the retained owner moved on");

            long skips = UltimaBatcher2D.StaleMeshSkips;
            long invalid = UltimaBatcher2D.InvalidMeshSubmits;
            batcher.BeginFrame();
            batcher.Begin();
            batcher.DrawLayerMesh(firstRun, texture);
            batcher.End();
            CheckThat("stale mesh is skipped before CanvasMesh",
                UltimaBatcher2D.StaleMeshSkips > skips
                && UltimaBatcher2D.InvalidMeshSubmits == invalid,
                "no invalid RID submitted");

            // Pool/reuse after disposal: the same layer object must rebuild a
            // fresh live mesh rather than replay the retired one.
            FillMeshLayer(layer, texture, 1, 1);
            ArrayMesh rebuilt = layer.GetRunMesh(0);
            CheckThat("pooled chunk mesh rebuilds after disposal",
                rebuilt != null && rebuilt.GetRid().IsValid
                && !ReferenceEquals(rebuilt, firstRun),
                "new mesh RID");
            batcher.BeginFrame();
            batcher.Begin();
            int drawn = batcher.DrawMeshLayer(layer);
            batcher.End();
            CheckThat("reused chunk mesh draws again", drawn == 1,
                $"{drawn} sprites");
        }
        finally
        {
            layer.Reset();
            layer.Dispose();
            UltimaBatcher2D.RetainCanvas = oldRetain;
            // Let the queue drain while the probe still owns a batcher.
            batcher.BeginFrame();
            batcher.Begin();
            batcher.End();
        }
    }

    private static void FillMeshLayer(MeshLayer layer, Texture2D texture, int x, int y)
    {
        layer.EnsureCapacity(1);
        layer.Count = 1;
        layer.WriteQuadAt(0, texture, new GUO.Compat.Rectangle(0, 0, 2, 2),
            x, y, ShaderHueTranslator.GetHueVector(0), 0f);
        layer.ResetVisibility();
        layer.SetVisible(0, 0xFF);
        layer.BuildVisibleIndices();
    }
}
