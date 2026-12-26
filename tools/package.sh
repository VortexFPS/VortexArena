#!/usr/bin/env bash
# Package VortexArena distributions (T33 — ADR-0014; extended 2026-06 for the full release matrix).
# Takes the export-preset outputs under dist/<target>/ (produced by `./vx export`, `ci/ci.sh --export`,
# or the release workflow), lays the game assets beside each binary, adds the launcher + licenses + a
# README, and zips each into a versioned "complete" archive (binary + Godot runtime + all game data
# — one download, unzip and play). Mirrors the upstream layout: one install dir = binary + data +
# launch script.
#
# --parts picks what to write (comma-separated, default "complete"):
#   complete   the archive described above
#   core       the same folder without data/, as <name>-core.zip. The launcher pairs it with the content pack.
#   content    VortexArena-assets-<key>.zip: data/ once, shared by every platform. <key> is a hash of the files
#              in it (tools/content-pack.py), so a release that changes no content reuses the pack players have.
# Dedicated servers get only a complete archive, without client-only art and sound (tools/copy-server-content.py).
# A core archive would make the launcher fetch the whole content pack for a server, which is seven times larger.
#
# Targets (each = one export preset → one zip):
#   windows-client    dist/windows-client/VortexArena.exe            → VortexArena-<ver>-windows-x86_64.zip
#   linux-client      dist/linux-client/VortexArena.x86_64           → VortexArena-<ver>-linux-x86_64.zip
#   windows-dedicated dist/windows-dedicated/vortexarena-dedicated.exe → VortexArena-<ver>-windows-dedicated-x86_64.zip
#   linux-dedicated   dist/linux-dedicated/vortexarena-dedicated.*   → VortexArena-<ver>-linux-dedicated-x86_64.zip
#   macos-client      dist/macos-client/VortexArena.app              → VortexArena-<ver>-macos-universal.zip
#       (macOS keeps its data INSIDE the bundle at Contents/Resources/data — DataPaths.Resolve
#        probes ../Resources relative to the executable, so a double-clicked .app finds it.)
#
# Usage:
#   tools/package.sh                          # package every target whose export output exists
#   tools/package.sh windows-client           # only the named target(s)
#   tools/package.sh --version 0.1.0          # stamp the zip names (default: `git describe` or "dev")
#   tools/package.sh --no-zip                 # lay out the dist dirs but skip archiving
#   tools/package.sh --parts complete,core    # what the release workflow builds per platform
#   tools/package.sh --parts content          # only the shared content pack; needs no export
#
# Content is committed to the repo (maps via tools/data/fetch-maps.py). Zipping prefers `zip`,
# then `7z`, then python3's zipfile — so it works on the Windows runner (Git Bash has no `zip`) too.

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# Python spelling differs by platform (`python` is gone on macOS 12.3+/most Linux; `python3` does not
# exist under the python.org Windows install), so resolve it for the hints below rather than guessing.
. "$ROOT/tools/lib/find-python.sh"
VX_PY="$(find_python 2>/dev/null || echo python3)"
DIST="$ROOT/dist"
# The committed port content. Was $ROOT/assets/data, which on a dev box is a JUNCTION to the
# pristine upstream reference — packaging from it shipped upstream content with no vortex-*.cfg
# layer and no core.pk3dir. Must stay in step with DataPaths.Resolve's default (res://data): the
# packaged probe is derived from that default, so a mismatch here ships a build that finds nothing.
ASSETS_SRC="$ROOT/data"

info()  { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
warn()  { printf '\033[1;33mWARN:\033[0m %s\n' "$*"; }
error() { printf '\033[1;31mERROR:\033[0m %s\n' "$*" >&2; }

# ── args ──────────────────────────────────────────────────────────────────────
do_zip=true
version=""
parts="complete"
requested=()
while [ $# -gt 0 ]; do
    case "$1" in
        --no-zip)   do_zip=false ;;
        --version)  shift; version="${1:-}" ;;
        --version=*) version="${1#--version=}" ;;
        --parts)    shift; parts="${1:-}" ;;
        --parts=*)  parts="${1#--parts=}" ;;
        --help|-h)  grep '^#' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        --*) echo "Unknown option: $1 (try --help)"; exit 1 ;;
        *) requested+=("$1") ;;
    esac
    shift
