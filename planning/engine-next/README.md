# Linux rendering device handoff

[The 4.6.3 backport candidate](godot-4.6.3-pr126350-render-shutdown.patch) is outside the active
patch set. Neither the pinned editor nor the published export template includes it.

A stock Fuse match on Linux with separate rendering finished its benchmark and then segfaulted
during shutdown, including with texture compression disabled. An empty GDScript scene reproduces
the rendering device error without any C# or map resources.

In [4.6.3](https://github.com/godotengine/godot/blob/4.6.3-stable/servers/rendering/rendering_server_default.cpp#L284-L296)
the worker takes ownership of the rendering device on startup. The main thread waits for the
worker to exit, then resets the rendering server's thread ID. The device still points to the
departed worker. When [X11 destroys the device](https://github.com/godotengine/godot/blob/4.6.3-stable/platform/linuxbsd/x11/display_server_x11.cpp#L7464),
the [thread guard](https://github.com/godotengine/godot/blob/4.6.3-stable/servers/rendering/rendering_device.cpp#L7469-L7471)
prevents cleanup. [Upstream commit 3ae9e4d](https://github.com/godotengine/godot/commit/3ae9e4dd27f88c0d11082695063819e1a999fbca)
reclaims ownership after the join. The candidate mirrors the 4.6.3 startup code, where the
rendering device type is always available and the singleton can be null.

## Verification before promotion

1. Check this patch against a clean `4.6.3-stable` source tree with `git apply --check`. Build a
   disposable patched editor and template. Keep the published artifact hashes unchanged until
   replacements have passed verification.
2. On Linux with Vulkan, compare safe and separate rendering with an empty scene, then with stock
   Fuse and the themed Fuse and Final Rage matches. Use the same driver, scene, camera and settings
   each time. Run both editor and exported builds repeatedly. Headless mode skips the affected path.
3. Confirm each run returned zero, preserved the benchmark output and emitted no rendering device
   finalization error or crash. Confirm the separate-mode startup warning actually appeared in each
   separate run. A single clean process exit can hide the thread error.
4. When both pinned runtimes contain the fix, revisit the Linux override in `project.godot` and the
   matching defaults in `tools/vx/Commands/RenderThread.cs`. Update `tools/test-vx-render-thread.py`
   and [the launch guide](../../docs/RUNNING.md) together. The launcher test exercises local preferences
   without changing a developer's overrides.

## Isolated test results, December 2026

**Decision** — Keep the two patches here for evaluation. The Linux launch default,
editor, template pins and release artifacts stay unchanged. The test exercised X11
and Vulkan on one RTX 3080. The experimental threaded renderer still has a different
synchronization path on other drivers and platforms.

Build the 4.6.3 source with the existing `tools/engine-patches` series, followed by
the shutdown patch and [the font atlas snapshot](godot-4.6.3-font-atlas-snapshot.patch).
For the optimized template the SCons options were
`platform=linuxbsd arch=x86_64 target=template_release module_mono_enabled=yes cvtt_export_templates=yes wayland=no`.
Use matching 4.6.3 C# bindings. The diagnostic editor used `target=editor optimize=none`
and omitted the raycast module. Use the optimized template with occlusion culling for
timing. Only the disposable export used a different template path.

The device handoff fixed the observed shutdown error in the isolated builds. A
second issue only appeared consistently with the optimized template. All six
separate-thread matches exited successfully **and** logged a total of 56 empty
image updates. The six safe runs logged zero. Looking only at process exits or
the benchmark output would have missed the problem.

[Godot issue 126109](https://github.com/godotengine/godot/issues/126109) describes
the glyph cache race. While a renderer is reading a queued font page, adding
another glyph can temporarily leave its pixel buffer empty during copy-on-write.
The second patch gives queued uploads a separate Image, with the pixels shared
until a write. Immediate updates still use the original page. The mipmap path
uses the same single copy as before. The patch covers both initial texture creation
and updates in both text servers. The advanced server ran in the game. The
optional fallback server passed a separate compilation check.

The corrected, optimized experiment completed **12 six-bot matches** across stock
Fuse, Fuse with Brassworks and Final Rage with Canopy Lab. Each scene ran twice in
each mode. All 12 client and display exits returned zero. Each retained a playable
benchmark, at least one complete 360-frame orbit and the expected mode indication.
No finalization errors, empty image updates or simulation exceptions occurred in
this set. Four empty-scene runs also reached frame 24 on the optimized template
with both patches. A separate check of the diagnostic editor exercised both
modes on all three scenes and saved six in-game frames.

The first comparison of the font change used the same C# binaries on both sides.
One of those trials logged an unrelated server exception. The font change took
the image update count from 56 to zero across the six separate launches, but all
timing figures in the route report were collected again after the server fix.

For the initial comparison, the exported VortexArena.dll had SHA-256
`c59d09fc51406966afa42f2a6e97665d4ab11e76ab3db97689807e553a9c09c0` in
the pinned-engine export and both optimized experiments. The first test package
for the empty scene lacked its script registry. The final empty-scene checks used
an adjacent PCK with an explicit empty registry. The release template intentionally
rejects a command-line pack override.

Use the [route and lifecycle procedure](../../docs/ARENA-ART-STUDIES.md#linux-rendering-loading-and-highlight-checks)
for the game runs. Check that separate mode emitted its experimental warning.
Check both client streams for rendering errors, verify a playable benchmark or
capture, and read the client and display exit codes. The empty scene should
reach frame 24 on Forward+ before quitting.
