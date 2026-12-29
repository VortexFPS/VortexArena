# Map Pack Lightmap Floor-Leak Audit (2026-12-27)

**Conclusion.** Across all **30 compiled map packs** shipped in VortexMaps release `maps-2026.08` (installed in `data/maps/`), **only 1 map (`xoylent.pk3`) has confirmed lightmap floor leaks**. Seven additional maps (`vorix`, `atelier`, `geoplanetary`, `stormkeep`, `catharsis`, `trident`, `fuse`) triggered secondary isolated-peak alerts (`SUSPECT`), and all 7 were verified by geometry and bottom-up lightmap inspection to be benign interior ceilings, recessed lamps, or courtyard shadow edges with **zero** thin-floor punch-throughs. The remaining **22 maps are `CLEAN`**.

Every one of the 30 compiled maps was built with the same base `-light` flags from `VortexFPS/VortexMaps` (`q3map2 2.5.17n-git-b4b295d`, **missing `-fast`**), so fixing `build/map-compiler-config.pl` in `VortexFPS/VortexMaps` and recompiling is still the right lasting fix. `VortexMaps` is **not** checked out locally on this host (`maps-src/` is an uninitialized `update = none` submodule and `q3map2` is not installed), so recompilation requires a separate PR and CI workflow run in `VortexFPS/VortexMaps`.

---

## 1. Root Cause Confirmed on `xoylent.pk3`

Cross-referencing `xoylent.bsp`, `shared.pk3` + `xoylent.pk3` shader scripts, external lightmap/deluxemap pages (`lm_0000.png`–`lm_0007.png`), and the Xonotic 0.8.6 reference repair files (`data/core.pk3dir/maps/xoylent/lm_*.lmrepair`) confirms the exact mechanism behind the rings of bright dots documented in [xoylent-underside-lights-2026-12-27.md](xoylent-underside-lights-2026-12-27.md):

1. **Thin floor beneath downward-angled `q3map_surfacelight` strips.** The upper-room perimeter trims use `textures/map_xoylent/border_withlight` (`q3map_surfacelight 2500`, default `q3map_backsplash 5 23`) angled downward at ~45° (`nz = -0.71` to `-0.73`) at `z = 76..80` (and `z = 396..400`). Directly beneath them sits a solid recessed floor (`textures/exx/wall-pipe` at `z = 76`, `nz = +1.0`) whose dark exterior hull underside (`textures/map_xoylent/panels_floor` and `textures/exx/floor-clang01b`, `nz = -1.0`) lies at `z = 64` (and `z = 384`) — a floor slab only **12–16 world units thick**.
2. **Backsplash / sub-light punch-through.** Pushing a surfacelight's default 23-unit backsplash offset along `nz = -0.73` shifts the spawned sub-light vertically by `23 × (-0.73) = -16.8u`, overshooting the `12–16u` slab by **0.3–4.8 world units** so the sub-light lands directly beneath the exposed underside hull (`z ≈ 59..63` and `z ≈ 379..383`).
3. **Baked lightmap + deluxemap signature.** Each punched-through sub-light bakes a compact, circular warm dot (`FWHM = 5–11` luxels, luminance `73–107` on primary floor faces and up to `241` on narrow trim/seam luxels over a `20–30` dark-blue ambient hull) paired with a sharp **converging radial deluxemap dipole** (`dipole = 0.55–0.68`, with `R` flipping across X and `G` flipping across Y around each dot).
4. **Comparison with `.lmrepair` ground truth.** Our blind offline auditor (`tools/data/audit-lightmap-leaks.py`) flags all **9 primary exposed underside floor faces** on `lm_0002` and `lm_0004` (`89` isolated ring peaks, `53` direct backsplash punch-through hits). The reference-diff repair (`data/core.pk3dir/maps/xoylent/lm_*.lmrepair`) additionally patches narrower underside border trims and `models/map_xoylent/spine` faces on `lm_0000` and `lm_0006` (`31,205` total luxels with channel delta `> 8`, `9,323` with delta `> 30` across all 4 lightmap pages).

---

## 2. Audit Methodology (`tools/data/audit-lightmap-leaks.py`)

The reusable offline tool [`tools/data/audit-lightmap-leaks.py`](../tools/data/audit-lightmap-leaks.py) uses only the Python standard library, supports both **`.png` and `.tga`** external lightmap/deluxemap pages (`maps/<map>/lm_NNNN.{png,tga}`), and performs three checks per `.pk3`:

