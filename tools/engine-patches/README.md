# Engine patches (custom Godot export template)

Every shipped build is exported with a Godot 4.6.3 export template pinned in `engine.lock.json`, so the
engine it runs is a recorded fact rather than whatever the build machine happened to have installed. The
editor and C# tooling stay stock; only the template binary the export embeds is ours.

All templates carry the cross-platform patches below. The mouse-input backport touches
`platform/windows/` alone.

| | Windows | Linux | macOS |
| --- | --- | --- | --- |
| template fetched, sha256 and form checked before export | yes | yes | yes |
| **shipped binary's content proves which engine** | **yes** | **yes** | **yes** |

Since `vortex6`, `release-lost-device-report.patch` compiles the Vulkan lost-device breadcrumb text into
every release template (stock builds omit it outside debug builds), so `verify-engine-template.py --binary`
proves the patched engine on Windows, Linux, Linux ARM64, and macOS (Windows also checks `GetRawInputBuffer`
from the mouse-input backport). Every preset is also checked before export (`--preset-config`).

### The macOS template is a zip

Windows and Linux take the template **binary**, copy it and append the pck. macOS does not:
`platform/macos/export/export_plugin.cpp` opens `custom_template/release` as a zip and reads entries under
`macos_template.app/`. `tools/make-macos-template-zip.py` wraps the raw universal binary from `lipo` in
Godot's empty app bundle. Pointing the preset at the raw binary stops the export with "Could not find
template app to export"; it does not fall back to stock.

`verify-engine-template.py --preset-config` therefore asserts the pinned file's **form** as well as its
hash. `--audit-presets` asserts every preset is pinned, declared a gap, or declared built from source, so a
preset added later cannot go unchecked.

## Current patches

- **godot-4.6.3-etcpak-runtime-encode.patch** (2026-08-02, template `vortex2`) — removes the
  `TOOLS_ENABLED` guard around etcpak's BC/ETC **encoder** registrations
  (`modules/etcpak/register_types.cpp` + the matching declaration/definition guards in
  `image_compress_etcpak.h/.cpp`). Upstream treats runtime VRAM-compression *encoding* as an
  editor/import feature, so export templates ship decode-only — which made `gl_texturecompression`
  a silent no-op in release builds (250 "unsupported source format" skips per session; measured
  2026-08-02, planning/perf-deep-dive-2026-08-02.md §5c) while the editor compressed the same set
  to a third of the VRAM. The encode kernels (thirdparty ProcessDxtc/ProcessRGB) were always
  compiled into templates; only the entry points were stripped, so the patch adds ~0 bytes of new
  code. cvtt (BPTC) needs no patch — it registers unconditionally, which is also the automatic
  fallback path AssetSystem uses on an unpatched template. Not upstreamable as-is (it reverses a
  deliberate upstream design line); re-check the guard on every engine upgrade.

- **godot-4.6.3-pr109639-mouse-input-backport.patch** — backport of
  [godotengine/godot#109639](https://github.com/godotengine/godot/pull/109639) (merged upstream
  2026-07-24, milestone 4.8): batch-drain raw mouse input via `GetRawInputBuffer` + coalesce
  captured-mouse motion to one event/frame + never dispatch WM_INPUT through the per-message pump.
  Fixes the high-polling-rate mouse frame-cadence collapse — the felt movement stutter while the
  mouse moves (measured: +1.38 ms median frame cost while turning on stock, +0.01 ms patched; see
  planning/wobble-independent-audit-2026-07-26.md §3d). Adaptations vs upstream: 4.6.3's WM_INPUT
  Shift handling kept (extra GetAsyncKeyState check), `UINT_MAX` instead of `std::numeric_limits`,
  plain `WindowID` instead of `DisplayServerEnums::` qualification.

