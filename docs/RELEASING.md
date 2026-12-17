# Releasing Vortex Arena

How packaged client and dedicated-server builds are produced and published to GitHub Releases. Design rationale lives in [ADR-0014](../planning/decisions/ADR-0014-ci-packaging-distribution.md) and [ADR-0017](../planning/decisions/ADR-0017-engine-patches.md).

---

## Cutting a Release

```bash
git tag v0.2.0-alpha
git push origin v0.2.0-alpha
```

Pushing any `v*` tag triggers [`.github/workflows/release.yml`](../.github/workflows/release.yml), which exports each target on its native OS runner, packages the game content, checksums the zips, and publishes a GitHub Release at **[github.com/VortexFPS/VortexArena/releases](https://github.com/VortexFPS/VortexArena/releases)**.

- Tags containing `-alpha`, `-beta`, or `-rc` are automatically published as GitHub **prereleases**.
- To dry-run the release pipeline without publishing a GitHub Release, trigger **Actions → Release → Run workflow** manually (`workflow_dispatch`). That produces the zips as workflow artifacts only.

> **Important:** Never publish a non-game-build release (such as an engine template or tooling artifact) as a full release in this repository. GitHub resolves `/releases/latest` to the newest non-prerelease release, and `VortexLauncher` reads `/releases/latest/download/latest.json` as its primary stable feed. Always mark non-game releases as `prerelease`.

---

## Shipped Archives

Every archive is a self-contained **"complete" zip** containing the game executable, Godot runtime, and all game content (`data/`). Extract and run—keep the extracted files together because `DataPaths.Resolve` locates `data/` beside the executable (or inside `Contents/Resources/` on macOS).

*(Older launcher builds referred to these as `fat` zips; `tools/make-manifest.py` keeps the `fat` alias beside `complete` in `latest.json` for backward compatibility.)*

| Archive | Contents | Launch |
|---|---|---|
| `VortexArena-<ver>-windows-x86_64.zip` | `VortexArena.exe`, `.NET` data folder, `data/` | Double-click `VortexArena.exe` |
| `VortexArena-<ver>-windows-dedicated-x86_64.zip` | `vortexarena-dedicated.exe`, `run-dedicated.cmd`, `data/` | `run-dedicated.cmd [map]` |
| `VortexArena-<ver>-linux-x86_64.zip` | `VortexArena.x86_64`, `run-client.sh`, `data/` | `./run-client.sh` |
| `VortexArena-<ver>-linux-dedicated-x86_64.zip` | `vortexarena-dedicated.x86_64`, `run-dedicated.sh`, `data/` | `./run-dedicated.sh [map]` |
| `VortexArena-<ver>-macos-universal.zip` | `VortexArena.app` (content in `Contents/Resources/`) | See macOS note below |
| `SHA256SUMS-<ver>.txt` | SHA-256 checksums for all archives | — |

There is deliberately no `macos-dedicated` archive. Server operators run Windows or Linux hosts, and can manage packaged or source-built servers with [VortexLauncher](https://github.com/VortexFPS/VortexLauncher) (`vortex server *`).

---

## Pipeline Overview

```text
push tag v* ─┬─ windows  export windows-client + windows-dedicated ─┐
             ├─ linux    export linux-client + linux-dedicated      ├─► package.sh ─► release job (checksums + GitHub Release)
             └─ macos    export macos-client (continue-on-error)   ─┘
```

- Core content is committed to the repository and arrives with `actions/checkout`. Compiled maps are fetched per `data/maps.lock.json` and cached by lockfile hash.
- Every platform exports on its own native runner (no cross-OS exporting).
- Windows and Linux builds verify the pinned engine templates (`tools/engine-patches/engine.lock.json`) before exporting and run post-export binary checks afterward.

---

## Building a Release Archive Locally

Ensure Godot 4.6.3 (.NET) and maps are installed (`./vx setup`), then run:

```bash
./vx maps                                          # ensure compiled maps are present
ci/ci.sh --export                                  # fetch + verify templates, export, verify binaries
tools/package.sh --version 0.2.0 linux-client      # assemble content + zip in dist/
```

Running `tools/package.sh` without target arguments packages every exported target present in `dist/`. If `--version` is omitted, it defaults to `git describe --tags --always --dirty`.

### Exporting a single preset manually

Always fetch and verify the pinned template first so Godot cannot silently fall back to an unpatched stock template:

```bash
python tools/data/fetch-engine-template.py --only linux
python tools/verify-engine-template.py --preset-config linux-client
"$GODOT" --headless --path . --export-release "linux-client" dist/linux-client/VortexArena.x86_64
python tools/verify-engine-template.py --binary dist/linux-client/VortexArena.x86_64 --preset linux-client
```

### Engine-template verification limits

- **Windows (`windows-client`, `windows-dedicated`):** Verified both on input (`--preset-config`) and on the exported binary (`--patches --binary`, asserting the `GetRawInputBuffer` backport marker and the dev-contamination canary).
- **Linux (`linux-client`, `linux-dedicated`):** Verified on input (`--preset-config`, SHA-256 + ELF check) plus the post-export contamination canary. No Windows-specific binary marker exists in the Linux binary.
- **macOS (`macos-client`):** Currently exports from the **stock** Godot 4.6.3 template (declared under `unpinned_presets` in `engine.lock.json`) because Godot's macOS exporter expects a `macos.zip` bundle containing `macos_template.app/` rather than a raw Mach-O fat binary.

---

## macOS Note (Best-Effort)

The `macos` release job runs with `continue-on-error: true` so macOS packaging issues never block Windows/Linux releases. Current macOS archives are **unsigned**, so users must clear the quarantine flag on first launch:

```bash
xattr -dr com.apple.quarantine VortexArena.app
```

---

## Versioning & Launcher Contract

Use [SemVer](https://semver.org) tags (`v0.1.0-alpha`, `v0.2.0-beta`, `v1.0.0`). `latest.json` (generated by `tools/make-manifest.py`) is the contract between this repository and [VortexLauncher](https://github.com/VortexFPS/VortexLauncher)—any schema or artifact-naming change must be coordinated across both repositories.

*(Historical note: older pre-rename `XonoticGodot-*` installs do not auto-upgrade across the `VortexArena-*` artifact rename and must reinstall once; `VortexLauncher` still accepts both prefixes during transition.)*
