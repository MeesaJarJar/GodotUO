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

        // PORT DEVIATION (GUO): the staff Normals gump needs to show what is
        // queued, what failed and why, and retry it. Keep the failed jobs
        // themselves (bounded) so a retry can re-run them without re-reading
        // the art or asking the scene for the pixels again.
        private static readonly ConcurrentDictionary<string, Job> _failedJobs = new();
        private static readonly ConcurrentDictionary<string, string> _failedReasons = new();

        internal static int PendingCount => _statics.Count + _land.Count;
        internal static int CompletedCount => _completed;
        internal static int FailedCount => _failed;

        /// <summary>
        /// False where the generator cannot run: it is tools/moge/moge_normals.py
        /// (Python + PyTorch), so a browser tab has no process to start. The canvas
        /// sprite path derives its relief in the shader instead
        /// (Profile.CanvasArtNormals), so nothing is lost there.
        /// </summary>
        internal static readonly bool Available = !OperatingSystem.IsBrowser();

        /// <summary>Every distinct job ever accepted this session (queued once).</summary>
        internal static int AcceptedCount
        {
            get
            {
                lock (_sync)
                {
                    return _seen.Count;
                }
            }
        }

        /// <summary>Graphic ids still waiting in the queue, statics first.</summary>
        internal static List<(bool IsLand, ushort Graphic)> PendingJobs()
        {
            var list = new List<(bool IsLand, ushort Graphic)>(PendingCount);
            foreach (Job job in _statics.ToArray())
            {
                list.Add((false, job.Graphic));
            }
            foreach (Job job in _land.ToArray())
            {
                list.Add((true, job.Graphic));
            }
            return list;
        }

        /// <summary>Failed graphics with the short reason recorded for each.</summary>
        internal static List<(bool IsLand, ushort Graphic, string Reason)> FailedJobs()
        {
            var list = new List<(bool IsLand, ushort Graphic, string Reason)>(_failedJobs.Count);
            foreach (var pair in _failedJobs)
            {
                Job job = pair.Value;
                list.Add((job.IsLand, job.Graphic,
                    _failedReasons.TryGetValue(pair.Key, out string reason) ? reason : "failed"));
            }
            return list;
        }

        /// <summary>
        /// Re-queues every failed job once. The failed entries are cleared so
        /// a second failure is a new failure, not a duplicate.
        /// </summary>
        internal static int RetryFailed()
        {
            int retried = 0;
            foreach (var pair in _failedJobs)
            {
                if (!_failedJobs.TryRemove(pair.Key, out Job job))
                {
                    continue;
                }
                _failedReasons.TryRemove(pair.Key, out _);
                lock (_sync)
                {
                    _seen.Remove(pair.Key);
                }
                (job.IsLand ? _land : _statics).Enqueue(job);
                retried++;
            }
            if (retried > 0)
            {
                EnsureStarted();
            }
            return retried;
        }

        /// <summary>
        /// Deletes the cached normal PNGs for the given static graphics (and
        /// only those), so the next request bakes them again.
        /// </summary>
        internal static int ClearCached(IEnumerable<ushort> statics)
        {
            int removed = 0;
            string dir = Path.Combine(ArtLoader.OverrideDir(), "Normals", "Statics");
            foreach (ushort graphic in statics)
            {
                string path = Path.Combine(dir, graphic + ".png");
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        removed++;
                    }
                }
                catch
                {
                }
                string key = "S/" + graphic;
                lock (_sync)
                {
                    _seen.Remove(key);
                }
                _failedJobs.TryRemove(key, out _);
                _failedReasons.TryRemove(key, out _);
            }
            return removed;
        }

        private static void NoteFailed(in Job job, string reason)
        {
            if (_failedJobs.Count < 64)
            {
                _failedJobs[job.Key] = job;
            }
            _failedReasons[job.Key] = reason;
        }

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
            if (!Available)
            {
                // PORT DEVIATION (GUO): the generator is tools/moge/moge_normals.py,
                // a Python/PyTorch tool. A browser has no process to start, so every
                // job would fail; the canvas sprite path derives its relief in the
                // shader instead (Profile.CanvasArtNormals).
                return;
            }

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
                    NoteFailed(job, e.GetType().Name + ": " + e.Message);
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
                Interlocked.Increment(ref _failed);
                NoteFailed(job, tool == null ? "no normal tool" : "no python");
                return;
            }

            string root = ArtLoader.OverrideDir();
            string sub = job.IsLand ? "Land" : "Statics";
            string outDir = Path.Combine(root, "Normals", sub);
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, job.Graphic + ".png");
            if (File.Exists(outPath))
            {
                _failedJobs.TryRemove(job.Key, out _);
                _failedReasons.TryRemove(job.Key, out _);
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
                    Interlocked.Increment(ref _failed);
                    NoteFailed(job, "timeout");
                    return;
                }
                if (proc.ExitCode != 0 || !File.Exists(outPath))
                {
                    Interlocked.Increment(ref _failed);
                    NoteFailed(job, $"tool exit {proc.ExitCode}");
                    return;
                }

                Interlocked.Increment(ref _completed);
                _failedJobs.TryRemove(job.Key, out _);
                _failedReasons.TryRemove(job.Key, out _);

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
