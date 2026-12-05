// SPDX-License-Identifier: BSD-2-Clause

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;

namespace GUO.IO.Audio
{
    /// <summary>
    /// Text-to-speech in the player's own voice, client-side and local.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A voice is a profile (tools/comfy/voice.py: sample + auto-transcript
    /// from TEXT2SPEACHWORKINGFASTQWEN) living in GUO_VOICES (else
    /// %APPDATA%/GUO/voices). Anything the player types is spoken in that
    /// voice after it goes out (GameActions.Say hook); distance attenuates the
    /// volume the way footsteps do, so future voices will sit in the world.
    /// The player's own lines play full (distance 0).
    /// </para>
    /// <para>
    /// Threading: synthesis (child process + files) runs on a worker, but
    /// every Godot call happens in <see cref="Pump"/>._Process on the scene
    /// thread. v1 shells tools/comfy/voice.py, which owns the ComfyUI queue
    /// and the ffmpeg conversion to the 22050 Hz mono 16-bit the client plays;
    /// a native HTTP client is the follow-up.
    /// </para>
    /// </remarks>
    internal static partial class VoiceManager
    {
        private sealed class Job
        {
            public string Text = "";
            public int Distance;
            public string Voice = "";
            public int Seed = -1;
            public string Speaker = "";
            public float Pan;
            public uint Serial;
            // PORT DEVIATION (GUO): timing, so the log says when the line was
            // requested, when synthesis started and when the audio arrived.
            public long RequestedMs;
            public DateTime RequestedAt;
            public long StartedMs;
            public DateTime StartedAt;
        }

        private sealed class Result
        {
            public Job Job;
            public byte[] Pcm;
            public string Error = "";
            public bool Designed;
            public bool Cached;
        }

        /// <summary>Scene-thread pump: starts synthesis workers, plays finished clips.</summary>
        private sealed partial class Pump : Node
        {
            private Task<Result> _running;

            public override void _Process(double delta)
            {
                if (_running == null)
                {
                    lock (_queue)
                    {
                        // Speech first: the player's own lines, then NPC lines.
                        // A design only starts after a quiet moment, so it can
                        // never sit in front of lines that arrive later.
                        Job job = _selfQueue.Count > 0 ? _selfQueue.Dequeue()
                                : _queue.Count > 0 ? _queue.Dequeue()
                                : _designQueue.Count > 0 && System.Environment.TickCount64 - _lastSpeechMs >= DesignQuietMs
                                    ? _designQueue.Dequeue()
                                : null;
                        if (job != null)
                        {
                            job.StartedMs = System.Environment.TickCount64;
                            job.StartedAt = DateTime.UtcNow;
                            if (job.Voice.StartsWith("design:"))
                            {
                                Status = $"designing '{job.Voice}'";
                                _running = Task.Run(() => Design(job));
                            }
                            else
                            {
                                Status = $"working '{Short(job.Text)}'";
                                _running = Task.Run(() => Synthesize(job));
                            }
                        }
                    }
                }
                else if (_running.IsCompleted)
                {
                    Result r = _running.Result;
                    _running = null;
                    if (r.Error.Length == 0 && r.Pcm != null)
                    {
                        _lastSpeechMs = System.Environment.TickCount64;
                        Play(r);
                    }
                    else if (r.Error.Length == 0 && r.Designed)
                    {
                        Status = $"designed '{DesignName(r.Job.Voice)}'";
                        GD.Print($"[GUO] voice: {Status} [{Timing(r.Job, "sample")}]");
                    }
                    else
                    {
                        Status = r.Error;
                    }
                }
            }
        }

        private static readonly Queue<Job> _queue = new();
        // PORT DEVIATION (GUO): the player's own lines, drained before the NPC
        // backlog so self speech is never dropped by a full queue.
        private static readonly Queue<Job> _selfQueue = new();
        // PORT DEVIATION (GUO): designs run on their own lane, and only when
        // speech has been quiet for a moment. A 30-60 s design sitting in the
        // speech FIFO held every later line hostage.
        private static readonly Queue<Job> _designQueue = new();
        private static long _lastSpeechMs;
        private const long DesignQuietMs = 5000;
        // Designs are never cancelled any more: a cancellation killed every
        // design in a busy bank and auto-cast never finished. Speech takes
        // priority by never starting a design while lines are in flight, and
        // cache hits bypass the queue entirely.
        private static Pump _pump;

        private static string _profileName =
            System.Environment.GetEnvironmentVariable("GUO_VOICE") ?? "";

        /// <summary>
        /// Voice profile name (GUO_VOICE when set). Otherwise the default
        /// voice, so typed lines speak as soon as any voice is configured
        /// instead of staying silent for an unset variable.
        /// </summary>
        public static string ProfileName
        {
            get => string.IsNullOrWhiteSpace(_profileName) ? DefaultVoice() ?? "" : _profileName;
            set => _profileName = value ?? "";
        }

        /// <summary>What the driver is doing, for probes and the log.</summary>
        public static string Status { get; private set; } = "idle";

        /// <summary>The last spoken line (never a key).</summary>
        public static string LastText { get; private set; } = "";

        // PORT DEVIATION (GUO): live monitor data for the -voices gump.
        internal readonly record struct VoiceEvent(DateTime AtUtc, string Speaker, string Voice,
            int Distance, float Volume, bool Cached, string Text);
        private static readonly Queue<VoiceEvent> _events = new();
        private const int MaxEvents = 24;

