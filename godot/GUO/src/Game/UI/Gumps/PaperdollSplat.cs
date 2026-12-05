// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Godot;
using GUO.Game.Data;
using GUO.Game.GameObjects;

namespace GUO.Game.UI.Gumps
{
    /// <summary>
    /// PORT DEVIATION (GUO): paperdoll → MoGe splat pipeline. Captures the open
    /// paperdoll from the viewport, hashes the loadout, and runs
    /// tools/moge/moge_to_ply.py in the background. One PNG and one PLY per
    /// loadout hash; the 3D preview reads them from here.
    /// </summary>
    internal static class PaperdollSplat
    {
        public static string DirectoryPath => Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
            "GUO", "paperdoll3d");

        public static string Status { get; private set; } = "idle";

        // The doll's arch interior inside the 257x341 paperdoll art. The MoGe
        // capture is cropped to it so the frame, buttons and name plate never
        // become geometry.
        public const int CropX = 36;
        public const int CropY = 24;
        public const int CropW = 180;
        public const int CropH = 280;

        private static readonly HashSet<string> _running = new();
        private static readonly Dictionary<string, GUO.Renderer.SplatLodChain> _chains = new();

        /// <summary>The cached splat chain for this loadout, if its PLY exists.</summary>
        public static bool TryGetChain(World world, out GUO.Renderer.SplatLodChain chain)
        {
            chain = null;
            try
            {
                if (!TryPaths(world, out _, out string ply) || !File.Exists(ply))
                {
                    return false;
                }

                lock (_chains)
                {
                    if (_chains.TryGetValue(ply, out chain) && chain != null)
                    {
                        return true;
                    }
                }

                chain = GUO.Renderer.SplatLodChain.Load(new[] { ply });
                lock (_chains)
                {
                    _chains[ply] = chain;
                }

                Godot.GD.Print($"[GUO] paperdoll splat: loaded {Path.GetFileName(ply)} ({chain.Levels[0].Gaussians.Length} gaussians)");

                return chain.Count > 0;
            }
            catch
            {
                chain = null;
                return false;
            }
        }

        public static string LoadoutHash(World world)
        {
            Mobile player = world?.Player;
            if (player == null)
            {
                return "none";
            }

            var text = new StringBuilder(128);
            // Capture/crop version: bump to invalidate PLYs made with an older
            // paperdoll region.
            text.Append("v2:");
            text.Append(player.Graphic).Append(':').Append(player.Hue).Append(':').Append(player.IsFemale ? 1 : 0);
            for (int layer = 0; layer < 0x1D; layer++)
            {
                Item item = player.FindItemByLayer((Layer)layer);
                if (item == null)
                {
                    continue;
                }

                text.Append('|').Append(layer).Append(':').Append(item.Graphic).Append(':').Append(item.Hue);
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        public static bool TryPaths(World world, out string png, out string ply)
        {
            string hash = LoadoutHash(world);
            png = Path.Combine(DirectoryPath, hash + ".png");
            ply = Path.Combine(DirectoryPath, hash + ".ply");
            return File.Exists(ply);
        }

        /// <summary>
        /// Captures the paperdoll region and, when the PLY for this loadout is
        /// missing, starts the MoGe conversion. Returns true when a PLY already
        /// exists (a preview can be shown now).
        /// </summary>
        public static bool Ensure(World world, PaperDollGump gump)
        {
            string png = null;
            string ply = null;
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                string hash = LoadoutHash(world);
                png = Path.Combine(DirectoryPath, hash + ".png");
                ply = Path.Combine(DirectoryPath, hash + ".ply");

                if (!File.Exists(png))
                {
                    Capture(gump, png);
                }

                if (File.Exists(ply))
                {
                    Status = "ready: " + Path.GetFileName(ply);
                    return true;
                }

                if (!File.Exists(png))
                {
                    Status = "capture failed (open the paperdoll first)";
                    return false;
                }

                StartConversion(png, ply);
                return false;
            }
            catch (Exception e)
            {
                Status = "error: " + e.Message;
                return false;
            }
        }

        private static void Capture(PaperDollGump gump, string path)
        {
            if (gump == null || DisplayServer.GetName() == "headless")
            {
                return;
            }

            var tree = Engine.GetMainLoop() as SceneTree;
            Image view = tree?.Root?.GetTexture()?.GetImage();
            if (view == null)
            {
                return;
            }

            int x = Math.Clamp(gump.X + CropX, 0, view.GetWidth() - 1);
            int y = Math.Clamp(gump.Y + CropY, 0, view.GetHeight() - 1);
            int w = Math.Clamp(CropW, 1, view.GetWidth() - x);
            int h = Math.Clamp(CropH, 1, view.GetHeight() - y);

            using Image crop = view.GetRegion(new Rect2I(x, y, w, h));
            crop.SavePng(path);
            view.Dispose();
        }

        private static void StartConversion(string png, string ply)
        {
            string key = Path.GetFileNameWithoutExtension(ply);
            lock (_running)
            {
                if (!_running.Add(key))
                {
                    return;
                }
            }

            Status = "converting " + key + "...";

            Task.Run(() =>
            {
                try
                {
                    string python = System.Environment.GetEnvironmentVariable("GUO_PYTHON");
                    if (string.IsNullOrWhiteSpace(python))
                    {
                        python = OperatingSystem.IsWindows() ? "python" : "python3";
                    }

                    string root = ProjectSettings.GlobalizePath("res://");
                    string tool = Path.GetFullPath(Path.Combine(root, "..", "..", "tools", "moge", "moge_to_ply.py"));

                    var info = new ProcessStartInfo(python)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        WorkingDirectory = Path.GetDirectoryName(tool) ?? root,
                    };
                    info.ArgumentList.Add(tool);
                    info.ArgumentList.Add(png);
                    info.ArgumentList.Add("--out");
                    info.ArgumentList.Add(ply);
                    info.ArgumentList.Add("--mask-background");

                    using var process = Process.Start(info);
                    if (process == null)
                    {
                        Status = "could not start python";
                        return;
                    }

                    string output = process.StandardOutput.ReadToEnd();
                    string error = process.StandardError.ReadToEnd();
                    process.WaitForExit();

                    Status = process.ExitCode == 0 && File.Exists(ply)
                        ? "ready: " + Path.GetFileName(ply)
                        : $"conversion failed ({process.ExitCode}): {Short(error.Length > 0 ? error : output)}";
                }
                catch (Exception e)
                {
                    Status = "conversion error: " + e.Message;
                }
                finally
                {
                    lock (_running)
                    {
                        _running.Remove(key);
                    }
                }
            });
        }

        private static string Short(string value) =>
            string.IsNullOrEmpty(value) ? "" : (value.Length > 160 ? value[..160] + "..." : value).Replace('\n', ' ');
    }
}
