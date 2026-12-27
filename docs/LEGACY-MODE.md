# Legacy Xonotic Mode & DarkPlaces Audio Mixer

Vortex Arena includes a separate **legacy compatibility stack** (`src/VortexArena.QuakeC` + `src/VortexArena.Legacy` + `game/legacy/`) that speaks the DarkPlaces DP7 protocol and runs server-supplied QuakeC bytecode (`csprogs.dat`, `menu.dat`, `progs.dat`) in a validated VM. This lets a Vortex Arena client join unmodified stock Xonotic servers without changing the native Vortex Arena protocol ([ADR-0019](../planning/decisions/ADR-0019-legacy-compatibility-mode.md)).

---

## Joining a Stock Xonotic Server

Legacy compatibility mode is **enabled by default**: clicking any stock Xonotic server in the multiplayer server browser (or running `legacy_connect <host[:port]>`) connects automatically.

When `legacy_xonotic_data` is empty (the default), Vortex Arena first auto-detects an installed Xonotic `data` directory in conventional locations and otherwise links its own bundled `data/` directory (downloading the server's `csprogs.dat` and any missing maps on demand into `~/XonData/legacy/dlcache/`). You can still override the data directory explicitly:

```bash
# Command line
./vx run -- --legacy-connect <host[:port]>
./vx run -- --legacy-data /path/to/xonotic/data --legacy-connect <host[:port]>

# Or inside the Vortex Arena console
legacy_connect <host[:port]>
legacy_xonotic_data "/path/to/xonotic/data"   # optional override (also used for legacy_menu / legacy_map)
```

Other legacy launch flags and commands:

- `--legacy-menu` — launch directly into Xonotic's `menu.dat` front-end (requires a Xonotic `data` folder containing `menu.dat`)
- `--legacy-map <map>` / console `legacy_map <map>` — host a local `progs.dat` listen server inside the game process (requires a Xonotic `data` folder containing `progs.dat`)
- `legacy_status 1` — print a one-second status line in the console

### Configuration isolation & HTTP map downloads

- Legacy sessions use their own cvar store, VFS, and config (`~/XonData/legacy/data/config.cfg`), completely isolated from your native Vortex Arena `config.cfg`.
- When a stock server requires a map or package missing locally, the client downloads it via the server's `curl --pak` flow into `~/XonData/legacy/dlcache/` (controlled by `legacy_curl_*` cvars).
- The loading screen shows each file while it arrives: `MAP PK3`, `ASSET PACK` or `LEGACY CSPROGS` (the server's client program, whether it comes over HTTP or through the game connection), with its size, speed and time left.
- Session logs write to `~/XonData/logs/legacy-<stamp>.log`.
- **WSL2 local server note:** Windows UDP traffic to `127.0.0.1` is not forwarded into WSL2; bind a WSL `darkplaces-dedicated` test server to the WSL interface (`wsl hostname -I`) with `sv_public 0`.

Full technical specification and remaining checklist: **[`planning/specs/legacy-compat.md`](../planning/specs/legacy-compat.md)**.

---

## DarkPlaces Software Audio Mixer

Both native Vortex Arena and legacy compatibility mode route audio through a Godot-free port of DarkPlaces' software mixer (`src/VortexArena.Engine/Audio/DpSoundSystem.cs` + `game/audio/DpAudio.cs`), mixing 512-frame blocks at 48 kHz directly on the audio thread (`DpMixerStream`) for faithful attenuation, panning, looping, underwater filtering, soft clipping, and channel stealing.

### Key audio cvars

- Volumes: `mastervolume`, `volume`, `bgmvolume`, `snd_staticvolume`, `snd_channel0volume`..`snd_channel7volume`
- Spatialization & quality: `snd_soundradius`, `snd_attenuation_exponent`, `snd_attenuation_decibel`, `snd_spatialization_occlusion`, `snd_softclip`, `snd_maxchannelvolume`, `snd_swapstereo`, `snd_mutewhenidle`
- Fallback toggle: `snd_darkplaces 0` restores the earlier Godot audio-node path (read when audio settings are applied).

### Audio diagnostics & offline capture

Useful environment variables when testing audio parity or latency without speakers:

- `VORTEX_AUDIO_TRACE=1` — logs active path (`direct` vs `queue`), channel counts, latency stats, underruns, and mixer cost once per second
- `VORTEX_AUDIO_QUEUE=1` — force the queued generator thread fallback (or pass a frame count >= 256)
- `VORTEX_AUDIO_CAPTURE=<file.wav>` — record the Master bus to a WAV file
- `VORTEX_AUDIO_MIXDUMP=<file.f32>` — dump raw float32 stereo 48 kHz mixer output
- `VORTEX_AUDIO_OFFLINE=750` — mix fixed frame counts per server tick offline (for deterministic comparison against DarkPlaces `-simsound`)
- `VORTEX_AUDIO_NOIDLEMUTE=1` — keep audio active when the window is unfocused or headless
- `VORTEX_AUDIO_SILENT=1` — run the mixer normally while outputting silence

---

## Renderer Comparison Dev Commands

When comparing native rendering frames side-by-side against DarkPlaces (typically paired with `--observe` and `+defer`), these console commands (`game/client/RenderDevCommands.cs`) are available:

- `r_observe x y z [yaw pitch]` — reposition the observer camera at runtime
- `r_shot <absolute-path.png>` — save the next drawn frame
- `r_hud 0` — hide all 2D match overlays (including vignette) for clean color comparisons
- `r_effect <effectinfo-name> x y z` — spawn a named particle effect at a point
- `r_frametimes <seconds> <path>` — write frame-time statistics to disk
- `r_dumpmaterials` — list material types currently in view
- `r_darkplaces_colour` *(default `1`, read at boot)* — use DarkPlaces color/lighting arithmetic (`0` selects the earlier linear-light combine)
