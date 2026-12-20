# Client shutdown and texture lifetime

Run from the repository root after `./vx maps` and `dotnet build VortexArena.csproj`. Use the project's Godot .NET build or set `GODOT` to its executable. Run one game job at a time.

## Quit during live asset work

```sh
python3 planning/parity/asset-lifecycle/check.py shutdown --repeat 2
```

This regression check starts a local dedicated server and a remote client on Xoylent, then Darkzone. It enables both client warmups and waits for a real inline mesh and a live asset job. The client requests a normal scene-tree quit. The check requires a successful connection, a worker join message, clean exits and no client leaks, disposed resources or engine errors. It uses safe rendering to isolate worker shutdown from the dummy renderer issue below. An existing dedicated host warning about an AudioStreamPlayback instance is reported separately.

Previously, exiting during model loading could leave background threads creating animations or images during Godot finalization. The process sometimes aborted or segfaulted. The application now stops accepting jobs and discards pending work under the queue lock, wakes idle workers and joins all workers outside the lock. Texture predecode stops waiting for space once the application stops consuming parked images. Leaving a single match only discards callbacks for that match.

## Isolate the headless texture error

```sh
python3 planning/parity/asset-lifecycle/check.py textures --repeat 2
```

The standalone GDScript loads no map, client, assets or network connection. It creates 16 batches of 1,024 tiny textures on the main thread. One variant drops each reference immediately. The control keeps each batch alive through a render sync. Both use the same number of syncs.

On the pinned Godot 4.6.3 .NET Linux build, the separate rendering thread with immediate release reproduced `ERROR: Parameter "t" is null.` in `servers/rendering/dummy/storage/texture_storage.h` at `texture_2d_initialize`. Safe rendering and both retained batches finished without errors. Godot can exit zero despite reporting these errors. The probe reports counts and accepts the diagnostic reproduction only for the separate thread with immediate release. A clean run on a fixed engine is also valid.

This demonstrates a failure without game code. It does not identify the exact texture behind every client startup message or show a problem with a windowed renderer. No production render-thread setting was changed.
