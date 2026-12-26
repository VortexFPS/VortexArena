#!/usr/bin/env python3
"""Generate the launcher release manifest (latest.json) — ADR-0015 §5.

Runs in the release job (.github/workflows/release.yml) after the zips are collected and
checksummed. Reads the release's SHA256SUMS file, maps each zip to its platform key, and emits
the machine-readable manifest the launcher consumes. Attached to every release as `latest.json`;
the stable channel fetches it via the /releases/latest/download/latest.json redirect (no API).

Usage:
  tools/make-manifest.py --tag v0.2.0 --repo VortexFPS/VortexArena \
      --dir final --sums final/SHA256SUMS-v0.2.0.txt --out final/latest.json \
      [--channel stable] \
      [--assets-name VortexArena-assets-<hash12>.zip]        # assets pack in --dir (fresh upload)
      [--assets-url URL --assets-sha256 HEX --assets-size N]  # …or deduped: point at a PREVIOUS
                                                              # release's identical pack (ADR-0015 §4)

The pack's name, and the key in it, come from tools/content-pack.py.

Platforms whose zips are absent (e.g. the best-effort macOS job failed) are simply omitted.

Platforms this project supports but publishes NO binaries for (ppc64le) are a different thing entirely
and are DECLARED, under `source_build`, rather than left absent - see SOURCE_BUILD below. A launcher
cannot tell an omission meaning "we do not build this" from one meaning "today's build failed", so the
distinction has to be in the file.

Recovered onto main 2026-07-30 from `feature/launcher-updater`, which is being retired now that the
launcher itself lives in VortexFPS/VortexLauncher. This file is the GAME side of that boundary — it emits
the manifest the launcher CONSUMES — so it belongs here rather than there. `latest.json` is the only
interface between the two repositories, which makes a change to its shape a two-repo change.
"""

import argparse
import json
import os
import re
import sys

# zip-name suffix (tools/package.sh suffix_for) → manifest platform key + the zip's internal
# top-level directory (package.sh zips dist/<target>/, so the export-target name is the root).
SUFFIX_TO_PLATFORM = {
    "windows-x86_64": ("windows-x86_64", "windows-client"),
    "windows-dedicated-x86_64": ("windows-dedicated-x86_64", "windows-dedicated"),
    "linux-x86_64": ("linux-x86_64", "linux-client"),
    "linux-dedicated-x86_64": ("linux-dedicated-x86_64", "linux-dedicated"),
    "macos-universal": ("macos-universal", "macos-client"),
}

# Platforms the project supports but deliberately publishes NO binaries for — see SOURCE_BUILD below.
# They are absent from SUFFIX_TO_PLATFORM on purpose: an entry there is a promise that a download exists,
# and for these it never will.

# The two `-dedicated-` keys are what a server operator's launcher resolves. Keeping them in the same
# manifest as the client builds is the point: a host runs `vortex source build` only when it wants a
# specific ref, and otherwise pins a published build through exactly the path a player's client uses,
# so update and rollback behave identically on a server and on a desktop.
DEDICATED_PLATFORMS = frozenset({"windows-dedicated-x86_64", "linux-dedicated-x86_64"})

# ── source-build platforms (ADR-0015 §5, extended 2026-08-19) ────────────────────────────────────────
# A platform the game RUNS on but ships no binary for. The launcher must not treat these as "no build
# available" and stop: the supported answer there is to build from source at the same ref the release
# names, so a POWER machine tracks releases exactly like a Windows one, just with a compile in the middle.
#
# Why this is a declaration and not an omission. Absence is ambiguous — a missing platform key looks
# identical to a release whose Linux job failed, and a launcher cannot tell "we do not build this" from
# "this build is broken today". Saying it out loud is what lets the launcher do the right thing without
# hardcoding a list of architectures that would then drift from this repo.
#
# Additive and safe for existing clients: a launcher that has never heard of "source_build" ignores the
# key and behaves exactly as it does today. A launcher that HAS heard of it gets `ref` — the tag this
# manifest describes — which is the piece it cannot derive for itself.
#
# THE OTHER HALF OF THIS LIVES IN VortexFPS/VortexLauncher. latest.json is the only interface between
# the two repos, so a change to its shape is a two-repo change; this side can ship first because the
# addition is ignorable.
SOURCE_BUILD = {
    "linux-ppc64le": {
        "reason": "64-bit little-endian PowerPC (IBM POWER8+). Upstream Godot publishes no engine build "
                  "for this architecture, so there is nothing to prebuild against and no binaries are "
                  "released. Building from source is supported and expected here.",
        "clone": "https://github.com/VortexFPS/VortexArena.git",
        "docs": "https://github.com/VortexFPS/VortexArena/blob/main/planning/ppc64le-port-2026-08-19.md",
        # Ordered, and each one is a real command in this repo. The engine build is the long pole (hours)
        # and is the step a launcher should warn about before starting rather than after.
        "steps": [
            "./vx setup --yes",
            "./vx build-engine --install",
            "./vx build",
            "./vx export --preset linux-client-ppc64le",
            "./vx run",
        ],
        "needs": ["a C++ toolchain", "scons", ".NET SDK 10+", "python3", "git"],
        "expect": "hours: the engine is compiled twice (the editor generates the C# glue the template needs)",
    },
}

