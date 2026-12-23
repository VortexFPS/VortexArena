# Releasing Vortex Arena

How packaged client and dedicated-server builds are produced and published to GitHub Releases. Design rationale lives in [ADR-0014](../planning/decisions/ADR-0014-ci-packaging-distribution.md) and [ADR-0017](../planning/decisions/ADR-0017-engine-patches.md).

---

## Cutting a Release

```bash
git tag v0.2.0-alpha
git push origin v0.2.0-alpha
```

Pushing any `v*` tag runs [`.github/workflows/release.yml`](../.github/workflows/release.yml). It exports each
platform on its own system, packages the results, starts every zip and plays a short match in it, and publishes a
[GitHub Release](https://github.com/VortexFPS/VortexArena/releases). Nothing is published if any Windows or Linux
step fails.

- A version with a suffix (`-alpha`, `-beta.2`, `-rc1`) becomes a **prerelease**. GitHub never calls a prerelease
  "latest".
- **Rehearse first:** Actions → Release → Run workflow. It does everything a tag does except sign and publish, and
  keeps the files as run artifacts for three days.
- **Nightly builds** of `main` run at 07:23 UTC (2:23 AM Eastern in winter). They are run artifacts, kept for a week:
  the small `core` zips, the servers, and the content pack when it changed. They are not releases, because older
  launchers offer players the newest release of any kind.

> **Do not publish anything but game builds as a release here.** Launchers up to v0.1.3 take the newest release of
> any kind, prereleases included. Engine templates live in
> [VortexEngine](https://github.com/VortexFPS/VortexEngine) for this reason.

---

## Shipped Archives

| Archive | Contents | Size |
|---|---|---|
| `VortexArena-<ver>-<platform>.zip` | Everything: game, runtimes, content. Unzip and play. | 1.75 GB |
| `VortexArena-<ver>-<platform>-core.zip` | The same without content, for the launcher | 0.12 GB |
| `VortexArena-assets-<key>.zip` | The content, once for all platforms | 1.53 GB |
| `VortexArena-<ver>-<platform>-dedicated-x86_64.zip` | Server, without the pictures and sounds only a client uses | 0.27 GB |
| `latest.json` | What the launcher reads: addresses, sizes and checksums | |
| `SHA256SUMS-<ver>.txt` | Checksums of all zips | |

`<platform>` is `windows-x86_64`, `linux-x86_64` or `macos-universal` (servers: `windows`, `linux`).

`<key>` is a hash of the files in `data/` (`tools/content-pack.py`). The launcher keeps the pack and fetches it again
only when the key changes, so an update that touches only code costs a player about 0.12 GB. To run a core zip
without the launcher, unzip the pack and start the game with `--data <folder>/assets/data`.

- Servers have no core zip. The launcher would pair it with the full content pack, which is far larger.
- An **ARM64 Linux server** is published as a Docker image, not as a release file. See
  [The ARM64 Server Image](#the-arm64-server-image).
- There is no macOS server. Operators rent Windows or Linux hosts, and can manage servers with
  [VortexLauncher](https://github.com/VortexFPS/VortexLauncher) (`vortex server *`).
- GitHub refuses files of 2 GiB. `tools/package.sh` stops at 1.9 GiB, so growth shows up before a release does.

---

## What the Release Checks

| Step | Script | Fails when |
|---|---|---|
| Version | `tools/stamp-version.py` | the tag is not a version. It sets what the console, server list and file details show. |
| Engine | `tools/verify-engine-template.py` | a preset does not use the pinned engine, or the exported program lacks its patches |
| Export | `tools/export-release.sh` | Godot returns an error code, prints an error line, or does not finish the game pack |
| Package | `tools/package.sh` | content is missing or a zip is too large |
| Start test | `tools/boot-package.py` | the unpacked zip does not play a match with two bots, logs an error, or reports another version |

### When the macOS download is missing

The macOS job does not hold back the others when it fails or when GitHub has no Mac free. The release then goes out
without a macOS download, and the run shows a warning. To add it, open the run and choose **Re-run failed jobs** within
three days, while the run's files still exist. When the Mac build passes, `tools/publish-release.py` adds the macOS zips
to the release and then replaces the checksums, `latest.json` and its signature.

It never replaces a published zip. **Re-run all jobs** builds everything anew, so it stops there without changing
anything. Release a new version instead.

---

## Building a Release Archive Locally

Ensure Godot 4.6.3 (.NET) and maps are installed (`./vx setup`), then run:

```bash
./vx maps                                          # ensure compiled maps are present
ci/ci.sh --export                                  # fetch + verify templates, export, verify binaries
tools/package.sh --version 0.2.0 linux-client      # assemble content + zip in dist/
python tools/boot-package.py dist/VortexArena-0.2.0-linux-x86_64.zip   # start it and play a match
```

`--parts core,content` makes the launcher's zips instead. Package Linux builds on Linux: a zip made on Windows does not
mark the game as executable.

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
- **Linux (`linux-client`, `linux-dedicated`, `linux-dedicated-arm64`):** Verified on input (`--preset-config`, SHA-256 + ELF check) plus the post-export contamination canary. No Windows-specific binary marker exists in the Linux binary.
- **macOS (`macos-client`):** Uses a pinned template like the others. The file is a zip, because Godot's macOS exporter opens one (see `tools/make-macos-template-zip.py`).

---

## macOS

The macOS app is start-tested like the others. `tools/sign-macos-app.sh` signs it after the export and again after
content is added, because macOS 26 kills the app with the signature Godot writes. This is a local ("ad hoc") signature.
The app is **not signed by Apple**, which needs a paid Apple Developer account, so players must clear the quarantine flag once:

```bash
xattr -dr com.apple.quarantine VortexArena.app
```

---

## The ARM64 Server Image

Every release and nightly run builds the dedicated server for ARM64 Linux as a Docker image, starts it and plays a match
in it ([`server-image-arm64.yml`](../.github/workflows/server-image-arm64.yml)). Each run keeps the image as an artifact.

A release then pushes the tested image to GitHub's container registry, as
`ghcr.io/vortexfps/vortexarena-dedicated:<version>`. A full release also moves the `latest` tag; a prerelease does not.
The push needs no secret of ours, because the workflow's own GitHub token may write packages.

**GitHub's registry is a stopgap. We want to move the image off it.** To keep that move small:

- Its address is written in two places: `IMAGE` in [`release.yml`](../.github/workflows/release.yml), and the `docker run`
  example in [DEDICATED-SERVER.md](DEDICATED-SERVER.md). Do not add a third.
- Nothing may depend on it to install or update a game. The launcher reads `latest.json`, which does not list the image.
- After a move, keep the old address filled for a few releases. Servers pull from the address they were set up with.

---

## Signing the Update Feed

The launcher can check a [minisign](https://jedisct1.github.io/minisign/) signature on `latest.json`. That file holds
the checksum of every zip, so one signature covers the whole release. **Every release after v0.2.0-alpha is signed.**

A launcher that has no key for a signature refuses the release. Launchers up to v0.1.3 have none, so their players must
update the launcher first. To stop signing, delete the Actions secret `MINISIGN_SECRET_KEY`.

How it was set up, finished on 2026-12-22. A new key would need the same steps in this order:

1. Make the private key. It is one generated password, kept in the Bitwarden item `Vortex Arena release signing key`.
   `tools/release-signing-key.py` works out the minisign key pair from it, so the private key is never a file. **Never
   change that password.** If it is lost or changed, players must update their launcher by hand.
2. Add the public key to the launcher (`TrustedKeyLines`), release the launcher, and give players time to update.
3. Commit the public key here as `tools/release-signing.pub`.
4. Save the private key as the Actions secret `MINISIGN_SECRET_KEY`, by piping the password through the script:
   `python tools/release-signing-key.py --secret | gh secret set MINISIGN_SECRET_KEY`. From then on releases are signed, and
   the workflow checks the signature against the public key before publishing.

On its default beta channel the launcher reads GitHub's release list, which cannot be signed. A launcher with the
public key then checks the signed `latest.json` of the release it picked. An unsigned release still installs. Only when
every release a launcher can reach is signed may it refuse the rest: `release-signing.md` in the launcher's repository.

---

## Versioning & Launcher Contract

Use [SemVer](https://semver.org) tags (`v0.1.0-alpha`, `v0.2.0-beta`, `v1.0.0`). `latest.json` (generated by `tools/make-manifest.py`) is the contract between this repository and [VortexLauncher](https://github.com/VortexFPS/VortexLauncher)—any schema or artifact-naming change must be coordinated across both repositories.

*(Historical note: older pre-rename `XonoticGodot-*` installs do not auto-upgrade across the `VortexArena-*` artifact rename and must reinstall once; `VortexLauncher` still accepts both prefixes during transition.)*
