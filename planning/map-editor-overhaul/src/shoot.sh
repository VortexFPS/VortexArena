#!/usr/bin/env bash
# Screenshot the mockup pages in this folder to ../mockups/<page>.jpg, at 1600x900 (needs ImageMagick).
#
#   ./shoot.sh                 every NN-*.html page
#   ./shoot.sh 01-fly 04-rad   only pages whose name contains one of these
#
# The pages are served over a local web server (bound to 127.0.0.1 only) rather than opened as files,
# because a sandboxed (snap) Firefox cannot read arbitrary folders; for the same reason the screenshot is
# first written under Firefox's own writable folder and then moved. $FIREFOX overrides the browser.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../.." && pwd)"                    # repo root: the pages load the game's font from data/
out="$here/../mockups"; mkdir -p "$out"
ff="${FIREFOX:-firefox}"
port="${PORT:-8765}"
tmp="${SHOT_TMP:-$HOME/snap/firefox/common/vx-mock-shots}"; mkdir -p "$tmp"

python3 -I -m http.server "$port" --bind 127.0.0.1 --directory "$root" >/dev/null 2>&1 &
srv=$!
trap 'kill "$srv" 2>/dev/null || true' EXIT
sleep 1

rel="${here#"$root"/}"
for page in "$here"/[0-9][0-9]-*.html; do
  name="$(basename "$page" .html)"
  if [ "$#" -gt 0 ]; then
    hit=0; for want in "$@"; do case "$name" in *"$want"*) hit=1;; esac; done
    [ "$hit" = 1 ] || continue
  fi
  rm -f "$tmp/$name.png"
  "$ff" --headless --window-size=1600,900 --screenshot "$tmp/$name.png" "http://127.0.0.1:$port/$rel/$name.html" >/dev/null 2>&1 || true
  if [ -s "$tmp/$name.png" ]; then
    # Stored as high-quality JPEG (full colour resolution keeps the HUD text crisp): a third of the PNG's size.
    convert "$tmp/$name.png" -sampling-factor 1x1 -quality 92 "$out/$name.jpg" && rm -f "$tmp/$name.png"
    echo "ok    $name"
  else echo "FAIL  $name"; fi
done
