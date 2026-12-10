# ClipDeck

A tray-resident screen recorder with an always-armed replay buffer, built for clipping
Discord calls after the funny thing has already happened.

Press a hotkey and the last N seconds are on disk. No window has to be open, no overlay is
injected into your games, and your microphone and your friends' voices land on **separate
audio tracks** so you can rebalance them afterwards instead of being stuck with the mix.

> **Beta.** ClipDeck has been used and tested on one PC so far. If something breaks,
> please send the log (see below).

## Try it

1. **Download** `ClipDeck-…-win-x64.zip` from the [Releases](../../releases) page and
   extract it into a folder you'll keep, such as `Documents\ClipDeck` — not your Downloads
   folder, because "start when I sign in" remembers where it is.
2. **Install ffmpeg** once. Open PowerShell or Terminal and run:
   ```
   winget install Gyan.FFmpeg
   ```
3. **Run `ClipDeck.exe`.** The app isn't code-signed, so Windows may say *"Windows
   protected your PC"* — click **More info → Run anyway**.
4. Settings open on first launch. Pick your microphone, check the meters move, and close
   the window: ClipDeck keeps running in the tray (the white dot) with the buffer armed.

| hotkey | does |
|---|---|
| **Ctrl + Alt + S** | save the last 30 seconds |
| **Ctrl + Alt + R** | start / stop a recording |
| **Ctrl + Alt + B** | arm / disarm the buffer |

Clips go to `Videos\ClipDeck`. Right-click the tray dot for the editor (trim, crop, mix the
two audio tracks, export MP4 or GIF), the clips folder and settings.

**Something wrong?** Right-click the tray dot → *view log*, and send that file
(`%APPDATA%\ClipDeck\clipdeck.log`) along with what happened.

**Removing it:** untick *start clipdeck when i sign in* in settings, exit from the tray
menu, delete the folder. Settings live in `%APPDATA%\ClipDeck`.

## Why this exists

| | NVIDIA App / ShadowPlay | OBS replay buffer | ClipDeck |
|---|---|---|---|
| Lives in the tray | yes | needs configuring | yes |
| Mic captured reliably | often not | yes | yes |
| Mic on its own track | no | yes | yes |
| Pick exact input/output devices | no | yes | yes |
| Handles a mono mic on an interface | n/a | manual routing | yes, explicitly |
| Built-in trim / crop / GIF | no | no | yes |

## How it works

One ffmpeg process runs continuously while armed, writing one-second MPEG-TS segments into
a ring buffer. Saving a clip concatenates the tail of that ring with `-c copy` — a remux,
not a re-encode, so the cost is copying bytes rather than compressing them. Measured on
this machine, writing from the temp volume to the clips volume:

| Clip length | Size | Save time |
|---|---|---|
| 19 s | 45 MB | 2.2 s |
| 155 s | 372 MB | 9.8 s |
| 307 s | 734 MB | ~20 s |

Roughly one second of saving per fifteen seconds of footage. Re-encoding the same material
would take minutes.

```
 gfxcapture (Windows Graphics Capture, d3d11) ─┐
                                               ├─► ffmpeg ─► seg_000123.ts ─► ring buffer
 WASAPI mic ────┐                              │             (1s segments,        │
                ├─► 4-channel PCM ─► stdin ────┘           continuous time)       │
 WASAPI loopback┘    (sample-locked)                                              ▼
                                         hotkey ─► byte-join (concatf) -c copy ─► .mp4
```

Four decisions carry most of the weight:

**Captured frames go straight to NVENC.** Three capture paths were benchmarked at 1080p60
on an RTX 4060 before any of this was written — video only, to isolate the choice:

| Capture path | CPU |
|---|---|
| GPU capture → NVENC direct | **3.4% of one core** |
| via system memory (`hwdownload`) | 17.8% |
| `gdigrab` | 40.6% |

The complete pipeline — capture plus 4-channel PCM intake, two pan filters, two AAC
encoders and segment muxing — measured **9.9% of one core while armed**, which is 0.6% of a
16-thread machine. That is what makes it reasonable to leave running.