- **godot-4.6.3-ppc64-dotnet-rid.patch** (2026-08-19) — adds `"ppc64" => "ppc64le"` to
  `DetermineRuntimeIdentifierArch` in `modules/mono/editor/GodotTools/GodotTools/Export/ExportPlugin.cs`,
  the switch that turns Godot's architecture name into a .NET runtime identifier. Without it every export
  targeting PowerPC dies inside GodotTools with `ArgumentOutOfRangeException("Unexpected architecture")`
  before a byte is written, which puts the platform out of reach of `--export-release` however well the
  engine itself compiles. The C++ half of the same exporter already knows the architecture —
  `platform/linuxbsd/export/export_plugin.cpp` maps ELF `e_machine` `0x0015` to `"ppc64"` and offers it in
  the `binary_format/architecture` enum — so this is one missing line rather than a port. The two names
  differ on purpose: Godot spells the architecture `ppc64` (its SConstruct aliases `ppc64le` to it, and
  the engine is little-endian only) and .NET spells the RID `ppc64le`, there being no big-endian PowerPC
  RID at all. **Editor-side only** — GodotTools ships in the editor, never in a game binary, so this patch
  has no binary marker and could not have one. A genuine upstream candidate; drop it if Godot takes it.
  See `planning/ppc64le-port-2026-08-19.md`.