        private static void Record(Job job, float volume, bool cached)
        {
            lock (_events)
            {
                _events.Enqueue(new VoiceEvent(DateTime.UtcNow,
                    string.IsNullOrWhiteSpace(job.Speaker) ? "?" : job.Speaker,
                    job.Voice, job.Distance, volume, cached, Short(job.Text)));
                while (_events.Count > MaxEvents)
                {
                    _events.Dequeue();
                }
            }
        }

        /// <summary>Newest last; a copy so the gump can read it on any thread.</summary>
        public static VoiceEvent[] Recent()
        {
            lock (_events)
            {
                return _events.ToArray();
            }
        }

        public static (int Self, int Npc, int Design) Pending()
        {
            lock (_queue)
            {
                return (_selfQueue.Count, _queue.Count, _designQueue.Count);
            }
        }

        // PORT DEVIATION (GUO): per-mobile controls for the client context menu.
        private static readonly HashSet<uint> _muted = new();
        private static readonly Dictionary<uint, int> _mobileVolume = new();

        public static bool IsMuted(uint serial)
        {
            lock (_muted)
            {
                return serial != 0 && _muted.Contains(serial);
            }
        }

        public static void Mute(uint serial, bool muted)
        {
            if (serial == 0)
            {
                return;
            }

            lock (_muted)
            {
                if (muted)
                {
                    _muted.Add(serial);
                }
                else
                {
                    _muted.Remove(serial);
                }
            }
        }

        public static int MobileVolume(uint serial)
        {
            lock (_mobileVolume)
            {
                return serial != 0 && _mobileVolume.TryGetValue(serial, out int value) ? value : 100;
            }
        }

        public static void SetMobileVolume(uint serial, int percent)
        {
            if (serial == 0)
            {
                return;
            }

            lock (_mobileVolume)
            {
                if (percent == 100)
                {
                    _mobileVolume.Remove(serial);
                }
                else
                {
                    _mobileVolume[serial] = Math.Clamp(percent, 0, 200);
                }
            }
        }

        /// <summary>Mobiles voiced since startup (the hear-probe reads this).</summary>
        public static int MobSpeaks { get; private set; }

        /// <summary>
        /// Speak a mobile's line (counted separately from the player's). The
        /// serial stabilizes delivery: the same NPC reads the same way every
        /// line, and different NPCs read differently, all from one sample.
        /// </summary>
        public static void SpeakMob(string text, int distance, string voice, uint serial = 0, string speaker = "", float pan = 0f)
        {
            if (serial != 0 && IsMuted(serial))
            {
                return;
            }

            MobSpeaks++;
            Speak(text, distance, voice, serial == 0 ? -1 : StableSeed(serial), speaker, pan, serial);
        }

        /// <summary>Deterministic clone seed from a mobile serial (Knuth hash).</summary>
        public static int StableSeed(uint serial)
        {
            return (int)((serial * 2654435761u) % 2147483647u) + 1;
        }

        public static bool Enabled => !string.IsNullOrWhiteSpace(ProfileName);

        public static string ProfilesDir()
        {
            string dir = System.Environment.GetEnvironmentVariable("GUO_VOICES");
            if (!string.IsNullOrWhiteSpace(dir))
            {
                return dir;
            }

            return Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "GUO", "voices");
        }

        private static string ToolPath()
        {
            string tool = System.Environment.GetEnvironmentVariable("GUO_VOICE_TOOL");
            if (!string.IsNullOrWhiteSpace(tool))
            {
                return tool;
            }

            string guess = Path.GetFullPath(Path.Combine(ProfilesDir(), "..", "comfy", "voice.py"));
            return File.Exists(guess) ? guess : null;
        }

        private static string Python()
        {
            string py = System.Environment.GetEnvironmentVariable("GUO_PYTHON");
            return string.IsNullOrWhiteSpace(py) ? (OperatingSystem.IsWindows() ? "python" : "python3") : py;
        }

        private static void EnsurePump()
        {
            if (_pump != null && GodotObject.IsInstanceValid(_pump))
            {
                return;
            }

            _pump = new Pump { Name = "Voice" };
            AudioHost.RootNode.AddChild(_pump);
        }

        /// <summary>
        /// A mobile's sex from its body graphic, as the design prompt's noun.
        /// Only the paired humanoid bodies (human, elf, gargoyle, and their
        /// ghosts) carry it; anything else returns empty and is not auto-cast.
        /// </summary>
        public static string SexKind(ushort body) => body switch
        {
            400 or 402 or 605 or 607 or 666 or 694 => "male human",
            401 or 403 or 606 or 608 or 667 or 695 => "female human",
            _ => "",
        };

        // PORT DEVIATION (GUO): auto-cast. An NPC with no rule gets a designed
        // voice the first time it talks, so nobody has to cast it by hand.
        // One request per serial per 10 minutes: a dropped design (queue cap)
        // retries on a later line instead of being blocked forever.
        private static readonly Dictionary<uint, long> _autoCastAt = new();
        private const long AutoCastRetryMs = 2 * 60 * 1000;