1. **Compiler flag inspection:** parses `_q3map2_version` and `_q3map2_cmdline` from the BSP `worldspawn` entity lump and checks whether `-fast` is present in `-light`.
2. **Direct thin-floor backsplash punch-through check (Pass 1):** parses `scripts/*.shader` from `shared.pk3` and the map `.pk3` to resolve exact `q3map_surfacelight` intensities, `q3map_backsplash` distances, and transparent/grate (`surfaceparm trans`/`alphashadow`) exclusions. For every downward-angled surfacelight (`nz < -0.1`), projects its backsplash point (`P + backsplash_dist × N`) and tests whether it crosses a solid upward-facing floor slab (`1–48u` thick) onto an opaque downward-facing lightmapped face with no front-side light entity or surfacelight below it, then checks the baked luminance contrast and deluxemap dipole at that UV.
3. **Blind exposed-underside isolated-spike scan (Pass 2):** finds every opaque downward-facing (`nz < -0.5`) surface not covered below by any opaque brushwork or patch, locates interior 5×5 luminance maxima with high local ring contrast (`diff >= 28`, `peak / ring_median >= 2.0`, compact `FWHM`, no below-side light sources), and classifies each map as:
   - **`CONFIRMED`**: exposed underside or thin-floor-separated opaque downward faces with backed `q3map_surfacelight` punch-through, isolated bright peaks, and radial deluxemap dipoles (`>= 3` confirmed peaks, `>= 2` confirmed faces, or `>= 3` strong punch-through hits).
   - **`SUSPECT`**: exposed downward faces with isolated high-contrast unlit spikes and deluxemap dipoles (`>= 0.35`) or thin-floor proximity, but **no** confirmed `q3map_surfacelight` floor punch-through.
   - **`CLEAN`**: neither confirmed floor leaks nor suspect underside spikes.

All 30 maps were also visually verified by software-rendering bottom-up orthographic lightmap views (the same view used in `planning/xoylent-underside-lights-2026-12-27.png`).

---

## 3. Full 30-Map Audit Results (`maps-2026.08`)

Command run (`[verified — python3 tools/data/audit-lightmap-leaks.py --maps-dir data/maps]`):
- **30 compiled maps audited** (`shared.pk3` provides shared shaders and contains no `.bsp`).
- **30 / 30 maps compiled with `q3map2 2.5.17n-git-b4b295d` without `-fast`.**
- **Summary:** `1 CONFIRMED`, `7 SUSPECT` (all 7 verified benign on visual/geometric inspection), `22 CLEAN`.

| Rank | Map | Severity | Confirmed Faces (`CFAC`) | Confirmed Peaks (`CPKS`) | Punch-Through Hits (`PT`) | Suspect Faces (`SFAC`) | Suspect Peaks (`SPKS`) | Peak Lum (0–255) | Peak / Face Median Ratio | Affected Pages | Worst Spot World Coords `(x, y, z)` | Notes |
|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---|---|---|
| 1 | **`xoylent`** | **CONFIRMED** | **9** | **89** | **53** | 0 | 0 | **107** | **4.9×** | `lm_0002`, `lm_0004` *(+`lm_0000`, `lm_0006` trims/spine per `.lmrepair`)* | `(-396, -868, 384)` | **Confirmed floor leak.** 4 rings of warm dots baked through 12–16u floor from `border_withlight`. |
| 2 | `vorix` | SUSPECT | 0 | 0 | 0 | 2 | 4 | 99 | 10.8× | `lm_0002` | `(-788, -1466, 512)` | Benign: recessed interior ceiling louver bays (`base-pits1a`); `floor_thickness=None`, `sl_down_above=0`. |
| 3 | `atelier` | SUSPECT | 0 | 0 | 0 | 1 | 4 | 223 | 4.3× | `lm_0000` | `(624, -472, 448)` | Benign: real interior corridor ceiling lights (`base-holes1b`); `sl_down_above=0`. |
| 4 | `geoplanetary` | SUSPECT | 0 | 0 | 0 | 1 | 3 | 228 | 2.7× | `lm_0000` | `(1344, 2952, 320)` | Benign: exterior underside hull is flat clean grey; face 5787 is an interior overhang (`sl_down_above=0`). |
| 5 | `stormkeep` | SUSPECT | 0 | 0 | 0 | 1 | 3 | 173 | 2.4× | `lm_0000` | `(968, 1112, 288)` | Benign: interior ceiling (`wall-bigrib02`) above open atrium/recessed ceiling sockets (`sl_down_above=0`). |
| 6 | `catharsis` | SUSPECT | 0 | 0 | 0 | 1 | 1 | 252 | 62.9× | `lm_0002` | `(-1094, 475, 302)` | Benign: single dark alcove lip (`face_med=0.0`) near interior lighting; `sl_down_above=0`. |
| 7 | `trident` | SUSPECT | 0 | 0 | 0 | 1 | 1 | 166 | 6.8× | `lm_0000` | `(468, -404, 192)` | Benign: outdoor courtyard ceiling (`wood1c`) sharp sunlight doorway shadow; `sl_down_above=0`. |
| 8 | `fuse` | SUSPECT | 0 | 0 | 0 | 1 | 1 | 149 | 6.4× | `lm_0000` | `(-752, -64, 320)` | Benign: single interior overhang highlight (`base-metal06rust`); `sl_down_above=0`. |
| 9 | `_hudsetup` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 10 | `afterslime` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean (lava pipe trim `dz=4u` is open fixture lip, not floor-separated). |
| 11 | `boil` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean flat octagonal underside. |
| 12 | `bromine` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 13 | `courtfun` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 14 | `dance` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean floating underside (only intentional perimeter square lamps). |
| 15 | `darkzone` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean (transparent grates `floor-grate01/04-cull` excluded). |
| 16 | `erbium` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean (`face 7280` sits beneath transparent `floor-grate01-cull` flush with `moss` at `z=-16`). |
| 17 | `finalrage` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 18 | `glowplant` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 19 | `go` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean floating underside. |
| 20 | `implosion` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean floating underside (symmetric bay lamps; glass bridge strips are transparent `misc-glass`). |
| 21 | `leave_em_behind` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 22 | `nexballarena` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 23 | `opium` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean (recessed `dz=2u` ceiling lamps have no floor separation). |
| 24 | `runningman` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 25 | `runningmanctf` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 26 | `silentsiege` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 27 | `solarium` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean blue floating underside (3 intentional symmetric underside bay lamps). |
| 28 | `space-elevator` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean 3-tower undersides. |
| 29 | `techassault` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |
| 30 | `warfare` | CLEAN | 0 | 0 | 0 | 0 | 0 | — | — | — | — | Clean. |

