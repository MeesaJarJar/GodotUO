# ADR-0059 — Shard-authoritative NPC text-to-speech

Status: accepted (implemented; staged: per-NPC voices)

## Context

Players already have client-side voice cloning for their own typed speech
(`VoiceManager` + `tools/comfy/voice.py`). That path cannot serve NPCs:

- It runs a local Python tool and a local ComfyUI graph, which the **browser
  client cannot do at all** (no child processes, and an https page cannot call
  a plain-http ComfyUI box).
- Every client would synthesise the same line separately, so the same NPC would
  sound different on each machine and the GPU cost would multiply by the number
  of players.

The owner wants NPC lines generated **once**, cached, and heard **identically**
by every client, on desktop and on the web.

## Decision

Move NPC speech synthesis into the shard.

1. **Trigger.** `Mobile.PublicOverheadMessage` raises
   `Mobile.OverheadSpeechSaid` (small ModernUO patch,
   `patches/0007-overhead-speech-hook.patch`). `GuoTts` ignores players,
   non-speech message types, internal maps, empty text and text over 200
   characters. `[GuoTts <text>` (GameMaster) broadcasts a line on demand for
   testing.
2. **Generation.** A bounded channel (12) feeds one worker that POSTs an inline
   ComfyUI graph — `LoadAudio` (a voice sample) → `Qwen3Loader`
   (Qwen3-TTS-12Hz-1.7B-Base) → `Qwen3VoiceClone` (literal reference
   transcript, hash-derived seed) → `SaveAudioMP3 128k` — then polls
   `/history` and downloads the result with `/view`. The address is
   `guo.tts.url` (default `http://guo.meesajarjar.com:8188`), sample and
   reference transcript are settings too. The ASR model is skipped because the
   transcript is known.
2b. **Auto-designed voices.** The first time an NPC speaks it gets its own
   voice, cast by the shard with no authoring: `Qwen3VoiceDesign` speaks the
   pangram from an instruct built deterministically from the serial (sex plus
   timbre/age/pace picked by hash), seeded by that serial. The sample is
   uploaded back to ComfyUI's input directory as `npc_<serial>.mp3` and a small
   manifest goes to `Data/GuoTts/voices/<serial>.json`. That line is skipped
   (so a name never changes voice mid-sentence) and every later line clones the
   designed voice. `guo.tts.design=false` falls back to one configured voice.
3. **Cache.** Key is `SHA-256(voice + "\n" + normalised text)`. The hash also
   seeds the model, so a line sounds the same forever. Clips live in memory
   (128) and on disk at `Data/GuoTts/<hash>.mp3` (pruned to 2000 files). A
   repeat of the same line is a disk/memory hit: no generation, immediate
   broadcast.
4. **Broadcast.** The worker posts back to the game loop and sends the clip to
   every capable client within 24 tiles (`GuoTts.GetClientsInRange`), chunked at
   60 KB. A minimum gap and a per-line "pending" flag stop storms.
5. **Protocol.** On the 0xBF custom channel, in the low-byte range the shard's
   extended table actually dispatches:

   | Direction | Packet |
   |---|---|
   | client → shard | `0xBF 0x71`, byte version — "I understand TTS" |
   | shard → client | `0xBF 0x70`, uint serial, byte[16] hash, byte chunks, byte index, ushort length, MP3 chunk |

   The client sends the hello on `LoginComplete`. Classic clients never send it,
   so they never receive audio. Capability is tracked per `NetState` in a
   `ConditionalWeakTable`, so it dies with the connection.
6. **Playback.** `GuoTtsClient` reassembles chunks by hash, computes distance
   and pan from the speaker, and hands the MP3 to `VoiceManager.PlayServerClip`
   (`AudioStreamMP3 { Data = bytes }`). That is the same slot pool, distance
   curve and volume as local voices, and it decodes from memory — which is why
   it works in the browser.
7. **Opt-in.** Playback stays behind the existing
   `Profile.ContentAudioEnabled` switch ("Regional audio and recorded NPC
   voices", Options → GUO → Content). Off by default, like every other
   recorded-content feature.

## Consequences

- One GPU generation per distinct line for the whole shard; repeats cost a
  socket write.
- The web client gets NPC voices without ComfyUI access or mixed content.
- The shard now depends on reaching ComfyUI. If the box is down, lines are
  simply silent (generation errors are logged and the queue retries later);
  speech, journal text and the rest of the game are unaffected.
- Only **literal** overhead text is synthesised. Cliloc-based NPC speech
  (numbers resolved on the client) has no server-side text, so those lines stay
  silent until a transcript or ASR pass exists.
- Voices are designed lazily: an NPC's first spoken line is silent while its
  voice is cast (a few seconds, cached on disk and reused across restarts).
  Designing and speaking use different models, so each switch pays a ComfyUI
  reload; bursts of new NPCs cost more than steady play.
- The design is deterministic but not reviewed: an NPC may end up with a voice
  that does not suit it. The manifest in `Data/GuoTts/voices/` is the override
  point for a hand-cast sample.
- The live JarJarsWorld shard runs an older ModernUO commit (e7f85d404) than
  this checkout, and its save cannot be read by assemblies from here. It is
  built on the host from its own tree; `GuoTts.cs` and the speech hook are
  copied there and the same `publish.sh release linux x64` is used. Porting
  these files forward (or upgrading the shard) is required before that host can
  take this checkout's binaries.