        public static bool AutoDesign(uint serial, string name, ushort body)
        {
            if (serial == 0)
            {
                return false;
            }

            string kind = SexKind(body);
            if (kind.Length == 0)
            {
                return false;
            }

            string voice = "npc_" + serial;
            try
            {
                if (File.Exists(Path.Combine(ProfilesDir(), voice + ".json")))
                {
                    return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(ResolveRule(serial, name, body, skipBodyRules: true)))
            {
                return false;
            }

            long now = System.Environment.TickCount64;
            lock (_autoCastAt)
            {
                if (_autoCastAt.TryGetValue(serial, out long at) && now - at < AutoCastRetryMs)
                {
                    return false;
                }

                _autoCastAt[serial] = now;
            }

            DesignVoice((int)serial, name, body, kind);
            return true;
        }

        /// <summary>
        /// Design a voice for an NPC (local LLM description + voice-design
        /// workflow sample) and map it to the NPC's serial going forward.
        /// Fire-and-forget; Status tracks it ("designing" then "designed").
        /// </summary>
        public static void DesignVoice(int serial, string name, int body, string typeName)
        {
            EnsurePump();
            lock (_queue)
            {
                while (_designQueue.Count >= 3)
                {
                    _designQueue.Dequeue();
                }

                _designQueue.Enqueue(new Job
                {
                    Text = "",
                    Distance = 0,
                    Voice = $"design:{serial}|{name}|{body}|{typeName}",
                    RequestedMs = System.Environment.TickCount64,
                    RequestedAt = DateTime.UtcNow,
                });
            }

            Status = $"designing '{name}'";
        }

        /// <summary>Speak the player's own line at full volume. Fire-and-forget.</summary>
        public static void SpeakOwn(string text)
        {
            if (!Enabled || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            // Shard commands are not speech.
            if (text.StartsWith("["))
            {
                return;
            }

            // A profile named "player" is the character's own voice; otherwise
            // GUO_VOICE / the default voice speaks for them.
            string voice = ProfileName;
            try
            {
                if (File.Exists(Path.Combine(ProfilesDir(), "player.json")))
                {
                    voice = "player";
                }
            }
            catch (Exception)
            {
            }

            // A fixed seed keeps the character's own delivery stable and lets
            // the line cache match, so a repeated line replays instantly.
            Enqueue(text, 0, voice, StableSeed(0x5E1F), self: true, speaker: "You");
            GD.Print($"[GUO] voice: own line queued as '{voice}' -- \"{Short(text)}\" [requested {DateTime.UtcNow:HH:mm:ss.fff}]");
        }

        /// <summary>Speak a line at a distance in tiles (volume fades past 2, silent past 20).</summary>
        public static void Speak(string text, int distanceTiles, string voice, int seed = -1, string speaker = "", float pan = 0f, uint serial = 0)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(voice))
            {
                return;
            }

            Enqueue(text, distanceTiles, voice, seed, speaker: speaker, pan: pan, serial: serial);
        }

