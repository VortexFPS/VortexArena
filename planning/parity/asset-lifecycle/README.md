# Client startup, shutdown and texture lifetime

Run from the repository root after `./vx maps` and `dotnet build VortexArena.csproj`. Use the project's Godot .NET build or set `GODOT` to its executable. Run one game job at a time.

## Navigate the startup disclaimer

```sh
python3 planning/parity/asset-lifecycle/check.py menu-focus
```

The normal menu intro temporarily disables keyboard input. Previously the disclaimer's **OK** button requested focus one frame after creation, while Godot still reported its effective focus mode as `None`. The request failed and Enter could not dismiss the dialog on its own.

The check sends key events directly to the headless viewport with an isolated configuration. Enter during the intro must have no effect. Once the intro enables input, **OK** must have focus. Shift+Tab must move to the preference checkbox, Tab must return to **OK**, and Enter must dismiss the dialog. The check also rejects Godot's focus warning.

## Quit during live asset work

```sh
python3 planning/parity/asset-lifecycle/check.py shutdown --repeat 2
```

This regression check starts a local dedicated server and a remote client on Xoylent, then Darkzone. It enables idle warmup and waits for a real inline mesh and a live asset job. The client requests a normal scene-tree quit. The check requires a successful connection, join messages from both the model workers and the Vorbis decoder, clean exits and no client leaks, disposed resources or engine errors. A job can finish between the quit request and the final join. The probe uses safe rendering and reports dedicated host ObjectDB warnings separately.

Previously, exiting during model loading could leave background threads creating animations or images during Godot finalization. The process sometimes aborted or segfaulted. The application now stops accepting jobs and discards pending work under the queue lock, wakes idle workers and joins all workers outside the lock. Texture predecode stops waiting for space once the application stops consuming parked images. Leaving a single match only discards callbacks for that match.

### Vorbis shutdown trace

The native sample bank and the legacy sound cache share a separate decoder thread. In a Darkzone run with a temporary 8 ms delay per sample, the thread logged four stream/playback pairs after the root scene exited. Two pairs matched all four object IDs in Godot's leak report. Godot then printed `handle_crash: Program crashed with signal 11` despite returning zero. The probe checks the crash message independently of the exit code.

At application exit the queue now rejects new work, drops both priority backlogs and waits for the active decode to release its temporary objects. With a 55 ms delay on each of Xoylent and Darkzone, the active decode finished between the model worker join and the decoder join. No further decodes appeared after root exit. The temporary tracing and delays were removed. The queue tests exercise the same ordering with a blocked job and no artificial audio delay.

```sh
dotnet test tests/VortexArena.Tests/VortexArena.Tests.csproj --filter FullyQualifiedName~SerialDecodeQueueTests
```

## Trace ObjectDB warnings after a local match

Run the first command against a Debug host. To check the engine shipped to players, run the second command against an existing release export. The editor and the export can contain different engine fixes.

```sh
python3 planning/parity/asset-lifecycle/check.py listen-shutdown --repeat 3
python3 planning/parity/asset-lifecycle/check.py listen-shutdown --client dist/windows-client/VortexArena.exe
```

The probe hosts a private Catharsis deathmatch with three bots, full world loading, dummy audio and no window. It uses a temporary profile, disables demo recording and requests a timed quit after 30 seconds. It checks for a completed handshake, a playable frame, model worker shutdown and Vorbis decoder shutdown.

Both shutdown checks now run Godot with `--verbose`. A client leak fails the check even when the process returns zero. Look for `Leaked instance:` lines in the failure report to identify the native class, instance ID and reference count or path where available. The remote check reports dedicated host leaks separately. A clean headless run cannot rule out a leak that depends on a physical audio device or graphics driver.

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

## Check map texture ownership through exit

```sh
for i in $(seq 1 10); do
    planning/parity/brush-movers/check.sh erbium || exit 1
done
```

The Erbium check forces world texture batching on, verifies that the renderer built batches, and moves the lift through a full cycle. It reads the entire process log, including messages after scene shutdown. A Godot error or leaked ObjectDB instance fails the check even when Godot returns zero.

Before the fix, one of ten ordinary Erbium runs logged a leaked `DummyTexture` after Godot finished disposing tracked instances. The map loader was still uploading texture arrays on two threads with prewarming disabled. The dummy renderer allocates a resource slot on the calling thread before queueing initialization. Two live textures could claim the same slot.

To trace ownership, temporary instrumentation in `WorldMegaBatch.TryBuildPlan` recorded each live array's bucket, channel and resource ID before binding the arrays to materials. The low 32 bits identify the slot in Godot 4.6.3. In one first pass, bucket 12's normal and gloss arrays both held slot 404 with different IDs. That left only 42 distinct slots for 43 live arrays.

| Erbium stress test | Upload passes | Duplicate live slots | Leaked allocations reported at exit |
| --- | ---: | ---: | ---: |
| Two upload workers | 100 | 34 | 20 |
| Serial uploads | 100 | 0 | 0 |

Each variant ran four processes with 25 uploads of the same 43-array set per process. Intermediate sets were disposed and synchronized before the next upload. The last set stayed with the scene through shutdown. The trace and repetition loop were removed after diagnosis.

The dummy renderer now resolves missing world materials and uploads arrays serially. It still builds the same batches. Graphical clients keep their existing parallel paths.
