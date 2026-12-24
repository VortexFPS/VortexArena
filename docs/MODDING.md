# Client Mods (WebAssembly Sandbox)

Vortex Arena includes a deny-by-default WebAssembly sandbox (powered by Wasmtime) so modded servers can deliver custom HUDs, overlays, audio cues, and UI panels to clients without requiring players to install a custom game build.

- **Security boundary:** Mods can read networked match/player state and submit 2D draw commands, audio cues, and UI—they cannot touch the filesystem, network sockets, OS environment, or authoritative physics/movement.
- **Current status:** Opt-in during Alpha (`cl_allow_mods 0` by default). Core hosting, in-band download, SHA-256 caching, off-thread compilation, consent prompts, and the C# guest SDK work on Windows x64; remaining Alpha items (connecting per-mod asset packs to the game host, download progress UI, cross-platform packaging verification) are tracked on the [Roadmap](../ROADMAP.md#sandboxed-webassembly-client-mods).

---

## For Players

Client mods are disabled until you opt in:

```text
cl_allow_mods 1
```

When you join a server that offers a mod:

1. Vortex Arena displays a consent prompt showing the mod's title, author, description, and requested capabilities (`net`, `sound`) **before downloading anything**.
2. Approve or refuse with the prompt's function keys (`F1`–`F4`) or console commands:
   - `mod_allow [once|server|everywhere]`
   - `mod_deny [once|mod|server]`
3. Manage remembered decisions with `mod_consent_list` and `mod_consent_forget` (stored in `~/XonData/mod-consent.json`). Consent is bound to the manifest SHA-256—any file or metadata change triggers a fresh prompt.

Downloaded modules are stored by content hash in `~/XonData/modcache/` and compiled native caches in `~/XonData/modcompiled/`. Both directories are safe to delete at any time.

### Testing a local `.wasm` module without a server

Place the compiled `.wasm` file in `~/XonData/mods/` (for example `~/XonData/mods/hello-hud.wasm`) and run in the console during a match:

```text
cl_allow_mods 1
mod_load hello-hud
mod_status
mod_unload
```

`mod_status` reports whether the mod is running or why the sandbox disabled it (trap, memory cap, or frame-budget overrun).

---

## For Server Operators

Configure a server-offered mod via `server.cfg` or `--cvar` flags before the map boots. The server hashes the files and generates the manifest automatically:

| Cvar | Description |
|---|---|
| `sv_mod_module` | Path to the client `.wasm` module (empty = no mod offered) |
| `sv_mod_packs` | Semicolon-separated paths to `.pk3` asset packs |
| `sv_mod_id`, `sv_mod_version` | Short identifier (`[A-Za-z0-9._-]`) and version string |
| `sv_mod_title`, `sv_mod_description`, `sv_mod_author` | Metadata shown to players on the consent prompt |
| `sv_mod_capabilities` | Requested capabilities (`net`, `sound`) |
| `sv_mod_required` | `1` disconnects clients who decline or fail to load the mod; `0` (default) lets them play without it. Not enforced on a listen host's own local client. |

Server logs record each peer's decision (`[mods] mod: peer N is running the mod` or `ConsentDenied`).

### Local two-process test

```bash
# Terminal 1: host offering hello-hud
"$GODOT" --headless --path . --host stormkeep --port 26712 \
  --cvar sv_mod_module "$PWD/modding-sdk/csharp/templates/hello-hud/bin/Release/net10.0/wasi-wasm/publish/hello-hud.wasm" \
  --cvar sv_mod_id hello-hud --cvar sv_mod_title "Hello HUD"

# Terminal 2: client joining with mods enabled
"$GODOT" --path . --connect 127.0.0.1:26712 --cvar cl_allow_mods 1 --cvar sv_autopause 0
```

---

## For Mod Authors

- **[`modding-sdk/README.md`](../modding-sdk/README.md)** — building a C# mod with NativeAOT-LLVM + WASI SDK and trying the `hello-hud` template
- **[`modding-sdk/ABI.md`](../modding-sdk/ABI.md)** — language-neutral `vortex_1` export/import ABI, draw command buffer, and frame budgets
- **[`planning/specs/modding.md`](../planning/specs/modding.md)** — full security model, offer wire protocol, and pre-ship checklist
