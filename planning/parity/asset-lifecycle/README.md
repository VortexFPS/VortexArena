# Client shutdown and texture lifetime

Run from the repository root after `./vx maps` and `dotnet build VortexArena.csproj`. Use the project's Godot .NET build or set `GODOT` to its executable. Run one game job at a time.

## Quit during live asset work

```sh
python3 planning/parity/asset-lifecycle/check.py shutdown --repeat 2
```

This regression check starts a local dedicated server and a remote client on Xoylent, then Darkzone. It enables idle warmup and waits for a real inline mesh and a live asset job. The client requests a normal scene-tree quit. The check requires a successful connection, a worker join message, clean exits and no client leaks, disposed resources or engine errors. A job can finish between the quit request and the final join. The probe uses safe rendering and reports dedicated host ObjectDB warnings separately.

Previously, exiting during model loading could leave background threads creating animations or images during Godot finalization. The process sometimes aborted or segfaulted. The application now stops accepting jobs and discards pending work under the queue lock, wakes idle workers and joins all workers outside the lock. Texture predecode stops waiting for space once the application stops consuming parked images. Leaving a single match only discards callbacks for that match.

## Isolate early texture release

```sh
python3 planning/parity/asset-lifecycle/check.py textures --repeat 2
```

The standalone GDScript loads no map, client, assets or network connection. It creates 16 batches of 1,024 tiny textures on the main thread. One variant drops each reference immediately. The control keeps each batch alive through a render sync. Both use the same number of syncs.

On the pinned Godot 4.6.3 .NET Linux build, the separate rendering thread with immediate release reproduced `ERROR: Parameter "t" is null.` in `servers/rendering/dummy/storage/texture_storage.h` at `texture_2d_initialize`. Safe rendering and both retained batches finished without errors. Godot can exit zero despite reporting these errors. The probe reports counts and accepts the diagnostic reproduction only for the separate thread with immediate release. A clean run on a fixed engine is also valid.

## Isolate concurrent texture creation

The startup error also appeared **before the handshake** on a Darkzone client with safe rendering. A second standalone probe keeps all textures alive through the sync and varies only whether two workers and the main thread can create textures at the same time.

Run the serialized control first. The second command deliberately races the dummy renderer and **can crash its Godot process**. Run each in isolation. Check the log for errors even if the process exits successfully.

```sh
"${GODOT:-godot}" --headless --path . --render-thread safe --script planning/parity/asset-lifecycle/texture-uploads.gd
"${GODOT:-godot}" --headless --path . --render-thread safe --script planning/parity/asset-lifecycle/texture-uploads.gd -- parallel
```

On Godot 4.6.3 the parallel case reported duplicate resource IDs, null textures and a segmentation fault. The serialized control finished cleanly. A fixed engine may pass both. These probes demonstrate two ways to trigger the same symptom without game code. They cannot identify the exact texture behind every startup message.

Headless clients without a rendering device now use the ordinary main-thread precache path during match startup. This can make those loads slower. The shared streamer still runs during play. Graphical clients retain parallel loading and the project render-thread setting is unchanged.