- **godot-4.6.3-hinted-glyph-advance.patch** (2026-10-08, template `vortex3`) - in both
  text servers' `_ensure_glyph` (`modules/text_server_adv`, `modules/text_server_fb`), a fully hinted
  outline glyph takes its horizontal advance from the glyph FreeType just loaded instead of from
  `FT_Get_Advance`. For a CFF font (Xolonium, the game's main face) `FT_Get_Advance` takes FreeType's
  advance-only path, which skips the outline and so returns the *unhinted* advance, while the glyph
  that is drawn was fitted to the pixel grid and can be a pixel wider or narrower. DarkPlaces uses the
  loaded glyph's advance, so Xonotic's text is laid out with it; before the patch 7,270 of 10,314
  Xolonium Regular size x glyph cells matched DarkPlaces and whole lines came out 3-5% narrow. Unhinted
  and lightly hinted fonts are untouched. Cross-platform (it is in `modules/`). No binary marker: it
  adds no symbol or string. Verify behaviourally: run the game once with `VORTEX_FONT_PROBE=<file>`
  (`game/text/DpText.cs` writes every advance the engine returns) and compare against DarkPlaces'
  FreeType. A real upstream bug candidate.

- **godot-4.6.3-font-atlas-upload-race.patch** (2026-12-12, template `vortex3`) — fixes
  [godotengine/godot#126109](https://github.com/godotengine/godot/issues/126109) in both text servers
  (`modules/text_server_adv/text_server_adv.cpp`, `modules/text_server_fb/text_server_fb.cpp`):
  every glyph-atlas upload site (`_font_set_texture_image`, `_font_get_glyph_texture_rid`,
  `_font_get_glyph_texture_size`, `_font_draw_glyph`, `_font_draw_glyph_outline`) now hands
  `ImageTexture::create_from_image` / `update` a distinct `tex.image->duplicate()` wrapper (O(1)
  `CowData` refcount bump) instead of aliasing `tex.image` directly. Under `thread_model=2` (separate
  render thread), passing `tex.image` directly raced with the next glyph's `tex.image->ptrw()` calling
  `CowData::_copy_to_new_buffer_exact()` (transiently setting `_ptr = nullptr` / `size = 0`), producing
  `_texture_2d_update: p_image->is_empty()` and `Required size (131072) != supplied size (0)` errors on
  Vulkan (and a fatal OOB crash in GLES3). Cross-platform (`modules/`), no binary marker; verify
  behaviourally under `thread_model=2`.

- **godot-4.6.3-rd-ownership-after-render-thread.patch** (2026-12-20, template `vortex4`) — backport of
  [godotengine/godot#126350](https://github.com/godotengine/godot/pull/126350) (merged to `master`
  2026-12-11, milestone 4.9; fixes [#119000](https://github.com/godotengine/godot/issues/119000)).
  `RenderingServerDefault::finish()` in `servers/rendering/rendering_server_default.cpp` now calls
  `RenderingDevice::make_current()` once the render thread has exited, so the main thread owns the
  device again. Under `thread_model=2`, `_assign_mt_ids` gives the device to the render thread at startup
  and nothing gave it back, so when the display server deleted it on the main thread
  (`~DisplayServerWindows` → `memdelete(rendering_device)` → `~RenderingDevice` → `finalize()`),
  finalize's render-thread guard failed and it returned before freeing anything. Every threaded run
  ended with `ERROR: This function (finalize) can only be called from the render thread.` and
  `WARNING: ObjectDB instances leaked at exit`; neither appears under `--render-thread safe`.
  Cross-platform (`servers/`), no binary marker. Verify it behaviourally: launch a build from the new
  template, quit from the menu, and check that neither line is printed. The only difference from
  upstream is the missing `#ifdef RD_ENABLED`: 4.6.3 uses `RenderingDevice` unguarded in the same file.
  Drop it at 4.9, or earlier if it is cherry-picked to 4.8.x.

- **godot-4.6.3-csharp-released-handle.patch** (2026-12-22, template `vortex5`) — our own fix, not
  an upstream backport. In `modules/mono/csharp_script.cpp`, `_instance_binding_free_callback` and
  `_instance_binding_reference_callback` now skip a C# wrapper handle that is already released. Without it,
  a reference-counted object that native code takes up again after its C# wrapper was collected logs
  `System.InvalidOperationException: Handle is not initialized`; the object itself is unharmed. Built for Windows
  x86_64 and tested as an editor and as a release template. Cross-platform (`modules/mono/`), no binary marker.
  Verify it with the reproduction in `planning/csharp-handle-error-2026-12-22.md`: three errors without the patch,
  none with it. Drop it when upstream checks the handle in both functions.

- **godot-4.6.3-rd-buffer-sync-and-depth-copy.patch** (2026-12-24, template `vortex6`; TAA copy added
  2026-12-25, template `vortex7`) — four mistakes in how the renderer talks to Vulkan, all reported by
  the Vulkan validation layer (the Khronos tool that checks a program's Vulkan calls) during a match.
  Vulkan leaves the result of each undefined. They were found while looking into a graphics-card hang;
  nothing proves that any of them caused it.
  - *Depth copy* (`servers/rendering/renderer_rd/renderer_scene_render_rd.cpp`). The copy of the depth
    buffer that shaders read used `copy_to_rect`, whose compute shader declares an `rgba16f` image,
    while the target is `r32f`. It now uses `copy_depth_to_rect`, Godot's own variant for this. `master`
    has the same change, so drop this part at the first engine that contains it.
  - *TAA motion-vector copy* (`servers/rendering/renderer_rd/shaders/effects/copy.glsl`,
    `effects/copy_effects.h/.cpp`, `effects/taa.cpp`). With TAA on, `TAA::process` copied `velocity_buffer`
    into `prev_velocity` (`R16G16_SFLOAT`) via `copy_to_rect`, whose shader declares `rgba16f`. Adds
    `COPY_MODE_SIMPLY_COPY_RG16F` (`DST_IMAGE_RG16F` -> `layout(rg16f)`) and `CopyEffects::copy_rg16f_to_rect`,
    and switches `TAA::process` to it.
  - *SSIL image format* (`ssil.glsl`, `ssil_blur.glsl`, `ssil_interleave.glsl` under
    `servers/rendering/renderer_rd/shaders/effects/`). Screen-space indirect lighting declared four of
    its images `rgba16` (whole numbers scaled to 0..1) while the textures are `RGBA16F` (floating
    point). They now say `rgba16f`, the same four lines as `master`.
  - *Buffer ordering* (`servers/rendering/rendering_device_graph.cpp`). The render graph forgets a
    buffer's last writer at the start of each frame, so a buffer written in two consecutive frames with
    no read between them got no barrier, and the two writes could overlap on the card. The first
    write of a frame now gets one when the previous use was also a write. `master` still has the
    mistake. An upstream candidate.

  Cross-platform (`servers/`), no binary marker. To verify: run a match with SSIL and TAA on, with
  `VK_LAYER_KHRONOS_validation` and synchronization validation enabled, and raise the layer's
  `duplicate_message_limit` (it otherwise stops after a few copies of a message, and frequent messages
  hide rare ones). There should be no `SYNC-HAZARD-WRITE-AFTER-WRITE` on `vkCmdCopyBuffer`, and no
  `Undefined-Value-StorageImage-FormatMismatch-ImageView` naming `VK_FORMAT_R32_SFLOAT` (depth),
  `VK_FORMAT_R16G16_SFLOAT` (TAA motion vectors), or `Rgba16` (SSIL).

- **godot-4.6.3-release-lost-device-report.patch** (2026-12-24, template `vortex6`) — a release
  build that loses the graphics device now prints what the card was doing. Godot marks each render pass
  with a "breadcrumb" and lists the last ones when the device is lost, but compiles that into debug
  builds only, so a player's log used to end at `Vulkan device was lost`. The patch removes those
  `DEBUG_ENABLED` guards from `rendering_device_graph.h/.cpp` and
  `drivers/vulkan/rendering_device_driver_vulkan.h/.cpp`, and lets a release build take
  `--accurate-breadcrumbs` (`core/config/engine.h/.cpp`, `main/main.cpp`). Two limits: only render
  passes are marked, not compute work, and the list is approximate unless the game is started with
  `--accurate-breadcrumbs`, which is slower. Vulkan only; Metal and Direct3D 12 ignore the marks. A deliberate deviation from
  upstream, so re-check the guards on every engine upgrade.

- **godot-4.6.3-metal-shader-cache-shutdown.patch** (2026-12-24, template `vortex8`) — fixes the macOS
  Metal cold-cache shutdown SIGSEGV (`EXC_BAD_ACCESS` in `RenderingDeviceDriverMetal::shader_cache_free_entry`
  on Apple Metal's `MTLCompilerScheduler` background dispatch queue during `exit()`) and backports the
  `_shader_cache` mutex from [godotengine/godot#120545](https://github.com/godotengine/godot/pull/120545)
  (issue [#120504](https://github.com/godotengine/godot/issues/120504)). In 4.6.3-stable, `MDImmediateLibrary`
  launches async `[MTLDevice newLibraryWithSource:options:completionHandler:]` whose ARC block strongly
  retains `self`, outliving `~RenderingDeviceDriverMetal()`, which previously `memdelete`d every
  `ShaderCacheEntry` and destroyed `_shader_cache` without waiting for in-flight compiles. Moves cache state
  and its `Mutex` into a `std::shared_ptr<ShaderCacheState>`, makes `MDLibrary` exclusively own its
  `ShaderCacheEntry`, and waits on all in-flight `MDImmediateLibrary` compiles outside the lock in
  `~RenderingDeviceDriverMetal()`. Metal-only (`drivers/metal/`), no binary marker. Drop at Godot 4.8
  (both fixes ship in `4.8-stable`; `4.7.2-stable` has the destructor wait only).

- **godot-4.6.3-audio-server-finish-playback-leak.patch** (2026-12-24, template `vortex8`) — backport of
  [godotengine/godot@dfbb674fa5](https://github.com/godotengine/godot/commit/dfbb674fa5)
  (*"Audio: Fix stream playbacks leaking at exit"*). In `servers/audio/audio_server.cpp`,
  `AudioServer::finish()` now erases every remaining node in `playback_list` and calls `_cleanup_lists()`
  after stopping the audio drivers. Without it, any playback still active or in `FADE_OUT_TO_DELETION` when
  mixing stops leaks its `Ref<AudioStreamPlayback>` (refcount 1) and bus `StringName` (`"Master"`) at
  `ObjectDB::cleanup()`. Cross-platform (`servers/audio/`), no binary marker. Drop at Godot 4.9 (not in
  `4.6.3-stable`, `4.7.2-stable`, or `4.8-stable`).

- **godot-4.6.3-skeleton-bulk-bones.patch** (2026-12-29, target `vortex9`) — adds
  `RenderingServer.skeleton_set_bone_transforms(RID, PackedFloat32Array)`, which sets every bone of a 3D
  skeleton in one call. Stock Godot takes one bone per call, and with a separate render thread
  (`thread_model=2`) each of those is its own command in the queue: about 60 for every posed player on every
  frame. The array holds twelve floats a bone, the rows of its 3x4 matrix, which is how the skeleton buffer
  already stores them. `game/client/SkeletonBones.cs` asks for the method by name when the game starts and
  sends bone by bone on an engine without it, so an older template draws the same players at the old cost;
  `VORTEX_NO_BULK_BONES=1` forces the old path for an A/B on one binary. Cross-platform
  (`servers/rendering/`, `drivers/gles3/`), no binary marker. A deliberate addition, not a backport.
- **godot-4.6.3-material-update-list-lock.patch** (2026-12-29, target `vortex9`) — an unchanged backport of
  [godot#126394](https://github.com/godotengine/godot/pull/126394). Fixes a hang while a map loads. Godot
  keeps a list of materials whose values changed. Loading threads add to that list under a lock, but freeing
  a material took it off the list without the lock. When the two overlapped, the list kept pointing at freed
  memory and the render thread looped over it forever. The log then repeats two errors from
  `core/templates/self_list.h` without end: `p_elem->_root != this` and `p_elem->_root`. Cross-platform, no
  binary marker. Drop it with the first engine release that contains the pull request.
- **godot-4.6.3-memory-total-on-request.patch** (2026-12-29, target `vortex9`) — stock Godot adds up the
  total GPU memory in use on every frame, on the render thread, in case somebody reads the figure. On Vulkan
  and D3D12 that means walking every allocation. With this patch the total is added up when
  `RENDERING_INFO_VIDEO_MEM_USED` is read. The texture and buffer figures are plain counters and are still
  copied every frame. Cross-platform, no binary marker. A deliberate change, not a backport.

## Rebuilding the template

**Use `tools/build-engine.sh`** (`./vx build-engine`). It is the executable copy of the
[`build-templates` workflow in VortexEngine](https://github.com/VortexFPS/VortexEngine/blob/main/.github/workflows/build-templates.yml) — same tag, same patch set, same scons flags, same order —
and it also builds the editor, which the workflow does only as a means to the C# glue:

```bash
./vx build-engine --dry-run                  # the plan and every command, nothing run
./vx build-engine                            # host platform + host arch, editor and template
./vx build-engine --arch ppc64 --install     # POWER, installed where this tree looks for it
```

It verifies the patch hashes first — seconds, before the multi-hour part — skips patches already applied
so a re-run is safe, and prints the `sha256`, `bytes` and lockfile snippet a pin needs at the end.

The same thing by hand, which is what the script runs. Note the editor must be built FIRST even when a
template is all you want: the C# glue is generated by RUNNING an editor binary, and no .NET template can
be linked without it.

```bash
git clone --depth 1 --branch 4.6.3-stable https://github.com/godotengine/godot.git godot-4.6.3-vortex
cd godot-4.6.3-vortex
for p in ../VortexArena/tools/engine-patches/*.patch; do git apply "$p"; done
scons platform=windows target=editor arch=x86_64 module_mono_enabled=yes cvtt_export_templates=yes d3d12=no -j24
./bin/godot.windows.editor.x86_64.mono.exe --headless --generate-mono-glue ./modules/mono/glue
python ./modules/mono/build_scripts/build_assemblies.py --godot-output-dir=./bin --godot-platform=windows
scons platform=windows target=template_release arch=x86_64 module_mono_enabled=yes cvtt_export_templates=yes d3d12=no -j24
# -> bin/godot.windows.template_release.x86_64.mono.exe (+ .console.exe wrapper)
```

The Linux and macOS legs differ only in `platform=`/`arch=` and in dropping `d3d12=no`; the workflow's
matrix carries the per-leg values, and `build-engine.sh` derives them from the host.

`d3d12=no` because the D3D12 driver needs an extra SDK install and the project runs Vulkan
(the export preset also sets `application/export_d3d12=0`). The working clone lives at
`C:\Users\Bryan\Projects\Vortex\godot-4.6.3-inputfix` on the dev box.

**Drop the patch when upgrading to Godot ≥4.8** — it ships upstream from there. Re-check
`custom_template/release` in **every preset** on any engine upgrade: a stale custom template from an
older engine version will crash the export at runtime. Note that dropping the *patch* is not the
same as dropping the *pin*: once 4.8 ships the backport there is nothing left to patch, and
`tools/engine-patches/` should go, but that is a decision to make deliberately rather than by leaving
fields empty.

### Upstream status (checked 2026-07-30, against released source rather than dates)

PR109639 merged to `master` on **2026-07-24**, milestone **4.8**. Counting `GetRawInputBuffer` in
`platform/windows/display_server_windows.cpp` at each tag — it is the symbol the backport introduces:

| ref | occurrences | |
| --- | --- | --- |
| `4.6.3-stable` (ours) | 0 | |
| `4.7-stable` | 0 | |
| `4.7.1-stable` (latest stable) | 0 | shipped 2026-07-14, ten days before the merge |
| `4.8-dev2` | 0 | cut 2026-07-21, three days before the merge |
| `master` | 2 | |

So **no released or snapshot build carries the fix yet**, and there is no `cherrypick:` label on the PR —
Godot's convention for flagging a backport to a stable branch — so nothing suggests it is coming to
4.7.x. The patch stays necessary.

**But the fork's life is bounded and short, which is the useful part.** Official builds including full
mono export templates are published at
[`godotengine/godot-builds`](https://github.com/godotengine/godot-builds/releases)
(`Godot_v4.8-dev2_mono_export_templates.tpz`, ~1.2 GB). Dev snapshots run roughly fortnightly
(dev1 2026-07-06, dev2 2026-07-21), so **dev3 should be the first build to contain the fix**, and
4.8-stable is due around October–November on the recent minor cadence (4.5 2025-09, 4.6 2026-01,
4.7 2026-06).

Two things that follow, and one trap:

- Do **not** ship on a dev snapshot. The export template's version has to match the engine's, so
  adopting a 4.8-dev template means moving the whole project to 4.8-dev — an unreleased engine, across
  two minor versions.
- Do use dev3 to **rehearse** the upgrade on a scratch branch when it lands. It costs nothing to build
  or host, and it answers early whether the patch is genuinely redundant on 4.8 rather than assuming so.
- Because the replacement date is known and near, resist over-engineering the hosting for the patched
  template. See G10 / restructure item 29.

## Exporting on another machine

**No longer true as of 2026-07-30.** `custom_template/release` is now a repo-relative path into
`tools/engine-templates/`, fetched by `python tools/data/fetch-engine-template.py` and verified against
the sha256 in `engine.lock.json`. Any machine, including CI, can produce a correct build:

```bash
python tools/data/fetch-engine-template.py          # every pinned platform; --only windows for one
```

The filenames the fetcher writes are exactly the ones the presets name, so a fetch followed by an export
needs no manual step. `ci/ci.sh --export` does the fetch itself.

Templates are published in [VortexFPS/VortexEngine](https://github.com/VortexFPS/VortexEngine/releases),
which also holds the workflow that builds them. They used to be prereleases of this repository, where the
launcher, searching for the newest game build, picked an engine release instead (2026-12-22). The older
releases stay here because older commits pin them.

Every shipped preset is pinned. The macOS file is a zip because Godot's macOS exporter opens one:
`tools/make-macos-template-zip.py` wraps the raw universal binary in Godot's empty app bundle.

The paragraph below describes the OLD arrangement and is kept because its failure analysis still applies
to anyone who points the field somewhere by hand:

`custom_template/release` in `export_presets.cfg` was an **absolute path to the dev box** — anyone
exporting elsewhere had to re-point it at their own build. That is deliberate, and the failure mode is
safe: Godot hard-aborts an export whose custom template is missing. You get an error and no binary,
never a silently wrong one.

**Corrected 2026-07-30 after actually running it.** The abort is real — exit 1, no output file — but this
section used to claim the error names the missing path (`ERR_FILE_NOT_FOUND` from
`editor_export_platform_pc.cpp`). It does not. What Godot 4.6.3 prints is:

```
ERROR: Prepare Templates: Mismatching custom export template executable architecture: found "invalid", expected "x86_64".
ERROR: Project export for preset "windows-client" failed.
```

That matters, because nothing in it suggests "the file isn't there" — it reads like an arch mismatch, and
the natural response is to clear the field. **Clearing it is the one genuinely dangerous value:** an empty
`custom_template/release` makes Godot fall back to the stock template and export a complete, launchable
binary with none of the patches. Verified by export: an empty field produced a 108,301,144-byte binary
containing zero occurrences of `GetRawInputBuffer`, versus 70,699,368 bytes and one occurrence with the
patched template. That is G10, and `tools/verify-engine-template.py --binary` is what catches it.

**Do not "fix" this by blanking the field.** An EMPTY `custom_template/release` is the one dangerous
value: Godot then falls back to the stock export template *silently*, and the result is a release
build without the mouse-input backport — the frame-cadence stutter quietly returns and nothing in the
export output says so. A wrong path fails loudly; an empty one fails invisibly. Keep it populated.