### `xoylent.pk3` Confirmed Face Breakdown

All 9 primary exposed underside faces flagged by `audit-lightmap-leaks.py`:

| Face ID | Page | Texture | Confirmed Peaks | Punch-Through Hits | Face Median Lum | Peak Lum | Peak / Median | Deluxemap Dipole | Floor Thickness | Worst Spot `(x, y, z)` |
|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| 5238 | `lm_0002` | `textures/map_xoylent/panels_floor` | 20 | 18 | 29.2 | 99.8 | 3.43× | 0.631 | 12.0u | `(-396, -868, 384)` |
| 5159 | `lm_0004` | `textures/map_xoylent/panels_floor` | 19 | 17 | 22.3 | 98.0 | 4.40× | 0.667 | 12.0u | `(564, -732, 64)` |
| 5170 | `lm_0004` | `textures/map_xoylent/panels_floor` | 10 | 14 | 19.8 | 97.1 | 4.91× | 0.667 | 12.0u | `(412, -948, 64)` |
| 5076 | `lm_0004` | `textures/map_xoylent/panels_floor` | 17 | 3 | 30.7 | 107.1 | 3.49× | 0.639 | 12.0u | `(1072, -12, 64)` |
| 5178 | `lm_0004` | `textures/map_xoylent/panels_floor` | 11 | 0 | 26.5 | 99.9 | 3.77× | 0.675 | 12.0u | `(868, -432, 64)` |
| 5073 | `lm_0004` | `textures/map_xoylent/panels_floor` | 4 | 1 | 26.7 | 93.8 | 3.51× | 0.553 | 12.0u | `(1100, -436, 64)` |
| 5180 | `lm_0004` | `textures/map_xoylent/panels_floor` | 4 | 0 | 19.8 | 87.7 | 4.42× | 0.561 | 12.0u | `(460, -524, 64)` |
| 5114 | `lm_0004` | `textures/map_xoylent/panels_floor` | 3 | 0 | 28.4 | 97.8 | 3.45× | 0.549 | 12.0u | `(1020, -232, 64)` |
| 8639 | `lm_0004` | `textures/exx/floor-clang01b` | 1 | 0 | 24.0 | 72.9 | 3.04× | 0.384 | 12.0u | `(1236, -320, 64)` |

*(Additional secondary trim/spine spill on `lm_0000` and `lm_0006` is covered by the existing `.lmrepair` files until `xoylent.pk3` is recompiled.)*

---

## 4. Local Host Availability Check