**Windows Graphics Capture, not Desktop Duplication.** This matters most while a game is
running, which is exactly when clips get saved. A GPU-bound game starves Desktop
Duplication: frames stop arriving on time and ffmpeg fills the gaps with repeats, which
plays back as stutter. A real 30 s clip from a shooter at 165 Hz had **36% repeated frames**
— 38 new frames a second in a 60 fps file, with freezes up to 12 frames long.

Reproduced with a test load that behaves like a game (borderless fullscreen, flip model,
uncapped, GPU at 100%, picture changing every frame), measured through ClipDeck itself:

| Capture | repeated frames | new frames/s |
|---|---|---|
| Desktop Duplication | 13.8% | 51.2 |
| **Graphics Capture** (asked for 120, thinned to 60) | **0.5%** | **59.1** |
| either, with GPU headroom | 0% | 59.5 |

Graphics Capture also costs less idle CPU (4.4% against 5.9% of a core, video only), and
the game itself ran faster beside it (174 fps against 157). Things that were tried and did
nothing: raising ffmpeg's CPU priority, raising its GPU scheduling priority (accepted
without admin, no effect with hardware GPU scheduling on), and NVENC's fastest preset.
Realtime GPU priority actively corrupted Graphics Capture output.

Graphics Capture is selected by monitor handle rather than index, because its numbering is
not guaranteed to match. If an ffmpeg build lacks `gfxcapture`, or it dies straight after
starting, ClipDeck falls back to Desktop Duplication for the session. **Settings → Capture
→ Capture method** switches it by hand.

**Both audio sources travel as one 4-channel stream.** Channels 0/1 carry the mic and 2/3
the system mix, written in lockstep from a single thread, so the two are sample-locked by
construction; ffmpeg splits them back into two tracks with `pan` filters. Two separate
pipes would give two things that can drift and two things that can break.

**The PCM writer is paced by a wall clock, not by device callbacks.** Each pass writes
exactly as many frames as have elapsed in real time, drawing silence from idle or stalled
devices. Without this, audio drifts out of sync with video over a long session.

**A recording is the same mechanism as a replay.** Starting a recording pins the ring so
pruning stops; stopping it concatenates from the pin. A long recording therefore costs only
the time to copy its data, because it was never re-encoded either.

## Requirements

- Windows 10 2004 or later (Windows 11 recommended).
- **ffmpeg**, found on `PATH`, beside `ClipDeck.exe`, in a winget or scoop install, or set
  explicitly in Settings (`winget install Gyan.FFmpeg`). **FFmpeg 8 or later** for Graphics
  Capture; older builds fall back to Desktop Duplication, and builds before 5.1 also to the
  older segment joiner.
- Any GPU. The encoder setting defaults to **auto**: on first arm ClipDeck runs a
  one-second test capture with NVIDIA NVENC, AMD AMF, Intel Quick Sync, Windows Media
  Foundation (which drives whatever hardware encoder the PC has) and finally the CPU, and
  keeps the first that works. The settings status line says which one it is using.
- The release zip carries its own .NET runtime; building from source needs the .NET 10 SDK.

## Build and test

```
dotnet build -c Release
dotnet test
```

The executable lands in `src/ClipDeck/bin/Release/net10.0-windows10.0.19041.0/`.

To make the zip that goes on a GitHub release — one self-contained `ClipDeck.exe`, no .NET
install needed — run:

```
powershell -ExecutionPolicy Bypass -File tools\package.ps1
```

It writes `dist\ClipDeck-<version>-win-x64.zip`.

`dotnet test` runs the unit suite: ring-buffer ordering and retention, the channel mixer,
settings clamping, hotkey formatting, and the ffmpeg command builders. The command builders
are worth the coverage — a wrong `-map` or a missing filter produces a file that looks fine
until someone plays it.

## Default hotkeys

| Action | Keys |
|---|---|
| Save the last N seconds | `Ctrl + Alt + S` |
| Start / stop a recording | `Ctrl + Alt + R` |
| Arm / disarm the buffer | `Ctrl + Alt + B` |

