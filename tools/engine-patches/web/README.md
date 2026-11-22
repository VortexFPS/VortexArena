# Godot 4.7.2 LibGodot build

`web-engine.lock.json` pins the Godot tag, source revision, ordered patches, resulting tree, and single-threaded SCons configuration. The shipping desktop lock stays in the parent directory until the native upgrade passes its gates.

1. `libgodot-4.7.2.patch` is the seven commits from the draft LibGodot stack, applied in their original order to stable. The Web source-list conflict was resolved against the stable list, which has no MessagePort debugger source. [Upstream stack](https://github.com/godotengine/godot/pull/123930)
2. `vortex-4.7.2.patch` preserves the runtime etcpak encoder, ppc64 RID mapping, and hinted glyph advance fixes. The font face moved from the size cache to the font in 4.7. The native build continues to request `cvtt_export_templates=yes`. 4.7.2 already includes the buffered Windows raw-input fix. [Stable raw-input backport](https://github.com/godotengine/godot/commit/364304d3722da51174fd84fe9cf65347e053a2ff)
3. `dotnet10-web-template.patch` permits the pinned compiler for a static single-threaded build, emits the source marker, and supplies the LLVM 19 setjmp and older Emscripten main-loop interfaces used by the .NET 10 link. Keep the linker's undefined-symbol check enabled. [Emscripten setjmp ABI](https://github.com/emscripten-core/emscripten/blob/3.1.64/system/lib/compiler-rt/emscripten_setjmp.c)

## Build the templates

Prepare Python with SCons and a .NET 10 SDK with the `wasm-tools` workload. Configure `emcc`, `em++`, `emar` and `emranlib` on `PATH` for the workload's Emscripten **3.1.56**. The builder rejects other versions. The Linux rehearsal used .NET SDK 10.0.404, workload packs 10.0.15 and SCons 4.10.1.

```sh
./vx build-engine --target web --install
./vx build-engine --web-base
```

The Web template consists of `libgodot.a`, the Godot shell ZIP, and the JavaScript linker inputs under `tools/engine-templates/web/`. The second command builds native artifacts from the same pinned source, including the editor for generated glue. Its output stays in the source tree for qualification. The normal desktop build continues to use the shipping engine lock.

Use `--dry-run` to see commands or `--src` to choose a checkout. The candidate workflows require the exact stable commit and accept a clean checkout or the exact previously applied patch index. Keep local changes in a separate checkout.

## Link the smoke project

Use the demo commit from the lock and the `demo-net10.patch` in this directory. It selects the stable Godot SDK, .NET 10, portable managed symbols, single-threaded AOT and the Wasm longjmp link flag. The demo is a toolchain probe without Vortex gameplay.

```sh
vx_repo="$PWD"
git init _scratch/libgodot-demo
git -C _scratch/libgodot-demo fetch --depth 1 https://github.com/NoctemCat/GodotPRDemos.git \
    8aa8b99d6ecec8e74d63d11208bdb570e80bc752
git -C _scratch/libgodot-demo checkout --detach FETCH_HEAD
git -C _scratch/libgodot-demo apply "$vx_repo/tools/engine-patches/web/demo-net10.patch"
cd _scratch/libgodot-demo/project
dotnet publish MinimalNetLibGodotExample.csproj -c ExportRelease -r browser-wasm \
    -p:LibGodotLibraryType=static -p:GodotSdkImportsMicrosoftNetSdk=false \
    "-p:LibGodotDirPath=$vx_repo/tools/engine-templates/web/"
```

Run the command below on the published application module. The exact filename can be fingerprinted. The marker must be present in the WebAssembly data section after static linking. It is derived from the locked engine revision, patch tree, compiler version, and build flags.

```sh
python3 tools/verify-engine-template.py --web-wasm path/to/dotnet.native.wasm
```

The demo link and the marker prove inclusion of the pinned engine in the module. Browser startup, the JavaScript bridge and WebGL presentation need a localhost smoke run in the browser pane.

## Stage the browser loader

After publishing, extract `godot.web.zip` and combine its `godot.js` with the published
`GodotBrigde.js` using the staging helper.

```sh
python3 tools/engine-patches/web/stage-browser-shell.py \
    path/to/publish/GodotBrigde.js path/to/site/godot.js path/to/site/index.js
```

Use `index.js` in the HTML shell. Stage the published `_framework` files and put the linked
native module at `index.wasm`. The helper hands .NET the WebAssembly response already fetched
by Godot's preloader. It checks both pinned script shapes so a changed upstream loader fails
at staging. Serve `index.wasm` as `application/wasm`. If serving a precompressed copy, use
the matching `Content-Encoding` header and vary the response by `Accept-Encoding`.

When staging a PCK exported separately from the .NET publish, include `dotnet` in the
export preset's `custom_features`. This lets Godot initialize the managed runtime before
loading a scene that references a C# script. The probe PCK without this feature failed at
startup in `CSharpScript::reload`.
