# Client Mods (WebAssembly Sandbox)

Vortex Arena includes a deny-by-default WebAssembly sandbox (powered by Wasmtime) so modded servers can deliver custom HUDs, overlays, audio cues, and UI panels to clients without requiring players to install a custom game build.

- **Security boundary:** Client mods can read HUD state, draw, bind a weapon screen and read or capture gameplay input. While a mod has captured the keyboard it also receives the keys pressed and the text typed, but never anything typed into chat, the console or a menu. Escape and console binds remain available. File reads are limited to the mod’s own packs. Client mods cannot access personal files, sockets, the OS environment or authoritative physics.
- **Current status:** Opt-in during Alpha (`cl_allow_mods 0` by default). Core hosting, in-band download, SHA-256 caching, off-thread compilation, consent prompts, and the C# guest SDK work on Windows x64; remaining Alpha items (download progress UI, cross-platform packaging verification) are tracked on the [Roadmap](../ROADMAP.md#sandboxed-webassembly-client-mods).

---

## For Players

Client mods are disabled until you opt in:

```text
cl_allow_mods 1
```

When you join a server that offers a mod:

1. Vortex Arena displays a consent prompt showing the mod's title, author, description, and requested capabilities (`net`, `sound`, `camera`, `replay_control`) **before downloading anything**.
2. Approve or refuse with the prompt's function keys (`F1`–`F4`) or console commands:
   - `mod_allow [once|server|everywhere]`
   - `mod_deny [once|mod|server]`
3. Manage remembered decisions with `mod_consent_list` and `mod_consent_forget` (stored in `~/XonData/mod-consent.json`). Consent is bound to the manifest SHA-256—any file or metadata change triggers a fresh prompt.

While the files arrive during a join, the loading screen names the one being downloaded (`WASM MOD` for the module, `ASSET PACK` for its packages), with its size, speed, time left and place among the others.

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

### Camera and demo mods

Two capabilities let a mod direct what you see. Both are presentation only: nothing a mod does with them reaches the server, a recording, or anyone else.

- **`camera`** — the mod may move **your** camera, but only while you spectate, watch through a relay, or watch a demo. While you play, your view is your own: the request is refused. It can pick one of the game's camera directors (`freefly`, `follow`, `campath`) or place the camera itself. It never changes your `cl_camera_director`; when the mod stops, lets go, or the moment passes (you join the match), your own camera comes back.
- **`replay_control`** — the mod may seek, pause, change the speed of, step and set timed triggers on a demo you play **on your own**. Never on a relay, a replay other people are watching, or a live match.

A mod you load yourself with `mod_load` gets both (you chose the file). `mod_status` shows whether the mod holds the camera, how many demo triggers it has set, and how many requests it was refused. The `orbit-cam` template in `modding-sdk/csharp/templates/` is a small example.

---

## For Server Operators

The client verifies each cached pack against its manifest SHA-256 before mounting it, including
assets-only offers. Game pictures and sounds take priority over downloaded assets. Configuration
readers ignore downloaded packs. A mod can list and read its own pack files using UTF-8 relative
paths up to 256 characters. Sound playback and streamed PCM both require the `sound` capability.
The client clears mod assets and input capture on failure, disconnect or `mod_unload`.

Configure a server-offered mod via `server.cfg` or `--cvar` flags before the map boots. The server hashes the files and generates the manifest automatically:

| Cvar | Description |
|---|---|
| `sv_mod_module` | Path to the client `.wasm` module (empty = no mod offered) |
| `sv_mod_packs` | Semicolon-separated paths to `.pk3` asset packs |
| `sv_mod_id`, `sv_mod_version` | Short identifier (`[A-Za-z0-9._-]`) and version string |
| `sv_mod_title`, `sv_mod_description`, `sv_mod_author` | Metadata shown to players on the consent prompt |
| `sv_mod_capabilities` | Requested capabilities, space-separated: `net`, `sound`, `camera`, `replay_control` (see below) |
| `sv_mod_required` | `1` disconnects clients who decline or fail to load the mod; `0` (default) lets them play without it. Not enforced on a listen host's own local client. |
| `sv_mod_server_assembly` | Semicolon-separated paths of server mods (C# `.dll`), see [Server Mods](#server-mods-native-c). Works with or without a client mod |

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

## Server Mods (Native C#)

A server mod is a .NET class library that runs inside the server. It can add weapons, items, monsters, turrets, vehicles, mutators and gametypes, take over map entities, and react to what players do, without changes to the game's source. Players download nothing for it; a mod that also wants to draw on their screens pairs up with a client mod.

> **A server mod is not sandboxed.** It has every right of the server process: files, network, everything. Load only assemblies you trust.

```text
sv_mod_server_assembly "/srv/mods/smb/SmbServer.dll;/srv/mods/other/Other.dll"
```

Set it before the map starts (`server.cfg`, `--cvar`, or the server console followed by a map change). Relative paths start at the server's working directory. Mods are loaded afresh for every match, so a rebuilt `.dll` is picked up on the next map. A mod that cannot be loaded is reported in the log and left out; the server starts regardless. `servermods` in the server console lists what is loaded.

### Writing one

Reference `VortexArena.Common` (and `VortexArena.Server` if you need it) with `<Private>false</Private>`, so that the game's assemblies are not copied beside yours, and implement `IVortexServerMod`:

```csharp
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Modding;

[Monster]
public sealed class Goomba : Monster
{
    public Goomba() { NetName = "goomba"; DisplayName = "Goomba"; StartHealth = 10; }
}

public sealed class SmbMod : IVortexServerMod
{
    private IServerModContext _ctx = null!;

    public string Id => "smb";
    public string Name => "Super Example";
    public string Version => "1.0";
    public string Description => "Blocks and coins";
    public string Author => "you";

    public void OnLoad(IServerModContext ctx)
    {
        _ctx = ctx;
        ctx.RegisterCvar("smb_lives", "3", "lives per player");
        ctx.RegisterMapEntitySpawner("smb_block", e => { e.Entity!.NetName = e.GetString("contents", "coin"); return true; });
        ctx.RegisterImpulse(200, player => { player.Velocity.Z = 700; return true; });
        ctx.RegisterClientCommand("smb_warp", c => { c.Reply($"to {c.Args[0]}"); return true; }, "go to a level");
        ctx.AddHook(GameHooks.PlayerPhysicsModify, (ref GameHooks.PlayerPhysicsModifyArgs a) =>
        {
            a.GravityMultiplier = 0.5f;
            return false;
        });
    }

    public void OnMapStart(string mapName) { }
    public void OnServerTick(float dt) { }
    public void OnClientMessage(int peerId, ReadOnlySpan<byte> payload) => _ctx.Channel.SendToClient(peerId, 1, payload);
    public void OnUnload() { }
}
```

- **Content** marked `[Weapon]`, `[Item]`, `[Monster]`, `[Turret]`, `[Vehicle]`, `[Mutator]` or `[GameType]` is registered on its own. It is numbered after the built-in content, so the built-in ids that clients know do not move. A name that is already taken is reported and skipped. The game holds at most 64 weapons.
- **Hooks** are in `GameHooks` and `MutatorHooks`. Subscribe with `ctx.AddHook`, which removes the handler when the mod unloads and catches its exceptions; `HookChain.Add` does neither.
- **Threads:** everything runs on the server's simulation thread, except that on a listen server `PlayerPhysicsModify` also runs on the main thread for the host's own movement prediction (`Predicted` is set).
- **Messages** need a client mod that the same server offers (`sv_mod_module`, capability `net`). What it sends with `send_to_server` arrives in `OnClientMessage`; what the server mod sends arrives in its `mod_event`. Sending returns false until that player's client mod runs. Treat every payload as untrusted input.
- **What clients see:** a client does not have the server mod's code. It shows no weapon for a mod weapon, and it predicts movement without the mod's physics changes, so the server corrects it.
- **Unloading:** put into `OnUnload` whatever the server cannot know about, such as timers, threads and static events. Something left behind keeps the old assembly in memory.

### Walking monsters

Monsters using `MonsterAI.Move` automatically share the neural bots' map navigation field.
Custom movement scripts such as SMBMod's can use `IMonsterNavigation` from
`VortexArena.Common.Services` on the simulation thread.

```csharp
if (Api.Services is IMonsterNavigation nav &&
    nav.WalkTarget(monster, goal.Origin, stepHeight: 18f) is { } waypoint)
    direction = waypoint - monster.Origin;
```

Use the waypoint for steering only. Keep the actual goal for attack range, arrival and script triggers.
Pass the monster's step limit in map units. Walking routes exclude jumps and special transit links.
Keep local movement for flyers, swimmers and any frame where the service returns null, including
while a route is being built or when the monster's body cannot fit the next step.

With `bot_neural 0`, the first walking request loads the field without loading a bot policy.
`bot_neural_bake 0` limits both systems to existing compatible `.navfield` files.

---

## For Mod Authors

- **[`modding-sdk/README.md`](../modding-sdk/README.md)** — building a C# mod with NativeAOT-LLVM + WASI SDK and trying the `hello-hud` template
- **[`modding-sdk/ABI.md`](../modding-sdk/ABI.md)** — language-neutral `vortex_1` export/import ABI, draw command buffer, and frame budgets
- **[`planning/specs/modding.md`](../planning/specs/modding.md)** — full security model, offer wire protocol, and pre-ship checklist