All three are rebindable in Settings. If another application already owns a combination,
ClipDeck says so rather than failing silently, and it distinguishes that from two ClipDeck
actions sharing a binding.

## Audio, and the mono-mic trap

An audio interface presents its inputs as a single **stereo pair**. A mono microphone
plugged into input 1 therefore arrives with your voice on the left channel and digital
silence on the right. Recorded as-is it is hard-panned and half as loud as it should be,
which sounds like a half-broken microphone — even though Discord and a DAW both handle the
same device correctly, because they treat it as a mono source.

**Settings → Audio → Mic input** handles this: *Stereo*, *Input 1 centred*, *Input 2
centred*, or *both mixed to centre*. If one side of the pair never carries signal, the
settings window notices and says which option to pick.

**Settings → Audio → Record** chooses what the system track holds: *Everything I hear*, or
*Only Discord*. The second uses Windows' per-process loopback on the root of Discord's
process tree (its voice audio comes from a child process), so the game, the browser and
notification sounds stay out of the clip. If Discord is not running, everything you hear is
recorded instead and the live panel says so in amber; capture switches over within a few
seconds of Discord starting, and back when it closes. Checked with a stand-in app: its tone
was recorded and a second process's tone was absent (down to the bandpass filter's own
leakage, 20 dB under).

Audio settings apply the instant you change them — no Apply button. Hiding a device change
behind a button makes a correctly chosen microphone look broken, because the level meter
above it keeps reporting the device capture is still bound to.

### A/V sync

Two separate faults lived here, and the first one hid the second.

**The joiner was stretching every clip.** Segments used to be written with their timestamps
reset to zero and stitched with ffmpeg's concat demuxer, which places each file after the
previous one's *length*. A segment's length is set by its last AAC packet (21.3 ms each),
which overhangs its last video frame by a varying amount — so every one-second boundary
opened a 3–19 ms gap in the video and none in the audio. On a real 30 s clip: 25 gaps,
275 ms in total, 1800 frames claiming 30.27 s. Each gap is a visible hitch, once a second,
and together they let the video fall steadily behind the sound.

Now segments keep their continuous timestamps and a save joins them byte for byte
(`concatf`), which is what MPEG-TS is built for. Every packet survives; there are no gaps;
1800 frames are 30.000 s. A capture restart, where the new ffmpeg's clock starts again
near zero, is re-based by ffmpeg's discontinuity handling — tested down to a 3 s jump.

*An earlier version of this README reported the drift as effectively zero. That was wrong.
Those measurements fitted a line through offsets taken across the clip, and the stretch was
absorbed into the result rather than seen.*

**The correction was in the wrong place.** With the stretch gone the true constant offset
showed: audio about 230 ms late. Both ways of correcting it during capture — delaying the
PCM feed, and `-itsoffset` on the input — barely moved it, because ffmpeg re-zeroes each
encoded stream's start and the shift is absorbed into the start-up race between the first
sample and the first frame (100 ms more correction: 9 ms less lag).

A save, though, is a stream copy with no encoder to undo anything. It reads the segments
twice — video from one, audio from the other, time-shifted — and the shift holds exactly.

Measured end to end through ClipDeck with a flash-and-beep rig whose two signals share one
clock, 15 pairs per run:

| | offset | spread across the clip |
|---|---|---|
| Before (old join, old correction) | +114 drifting to −148 ms | 262 ms |
| Uncorrected, new join, Graphics Capture | +226 … +234 ms (4 runs) | 0–5 ms |
| Uncorrected, new join, Desktop Duplication | +197 … +206 ms (2 runs) | 4–7 ms |
| **Corrected (default)** | **+14 ms** | **0 ms** |

The built-in correction is per capture method, leaving audio slightly late rather than
early because early sound is noticed far sooner. **Settings → Audio → Sync nudge** adds a
manual offset on top; leave it at 0 unless a particular setup measures differently. It
applies at save time, so changing it no longer restarts capture.