ASSETS_NAME_RE = re.compile(r"^VortexArena-assets-([0-9a-f]{12})\.zip$")


def parse_sums(path):
    """SHA256SUMS format: '<hex>  <name>' (sha256sum) or '<hex> *<name>' (binary marker)."""
    sums = {}
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            m = re.match(r"^([0-9a-fA-F]{64})\s+\*?(.+)$", line)
            if m:
                sums[m.group(2)] = m.group(1).lower()
    return sums


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--tag", required=True, help="release tag, e.g. v0.2.0")
    ap.add_argument("--repo", required=True, help="owner/name, e.g. VortexFPS/VortexArena")
    ap.add_argument("--dir", required=True, help="directory holding the release zips")
    ap.add_argument("--sums", required=True, help="path to the SHA256SUMS file")
    ap.add_argument("--out", required=True, help="output manifest path")
    ap.add_argument("--channel", default="stable")
    ap.add_argument("--assets-name", help="assets pack zip name (in --dir unless --assets-url)")
    ap.add_argument("--assets-url", help="dedupe: URL of an identical pack on a previous release")
    ap.add_argument("--assets-sha256", help="dedupe: that pack's sha256 (GitHub asset digest)")
    ap.add_argument("--assets-size", type=int, help="dedupe: that pack's size in bytes")
    args = ap.parse_args()

    version = args.tag.lstrip("v")
    dl_base = f"https://github.com/{args.repo}/releases/download/{args.tag}"
    sums = parse_sums(args.sums)

    def entry(name, root):
        path = os.path.join(args.dir, name)
        if not os.path.isfile(path):
            return None
        sha = sums.get(name)
        if not sha:
            print(f"WARN: {name} present but missing from {args.sums} — omitted", file=sys.stderr)
            return None
        return {"name": name, "root": root, "size": os.path.getsize(path),
                "sha256": sha, "url": f"{dl_base}/{name}"}

    platforms = {}
    for suffix, (key, root) in SUFFIX_TO_PLATFORM.items():
        complete = entry(f"VortexArena-{version}-{suffix}.zip", root)
        core = entry(f"VortexArena-{version}-{suffix}-core.zip", root)
        if complete or core:
            # "complete" is what this everything-in-one-zip package is called now. "fat" was the
            # original name and is emitted alongside it, pointing at the same object, deliberately.
            #
            # latest.json is a contract with VortexLauncher and the two repos release on their own
            # schedules. A launcher built before the rename reads only "fat"; one built after reads
            # either and prefers "complete". Emitting both means neither side has to ship first and
            # no player ends up on a launcher that cannot see a package in the release at all.
            #
            # Drop "fat" once no supported launcher still needs it — the same kind of cutover as
            # the XonoticGodot artifact-prefix list on the launcher side.
            platforms[key] = {"complete": complete, "core": core, "fat": complete}

    if not platforms:
        print(f"ERROR: no release zips found in {args.dir} — refusing to emit an empty manifest",
              file=sys.stderr)
        return 1

    assets = None
    if args.assets_name:
        m = ASSETS_NAME_RE.match(args.assets_name)
        if not m:
            print(f"ERROR: --assets-name {args.assets_name!r} doesn't match "
                  f"VortexArena-assets-<hash12>.zip", file=sys.stderr)
            return 1
        if args.assets_url:  # deduped: identical pack already lives on a previous release
            if not args.assets_sha256 or not args.assets_size:
                print("ERROR: --assets-url needs --assets-sha256 and --assets-size", file=sys.stderr)
                return 1
            assets = {"name": args.assets_name, "version": m.group(1),
                      "size": args.assets_size, "sha256": args.assets_sha256.lower(),
                      "url": args.assets_url}
        else:
            e = entry(args.assets_name, None)
            if e is None:
                print(f"ERROR: assets pack {args.assets_name} not found/checksummed in {args.dir}",
                      file=sys.stderr)
                return 1
            del e["root"]
            assets = {**e, "version": m.group(1)}

    manifest = {
        "schema": 1,
        "version": version,
        "tag": args.tag,
        "channel": args.channel,
        "notesUrl": f"https://github.com/{args.repo}/releases/tag/{args.tag}",
        "assets": assets,
        "platforms": platforms,
        # `ref` is stamped per release rather than stored in the constant: the whole point is that a
        # source build lands on the SAME version the manifest describes, not on whatever main happens
        # to be that day.
        "source_build": {k: {**v, "ref": args.tag} for k, v in SOURCE_BUILD.items()},
    }
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
        f.write("\n")
    print(f"wrote {args.out}: {version} — platforms: {', '.join(sorted(platforms))}"
          f"{' + assets pack' if assets else ''}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