- **`maps-src` submodule (`VortexFPS/VortexMaps`):** **Not checked out** `[verified — ls -la maps-src/ and /home/tasual/projects/VortexArena/maps-src/]`. Both directories are empty; `.gitmodules` configures `update = none` and pins commit `3a362282e906b723f5cb4e8c264b19a4eb6eefc9`.
- **Standalone `VortexMaps` checkout:** **None found** under `/home/tasual/projects/` or `/home/tasual/src/` `[verified — ls -la /home/tasual/projects /home/tasual/src]`.
- **`q3map2` compiler binary:** **Not installed** on `PATH` `[verified — which q3map2]`.
- **Xonotic 0.8.6 reference `.pk3` packs:** **None found** on this host `[verified — find /home/tasual/XonData /home/tasual/projects /opt]`.

Because neither `VortexMaps` nor `q3map2` is present locally, the fix must be made via a PR to **`VortexFPS/VortexMaps`** and compiled through its GitHub Actions `build-maps.yml` workflow (or on a Linux host after `git submodule update --init maps-src` and building `q3map2` from `netradiant`).

---

## 5. Recommended `VortexMaps` `build/map-compiler-config.pl` Fix

Inspecting `_q3map2_cmdline` inside all 30 `maps-2026.08` BSPs `[verified — BSP entity lump scan]` shows that every map shares the exact same base `-light` flags:

```text
# Current VortexMaps (maps-2026.08, q3map2 2.5.17n-git-b4b295d) — ALL 30 maps:
-light -lightmapsize 1024 -lightmapsearchpower 4 -fastallocate -deluxe -patchshadows \
  -samples 4 -randomsamples -bounce 8 -fastbounce -bouncegrid -nobouncestore \
  -dirty -dirtdepth 64 -dirtscale 0.8 -fill -sRGBtex -sRGBcolor -sRGBlight
```

*(Nine maps append map-specific `.map.options` overrides after `-fill`: `dance`, `darkzone`, `fuse`, `nexballarena`, `runningman`, `runningmanctf`, `solarium`, `trident`, `warfare`.)*

Compared with Xonotic 0.8.6's clean compile (from [xoylent-underside-lights-2026-12-27.md](xoylent-underside-lights-2026-12-27.md)):

| Setting | Current (`VortexMaps` `maps-2026.08`) | Recommended (match Xonotic 0.8.6) |
|---|---|---|
| Core light sampling & bounce | `-samples 4 -randomsamples -bounce 8 -fastbounce -bouncegrid` *(no `-fast`)* | **`-fast -fastbounce -samples 4 -randomsamples -bouncegrid -bounce 8`** |
| Extra flags absent in Xonotic 0.8.6 | `-fastallocate -nobouncestore -dirtdepth 64 -dirtscale 0.8` | Remove `-fastallocate -nobouncestore -dirtdepth 64 -dirtscale 0.8` (keep `-dirty` if Xonotic's stock config uses default dirt depth/scale, or match Xonotic's exact `build/map-compiler-config.pl` `-light` line verbatim) |
| Compiler build | `2.5.17n-git-b4b295d` | Verify whether `-fast` alone eliminates the Xoylent underside dots on `2.5.17n-git-b4b295d` before republishing all 30 maps; if dots persist with `-fast` on `b4b295d`, also test pinning `q3map2` to Xonotic 0.8.6's `cd7ff1a1` or checking `q3map2` backsplash tracing changes between `cd7ff1a1` and `b4b295d`. |

**Exact change to prepare in `VortexFPS/VortexMaps` → `build/map-compiler-config.pl`:**
- Add `-fast` to the `-light` flag list so the bounce/sampling flags match Xonotic 0.8.6:
  ```text
  -fast -fastbounce -samples 4 -randomsamples -bouncegrid -bounce 8
  ```
- Align the remaining `-light` flags (`-fastallocate`, `-nobouncestore`, `-dirtdepth 64 -dirtscale 0.8`) with Xonotic 0.8.6's `map-compiler-config.pl`, keeping `-lightmapsize 1024 -lightmapsearchpower 4 -deluxe -patchshadows -dirty -fill -sRGBtex -sRGBcolor -sRGBlight`.

---

## 6. Verification Checklist for Recompiling & Republishing

Use this checklist when landing the `VortexMaps` PR and updating `VortexArena`:

1. **Single-map rehearsal on `xoylent` first (fast feedback before a multi-hour full build):**
   - Apply the `build/map-compiler-config.pl` flag update in `VortexFPS/VortexMaps`.
   - Compile `xoylent` alone (`build/compile-map.sh xoylent` or single-map CI dispatch).
   - Confirm `_q3map2_cmdline` in the newly built `maps/xoylent.bsp` contains `-fast`.
