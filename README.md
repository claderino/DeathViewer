# DeathViewer

A [Dalamud](https://github.com/goatcorp/Dalamud) plugin that acts as a companion to
[DeathRecap](https://github.com/Kouzukii/ffxiv-deathrecap): whenever a death is
reported, DeathViewer prints a single clickable chat link next to it:

- **[Deaths]** — opens the DeathRecap-style death list window for the current instance.
  From there you can open each death's **video recording** (▶ per death), the
  **fflogs-style replay** (damage-over-time chart + event table for the selected death),
  and the **ARR-style `.dat` playback** (▶ Play .dat button)

## Features

- **Rolling video buffer, cut at the death (DeathRecap-style)**: the game window (or any
  window you pick, e.g. a [Mask of Kefka](https://github.com/doomzao/mask-of-kefka) mirror
  window) is captured continuously via the Windows Graphics Capture API and piped into
  ffmpeg as fragmented-mp4 segments. Only the last `BufferSeconds` (default **30**,
  configurable) are kept in the rolling buffer; when someone dies, the last N seconds —
  ending right at the death — are assembled into their own mp4
  (`Death_<player>_<timestamp>.mp4`) in your configured output folder
  (default `Videos\DeathViewer`). The live buffer keeps rolling afterwards, so multiple
  deaths in one pull each get their own video.
- **Chat links**: uses Dalamud's clickable chat-link payloads, same mechanism DeathRecap
  uses for its "[ Show Death Recap ]" link. Death detection hooks the same game packets
  DeathRecap hooks, so the links appear exactly when DeathRecap reports a death.
- **fflogs-style replay**: a damage-over-time chart plus a table of damage/heals/DoTs/HoTs
  with icons, crits and direct hits, in the style of [Better Deaths](https://github.com/Nainaiowo/better-deaths).
- **ARR-style packet replay (.dat)**: DeathViewer also drives the game's own duty-replay
  recorder (via the vendored Hypostasis structs, same mechanism
  [ARealmRecorded](https://github.com/UnknownX7/ARealmRecorded) uses) and copies the
  resulting `.dat` files into the output folder. If ARealmRecorded is loaded, it drives
  the recording instead and DeathViewer just collects the files. Play the `.dat` back in
  ARealmRecorded.
- **Native `.dat` playback**: each `.dat` in the recordings window has a **▶ Play** button
  that starts playback through the game's own replay system (ported from ARealmRecorded's
  ReplayManager — no ARR needed; if ARR is loaded it keeps driving replays instead).
  When playback starts, the **party camera panel opens automatically**.
- **Party camera panel** (`/dv party`): clickable party list — click a player (or 🎥) to
  swing the camera to them via idle cam, or GPose to click any character in the viewport.
  Works live and during playback of a DeathViewer-recorded `.dat` (every party member
  is in the packet log, so no need for their .dat to view your own recording from their
  position). To see a fight from a perspective your client never saw, that player still
  needs to share their own `.dat`/mp4.

## Install / auto-updates

In Dalamud's plugin installer, add this as a **custom repository**:

```
https://github.com/claderino/DeathViewer/releases/latest/download/pluginmaster.json
```

The `latest` GitHub release is overwritten on every push to `main` by
`.github/workflows/release.yml`, so Dalamud will offer automatic updates.

## Configuration (`/deathviewer` or `/dv`)

| Option | Default | Description |
| --- | --- | --- |
| Record continuously | on | Rolling buffer; start/stop with `/dv record on|off`, the DTR / server info bar entry (`● REC` / `○ DV`, top of the game window), or the plugin's own toggle bar |
| Buffer length | 30 s | Seconds of video kept before each death |
| After-death seconds | 1 s | Video also rolls this long past the death before being cut |
| Capture FPS | 30 | Frame rate fed to the encoder |
| Quality (CRF) | 23 | x264 CRF, lower = better/bigger |
| Resolution scale | 100 % | Downscale before encoding |
| Output folder | `Videos\DeathViewer` | Where death mp4s are saved |
| ffmpeg path | auto | Empty = auto-detect (PATH, OBS, winget); can download a static build |
| Capture source | clean mirror window (MoK-style) | By default DeathViewer spins up its own Mask-of-Kefka-like borderless background window showing the game backbuffer *without* Dalamud overlays (shared-texture bridge, starts minimized) and records that. Alternatives: game window, a picked window, whole display |
| Announce for | everyone | Just me / my party / everyone |
| Only when DeathRecap is loaded | off | Restrict chat links to when DeathRecap is installed |
| Verbose debug logging | off | More detail in the Dalamud log, tagged `[DeathViewer]` — enable this, reproduce the issue, then share the log (config window has buttons to open the log window/folder) |

## Requirements

- Windows 10 1809+ (window capture prefers 20348+; falls back to display capture + crop)
- ffmpeg (auto-detected, or downloaded via the config window)

## Development

```
dotnet build DeathViewer/DeathViewer.csproj -c Release
```

The packaged zip is produced by DalamudPackager at
`DeathViewer/bin/Release/DeathViewer/latest.zip`.