## The editor

Open it from the tray (it loads your most recent clip), or let it open automatically after
a save. Opened that way it never takes focus — a save usually happens mid-game, and
grabbing focus pulls you out of the match or minimises an exclusive-fullscreen game. With a
fullscreen app in front it opens minimised, ready in the taskbar. An editor that is
already open keeps its clip rather than having its trim and crop swapped out.

- **Play** — click the video, or press Space. Playback stays inside the trimmed range.
- **Scrub** — drag along the timeline. ← → step a frame, Shift+← → a second,
  Home / End jump to the in / out points.
- **Trim** — drag the handles, or press I / O at the playhead. The timeline draws both
  audio tracks — everyone else above, your mic below — so the moment someone spoke is
  visible before you play anything.
- **Crop** — drag across the video. A click never clears a crop; *Clear* does.
- **Mix** — independent faders for your mic and everyone else, each with its measured
  level, a live meter, and *Match levels*
- **Export** — MP4 (NVENC, falling back to CPU if the encoder is busy) or GIF with a
  per-clip 256-colour palette, with optional downscaling

Exports re-encode, because a crop changes frame geometry and a trim lands between
keyframes. Saving from the buffer never does.

### The preview mixes the audio itself

WPF's `MediaElement` plays exactly **one** of a clip's audio tracks, and offers no way to
choose which or to set a per-track gain. Measured on a two-track clip with a 300 Hz tone on
track 0 and 3 kHz on track 1, it plays **the last track** — system audio — with the
microphone 34 dB down, i.e. absent:

| preview | mic track (300 Hz) | system track (3 kHz) |
| --- | --- | --- |
| MediaElement, as it was | −67.4 dB | −33.1 dB |
| own mixer, "Mixed" | −27.1 dB | −27.1 dB |
| own mixer, "Microphone only" | −27.1 dB | −67.4 dB |
| own mixer, "System audio only" | −61.3 dB | −27.1 dB |
| own mixer, mic fader at 25 % | −39.1 dB | −27.1 dB |

So the editor's faders adjusted something nobody could hear, and switching to *Microphone
only* changed nothing audible — which looks exactly like a microphone that was never
recorded.

`PreviewAudio` decodes each track to wav once (~0.3 s for a 30 s clip) and mixes them with
the editor's own gains, summing and limiting at 0.97 the way the export's
`volume → amix → alimiter` graph does. Gains apply on the next buffer, so a fader is
audible as you drag it. `MediaElement` keeps the video and is muted. `MixState.For` is the
single mapping from export mode to what you hear, and it is unit-tested against the
exporter's mapping — including how both degrade on a clip with only one track.

Above 20 minutes the decode is skipped and `MediaElement`'s own audio is used instead; the
panel says so rather than pretending the faders work. Decoded wavs are deleted when the
editor closes, and any left behind by a crash are swept at startup.

### Seeing the levels

Each fader shows its track's peak and its level **while it is actually sounding**. That
distinction is the whole measurement: a microphone is silent between sentences and game
audio never stops, so averaging each track over the whole clip counts a speaker's pauses
against them. On a clip with speech in a tenth of it, measured here:

| | whole-clip average | while sounding |
| --- | --- | --- |
| mic | −37.1 dB | −27.1 dB |
| system | −30.2 dB | −30.2 dB |
| verdict | "mic is 7 dB under" | mic is 3 dB **over** |

The first reading is wrong in the direction that does damage: it would boost a correctly
set microphone by 7 dB, into the limiter. Levels are gated the way EBU R128 gates
loudness — an absolute floor at −60 dBFS to drop silence and room tone, then a relative
floor 10 dB under the running mean — and every judgement about balance uses the gated
figure.

**Match levels** moves the mic fader to sit level with the other track, in whichever
direction that needs. It stops at 400 %, and stops earlier than that if the mic's own peak
leaves less headroom, because boosting a track that already peaks near full scale just
feeds the limiter. When it stops short it says by how much, and which stop it hit.