done

for part in ${parts//,/ }; do
    case "$part" in
        complete|core|content) ;;
        *) echo "Unknown part: '$part' (use complete, core, content)"; exit 1 ;;
    esac
done
wants() { case ",$parts," in *",$1,"*) return 0 ;; *) return 1 ;; esac; }

if [ -z "$version" ]; then
    version="$(git -C "$ROOT" describe --tags --always --dirty 2>/dev/null || echo dev)"
fi
version="${version#v}"   # a "v0.1.0" tag → "0.1.0" in the file name
info "version: $version"

# ── target names carry an optional ARCHITECTURE SUFFIX ────────────────────────
# `linux-client` is the x86_64 build and `linux-client-ppc64le` is the same target built for 64-bit
# little-endian PowerPC. x86_64 is the default and carries NO suffix, so every name that existed before
# means exactly what it did before — nothing about the shipping matrix moves because a second
# architecture became expressible.
#
# The suffix is the DISTRIBUTION spelling (ppc64le), which is what uname, .NET's runtime identifier and
# every distro use, and it names the endianness that Godot's own `ppc64` only implies. The engine build
# needs the other spelling; see tools/build-engine.sh and planning/ppc64le-port-2026-08-19.md.
#
# Adding an architecture is these two functions and nothing else: everything below asks base_of/arch_of
# rather than matching a literal name.
arch_of() { case "$1" in
    *-ppc64le) echo "ppc64le" ;;
    *-arm64)   echo "arm64" ;;
    *)         echo "x86_64" ;;
esac; }
base_of() { case "$1" in
    *-ppc64le|*-arm64) echo "${1%-*}" ;;
    *)                 echo "$1" ;;
esac; }
is_dedicated() { case "$(base_of "$1")" in *-dedicated) return 0 ;; *) return 1 ;; esac; }

# target → (export-output marker, friendly zip suffix). The marker is relative to dist/, and the target
# name IS the dist directory, so a suffixed target reads its binary out of its own directory.
marker_for()  { case "$(base_of "$1")" in
    windows-client)    echo "$1/VortexArena.exe" ;;
    windows-dedicated) echo "$1/vortexarena-dedicated.exe" ;;
    linux-client)      echo "$1/VortexArena.$(arch_of "$1")" ;;
    linux-dedicated)   echo "$1/vortexarena-dedicated.$(arch_of "$1")" ;;
    macos-client)      echo "$1/VortexArena.app" ;;
esac; }
suffix_for()  { case "$(base_of "$1")" in
    windows-client)    echo "windows-$(arch_of "$1")" ;;
    windows-dedicated) echo "windows-dedicated-$(arch_of "$1")" ;;
    linux-client)      echo "linux-$(arch_of "$1")" ;;
    linux-dedicated)   echo "linux-dedicated-$(arch_of "$1")" ;;
    macos-client)      echo "macos-universal" ;;   # genuinely universal: arm64 + x86_64 in one binary
esac; }

