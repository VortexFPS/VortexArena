# Contributing to Vortex Arena

Thanks for your interest in contributing to Vortex Arena. This guide walks through setting up a development environment, how the repository is organized, the rules that keep the codebase healthy, and how to submit a pull request.

If you are looking for something to work on or want to discuss a larger change first, check the **[Roadmap](ROADMAP.md)**, browse open issues, or drop into the **[Vortex Discord](https://discord.gg/BVHvsefBqp)**.

---

## 1. Prerequisites

You only need two tools installed manually before `./vx` can handle the rest:

- **Git**
- **[.NET 10.0 SDK or newer](https://dotnet.microsoft.com/download)** (`global.json` pins `10.0.100` with `rollForward: latestMajor`, so any .NET 10 or newer SDK works)

Python 3, `curl`, and `unzip` are also used by several tooling scripts. `./vx doctor` detects what is missing and prints the exact install command for your system's package manager (or `./vx setup --install-deps` can install them after showing you the command and asking for confirmation).

---

## 2. Clone and Set Up

```bash
git clone --filter=blob:none https://github.com/VortexFPS/VortexArena.git
cd VortexArena

./vx setup      # Windows: .\vx.cmd setup
./vx ci         # verify build, unit tests, and headless smoke tests
```

What `./vx setup` does:

- Installs the pinned **Godot 4.6.3 (.NET)** editor into `.godot-bin/` inside your clone (never system-wide, so uninstalling is just deleting the repo folder).
- Fetches the pinned compiled maps (~700 MB) into `data/maps/` from [VortexMaps](https://github.com/VortexFPS/VortexMaps) per `data/maps.lock.json`.
- Fetches the pinned export templates for your platform into `tools/engine-templates/` per `tools/engine-patches/engine.lock.json`.

**Disk budget:** Plan for **~5.3 GB** for a full developer checkout (~1.7 GB repo + core content, ~0.7 GB compiled maps, ~0.3 GB pinned engine/template, ~0.2 GB build artifacts, and **~2.4 GB** for Godot's `.godot/` import cache generated the first time you open the project in the editor; headless builds and `./vx ci` do not need the editor import cache).

**Map sources (optional):** Compiled maps are fetched automatically, while raw `.map` sources live in the `maps-src` submodule (`update = none`, ~1.3 GB) and are only needed if you edit or recompile upstream maps:

```bash
git submodule update --init maps-src
```

---

## 3. Day-to-Day Commands

`./vx` (`vx.cmd` on Windows) is a thin front door over the underlying scripts and `dotnet` commands. Put real build or automation logic in the underlying scripts, not inside `vx`.

| Command | What it does |
|---|---|
| `./vx doctor` | Inspects your toolchain, engine pin, templates, and maps without changing anything |
| `./vx update` | Fast-forward pulls `main` and tells you if maps, engine templates, or builds changed (`--stash`, `--keep`, or `--discard` if dirty) |
| `./vx build` | Compiles `VortexArena.csproj` (`Release` by default; pass `debug` for `./vx run debug`, `--clean` for full rebuild) |
| `./vx test` | Runs the xUnit suite (`--filter <expr>` to run a subset; no Godot needed) |
| `./vx run` | Launches the exported release build from `dist/` (what players run and what perf measurements use) |
| `./vx run debug` | Launches the project directly via the Godot editor binary (fast C# iteration; not release-representative) |
| `./vx server [map]` | Starts a headless dedicated server |
| `./vx ci` | Runs the authoritative local CI gate: engine-patch audit, parity-ref check, build, full tests, and headless smokes |
| `./vx perf-smoke` | Pre-merge performance regression gate (add `--live` for a live release capture) |

The underlying `dotnet` commands work directly too:

```bash
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj
dotnet build VortexArena.csproj -c Debug
ci/ci.sh
```

> **Debugging with breakpoints:** Debug builds compile with `<Optimize>true</Optimize>` by default so daily dev playtesting avoids 2–5x unoptimized hot-loop overhead. For step-through debugging with unoptimized locals, build with `dotnet build -p:VaDebugUnoptimized=true`.

See **[docs/RUNNING.md](docs/RUNNING.md)** for full launch flags, editor usage, visual QA, and platform-specific details (including building Godot from source on `ppc64le`).

---

## 4. Architecture and Codebase Rules

Understanding a few core invariants up front prevents the most common PR review rejections.

### Keep `src/` Libraries Godot-Free

Gameplay, physics, collision, netcode, file formats, procedural decoration, modding, and legacy compatibility live under `src/` as plain .NET 10 class libraries. **`VortexArena.Common` and its sibling libraries must never reference Godot.** All Godot nodes, materials, audio playback, menus, HUD, and editor UI live under `game/`.

### Target .NET 10 and C# 13

`Directory.Build.props` pins `<LangVersion>13.0</LangVersion>`. Do not use C# 14 language features. `global.json`'s floor is `10.0.100`, the first .NET 10 SDK feature band, because that is what Linux distros package; CI includes an `oldest-sdk` job that builds on exactly that SDK so they can always compile from source.

### Keep Globalization Invariant

`<InvariantGlobalization>true</InvariantGlobalization>` is enabled project-wide so cvar serialization, configs, console formatting, and rcon always use period decimals regardless of the user's OS locale. Do not construct locale-specific `CultureInfo` instances in runtime code (`LocaleInvarianceTests` guards this).

### Config Layering (Do Not Edit Upstream Xonotic Configs)

Per [ADR-0018](planning/decisions/ADR-0018-config-layer.md), `xonotic-*.cfg` files under `data/core.pk3dir/` are kept faithful to upstream. Place Vortex Arena overrides and new settings additively in the corresponding `vortex-*.cfg` layer (`vortex-client.cfg`, `vortex-server.cfg`, `vortex-balance.cfg`, `vortex-physics.cfg`, `vortex-binds.cfg`).

### Performance Hygiene on Hot Paths

Simulation ticks (72 Hz) and render frames must avoid per-frame garbage collection pressure:

- Avoid LINQ, capturing closures, boxing, `params` arrays, and `Godot.Collections` inside per-tick or per-frame loops.
- Cache `StringName` and `NodePath` values in `static readonly` fields—analyzer error `XG0001` fails the host build on allocating string-keyed Godot calls.
- Any new per-frame system must include a `Prof.Sample` scope registered in `FrameProfiler.TopLevelNodeScopes`.
- Run `./vx perf-smoke` before merging performance-sensitive changes, and always benchmark on a **release export** (see [docs/PERF-DEBUGGING.md](docs/PERF-DEBUGGING.md)).

### Determinism in Simulation Code

In `VortexArena.Common/Physics`, `VortexArena.Common/Math`, and `VortexArena.Engine/Simulation`:

- Never read wall-clock time (`DateTime.Now`, `Stopwatch`, `Environment.TickCount`), use `System.Random`, call `Guid.NewGuid`, or use `FusedMultiplyAdd`.
- Iterate deterministic/ordered collections only. `DeterminismTests` enforces these rules automatically.

### Ported Behavior vs. Deliberate Divergence

Much of Vortex Arena's core combat and physics originates from Xonotic. When fixing a bug in ported behavior, check how the original logic worked before changing constants or ordering; when diverging intentionally for Vortex Arena, comment the reason clearly so future maintainers know it is deliberate.

### Content and Maps

- Core content (textures, models, sounds, fonts, configs) is committed under `data/`.
- **Never commit compiled maps**—`data/maps/` is gitignored and fetched per `data/maps.lock.json`. Map sources live in [VortexFPS/VortexMaps](https://github.com/VortexFPS/VortexMaps).
- Keep temporary logs and throwaway test outputs in `_scratch/` or `screenshots/` (both gitignored and `.gdignore`'d), never in the repository root.

---

## 5. Pull Request Process

1. **Create a focused branch** off `main` (for example, `fix/ctf-flag-drop` or `feat/hud-killfeed`).
2. **Write or update tests** alongside your change. Pure gameplay, physics, format, networking, and modding changes should have xUnit coverage under `tests/VortexArena.Tests/`.
3. **Run the local gate** before opening a PR:
   ```bash
   ./vx ci
   ```
   GitHub Actions runs the library tests, `oldest-sdk` build, macOS script gate, and host build, but **skips map-dependent tests and Godot headless smokes** (CI runners do not fetch compiled maps or install Godot for PRs). Running `./vx ci` locally with maps fetched is the authoritative check.
4. **Update the roadmap when applicable:** If your PR completes or advances an item on the [Roadmap](ROADMAP.md), update [`docs/roadmap.yaml`](docs/roadmap.yaml) and regenerate the outputs in the same PR:
   ```bash
   python tools/render-roadmap.py
   ```
5. **Keep PRs reviewable:** Explain *what* changed, *why*, and *how you verified it* (tests run, manual/visual checks, or before/after perf numbers if relevant).

---

## 6. Licensing

By contributing code to this repository, you agree to license your changes and additions under the **GNU General Public License version 3 or any later version** (GPLv3+), and confirm that you have the rights to do so. See [`COPYING`](COPYING) and [`GPL-3`](GPL-3).

If you submit new art, audio, fonts, or third-party assets, include clear provenance and compatible license documentation in `data/licenses/`.