        /// <summary>
        /// Expands shard shorthand into words a TTS voice reads correctly.
        /// Whole words only, case-insensitive, so "WTS" becomes "selling" but
        /// a word that merely contains those letters is untouched.
        /// </summary>
        [System.Text.RegularExpressions.GeneratedRegex(
            @"\b(?:wts|wtb|wtt|lfg|lf|pst|ty|thx|pls|plz|brb|afk|btw|omw|omg|imo|idk)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
        private static partial System.Text.RegularExpressions.Regex ShorthandRegex();

        private static string NormalizeForSpeech(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            try
            {
                return ShorthandRegex().Replace(text, static match => match.Value.ToLowerInvariant() switch
                {
                    "wts" => "selling",
                    "wtb" => "want to buy",
                    "wtt" => "want to trade",
                    "lfg" => "looking for group",
                    "lf" => "looking for",
                    "pst" => "please send tell",
                    "ty" => "thank you",
                    "thx" => "thanks",
                    "pls" or "plz" => "please",
                    "brb" => "be right back",
                    "afk" => "away from keyboard",
                    "btw" => "by the way",
                    "omw" => "on my way",
                    "omg" => "oh my god",
                    "imo" => "in my opinion",
                    "idk" => "I don't know",
                    _ => match.Value,
                });
            }
            catch (Exception)
            {
                return text;
            }
        }

        private static void Enqueue(string text, int distance, string voice, int seed = -1, bool self = false, string speaker = "", float pan = 0f, uint serial = 0)
        {
            EnsurePump();
            // PORT DEVIATION (GUO): TTS pronounces shard shorthand letter by
            // letter ("double you tee ess"). Expand the common ones before the
            // cache key, so the same line always maps to the same audio.
            text = NormalizeForSpeech(text);
            var job = new Job
            {
                Text = text, Distance = distance, Voice = voice, Seed = seed, Speaker = speaker, Pan = pan, Serial = serial,
                RequestedMs = System.Environment.TickCount64,
                RequestedAt = DateTime.UtcNow,
            };

            // A cache hit needs no GPU, no Python and no queue: play it now,
            // even while a synthesis is running. Only real work is queued.
            if (TryPlayCached(job))
            {
                LastText = text;
                return;
            }

            Queue<Job> queue = self ? _selfQueue : _queue;
            lock (_queue)
            {
                // Each lane keeps three jobs; the pump drains self lines first.
                while (queue.Count >= 3)
                {
                    queue.Dequeue();
                }

                queue.Enqueue(job);
            }

            LastText = text;
        }

        /// <summary>
        /// Plays a line straight from the audio cache on the calling (scene)
        /// thread and reports whether it did. A hit never waits behind a
        /// synthesis, so a repeated line is immediate.
        /// </summary>
        private static bool TryPlayCached(Job job)
        {
            if (job.Seed < 0)
            {
                return false;
            }

            try
            {
                string profile = Path.Combine(ProfilesDir(), job.Voice + ".json");
                if (!File.Exists(profile))
                {
                    return false;
                }

                string cache = Path.Combine(ProfilesDir(), "audio", CacheKey(job.Voice, job.Seed, job.Text, profile) + ".pcm");
                if (!File.Exists(cache))
                {
                    return false;
                }

                byte[] pcm = File.ReadAllBytes(cache);
                if (pcm.Length == 0)
                {
                    return false;
                }

                File.SetLastWriteTimeUtc(cache, DateTime.UtcNow);
                _lastSpeechMs = System.Environment.TickCount64;
                Play(new Result { Job = job, Pcm = pcm, Cached = true });
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Which voice speaks for a mobile: voices.json rules by serial, name
        /// or body, first match wins; else a stable bank pick by serial with
        /// a per-NPC clone seed; else the "default" voice (or
        /// GUO_DEFAULT_VOICE). Null only when no voices exist at all.
        /// voices.json: {"format":1,"default":"name","rules":[{"serials":[..],
        /// "bodies":[..],"names":[..],"voice":"name"}]} beside the profiles.
        /// </summary>
        public static string ResolveVoice(uint serial, string name, ushort body)
        {
            string rule = ResolveRule(serial, name, body);
            if (!string.IsNullOrWhiteSpace(rule))
            {
                return rule;
            }

            // No rule: deal every unmapped mobile a stable voice from the
            // enrolled bank (deterministic per serial, so relogs keep voices
            // and no rule file grows unbounded). Same sample, distinct seeds.
            try
            {
                List<string> bank = EnrolledVoices();
                if (bank.Count > 0)
                {
                    return bank[(int)(serial % (uint)bank.Count)];
                }
            }
            catch (Exception)
            {
            }

            return DefaultVoice();
        }

        /// <summary>
        /// Explicit voices.json rules only (serials/names/bodies): the design
        /// flow uses this to find mobiles still needing a designed voice.
        /// <paramref name="skipBodyRules"/> leaves body rules out: automatic
        /// speech uses it so the human player bodies (400/401) in a body rule
        /// never make other players talk in an NPC's voice.
        /// </summary>
        public static string ResolveRule(uint serial, string name, ushort body, bool skipBodyRules = false)
        {
            try
            {
                string path = Path.Combine(ProfilesDir(), "voices.json");
                if (!File.Exists(path))
                {
                    return null;
                }

                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("rules", out JsonElement rules))
                {
                    return null;
                }

                foreach (JsonElement rule in rules.EnumerateArray())
                {
                    if (!rule.TryGetProperty("voice", out JsonElement v)
                        || string.IsNullOrWhiteSpace(v.GetString()))
                    {
                        continue;
                    }

                    if (rule.TryGetProperty("serials", out JsonElement ss))
                    {
                        foreach (JsonElement s in ss.EnumerateArray())
                        {
                            if ((uint)s.GetInt64() == serial)
                            {
                                return v.GetString();
                            }
                        }
                    }

                    if (!skipBodyRules && rule.TryGetProperty("bodies", out JsonElement bb))
                    {
                        foreach (JsonElement b in bb.EnumerateArray())
                        {
                            if ((ushort)b.GetInt32() == body)
                            {
                                return v.GetString();
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(name) && rule.TryGetProperty("names", out JsonElement nn))
                    {
                        foreach (JsonElement n in nn.EnumerateArray())
                        {
                            if (string.Equals(n.GetString(), name, StringComparison.OrdinalIgnoreCase))
                            {
                                return v.GetString();
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        /// <summary>
        /// The explicitly chosen fallback only: GUO_DEFAULT_VOICE or
        /// voices.json "default". Used by automatic speech, where the implicit
        /// "first enrolled voice" fallback would hand every uncounted NPC the
        /// same voice instead of letting AutoDesign cast them.
        /// </summary>
        public static string ExplicitDefaultVoice()
        {
            string env = System.Environment.GetEnvironmentVariable("GUO_DEFAULT_VOICE");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env;
            }

            try
            {
                string path = Path.Combine(ProfilesDir(), "voices.json");
                if (File.Exists(path))
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.TryGetProperty("default", out JsonElement d)
                        && d.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(d.GetString()))
                    {
                        return d.GetString();
                    }
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        /// <summary>
        /// The fallback voice: GUO_DEFAULT_VOICE, else voices.json "default",
        /// else the first enrolled voice (something speaks rather than
        /// nothing). Null only when no voices exist at all.
        /// </summary>
        public static string DefaultVoice()
        {
            string env = System.Environment.GetEnvironmentVariable("GUO_DEFAULT_VOICE");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env;
            }

            try
            {
                string path = Path.Combine(ProfilesDir(), "voices.json");
                if (File.Exists(path))
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.TryGetProperty("default", out JsonElement d)
                        && !string.IsNullOrWhiteSpace(d.GetString()))
                    {
                        return d.GetString();
                    }
                }
            }
            catch (Exception)
            {
            }

            List<string> bank = EnrolledVoices();
            return bank.Count > 0 ? bank[0] : null;
        }

        /// <summary>Enrolled voice names (profiles on disk, minus rules and prompts).</summary>
        public static List<string> EnrolledVoices()
        {
            var names = new List<string>();
            try
            {
                foreach (string path in Directory.EnumerateFiles(ProfilesDir(), "*.json"))
                {
                    string stem = Path.GetFileNameWithoutExtension(path);
                    if (stem == "voices" || stem.EndsWith(".prompt"))
                    {
                        continue;
                    }

                    names.Add(stem);
                }

                names.Sort(StringComparer.Ordinal);
            }
            catch (Exception)
            {
            }

            return names;
        }

        /// <summary>
        /// Maps one mobile serial to a voice, first match wins (replaces any
        /// older rule holding that serial). Null voice clears the mapping.
        /// </summary>
        public static bool AssignVoice(uint serial, string voice)
        {
            try
            {
                string path = Path.Combine(ProfilesDir(), "voices.json");
                JsonDocument doc = null;
                try
                {
                    if (File.Exists(path))
                    {
                        doc = JsonDocument.Parse(File.ReadAllText(path));
                    }
                }
                catch (Exception)
                {
                }

                var rules = new List<Dictionary<string, object>>();
                if (doc != null && doc.RootElement.TryGetProperty("rules", out JsonElement existing))
                {
                    foreach (JsonElement r in existing.EnumerateArray())
                    {
                        bool holds = false;
                        if (r.TryGetProperty("serials", out JsonElement ss))
                        {
                            foreach (JsonElement s in ss.EnumerateArray())
                            {
                                if ((uint)s.GetInt64() == serial)
                                {
                                    holds = true;
                                    break;
                                }
                            }
                        }

                        if (!holds)
                        {
                            var keep = new Dictionary<string, object>();
                            foreach (JsonProperty p in r.EnumerateObject())
                            {
                                keep[p.Name] = ReadJson(p.Value);
                            }

                            rules.Add(keep);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(voice))
                {
                    rules.Insert(0, new Dictionary<string, object>
                    {
                        ["serials"] = new List<object> { serial },
                        ["voice"] = voice,
                    });
                }

                var root = new Dictionary<string, object> { ["format"] = 1, ["rules"] = rules };
                if (doc != null && doc.RootElement.TryGetProperty("default", out JsonElement d))
                {
                    root["default"] = d.GetString();
                }

                Directory.CreateDirectory(ProfilesDir());
                File.WriteAllText(path, JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true }) + "\n");
                doc?.Dispose();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Sets the fallback voice for unmapped mobiles (null clears).</summary>
        public static bool SetDefaultVoice(string voice)
        {
            try
            {
                string path = Path.Combine(ProfilesDir(), "voices.json");
                var rules = new List<object>();
                if (File.Exists(path))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                        if (doc.RootElement.TryGetProperty("rules", out JsonElement existing))
                        {
                            foreach (JsonElement r in existing.EnumerateArray())
                            {
                                var keep = new Dictionary<string, object>();
                                foreach (JsonProperty p in r.EnumerateObject())
                                {
                                    keep[p.Name] = ReadJson(p.Value);
                                }

                                rules.Add(keep);
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }
                }

                var root = new Dictionary<string, object> { ["format"] = 1, ["rules"] = rules };
                if (!string.IsNullOrWhiteSpace(voice))
                {
                    root["default"] = voice;
                }

                Directory.CreateDirectory(ProfilesDir());
                File.WriteAllText(path, JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true }) + "\n");
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static object ReadJson(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    return value.GetString();
                case JsonValueKind.Number:
                    if (value.TryGetInt64(out long l))
                    {
                        return l;
                    }

                    return value.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Array:
                    {
                        var list = new List<object>();
                        foreach (JsonElement item in value.EnumerateArray())
                        {
                            list.Add(ReadJson(item));
                        }

                        return list;
                    }
                default:
                    return value.GetRawText();
            }
        }

        public static float VolumeFor(int distanceTiles)
        {
            // Full through the immediate conversation (4 tiles), then a squared
            // falloff that reads as distance rather than a linear ramp; silent
            // past 24 tiles.
            if (distanceTiles <= 4)
            {
                return 1f;
            }

            if (distanceTiles >= 24)
            {
                return 0f;
            }

            float t = (distanceTiles - 4) / 20f;
            return (1f - t) * (1f - t);
        }

        /// <summary>Runs voice.py design for "design:serial|name|body|type" jobs.</summary>
        private static Result Design(Job job)
        {
            var r = new Result { Job = job };
            try
            {
                string[] parts = job.Voice.Split('|');
                if (parts.Length < 4 || !int.TryParse(parts[0].Substring("design:".Length), out int serial) || !int.TryParse(parts[2], out int body))
                {
                    r.Error = $"error: bad design job '{job.Voice}'";
                    return r;
                }

                string tool = ToolPath();
                if (tool == null)
                {
                    r.Error = "error: no voice tool (GUO_VOICE_TOOL)";
                    return r;
                }

                // Design is one fast pass (PERFECT_VOICE_DESIGN): the whole
                // job holds a hard ~2 min ceiling while speaks keep theirs.
                // Timeouts live here AND in the tool call: whichever fires
                // first reports, the other cleans up.
                var run = RunTool(new[] { tool, "design", "--serial", serial.ToString(), "--name=" + parts[1], "--body", body.ToString(), "--type=" + parts[3], "--timeout", "110" }, 3 * 60 * 1000);
                if (run == null)
                {
                    r.Error = "error: could not start python (GUO_PYTHON)";
                    return r;
                }

                var (exited, exitCode, stdout, stderr) = run.Value;
                if (!exited)
                {
                    r.Error = "error: voice design timed out";
                    return r;
                }

                if (exitCode != 0)
                {
                    r.Error = $"error: voice design exit {exitCode}: {Short(stderr.Length > 0 ? stderr : stdout)}";
                    return r;
                }

                r.Designed = true;
                return r;
            }
            catch (Exception ex)
            {
                r.Error = $"error: {ex.GetType().Name}: {ex.Message}";
                return r;
            }
        }

        // Arguments go through ArgumentList, so names and speech from the
        // server reach the tool as single arguments whatever they contain
        // (text values use --flag=value, so a leading '-' is not an option).
        // Both streams drain while it runs: reading them to the end first
        // would block until exit and the timeout could never fire.
        private static (bool Exited, int ExitCode, string Stdout, string Stderr)? RunTool(string[] args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(Python())
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }

            Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }

                return (false, -1, "", "");
            }

            proc.WaitForExit();
            return (true, proc.ExitCode, stdout.Result, stderr.Result);
        }

        private static Result Synthesize(Job job)
        {
            var r = new Result { Job = job };
            try
            {
                string tool = ToolPath();
                if (tool == null)
                {
                    r.Error = "error: no voice tool (GUO_VOICE_TOOL)";
                    return r;
                }

                string profile = Path.Combine(ProfilesDir(), job.Voice + ".json");
                if (!File.Exists(profile))
                {
                    r.Error = $"error: no voice profile '{job.Voice}' in {ProfilesDir()}";
                    return r;
                }

                // PORT DEVIATION (GUO): per-line audio cache. The seed is stable
                // per mobile, so the same NPC saying the same words is the same
                // audio; synth it once, then play the stored PCM. A re-designed
                // voice changes the profile's stamp and so misses the old files.
                string cacheDir = Path.Combine(ProfilesDir(), "audio");
                string cacheFile = job.Seed >= 0
                    ? Path.Combine(cacheDir, CacheKey(job.Voice, job.Seed, job.Text, profile) + ".pcm")
                    : null;
                if (cacheFile != null && File.Exists(cacheFile))
                {
                    try
                    {
                        r.Pcm = File.ReadAllBytes(cacheFile);
                        File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow);
                        if (r.Pcm.Length > 0)
                        {
                            r.Cached = true;
                            return r;
                        }
                    }
                    catch (Exception)
                    {
                        // Unreadable cache entry: synthesise as if it were absent.
                    }
                }

                string tmp = Path.Combine(Path.GetTempPath(), $"guo_voice_{Guid.NewGuid():N}");
                var run = RunTool(new[] { tool, "speak", "--voice=" + job.Voice, "--text=" + job.Text, "--seed", job.Seed.ToString(), "--out", tmp + ".mp3", "--wav" }, 2 * 60 * 1000);
                if (run == null)
                {
                    r.Error = "error: could not start python (GUO_PYTHON)";
                    return r;
                }

                var (exited, exitCode, stdout, stderr) = run.Value;
                if (!exited)
                {
                    r.Error = "error: voice synthesis timed out";
                    return r;
                }

                if (exitCode != 0)
                {
                    r.Error = $"error: voice tool exit {exitCode}: {Short(stderr.Length > 0 ? stderr : stdout)}";
                    return r;
                }

                string wav = tmp + ".wav";
                if (!File.Exists(wav))
                {
                    r.Error = "error: voice tool produced no wav";
                    return r;
                }

                r.Pcm = ReadMono22050(wav);
                if (cacheFile != null && r.Pcm is { Length: > 0 })
                {
                    StoreAudioCache(cacheDir, cacheFile, r.Pcm);
                }
                try
                {
                    File.Delete(tmp + ".mp3");
                }
                catch (Exception)
                {
                }

                try
                {
                    File.Delete(wav);
                }
                catch (Exception)
                {
                }

                if (r.Pcm == null || r.Pcm.Length == 0)
                {
                    r.Error = "error: voice wav unreadable (want 22050 mono 16-bit)";
                }

                return r;
            }
            catch (Exception ex)
            {
                r.Error = $"error: {ex.GetType().Name}: {ex.Message}";
                return r;
            }
        }

        private static byte[] ReadMono22050(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length < 44 || raw[0] != 'R' || raw[1] != 'I' || raw[2] != 'F' || raw[3] != 'F')
            {
                return null;
            }

            int at = 12, rate = 0, channels = 0, bits = 0;
            while (at + 8 <= raw.Length)
            {
                string kind = System.Text.Encoding.ASCII.GetString(raw, at, 4);
                int size = BitConverter.ToInt32(raw, at + 4);
                if (size < 0 || at + 8 + size > raw.Length)
                {
                    break;
                }

                if (kind == "fmt " && size >= 16)
                {
                    channels = BitConverter.ToInt16(raw, at + 10);
                    rate = BitConverter.ToInt32(raw, at + 12);
                    bits = BitConverter.ToInt16(raw, at + 22);
                }
                else if (kind == "data")
                {
                    if (channels != 1 || rate != 22050 || bits != 16)
                    {
                        return null;
                    }

                    byte[] body = new byte[size];
                    Buffer.BlockCopy(raw, at + 8, body, 0, size);
                    return body;
                }

                at += 8 + size + (size & 1);
            }

            return null;
        }

        // PORT DEVIATION (GUO): audio cache key and store. The key covers the
        // voice name, the deterministic seed and the exact line, plus the
        // profile's write stamp so a re-designed voice never reuses old audio.
        private const int MaxCachedLines = 512;
        private const long MaxCacheBytes = 64L * 1024 * 1024;

        private static string CacheKey(string voice, int seed, string text, string profilePath)
        {
            long stamp = 0;
            try
            {
                stamp = File.GetLastWriteTimeUtc(profilePath).Ticks;
            }
            catch (Exception)
            {
            }

            byte[] hash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{voice}\n{seed}\n{stamp}\n{text}"));
            return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
        }

        private static void StoreAudioCache(string dir, string path, byte[] pcm)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, pcm);
                File.Move(tmp, path, overwrite: true);
                PruneAudioCache(dir);
            }
            catch (Exception)
            {
                // A cache that cannot be written never blocks playback.
            }
        }

        private static void PruneAudioCache(string dir)
        {
            try
            {
                var files = new DirectoryInfo(dir).GetFiles("*.pcm");
                long total = 0;
                foreach (FileInfo f in files)
                {
                    total += f.Length;
                }

                Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                int index = 0;
                while (index < files.Length
                       && (files.Length - index > MaxCachedLines || total > MaxCacheBytes))
                {
                    total -= files[index].Length;
                    try
                    {
                        files[index].Delete();
                    }
                    catch (Exception)
                    {
                    }

                    index++;
                }
            }
            catch (Exception)
            {
            }
        }

        // PORT DEVIATION (GUO): a small pool, so several NPCs talking at once
        // layer instead of cutting each other off. Six is enough for a bank
        // crowd; past that the oldest line is recycled.
        private const int MaxConcurrentVoices = 6;

        private sealed class VoiceSlot
        {
            public AudioStreamPlayer Player;
            public long StartedMs;
        }

        private static readonly List<VoiceSlot> _players = new();

        /// <summary>
        /// PORT DEVIATION (GUO): play a clip the shard synthesised and broadcast
        /// (0xBF 0x70). The bytes are MP3; the browser can decode them from
        /// memory, which is why this path works where the local voice tool
        /// cannot run. Distance uses the same curve as every other voice.
        /// </summary>
        internal static void PlayServerClip(byte[] mp3, int distance, float pan, uint serial)
        {
            var profile = GUO.Configuration.ProfileManager.CurrentProfile;

            if (mp3 == null || mp3.Length < 1024 || profile == null || !profile.EnableSound
                || !profile.ContentAudioEnabled || distance >= 24)
            {
                return;
            }

            _ = pan; // AudioStreamPlayer has no per-stream pan; centred for now.

            float vol = VolumeFor(distance) * Math.Clamp(profile.VoiceVolume * 0.01f, 0f, 1f);
            if (serial != 0)
            {
                vol *= MobileVolume(serial) * 0.01f;
            }

            if (vol <= 0f)
            {
                return;
            }

            long now = System.Environment.TickCount64;
            long started = Stopwatch.GetTimestamp();
            VoiceSlot slot = null;
            VoiceSlot oldest = null;

            // PORT DEVIATION (GUO): drop dead slots instead of keeping them at
            // the cap (they would otherwise be stolen and crash on Play()).
            for (int i = _players.Count - 1; i >= 0; i--)
            {
                VoiceSlot candidate = _players[i];
                if (candidate.Player == null || !GodotObject.IsInstanceValid(candidate.Player))
                {
                    _players.RemoveAt(i);
                    continue;
                }

                if (!candidate.Player.Playing && slot == null)
                {
                    slot = candidate;
                }
                else if (oldest == null || candidate.StartedMs < oldest.StartedMs)
                {
                    oldest = candidate;
                }
            }

            if (slot == null && _players.Count < MaxConcurrentVoices)
            {
                AudioStreamPlayer created = AudioHost.CreatePlayer();
                if (created != null)
                {
                    slot = new VoiceSlot { Player = created };
                    _players.Add(slot);
                }
            }

            if (slot == null)
            {
                slot = oldest;
                if (slot == null)
                {
                    return;
                }

                slot.Player.Stop();
            }

            slot.StartedMs = now;
            AudioStream previous = slot.Player.Stream;
            slot.Player.Stream = new AudioStreamMP3 { Data = mp3 };
            previous?.Dispose();
            slot.Player.VolumeDb = vol >= 1f ? 0f : 20f * MathF.Log10(Math.Max(0.001f, vol));
            slot.Player.Play();

            double took = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            GUO.Utility.FrameWatch.Note(
                $"play {(mp3.Length / 1024.0):0}KB decode={took:0}ms slots={_players.Count} vol={(int)(vol * 100)}%");

            GD.Print($"[GUO] voice: shard clip ({(mp3.Length / 1024.0):0.0} KB, {distance} tiles, " +
                     $"{(int)(vol * 100)}% volume, decode+start {took:0}ms)");
        }

        private static void Play(Result r)
        {
            float vol = VolumeFor(r.Job.Distance);
            float profileVol = Math.Clamp(
                (GUO.Configuration.ProfileManager.CurrentProfile?.VoiceVolume ?? 100) * 0.01f, 0f, 1f);
            vol *= profileVol;
            if (r.Job.Serial != 0)
            {
                vol *= MobileVolume(r.Job.Serial) * 0.01f;
            }
            if (vol <= 0f)
            {
                Status = $"done (out of earshot, {r.Job.Distance} tiles)";
                GD.Print($"[GUO] voice: {Status} -- \"{Short(r.Job.Text)}\" [{Timing(r.Job, "audio")}]");
                Record(r.Job, 0f, r.Cached);
                return;
            }

            long now = System.Environment.TickCount64;
            VoiceSlot slot = null;
            VoiceSlot oldest = null;
            foreach (VoiceSlot candidate in _players)
            {
                if (candidate.Player == null || !GodotObject.IsInstanceValid(candidate.Player))
                {
                    candidate.Player = null;
                    continue;
                }

                if (!candidate.Player.Playing && slot == null)
                {
                    slot = candidate;
                }
                else if (oldest == null || candidate.StartedMs < oldest.StartedMs)
                {
                    oldest = candidate;
                }
            }

            if (slot == null && _players.Count < MaxConcurrentVoices)
            {
                AudioStreamPlayer created = AudioHost.CreatePlayer();
                if (created != null)
                {
                    slot = new VoiceSlot { Player = created };
                    _players.Add(slot);
                }
            }

            if (slot == null)
            {
                // Every voice is busy: recycle the one that started first.
                slot = oldest;
                if (slot == null)
                {
                    Status = $"ready '{r.Job.Voice}' ({r.Pcm.Length / 2} samples, no audio host)";
                    return;
                }

                slot.Player.Stop();
            }

            slot.StartedMs = now;
            var previous = slot.Player.Stream;
            slot.Player.Stream = StreamFor(r.Pcm, r.Job.Pan);
            previous?.Dispose();
            slot.Player.VolumeDb = vol >= 1f ? 0f : 20f * MathF.Log10(Math.Max(0.001f, vol));
            slot.Player.Play();
            // The client mutes the Master bus while its window is inactive
            // unless the profile reproduces sounds in the background. Say so
            // in the line, or a correct playback reads as silence.
            bool muted = AudioServer.GetBusVolumeLinear(0) <= 0.001f;
            string note = muted ? ", Master muted (window inactive)" : "";
            int layering = 0;
            foreach (VoiceSlot active in _players)
            {
                if (active.Player is { Playing: true })
                {
                    layering++;
                }
            }
            Status = $"playing '{r.Job.Voice}' ({r.Pcm.Length / 2} samples, {r.Job.Distance} tiles, {vol * 100f:0}% volume, pan {r.Job.Pan:+0.00;-0.00;0.00}, {layering} voice(s){note})";
            GD.Print($"[GUO] voice: {Status} -- \"{Short(r.Job.Text)}\" [{Timing(r.Job, "audio")}]");
            Record(r.Job, vol, r.Cached);
        }

        // PORT DEVIATION (GUO): positional mixing. UO's iso screen X is
        // (worldX - worldY), so a line's side of the screen is that difference;
        // the mono PCM is widened into a stereo stream with constant-power
        // gains (centre keeps the original level).
        internal static AudioStreamWav StreamFor(byte[] pcm, float pan)
        {
            if (MathF.Abs(pan) < 0.01f)
            {
                return new AudioStreamWav
                {
                    Data = pcm,
                    Format = AudioStreamWav.FormatEnum.Format16Bits,
                    MixRate = 22050,
                    Stereo = false,
                };
            }

            int samples = pcm.Length / 2;
            var stereo = new byte[samples * 4];
            float angle = (Math.Clamp(pan, -1f, 1f) + 1f) * (MathF.PI / 4f);
            float left = MathF.Cos(angle) * 1.41421356f;
            float right = MathF.Sin(angle) * 1.41421356f;
            for (int i = 0; i < samples; i++)
            {
                short sample = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                short l = (short)Math.Clamp(sample * left, short.MinValue, short.MaxValue);
                short r = (short)Math.Clamp(sample * right, short.MinValue, short.MaxValue);
                stereo[i * 4] = (byte)l;
                stereo[i * 4 + 1] = (byte)(l >> 8);
                stereo[i * 4 + 2] = (byte)r;
                stereo[i * 4 + 3] = (byte)(r >> 8);
            }

            return new AudioStreamWav
            {
                Data = stereo,
                Format = AudioStreamWav.FormatEnum.Format16Bits,
                MixRate = 22050,
                Stereo = true,
            };
        }

        // PORT DEVIATION (GUO): request -> synthesis start -> audio. UTC, the
        // same clock the client log prefixes every line with, so a voice line
        // can be read against the surrounding log without a timezone offset.
        // A cache hit shows a near-zero gap because no tool ran.
        private static string Timing(Job job, string ready)
        {
            long now = System.Environment.TickCount64;
            double total = Math.Max(0, now - job.RequestedMs) / 1000.0;
            string started = job.StartedAt == default
                ? "started -"
                : $"started {job.StartedAt:HH:mm:ss.fff}";
            return $"requested {job.RequestedAt:HH:mm:ss.fff}, {started}, {ready} {DateTime.UtcNow:HH:mm:ss.fff}, {total:0.0} s";
        }

        // design:<serial>|<name>|<body>|<kind> -> the profile the tool writes.
        private static string DesignName(string jobVoice)
        {
            if (!jobVoice.StartsWith("design:"))
            {
                return jobVoice;
            }

            string rest = jobVoice["design:".Length..];
            int bar = rest.IndexOf('|');
            return bar > 0 && int.TryParse(rest[..bar], out int serial) ? "npc_" + serial : rest;
        }

        private static string Short(string s) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length > 120 ? s[..120] + "..." : s).Replace("\n", " ");
    }
}