# There is deliberately no macos-dedicated. A dedicated server is a thing operators run on a host they
# rent, and nobody rents macOS hosts.
#
# ppc64le targets are deliberately NOT in this list, and that is policy rather than an unfinished job:
# this project publishes no PowerPC binaries. It supports ppc64le as a BUILD-FROM-SOURCE platform, so the
# export presets exist (export_presets.cfg, declared under engine.lock.json local_build_presets) and a
# person on POWER packages their own build by naming it — `tools/package.sh linux-client-ppc64le`. Putting
# them here would print a skip warning on every release for everyone, for an artifact nobody publishes.
ALL_TARGETS=(windows-client windows-dedicated linux-client linux-dedicated macos-client)
if [ ${#requested[@]} -eq 0 ] && { wants complete || wants core; }; then
    requested=("${ALL_TARGETS[@]}")
fi

# ── 1. find which requested targets actually have an export output ────────────
targets=()
for t in ${requested[@]+"${requested[@]}"}; do
    marker="$DIST/$(marker_for "$t")"
    if [ -e "$marker" ]; then
        targets+=("$t")
    else
        warn "$t: no export output at $marker — skipping (run the export preset first)"
    fi
done
if [ ${#targets[@]} -eq 0 ] && { wants complete || wants core; }; then
    error "no export outputs found under $DIST/."
    error "run 'ci/ci.sh --export' or the release workflow (needs the Godot 4.6.3 mono export templates) first."
    exit 1
fi
info "packaging: ${targets[*]-} (${parts})"

# ── 2. content ────────────────────────────────────────────────────────────────
# No download branch any more (item 18): core content, music and fonts arrive with the clone, and
# compiled maps come from tools/data/fetch-maps.py per data/maps.lock.json. So a missing or empty
# source tree is a hard error rather than something to paper over by fetching — packaging silently
# from an incomplete tree is how a shippable-looking zip ends up with no content in it.
if [ ! -d "$ASSETS_SRC" ] || [ -z "$(ls -A "$ASSETS_SRC" 2>/dev/null)" ]; then
    error "content tree missing or empty: $ASSETS_SRC"
    error "  core content is committed — if it is absent this checkout is broken."
    error "  compiled maps: $VX_PY tools/data/fetch-maps.py"
    exit 1
fi
if [ ! -d "$ASSETS_SRC/maps" ] || [ -z "$(ls -A "$ASSETS_SRC/maps" 2>/dev/null)" ]; then
    warn "no compiled maps in $ASSETS_SRC/maps — this build will ship without playable maps."
    warn "  run: $VX_PY tools/data/fetch-maps.py"
fi

clear_content() {  # clear_content <dest-data-dir>
    local dest="$1"
    # UNLINK FIRST. `dest` is dist/<target>/data, which is exactly where `./vx export` leaves a LINK to the
    # repo's data/ so an exported build can find content without a 0.9 GB copy (Wrappers.PlaceContent).
    # Packaging must replace that with a REAL directory, and writing through it instead is bad twice over:
    #   the copy     → source and destination resolve to the SAME tree.
    #   the `rm -rf` → one resolved link away from deleting data/ outright.
    # Removing the link (never its target) makes both paths operate on a fresh directory, which is what
    # every later step already assumes. -L catches Unix symlinks and, under Git Bash/MSYS, the Windows
    # junction `vx export` prefers there.
    if [ -L "$dest" ]; then
        info "  (replacing the dev link at ${dest#$DIST/} with a real copy)"
        rm -f "$dest"
    fi
    rm -rf "$dest"
}

copy_assets() {  # copy_assets <dest-data-dir> <target>
    local dest="$1"
    info "  content → ${dest#$DIST/}"
    clear_content "$dest"
    if is_dedicated "$2"; then
        "$VX_PY" "$ROOT/tools/copy-server-content.py" "$ASSETS_SRC" "$dest"
        return
    fi

    mkdir -p "$dest"
    # The .git exclusion is gone with the pk3dir clones it existed for: content is committed to this
    # repo now, so there are no nested checkouts under it to strip.
    if command -v rsync &>/dev/null; then
        rsync -a "$ASSETS_SRC/" "$dest/"
    else
        cp -r "$ASSETS_SRC/." "$dest/"
    fi
}

write_readme() {  # write_readme <dir> <target> <complete|core>
    local dir="$1" t="$2" about
    if [ "$3" = core ]; then
        about='This is the "core" build: the game program, the Godot runtime and the .NET runtime, without the game
content. The Vortex launcher downloads the content separately. To run it yourself, start the game with
--data <folder>, where <folder> is the assets/data folder of the matching VortexArena-assets zip.'
    else
        about='This is a "complete" build: the game binary, the Godot runtime, the .NET runtime, and the game data
are bundled together. You do not need .NET installed on your system. Keep the files together — the
game loads data/ from beside the binary.'
    fi
    cat > "$dir/README.txt" <<EOF
Vortex Arena — $t ($version)
A fork of Xonotic, reborn on Godot + C#.  https://github.com/VortexFPS/VortexArena

$about

Source code and licensing
-------------------------
Vortex Arena is free software under the GNU General Public License version 3 or later.
The complete corresponding source for this build, and the licence texts, are available at:

    game code + content   https://github.com/VortexFPS/VortexArena
    map sources           https://github.com/VortexFPS/VortexMaps

Licence texts for the bundled game content are in data/licenses/ beside this file.
No charge, no registration, same place as the download — see GPLv3 section 6(d).
EOF
    case "$(base_of "$t")" in
        windows-client)
            cat >> "$dir/README.txt" <<'EOF'

RUN:  double-click VortexArena.exe  (or VortexArena.console.exe for a debug console window).
EOF
            ;;
        linux-client)
            cat >> "$dir/README.txt" <<EOF

RUN:  ./run-client.sh        (or run ./VortexArena.$(arch_of "$t") directly)
EOF
            ;;
        windows-dedicated)
            cat >> "$dir/README.txt" <<'EOF'

RUN:  run-dedicated.cmd [map]       (dedicated server, e.g. run-dedicated.cmd stormkeep)

Use the .cmd rather than the .exe directly: the build finds data\ relative to the working
directory, and only the script guarantees that is this folder.

Server output goes to the window the script was started from. If you launch it by
double-clicking, a console window opens and closes with the server.
EOF
            ;;
        linux-dedicated)
            cat >> "$dir/README.txt" <<'EOF'

RUN:  ./run-dedicated.sh [map]      (dedicated server, e.g. ./run-dedicated.sh stormkeep)
EOF
            ;;
        macos-client)
            cat >> "$dir/README.txt" <<'EOF'