Live peak meters run under each fader while previewing, so a fader move has a visible
effect as well as an audible one.

### Keeping the preview's sound on the picture

The preview's sound used to run behind the picture, and nothing noticed. Drift was judged
by where the audio was *read*, which leads what is audible by the output buffer, against a
180 ms threshold that it never crossed. Measured by recording the editor's own playback of
a flash-and-beep clip, the sound arrived **~115 ms after the picture**: about 40 ms of audio
device start-up, the rest because MediaElement's reported position trails the frame it is
actually showing.

Now the sound starts once the picture is visibly moving, runs 125 ms ahead of
MediaElement's position (110 ms measured +34, 140 measured −22), and is judged by what the
device has actually played, against the offset measured just after it started — so normal
start-up variation is not mistaken for drift. Result: **within one frame (≈ −3 ms)**, and
no corrective restarts across three runs. Pausing now stops the device outright, so a seek
no longer replays a blip of the old position.

## Look

The windows follow bingbof.lol: monochrome (white alphas on black; the one colour,
`#ff8a8a`, marks clipping, fallback devices and failures), everything lowercase, square
corners, and two kinds of control — boxed controls are glass with a hairline edge and
invert to black-on-white with a white glow on hover. All of it lives in `UI/Theme.xaml`,
whose tokens mirror the site's `:root` block.

- **ArialTall** is the site's typeface: Arimo with every vertical coordinate × 1.45.
  `tools/build_arialtall.py` rebuilds it from full Arimo, so every glyph the app can show
  (arrows, accented device names) matches, and bakes in the site's 0.07em letter-spacing,
  since WPF has no letter-spacing. Arimo is SIL OFL 1.1; the licence ships beside the
  app in `Fonts/OFL.txt`.
- **The backdrop** is the site's background as a still frame: two noise fields upscaled
  into haze, faint scanlines, the vignette. It is drawn once and never animated — the
  site's own reduced-motion rendering — so the recorder spends nothing on its windows
  while a game runs.
- **Title bars** are black with square corners (DWM attributes), and the tray menu uses
  the same font and inverting rows.
- **Icons** keep the record dot, in black and white on a square tile: white when armed,
  dimmed when idle, inverted (black on white) while recording, slashed when capture has
  stopped. `tools/build_icons.py` draws them.
- **Hover sound**: the site's tick plays when the pointer enters an enabled button, at
  the site's level (a quarter of full). *Settings → behaviour* turns it off, instantly.
  Quick hovers overlap rather than cut each other off, and the audio output closes after
  a few idle seconds. Like any sound on the PC, it is heard by "everything I hear"
  capture, so hovering around while armed can leave a quiet tick in the replay buffer.
- **Lowercase** extends to generated text — device names, hotkeys, notifications and
  error messages are lowercased where they are shown, the way the site lowercases in
  CSS. File paths in the settings stay exactly as typed.

## Robustness

- **ffmpeg cannot outlive ClipDeck.** It is held in a Windows job object with
  `KILL_ON_JOB_CLOSE`, so even a Task Manager kill cannot leave it writing segments forever.
- **Capture restarts itself.** A lost d3d11 device — resolution change, lock screen, a game
  taking exclusive fullscreen — rebuilds the pipeline with backoff. Segment numbering
  continues across the restart rather than resetting to zero, which would otherwise
  overwrite live segments and scramble the ordering every save depends on. The restart
  budget resets once capture has been stable for 90 seconds.
- **Pruning stands down while a save is running.** A save reads the files it listed moments
  earlier; deleting them underneath it truncates the clip with no error anywhere.
- **Saves are checked.** The finished duration is compared against the span that was asked
  for, and a short clip is reported rather than quietly handed over.
- **Saves are atomic.** A clip is written under a working name and renamed only once ffmpeg
  succeeds, so an interrupted save can never leave a file in the clips folder that looks
  finished but will not open. Leftovers are cleared at startup.
- **A missing device is reported, not hidden.** If the device you chose is unavailable,
  capture falls back to the Windows default so you still get audio, and both the log and
  the settings window say the fallback is in use.
