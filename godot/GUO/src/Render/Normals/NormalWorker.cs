// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): lazy MoGe normal-map generation while playing.
// When a static/land normal is missing, the resolver enqueues the native
// pixels here; a single background thread writes a staged PNG, runs
// tools/moge/moge_normals.py once, and caches the result under
// <override>/Normals/{Statics,Land}/<id>.png (the same folder ArtLoader scans).
// One job at a time, paced, so the GPU stays playable. No Godot objects on the
// worker thread (SrPng is pure .NET).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using GUO.Assets;
using GUO.Renderer.SuperRes;
using GUO.Utility.Logging;

namespace GUO.Renderer.Normals
{
    internal static class NormalWorker
    {
        private readonly struct Job
        {
            internal readonly bool IsLand;
            internal readonly ushort Graphic;
            internal readonly int W;
            internal readonly int H;
            internal readonly uint[] Pixels;

            internal Job(bool isLand, ushort graphic, int w, int h, uint[] pixels)
            {
                IsLand = isLand; Graphic = graphic; W = w; H = h; Pixels = pixels;
            }

            internal string Key => (IsLand ? "L" : "S") + "/" + Graphic;
        }

        // Statics first: land has thousands of tiny tiles and would otherwise
        // starve the interesting world art.
        private static readonly ConcurrentQueue<Job> _statics = new ConcurrentQueue<Job>();
        private static readonly ConcurrentQueue<Job> _land = new ConcurrentQueue<Job>();
        private static readonly HashSet<string> _seen = new HashSet<string>();
        private static readonly object _sync = new object();
        private static Thread _thread;
        private static volatile bool _started;
        private static int _delayMs = 750; // pace so a play session stays smooth
        private static int _completed;
        private static int _failed;
        private static int _enqueueLogged;

        internal static int PendingCount => _statics.Count + _land.Count;
        internal static int CompletedCount => _completed;
        internal static int FailedCount => _failed;

        /// <summary>Number of baked normal PNGs already cached on disk.</summary>
        internal static int CachedCount()
        {
            int n = 0;
            try
            {
                string root = ArtLoader.OverrideDir();
                foreach (string sub in new[] { "Statics", "Land" })
                {
                    string dir = Path.Combine(root, "Normals", sub);
                    if (Directory.Exists(dir))
                    {
                        n += Directory.GetFiles(dir, "*.png").Length;
                    }
                }
            }
            catch
            {
            }
            return n;
        }

        internal static void Enqueue(bool isLand, ushort graphic, int w, int h, uint[] pixels)
        {
            if (w <= 0 || h <= 0 || pixels == null || pixels.Length < w * h)
            {
                return;
            }

            string key = (isLand ? "L" : "S") + "/" + graphic;
            lock (_sync)
            {
                if (!_seen.Add(key))
                {
                    return;
                }
            }

            (isLand ? _land : _statics).Enqueue(new Job(isLand, graphic, w, h, pixels));
            if (Interlocked.Increment(ref _enqueueLogged) <= 3)
            {
                try { Log.Warn($"[Normals] enqueue {key} ({w}x{h})"); } catch { }
            }
            EnsureStarted();
        }

        private static void EnsureStarted()
        {
            lock (_sync)
            {
                if (_started)
                {
                    return;
                }
                _started = true;
                _thread = new Thread(Loop) { IsBackground = true, Name = "GUO-NormalWorker" };
                _thread.Start();
            }
        }

        private static void Loop()
        {
            while (true)
            {
                if (!_statics.TryDequeue(out Job job) && !_land.TryDequeue(out job))
                {
                    Thread.Sleep(250);
                    continue;
                }

                try
                {
                    RunJob(job);
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref _failed);
                    try { Log.Warn($"[Normals] {job.Key} failed ({e.GetType().Name}: {e.Message})"); } catch { }
                }

                try { Thread.Sleep(_delayMs); } catch { }
            }
        }

        private static void RunJob(Job job)
        {
            string tool = ToolPath();
            string python = PythonPath();
            if (tool == null || python == null)
            {
                return;
            }

            string root = ArtLoader.OverrideDir();
            string sub = job.IsLand ? "Land" : "Statics";
            string outDir = Path.Combine(root, "Normals", sub);
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, job.Graphic + ".png");
            if (File.Exists(outPath))
            {
                return;
            }

            string stageDir = Path.Combine(Path.GetTempPath(), "guo_normals");
            Directory.CreateDirectory(stageDir);
            string staged = Path.Combine(stageDir, $"n_{(job.IsLand ? "L" : "S")}_{job.Graphic}.png");
            try
            {
                // uint 0xAABBGGRR -> RGBA bytes, then the deterministic PNG.
                byte[] rgba = new byte[job.W * job.H * 4];
                for (int i = 0; i < job.W * job.H; i++)
                {
                    uint p = job.Pixels[i];
                    rgba[i * 4] = (byte)p;
                    rgba[i * 4 + 1] = (byte)(p >> 8);
                    rgba[i * 4 + 2] = (byte)(p >> 16);
                    rgba[i * 4 + 3] = (byte)(p >> 24);
                }
                File.WriteAllBytes(staged, SrPng.EncodeRgba(rgba, job.W, job.H));

                var psi = new ProcessStartInfo
                {
                    FileName = python,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add(tool);
                psi.ArgumentList.Add("--single");
                psi.ArgumentList.Add(staged);
                psi.ArgumentList.Add("--out");
                psi.ArgumentList.Add(outPath);

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return;
                }
                proc.StandardOutput.ReadToEnd();
                proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(120000))
                {
                    try { proc.Kill(true); } catch { }
                    return;
                }
                if (proc.ExitCode != 0 || !File.Exists(outPath))
                {
                    Interlocked.Increment(ref _failed);
                    return;
                }

                Interlocked.Increment(ref _completed);

                // The resolver cached a miss; drop it so the next draw reloads.
                try { Client.Game?.UO?.Arts?.RefreshNormal(job.IsLand, job.Graphic); } catch { }
            }
            finally
            {
                try { if (File.Exists(staged)) File.Delete(staged); } catch { }
            }
        }

        private static string PythonPath()
        {
            string p = Environment.GetEnvironmentVariable("GUO_PYTHON");
            if (!string.IsNullOrWhiteSpace(p))
            {
                return p;
            }
            return "python";
        }

        private static string ToolPath()
        {
            string tool = Environment.GetEnvironmentVariable("GUO_MOGE_NORMALS_TOOL");
            if (!string.IsNullOrWhiteSpace(tool))
            {
                return tool;
            }
            string root = FindRepoRoot();
            if (root != null)
            {
                string guess = Path.Combine(root, "tools", "moge", "moge_normals.py");
                if (File.Exists(guess))
                {
                    return guess;
                }
            }
            return null;
        }

        private static string FindRepoRoot()
        {
            string[] bases = { AppDomain.CurrentDomain.BaseDirectory, Environment.CurrentDirectory };
            foreach (string b in bases)
            {
                try
                {
                    var dir = new DirectoryInfo(b);
                    for (int i = 0; i < 10 && dir != null; i++, dir = dir.Parent)
                    {
                        if (Directory.Exists(Path.Combine(dir.FullName, "godot", "GUO")) && Directory.Exists(Path.Combine(dir.FullName, "tools")))
                        {
                            return dir.FullName;
                        }
                    }
                }
                catch
                {
                }
            }
            return null;
        }
    }
}
