# Builds and packaging: review and plan (2026-12-22)

It reviews how Vortex Arena is built, zipped and delivered to players, and lists the changes worth making in order.
The sections below describe the state **before** the work. This table is the state after it (pull request #64):

| Item | Status |
|---|---|
| P1 launcher finds the game | Game side done: `latest.json` is published, and engine templates moved to [VortexEngine](https://github.com/VortexFPS/VortexEngine). Launcher side is VortexLauncher pull request #3, tested, not merged |
| P2 version stamp | Done (`tools/stamp-version.py`) |
| P3 start tests and size limit | Done (`tools/boot-package.py`); passed for all six Windows and Linux packages in a rehearsal |
| P4 release notes, shared setup | Done |
| P5 scripts close only their own game | Done |
| P6 pin vortex4 | Done |
| P7 split download | Done. An update without content changes fetched 120 MB instead of 1.7 GB |
| P8 slim server | Done: 260 to 275 MB, from about 1.6 GB |
| P9 sign the update feed | Workflow ready. Needs a key, and a launcher that knows it: [`RELEASING.md`](../docs/RELEASING.md) |
| P10 macOS | Done except for Apple signing. The template is pinned and the app is start-tested. That test found that macOS killed the app at launch, which `tools/sign-macos-app.sh` fixes. Apple signing needs a paid account |
| P11 icon and file details | Done |
| P12 nightly builds | Done as workflow artifacts, never as releases, because launchers up to v0.1.3 would install them |
| P13 Windows tests in CI | Done |

Related: [ADR-0014](decisions/ADR-0014-ci-packaging-distribution.md) (packaging),
[ADR-0017](decisions/ADR-0017-engine-patches.md) (engine patches),
[`docs/RELEASING.md`](../docs/RELEASING.md) (how to cut a release), and `TODO-CORE-ZIP` in [`TODO.md`](TODO.md).

## Summary

The build itself is sound. Windows and Linux exports use pinned, content-checked engine templates, and the
exports made for this review started and ran matches. The weak part is everything between a finished build and
a player:

1. **The launcher cannot find a game build today.** It lands on an engine-template release instead.
2. **The full download is close to GitHub's 2 GB per-file limit**, and every patch re-downloads all of it.
3. **The release job can publish a build nobody has started**, and every build reports version `1.0.0`.

Fix 1 and 3 before the next release. Fix 2 at the same time if possible, because players must re-download
everything once when it lands, and that costs less while few people have it installed.

## Where things stand

| Item | Today |
|---|---|
| Last player release | `v0.1.1-alpha`, July 30, 2026; 632 commits behind `main` |
| Zip size | 1.63 to 1.72 GB each in that release; about 1.74 GB estimated now, 1.8 GB on macOS |
| What fills the zip | About 1.6 GB of game content and 0.12 GB of program (estimated with all 31 map packs) |
| Largest content | Map packs 699 MB (`shared.pk3` alone is 514 MB), textures 506 MB, models 131 MB, music 117 MB, sounds 65 MB |
| Program | Executable 31 MB plus .NET folder 88 MB, both zipped |
| Launcher feed | `/releases/latest/download/latest.json` returns 404 |
| Engine template | `vortex3` is pinned; `vortex4`, with a shutdown fix, was published December 20, 2026 |

The estimates scale a measured Windows dedicated zip (1.594 GB with 5 of 31 map packs) by the pack sizes in
`data/maps.lock.json`.

## Stage 1: before the next release

### P1. Make the launcher find the game

The launcher first reads `latest.json` from GitHub's "latest" release. GitHub never treats a prerelease as
latest, and `release.yml` marks every `-alpha` tag as a prerelease, so that address returns 404. The launcher then
takes the newest release of any kind (`PickLatest` in its `ReleaseFeeds.cs`, the same in shipped v0.1.3 and
`main`). Today that is `engine-4.6.3-stable-vortex4`, which contains only engine templates.

Changes:

1. Launcher: consider only tags starting with `v` that carry a game zip, and read that release's `latest.json`
   when it has one. Request more than 10 releases, or engine releases can push the game off the page.
2. Game: run `tools/make-manifest.py` in the release job and attach `latest.json`.
3. Publish engine templates from a separate repository, or publish the next game version as a full release.
   Either one also repairs launchers that have not updated.

Done when: launcher v0.1.3 and the new launcher both offer the newest game build while an engine release is newer.

### P2. Stamp the real version

Every build reports `1.0.0+<commit>` whatever its tag. `BuildInfo` already reads the assembly version, but
`release.yml` never passes one. The Windows file version is blank and macOS says `1.0`.

Change: derive one version from the tag and pass it to the .NET build, the Windows and macOS preset fields, and
the zip names. Done when an exported build's console, file properties and zip name agree.

### P3. Never publish a build that has not started

The export steps end in `|| true` and then check only that the executable exists. An export that lost its
`.NET` folder would pass. No exported build is started before publishing.

Changes:

1. After export, require `VortexArena.dll` and the .NET host library beside the executable.
2. Boot each Windows and Linux build headless from its unpacked zip, on a map with two bots, and fail on any
   hard error. Testing the zip also catches content mistakes.
3. Fail if a zip exceeds 1.9 GB, so the 2 GB limit is not discovered during a release.

### P4. Correct the release notes and tidy the workflow

The release text says Linux carries no engine patches (it does since `vortex2`) and still opens with the
one-time rename notice. Comments in `release.yml` contain garbled characters. The three platform jobs repeat the same
setup, import and map-fetch steps, which should become one shared action.

### P5. Stop the local scripts from killing other games

On Windows, `ci/ci.sh` (two places) and `tools/perf-run.ps1` stop every running Godot process, including other
sessions' and the user's own game. They should stop only the process they started. `ci.sh` also prints an old
test count, "4233 passed"; the suite now has 7,537.

### P6. Move the engine pin to vortex4

`vortex4` adds the fix for the renderer error at exit. Update `engine.lock.json`, re-export, and run the boot
checks. Correct the lock's note that macOS loses no patches: the stock template lacks the etcpak and font patches.

## Stage 2: smaller downloads

### P7. Split the program from the content

Publish one small program zip per platform (about 120 MB) and one shared content pack (about 1.6 GB) named by
its content hash. A patch that changes no content then downloads about 120 MB instead of 1.7 GB.

Both ends mostly exist. `make-manifest.py` can describe the split, the launcher can install it, and the old packaging code
is on `origin/feature/launcher-updater`. `TODO-CORE-ZIP` deferred this until "the launcher is about to serve real
updates", which is what P1 does.

1. Port the split into `tools/package.sh`. Build the content pack once, not once per platform.
2. Keep the complete zip for people who do not use the launcher.
3. Hash the actual packed files. The current key hashes the committed `data/` tree, which covers map packs only
   through their lockfile.
4. Later, split maps from the other content. `shared.pk3` is the largest single file and changes rarely.

Done when: updating between two test releases with identical content downloads only the program zip.

### P8. Slim the dedicated server

The server zip carries every texture, song and model, though the slim server never loads client art. List the
files a server opens across all maps and modes, then ship only those. Model bounds and sound lengths may matter to
gameplay, so measure rather than guess. Players must still be able to download the full map from the server.

## Stage 3: trust and polish

### P9. Sign the update feed

The launcher can already check a minisign signature on `latest.json`, and accepts an unsigned file when there is
none. The game signs nothing. Create a key pair, keep the private key in an Actions secret, sign in the release job,
ship the public key in the launcher, and only then make signatures mandatory.

### P10. Bring macOS up to the other platforms

macOS exports from an unpinned stock template, is unsigned, and is allowed to fail without failing the release.

1. Repackage our macOS template in the zip form Godot expects, then pin and verify it.
2. Boot the exported app in CI.
3. Decide on Apple signing. It needs a paid Apple Developer account; without it, players must override Gatekeeper.

After the .NET 10 move the app needs macOS 12 or newer, because the .NET 10 runtime does.

### P11. Add an icon and file details

No preset has an icon, so Windows and macOS show a generic one. Add the icon with the version fields from P2.

## Stage 4: regular test builds

### P12. Rework the preview-build branch

`origin/review/development-preview-builds` publishes a build on every push, plus an ARM64 server image. It
predates .NET 10 and would upload about 6.5 GB per push.

Do it after P7: publish only the small program zips, nightly instead of per push, and delete old ones. Its stronger
export checks can go into P3 now.

### P13. Add a Windows test job

CI tests on Linux and macOS only, though most development happens on Windows. Run the suite on Windows for pull requests.

## Not yet: web packaging

The merged web work builds a browser engine; it does not produce a playable game. Browser packaging needs
the network transport, gateway and content streaming in phases 4 and 5 of
[`web-port-2026-11-19.md`](web-port-2026-11-19.md). P7 helps it, because a browser cannot download 1.6 GB up front
either.

## Order

1. P1 to P5: release correctness. P1 spans two repositories.
2. P6, then P7.
3. Cut `v0.2.0-alpha`, the first release the launcher serves properly.
4. P9 and P11, then P8, P10, P12 and P13 in any order.

If a release is needed sooner, P1 to P3 are the minimum.
