# SMBMod client checks and Release bot timings, 2026-12-29

These checks address three separate observations on Windows. The client sometimes stopped
drawing a board, some models were missing, and two bot timing checks exceeded their limits.

## Client frame deadlines

A Release replay used the published SMBMod WebAssembly client, its recording host, and the
opening board messages captured from a two-player Stormkeep session. Each pass displayed
Chess, Checkers, Nim, Pixel Art, Boggle, Space Guns and Snake for 100 frames each, with a
close event between games. The replay advanced the guest clock by 1/60 second per frame
without waiting for the GPU. The default frame budget was 8 ms.

| Calling thread | Completed frames | Median | 99th percentile | Outcome |
| --- | ---: | ---: | ---: | --- |
| No added worker | 2,800 | 73 µs | 541 µs | Completed |
| Two busy workers sharing its logical processor | 1,026 | 63 µs | 140 µs | Pixel Art timed out on frame 1,027 |
| No added worker | 2,800 | 16 µs | 28 µs | Completed |
| Two busy workers sharing its logical processor | 2,800 | 16 µs | 35 µs | Completed |

The timed-out call took 67.2 ms of elapsed time and about 11.6 million calling-thread cycles
(`Stopwatch` and Windows `QueryThreadCycleTime`). This includes work in the runtime and
host imports. The median call in that run used about 237,000 cycles. Both an increase in work
and time away from the CPU are plausible. The sample cannot identify the exact cause of
the original multiplayer fault.

After rebuilding the client, the same four runs completed all 11,200 board frames.
The longest contended call took 32.2 ms without tripping the deadline. A long wall-clock
sample alone does not show that a guest ran uninterrupted for that duration.

Wasmtime checks its epoch deadline at interruption points. The timer advances independently
of the calling thread. A delayed host callback can consume the budget even when the guest
has little to do. Delaying one recorded draw by 150 ms during Snake reproduced the timeout
and changed input capture from 1 to 0 before disposal. The automated regression uses a
non-returning frame to test the same cleanup path without depending on scheduler timing.

Run the regression with `dotnet test tests/VortexArena.Tests -c Release --filter FrameTimeout_ReleasesInput`
on a system with Wasmtime. Keep the deadline enabled. After a trap the guest can have partially
updated state, so the sandbox disables the guest and returns control to the player.

## Pack and model checks

The audit used the seven external pack versions in SMBMod's base download list plus the
generated Game Boy pack. The actual ZIP central directories, with the external payloads
omitted, passed the host's `ModPackScope.Open` metadata checks. The 5,038 files declare
284,799,081 expanded bytes. This checks names, sizes, directory structure, compression
and counts. It does not verify every payload or an end-to-end download.

The legacy cache contained different versions. In particular, `zzz-quake1-monsters_28.pk3`
was rejected because `progs/vampire.mdl_0.tga` expands 139 times. Combining assets 17,
items 25, champions 32 and monsters 28 with the three base packs and Game Boy would also
exceed the 512 MiB expanded limit. The supported list uses versions 05, 01, 01 and 01
respectively. The download limit is separate from both checks.

The Godot 4.6.3 model check used the game's asset loader and shader globals. The three
PropHunt models and five rune models in the local archives matched the CRC-32 values
in the declared packs. All eight rendered with textures, as did the Stormkeep crate.

- PropHunt uses `progs/backpack.mdl`, `progs/armor.mdl` and `progs/gib1.mdl`.
- The items pack supplies `progs/mg1_rune1.mdl` through `progs/mg1_rune5.mdl`.
  None of the seven external packs supplies `models/runematch/rune.mdl`.
- The crate at `models/containers/crate01.md3` comes from `data/maps/shared.pk3`.
  Include that pack when staging Stormkeep for a client test.

## Bot timing comparison

The unmodified Release tests started after two five-second CPU samples of 12.7% and 13.3%
on a Ryzen 9 3900X. System utilization during the three runs was 27.7%, 21.4% and 16.9%.

| Operation | Run 1 | Run 2 | Run 3 | Limit |
| --- | ---: | ---: | ---: | ---: |
| 512-wide neural evaluation | 73.52 µs | 43.99 µs | 45.79 µs | 45 µs |
| Low-ceiling landing, height 76 | 4.685 µs | 4.162 µs | 4.033 µs | 3 µs |

Both operations allocated zero bytes. A second series after rebuilding began at 18.5%
CPU. At 23.5% utilization the first run measured 45.92 and 4.287 µs. The next two runs
reached 65.8% and 55.2% utilization and are excluded from the quiet comparison.

To repeat, build Release first, then run
`dotnet test tests/VortexArena.Tests -c Release --no-build --filter "FullyQualifiedName~W18_B_BitParity|FullyQualifiedName~W18_B_LowCeilingJumpArc" -l "console;verbosity=detailed"`.

A separate warmed probe on one logical processor alternated three samples with and without
a competing worker. Each sample measured 10,000 evaluations and 250,000 landing calls.
Median elapsed time rose from 42.06 to 88.77 µs for evaluation and 1.84 to 3.41 µs for
landing. Median thread CPU time changed from 42.19 to 45.31 µs and 1.75 to 1.63 µs,
respectively. Scheduling accounts for much of the added delay in that probe. The original
shorter tests still missed budgets during the quiet window. A matched comparison with an
earlier build would be needed to establish a regression. No budgets changed.