RUN:  double-click VortexArena.app
This build is not signed by Apple. The first launch macOS will refuse it ("can't be opened"). Clear the
quarantine flag once, from Terminal in this folder:
    xattr -dr com.apple.quarantine VortexArena.app
then double-click it (or right-click → Open).
EOF
            ;;
    esac
}

# ── 3. zipping (zip → 7z → python3 fallback, so the Windows runner works too) ─
zip_dir() {  # zip_dir <out.zip> <dist-relative-dir>
    local out="$1" d="$2"
    rm -f "$out"
    if command -v zip &>/dev/null; then
        # -y: store symlinks AS symlinks (matters for the macOS .app's embedded-framework links).
        ( cd "$DIST" && zip -qry -y "$out" "$d" )
    elif command -v 7z &>/dev/null; then
        ( cd "$DIST" && 7z a -tzip -bso0 -bsp0 "$out" "$d" >/dev/null )
    elif command -v python3 &>/dev/null || command -v python &>/dev/null; then
        local py; py="$(command -v python3 || command -v python)"
        ( cd "$DIST" && "$py" - "$out" "$d" <<'PY'
import sys, os, zipfile
out, root = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=1) as z:
    for dp, _, fs in os.walk(root):
        for f in fs:
            full = os.path.join(dp, f)
            z.write(full, full)
PY
        )
    else
        error "no zip / 7z / python available — '$d' laid out but not archived"; return 1
    fi
}

# GitHub refuses a release file of 2 GiB or more, and finding that out during a release is too late.
MAX_ZIP_BYTES=$((1945 * 1024 * 1024))   # 1.9 GiB

