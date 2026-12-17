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