- **Recording stops before the disk fills.** It is saved and you are told. If the buffer
  drive fills while merely armed, capture stops and says the drive is full, instead of
  restarting five times and reporting only that it "stopped repeatedly".
- **Graphics Capture falls back.** Unavailable at start, or failing twice in a row before
  writing anything, it is replaced by Desktop Duplication for the session rather than
  leaving no capture at all. A single crash after a restart stays on Graphics Capture.
- **A screen-mode change keeps the picture.** Graphics Capture scales to the configured
  size (`resize_mode=scale_aspect`), so switching to 720p mid-game neither restarts capture
  nor leaves half the frame black.
- **A still screen still records the present.** Graphics Capture only delivers a frame
  when the desktop is redrawn, and ffmpeg writes nothing while it waits — so on an idle
  screen (a Discord call over the desktop) segments fell up to 46 s behind real time, a
  save returned footage that ended that long ago, and audio was dropped because ffmpeg
  stopped reading it. Two fixes: a one-pixel, 99.6 %-transparent, click-through window in
  the captured screen's top-left corner flips its opacity four times a second while armed and
  re-asserts always-on-top each second (the taskbar would otherwise cover it), forcing a
  frame at least every 250 ms (hidden while a fullscreen app is in front); and the audio
  feeder now reads the taps and writes the pipe on separate threads with up to 60 s queued
  between, so a stalled ffmpeg can never stop the microphone being read. On a still screen:
  before, 13 segments a minute with waits up to 11.6 s; after, one a second.
- **Sync no longer depends on luck.** Each of those stalls — including one at every start-up
  — left a random amount of audio waiting in the device buffers, and it never drained: the
  same test on two fresh launches of the old build gave +47 and +7 ms; the new build gives
  +15 and +4. A safety net also trims any standing backlog over 20 ms, a sample or two at a
  time.
- **Recordings survive a crash, a kill, a power cut or a shutdown.** A marker is written
  when a recording starts. If ClipDeck finds one at the next start, it moves the
  recording's segments aside before clearing the buffer and saves them as
  *Recording (recovered) …*, with a notification. Killed 25 s into a recording, the
  relaunch saved all 25.2 s with no gaps in under two seconds.
- **Nothing you did is lost by accident.** Disarming, exiting, or a settings change that
  needs a restart saves a running recording first; a second save pressed during the first
  is queued, not dropped; exit waits for a save in progress.
- **Capture stopping is announced.** A full drive or repeated crashes used to change only
  the tray icon; now a notification says what happened and how to resume. A
  recording is refused up front with under 2 GB free.
- **Audio comes back by itself.** A watchdog checks both taps every few seconds: a dead
  stream is restarted, a missing chosen device is replaced by the default and swapped back
  when it returns, and "Default playback device" follows Windows when you switch outputs.
- **The preview cannot disagree with the export.** Both derive from one mapping of audio
  mode to track gains, and "keep separate tracks" carries the faders through to the two
  exported tracks instead of silently discarding them.

## Notes and limits

- **Disk writes.** While armed, ClipDeck writes continuously at roughly your video bitrate
  (~2.6 MB/s at 20 Mbps). The ring is bounded, so space usage is capped, but leaving it
  armed around the clock is a meaningful amount of SSD wear. Arm it when you sit down to
  hang out, or point the buffer folder at a spare drive.
- **System audio follows a new default output within a few seconds.** Windows reroutes
  capture streams automatically but not loopback, so the watchdog notices the change and
  rebinds; a second or two of system audio can be missing around a switch.
- **One display at a time.** Pick which in Settings.
- **No AV1.** `av1_nvenc` encodes, but its segments could never be joined into a clip by
  the stream-copy save, so the option was removed; an old setting falls back to H.264.

## Possible next steps

- Keep game audio on its own third track when "Only Discord" is chosen.
- Capture a specific window rather than a whole display.
- Auto-arm when Discord starts, to avoid leaving the buffer running all day.