finish_zip() {  # finish_zip <zip-basename>: size limit, then checksum
    local size
    size="$(wc -c < "$DIST/$1" | tr -d ' ')"
    if [ "$size" -gt "$MAX_ZIP_BYTES" ]; then
        error "$1 is $((size / 1048576)) MiB. GitHub's limit is 2048 MiB per file and this project stops at $((MAX_ZIP_BYTES / 1048576))."
        exit 1
    fi
    if command -v sha256sum &>/dev/null; then
        ( cd "$DIST" && sha256sum "$1" >> "SHA256SUMS-$version.txt" )
    else
        ( cd "$DIST" && shasum -a 256 "$1" >> "SHA256SUMS-$version.txt" )
    fi
}

if $do_zip; then : > "$DIST/SHA256SUMS-$version.txt"; fi

# ── 4. lay out and archive each target ────────────────────────────────────────
# macOS: data lives INSIDE the bundle so a double-clicked .app finds it (exe-relative ../Resources).
content_dir() { case "$1" in
    macos-client) echo "$DIST/$1/VortexArena.app/Contents/Resources/data" ;;
    *)            echo "$DIST/$1/data" ;;
esac; }

for t in ${targets[@]+"${targets[@]}"}; do
    info "$t:"
    tdir="$DIST/$t"
    clear_content "$(content_dir "$t")"   # the core archive is cut before any content is laid in

    for lic in COPYING GPL-3; do
        [ -f "$ROOT/$lic" ] && cp "$ROOT/$lic" "$tdir/"
    done

    case "$(base_of "$t")" in
        linux-client)
            cp "$ROOT/tools/run-client.sh" "$tdir/"
            chmod +x "$tdir/run-client.sh" "$tdir/VortexArena.$(arch_of "$t")" 2>/dev/null || true ;;
        linux-dedicated)
            cp "$ROOT/tools/run-dedicated.sh" "$tdir/"
            chmod +x "$tdir/run-dedicated.sh" "$tdir/vortexarena-dedicated.$(arch_of "$t")" 2>/dev/null || true ;;
        windows-dedicated)
            # No chmod: the zip is built on the Windows runner and unpacked on Windows, where the
            # executable bit does not exist. Copy only.
            cp "$ROOT/tools/run-dedicated.cmd" "$tdir/" ;;
    esac

    # The app's signature covers its content too, so it is signed again whenever that changes.
    sign_app() { if [ "$(base_of "$t")" = macos-client ]; then "$ROOT/tools/sign-macos-app.sh" "$tdir/VortexArena.app"; fi; }

    name="VortexArena-$version-$(suffix_for "$t")"
    if wants core && ! is_dedicated "$t"; then
        write_readme "$tdir" "$t" core
        sign_app
        if $do_zip; then
            info "zipping $name-core.zip"
            zip_dir "$DIST/$name-core.zip" "$t"
            finish_zip "$name-core.zip"
        fi
    fi
    if wants complete; then
        write_readme "$tdir" "$t" complete
        copy_assets "$(content_dir "$t")" "$t"
        sign_app
        if $do_zip; then
            info "zipping $name.zip"
            zip_dir "$DIST/$name.zip" "$t"
            finish_zip "$name.zip"
        fi
    fi
done

if wants content; then
    pack="$("$VX_PY" "$ROOT/tools/content-pack.py" --name)"
    info "content pack: $pack"
    if $do_zip; then
        "$VX_PY" "$ROOT/tools/content-pack.py" --out "$DIST/$pack"
        finish_zip "$pack"
    fi
fi

info "Done. Distributions in $DIST/"
# An `if` rather than `$do_zip && info ...`: as the script's last command that AND-list makes the
# whole script exit 1 under --no-zip even though packaging succeeded (set -e never fires, since the
# test sits in a condition position), so callers reading the exit code saw a bogus failure.
if $do_zip; then
    cat "$DIST/SHA256SUMS-$version.txt"
fi
