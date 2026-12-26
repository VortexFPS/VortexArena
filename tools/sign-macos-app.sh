#!/usr/bin/env bash
# Sign an exported macOS app so that macOS will start it.
#
#   tools/sign-macos-app.sh dist/macos-client/VortexArena.app
#
# Godot signs the app itself while exporting, but macOS 26 refuses that signature and kills the game at launch
# with no message ("Code Signature Invalid"). Apple's own tool writes one it accepts. The signature is "ad hoc":
# it needs no Apple account and names nobody, so a downloaded copy still has to be allowed by hand once.
#
# A signature covers every file in the app. Run this again after adding content to it.
set -euo pipefail

app="${1:?usage: tools/sign-macos-app.sh APP}"
if ! command -v codesign >/dev/null 2>&1; then
    echo "WARNING: $app is not re-signed, because codesign exists only on a Mac. Recent macOS will not start it." >&2
    exit 0
fi

entitlements="$(mktemp "${TMPDIR:-/tmp}/vortex-entitlements.XXXXXX")"
trap 'rm -f "$entitlements"' EXIT
# The same four permissions as export_presets.cfg: .NET compiles code while the game runs and loads its own libraries.
cat > "$entitlements" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>com.apple.security.cs.allow-jit</key><true/>
<key>com.apple.security.cs.allow-unsigned-executable-memory</key><true/>
<key>com.apple.security.cs.allow-dyld-environment-variables</key><true/>
<key>com.apple.security.cs.disable-library-validation</key><true/>
</dict></plist>
PLIST
codesign --force --deep --sign - --entitlements "$entitlements" "$app"
codesign --verify --deep --strict "$app"