2. **Run the offline auditor as a hard gate on the recompiled `xoylent.pk3`:**
   ```bash
   python3 tools/data/audit-lightmap-leaks.py \
     --pack <path/to/new/xoylent.pk3> \
     --shared data/maps/shared.pk3 \
     --render-undersides _scratch/lm-verify \
     --fail-on-confirmed
   ```
   - Expected result: exit code `0`, `xoylent` reports `CLEAN` (`CFAC=0, CPKS=0, PT=0`).
   - Visually inspect `_scratch/lm-verify/xoylent_underside.png`: the 4 rings of warm dots must be completely gone while the 2 legitimate underside lamp bays remain intact.
3. **Full release build & publish in `VortexFPS/VortexMaps`:**
   - Trigger `gh workflow run build-maps.yml -R VortexFPS/VortexMaps -f publish=true` (after the `xoylent` single-map check passes).
   - Download or mount the new release's `.pk3` packs and run the full 30-map gate:
     ```bash
     python3 tools/data/audit-lightmap-leaks.py \
       --maps-dir <new-maps-dir> \
       --fail-on-confirmed
     ```
   - Expected result: `0 CONFIRMED`, `30/30` compiled with `-fast`, no regressions on floating-hull maps (`xoylent`, `dance`, `implosion`, `geoplanetary`, `go`, `space-elevator`, `boil`, `solarium`).
4. **Update `VortexArena` lockfile & retire the temporary `.lmrepair` workaround:**
   - Re-pin `data/maps.lock.json`:
     ```bash
     python3 tools/data/update-maps-lock.py --tag <new-maps-tag>
     python3 tools/data/fetch-maps.py --verify-only
     ```
   - Delete the now-obsolete `data/core.pk3dir/maps/xoylent/lm_0000.lmrepair` through `lm_0007.lmrepair` files (which are already inert once the new `lm_*.png` SHA-256 hashes no longer match).
   - Update `planning/xoylent-underside-lights-2026-12-27.md` to record the release tag that retired the `.lmrepair` files.

---

## 7. Follow-up Empirical Results (2026-12-29)

- **`maps-2026.12` (`VortexMaps` commit `530d81b`, CI run `52351535128`):** Recompiled all 31 packs with `-fast` and Xonotic 0.8.6's `-light` flags on `q3map2 2.5.17n-git-c00084b`. Auditing `maps-2026.12/xoylent.pk3` with `tools/data/audit-lightmap-leaks.py --fail-on-confirmed` confirmed **`0/1` without `-fast`**, but **`xoylent` still failed (`CONFIRMED`: `CFAC=9`, `CPKS=89`, `PT=58`, `PKLUM=106`, `RATIO=4.9×`, `lm_0002`/`lm_0004`)** and bottom-up rendering still showed all 4 warm dot rings unchanged. Because the leak remained, `data/maps.lock.json` was kept on `maps-2026.08` and the `.lmrepair` files were kept active.
- **`maps-2026.12.1`–`maps-2026.12.4` (`VortexMaps` commits `4913c4a`, `31946cc`, `bc5a56d`, `aec61e5`; published on CI run `52619876208`, 34/34 jobs green):** Added `q3map_backsplash 0 0` to `textures/map_xoylent/border_withlight` in `VortexMaps/sources/scripts/map_xoylent.shader` so downward-angled (`nz ≈ -0.73`) floor-trim strips at `z = 76`/`396` no longer spawn default 23-unit backsplash point lights through the 12-unit floor slabs onto the underside hull (`z = 64`/`384`), while retaining full `q3map_surfacelight 2500` + 8-bounce area lighting. Also hardened `VortexMaps` CI (`compress-textures.sh` sequential retry on parallel cache race, single-job `data/core.pk3dir` cache priming in `discover` with bounded retries, and `q3map2` cache restore in `build` jobs).
- **Resolution verified (`maps-2026.12.4`):** Auditing `maps-2026.12.4/xoylent.pk3` with `tools/data/audit-lightmap-leaks.py --fail-on-confirmed` passed with **`0 CONFIRMED, 0 SUSPECT, 1 CLEAN` (`CFAC=0`, `CPKS=0`, `PT=0`, `0/1` without `-fast`)**, and visual inspection of the bottom-up underside render confirmed all 4 warm dot rings are gone while the 4 legitimate underside bay lamps remain intact. `data/maps.lock.json` has been re-pinned to `maps-2026.12.4` and the obsolete `data/core.pk3dir/maps/xoylent/lm_0000.lmrepair`–`lm_0007.lmrepair` files have been retired.
