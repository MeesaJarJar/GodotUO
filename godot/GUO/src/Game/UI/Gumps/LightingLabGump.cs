// SPDX-License-Identifier: BSD-2-Clause

using GUO.Configuration;
using GUO.Game.Managers;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Input.Touch;
using GUO.Renderer.DepthWorld;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): a small staff lighting lab. Every control writes
    /// the same live values the chat commands use, so the owner can A/B the
    /// speed-mode lighting without typing. -lightlab opens it for any account;
    /// the staff auto-open is a best-effort account-name gate because the
    /// client has no access-level field on the player.
    /// </summary>
    internal sealed class LightingLabGump : Gump
    {
        private static readonly float[] NormalValues = { 0f, 1f, 2f, 3f, 4f, 6f, 8f };
        private static readonly float[] DisplacementValues = { 0f, 0.5f, 1f, 1.5f, 2f };
        private static readonly int[] StepValues = { 8, 16 };
        private static readonly int[] FloorValues = { 0, 20, 50, 80 };
        private static readonly int[] ArtValues = { 0, 20, 40, 60 };
        private static readonly float[] ParallaxValues = { 0f, 0.2f, 0.5f };
        private static readonly int[] CanvasValues = { 0, 25, 50, 75, 100 };
        private static readonly int[] TimeValues = { 6, 9, 12, 15, 18, 21, 0 };
        private static readonly string[] TimeLabels = { "06:00", "09:00", "12:00", "15:00", "18:00", "21:00", "00:00" };

        private readonly Label _status;

        public LightingLabGump(World world) : base(world, 0, 0)
        {
            CanMove = true;
            AcceptMouseInput = true;
            CanCloseWithEsc = true;
            Width = 520;
            Height = 378;
            X = 60;
            Y = 60;

            Add(new AlphaBlendControl(0.95f) { Width = Width, Height = Height });
            Add(new Label("Lighting lab (staff)", true, 0x03b2, Width - 20, 1) { X = 12, Y = 8 });

            Row("Normal strength", 40, NormalValues, 100);
            Row("Displacement", 78, DisplacementValues, 200);
            Row("Steps", 116, StepValues, 300);
            Row("Floor relief", 154, FloorValues, 400);
            Row("Art bump", 192, ArtValues, 500);
            Row("Parallax", 230, ParallaxValues, 600);
            Row("Canvas normals", 268, CanvasValues, 800);
            RowLabels("Time of day", 306, TimeLabels, 700);

            _status = new Label(string.Empty, true, 0xFFFF, Width - 150, 0)
            {
                X = 12,
                Y = 340,
            };
            Add(_status);
            Add(new NiceButton(Width - 130, 336, 118, 28, ButtonAction.Activate, "Close", 0)
            {
                ButtonParameter = 999,
            });

            GumpPresentation.Clamp(this);
            Sync();
        }

        private void Row(string title, int y, float[] values, int baseId)
        {
            Add(new Label(title, true, 0xFFFF, 160, 0) { X = 12, Y = y + 4 });
            for (int i = 0; i < values.Length; i++)
            {
                Add(new NiceButton(180 + i * 46, y, 44, 28, ButtonAction.Activate,
                    Format(values[i]), 0) { ButtonParameter = baseId + i });
            }
        }

        private void Row(string title, int y, int[] values, int baseId)
        {
            Add(new Label(title, true, 0xFFFF, 160, 0) { X = 12, Y = y + 4 });
            for (int i = 0; i < values.Length; i++)
            {
                Add(new NiceButton(180 + i * 46, y, 44, 28, ButtonAction.Activate,
                    values[i].ToString(), 0) { ButtonParameter = baseId + i });
            }
        }

        private void RowLabels(string title, int y, string[] labels, int baseId)
        {
            Add(new Label(title, true, 0xFFFF, 160, 0) { X = 12, Y = y + 4 });
            for (int i = 0; i < labels.Length; i++)
            {
                Add(new NiceButton(180 + i * 46, y, 44, 28, ButtonAction.Activate,
                    labels[i], 0) { ButtonParameter = baseId + i });
            }
        }

        private static string Format(float value) => value.ToString("0.##");

        private void Sync()
        {
            Profile profile = ProfileManager.CurrentProfile;
            _status.Text =
                $"Normal {OrderedWorldDevice.NormalStrength:0.##} | " +
                $"Disp {OrderedWorldDevice.DisplacementScale:0.##} | " +
                $"Steps {OrderedWorldDevice.DisplacementSteps} | " +
                $"Floor {profile?.SpeedModeFloorNormalStrength ?? 0} | " +
                $"Art {profile?.SpeedModeArtBump ?? 0} | " +
                $"Canvas {profile?.CanvasArtNormals ?? 0} | " +
                $"Parallax {OrderedWorldDevice.ParallaxDepth:0.##} | " +
                $"Time {profile?.SpeedModeTimeOfDay ?? 12f:00.00} " +
                $"{(profile?.SpeedModeTimeOfDayAuto == true ? "auto" : "manual")}";
        }

        public override void OnButtonClick(int id)
        {
            if (id == 999)
            {
                Dispose();
                return;
            }

            int group = id / 100;
            int index = id % 100;
            switch (group)
            {
                case 1 when index < NormalValues.Length:
                    OrderedWorldDevice.NormalStrength = NormalValues[index];
                    if (ProfileManager.CurrentProfile is { } normalProfile)
                        normalProfile.SpeedModeNormalStrength = NormalValues[index];
                    GameActions.Print(World, $"Normal strength: {NormalValues[index]:0.##}.");
                    break;
                case 2 when index < DisplacementValues.Length:
                    OrderedWorldDevice.DisplacementScale = DisplacementValues[index];
                    if (ProfileManager.CurrentProfile is { } displacementProfile)
                        displacementProfile.SpeedModeDisplacement = DisplacementValues[index];
                    GameActions.Print(World, $"Displacement: {DisplacementValues[index]:0.##}.");
                    break;
                case 3 when index < StepValues.Length:
                    OrderedWorldDevice.DisplacementSteps = StepValues[index];
                    GameActions.Print(World,
                        $"Displacement steps: {StepValues[index]}; variants recompile next frame.");
                    break;
                case 4 when index < FloorValues.Length:
                    if (ProfileManager.CurrentProfile is { } floorProfile)
                        floorProfile.SpeedModeFloorNormalStrength = FloorValues[index];
                    GameActions.Print(World, $"Floor normal relief: {FloorValues[index]}.");
                    break;
                case 5 when index < ArtValues.Length:
                    if (ProfileManager.CurrentProfile is { } artProfile)
                        artProfile.SpeedModeArtBump = ArtValues[index];
                    GameActions.Print(World, $"Art bump: {ArtValues[index]}.");
                    break;
                case 6 when index < ParallaxValues.Length:
                    OrderedWorldDevice.ParallaxDepth = ParallaxValues[index];
                    if (ProfileManager.CurrentProfile is { } parallaxProfile)
                        parallaxProfile.SpeedModeParallax = ParallaxValues[index];
                    GameActions.Print(World, $"Parallax: {ParallaxValues[index]:0.##}.");
                    break;
                case 7 when index < TimeValues.Length:
                    if (ProfileManager.CurrentProfile is { } timeProfile)
                    {
                        timeProfile.SpeedModeTimeOfDay = TimeValues[index];
                        timeProfile.SpeedModeTimeOfDayAuto = true;
                    }
                    GameActions.Print(World,
                        $"Time of day: {TimeLabels[index]} (sun driven by time).");
                    break;
                case 8 when index < CanvasValues.Length:
                    if (ProfileManager.CurrentProfile is { } canvasProfile)
                        canvasProfile.CanvasArtNormals = CanvasValues[index];
                    GameActions.Print(World,
                        $"Canvas art normals: {CanvasValues[index]} (web and Compatibility sprite path).");
                    break;
            }

            Sync();
        }
    }
}
