using System;
using System.Numerics;

namespace VortexArena.Formats.Bsp;

/// <summary>
/// The Q3 BSP <b>lightgrid</b> (lump 15): a uniform 3-D grid of baked light probes covering the world model,
/// one 8-byte cell per point — <c>ambient RGB, directed RGB, direction (longitude, latitude) bytes</c>. This is
/// how DarkPlaces lights every MODEL (players, items, viewmodels): it samples the grid at the entity origin
/// (<c>Mod_Q3BSP_LightPoint</c>, model_brush.c) so a gun in a dark red corridor is dim and red-tinted while the
/// same gun in a bright yard pops — the position-based model lighting the port lacked (playtest r12 "weapons
/// look dull": everything was lit by one global sun + a flat ambient).
///
/// Grid layout (ioquake3 <c>R_SetupEntityLightingGrid</c> / DP <c>Mod_Q3BSP_LoadLightGrid</c>):
/// cell size 64×64×128 by default, overridden by the embedded worldspawn gridsize,
/// origin/counts derived from the world model's bounds:
/// <c>origin[i] = size[i]*ceil(mins[i]/size[i])</c>, <c>count[i] = (size[i]*floor(maxs[i]/size[i]) −
/// origin[i])/size[i] + 1</c>, cells ordered x-fastest then y then z.
/// </summary>
public sealed class LightGridData
{
    /// <summary>World-space position of grid point (0,0,0), Quake coords.</summary>
    public Vector3 Origin { get; }

    /// <summary>Grid cell spacing (q3map default 64,64,128).</summary>
    public Vector3 CellSize { get; }

    /// <summary>Grid point counts per axis.</summary>
    public int Nx { get; }
    public int Ny { get; }
    public int Nz { get; }

    /// <summary>The raw cells, 8 bytes per point: ambient RGB, directed RGB, dir longitude, dir latitude.</summary>
    private readonly byte[] _cells;

    /// <summary>
    /// The raw cell bytes — 8 per grid point (<c>ambient RGB, directed RGB, pitch, yaw</c>), ordered x-fastest
    /// then y then z. Exposed so the GPU packer (<c>LightGridTexture</c>) can walk the grid in its own layout
    /// without re-running <see cref="Sample"/> per texel; every consumer that wants a *value* should use
    /// <see cref="Sample"/> instead, which does the trilinear blend and the direction decode.
    /// </summary>
    public ReadOnlySpan<byte> Cells => _cells;

    /// <summary>One raw cell byte by absolute index into <see cref="Cells"/>.</summary>
    public byte CellByte(int index) => _cells[index];

    /// <summary>Total number of grid points (<c>Nx·Ny·Nz</c>).</summary>
    public int CellCount => Nx * Ny * Nz;

    /// <summary>
    /// The map's average lit-cell intensity (mean of <c>ambient + 0.5·directed</c> luma over every NON-BLACK
    /// cell, 0..255 scale). Black cells are skipped — they're the grid points inside the void/solid, which
    /// dominate most maps and would drag the average toward zero. Callers normalize their samples by this so
    /// a modulate of 1.0 = "an averagely-lit spot on THIS map" regardless of how bright the map was compiled
    /// (playtest r13: a fixed /128 scale mostly darkened — typical Xonotic grids average well below 128).
    /// </summary>
    public float AverageIntensity { get; }

    private LightGridData(Vector3 origin, Vector3 cellSize, int nx, int ny, int nz, byte[] cells)
    {
        Origin = origin; CellSize = cellSize; Nx = nx; Ny = ny; Nz = nz; _cells = cells;

        double sum = 0; long lit = 0;
        for (int o = 0; o < cells.Length; o += 8)
        {
            // Luma of ambient + half the directed term (the same combination Sample consumers use).
            float v = (cells[o] + cells[o + 1] + cells[o + 2]) / 3f
                    + 0.5f * (cells[o + 3] + cells[o + 4] + cells[o + 5]) / 3f;
            if (v <= 1f)
                continue; // void/solid cell
            sum += v; lit++;
        }
        AverageIntensity = lit > 0 ? (float)(sum / lit) : 128f;
    }

    /// <summary>
    /// Derive the grid dims from the world model bounds and validate the lump length against them (DP warns
    /// and disables the grid on a mismatch — a mismatched grid samples garbage). Returns null when the lump
    /// is empty or inconsistent.
    /// </summary>
    public static LightGridData? Build(Vector3 worldMins, Vector3 worldMaxs, byte[] lump,
        Vector3? cellSize = null)
    {
        var size = cellSize ?? new Vector3(64, 64, 128);
        if (lump.Length < 8 || lump.Length % 8 != 0 || !float.IsFinite(size.X + size.Y + size.Z) ||
            size.X <= 0 || size.Y <= 0 || size.Z <= 0) return null;

        // q3map2 -scale rounds bounds and spacing separately. Only relax by
        // one representable float if the exact calculation disagrees with the lump.
        Vector3 lo = worldMins / size, hi = worldMaxs / size;
        return Layout(false) ?? Layout(true);

        LightGridData? Layout(bool relax)
        {
            static float Low(float v, bool expand) => MathF.Ceiling(expand ? MathF.BitDecrement(v) : v);
            static float High(float v, bool expand) => MathF.Floor(expand ? MathF.BitIncrement(v) : v);
            Vector3 first = new(Low(lo.X, relax), Low(lo.Y, relax), Low(lo.Z, relax));
            int nx = (int)(High(hi.X, relax) - first.X + 1);
            int ny = (int)(High(hi.Y, relax) - first.Y + 1);
            int nz = (int)(High(hi.Z, relax) - first.Z + 1);
            int cells = lump.Length / 8;
            if (nx <= 0 || ny <= 0 || nz <= 0 || (long)nx * ny > cells ||
                (long)nx * ny * nz != cells) return null;
            return new LightGridData(first * size, size, nx, ny, nz, lump);
        }
    }

    /// <summary>
    /// Trilinearly sample the grid at a world position (Quake coords) — the DP <c>Mod_Q3BSP_LightPoint</c>
    /// blend of the 8 surrounding cells. Outputs are 0..255-scale RGB (the raw q3map values; callers apply
    /// their own modulate) plus the blended directed-light direction (normalized, Quake axes; zero when the
    /// directed term is black).
    /// </summary>
    public void Sample(Vector3 pos, out Vector3 ambient, out Vector3 directed, out Vector3 direction)
    {
        // Continuous grid coords, clamped so any world position (or an out-of-grid one) samples the edge.
        float gx = (pos.X - Origin.X) / CellSize.X;
        float gy = (pos.Y - Origin.Y) / CellSize.Y;
        float gz = (pos.Z - Origin.Z) / CellSize.Z;
        // The corner loop checks bounds. Sample the final probe exactly and
        // allow sealed scenes whose grid has only a single layer on an axis.
        gx = Math.Clamp(gx, 0f, Nx - 1f);
        gy = Math.Clamp(gy, 0f, Ny - 1f);
        gz = Math.Clamp(gz, 0f, Nz - 1f);
        int x0 = (int)gx, y0 = (int)gy, z0 = (int)gz;
        float fx = gx - x0, fy = gy - y0, fz = gz - z0;

        ambient = Vector3.Zero;
        directed = Vector3.Zero;
        direction = Vector3.Zero;

        for (int corner = 0; corner < 8; corner++)
        {
            int cx = x0 + (corner & 1);
            int cy = y0 + ((corner >> 1) & 1);
            int cz = z0 + ((corner >> 2) & 1);
            if (cx >= Nx || cy >= Ny || cz >= Nz)
                continue;
            float w = ((corner & 1) != 0 ? fx : 1f - fx)
                    * (((corner >> 1) & 1) != 0 ? fy : 1f - fy)
                    * (((corner >> 2) & 1) != 0 ? fz : 1f - fz);
            if (w <= 0f)
                continue;

            int o = ((cz * Ny + cy) * Nx + cx) * 8;
            ambient += w * new Vector3(_cells[o], _cells[o + 1], _cells[o + 2]);
            directed += w * new Vector3(_cells[o + 3], _cells[o + 4], _cells[o + 5]);

            // Direction bytes: longitude/latitude on a unit sphere (ioq3 R_SetupEntityLightingGrid:
            // lat = data[7], lng = data[6]; dir = (cos lat·sin lng, sin lat·sin lng, cos lng)).
            // The divisor is 2π/256, not /255: both ioquake3 and DarkPlaces index a 256-entry sine table with
            // the raw byte (DP's mod_md3_sin[i] = sin(i·2π/256), model_alias.c:201), so a full turn is 256
            // steps. The /255 this used to carry skewed every direction by up to ~1.4°, and — more to the
            // point — disagreed with the GPU packer in LightGridTexture, which has to match DP bit-for-bit
            // because it feeds the ported MODE_LIGHTGRID shader.
            float lng = _cells[o + 6] * (MathF.PI * 2f / 256f);
            float lat = _cells[o + 7] * (MathF.PI * 2f / 256f);
            direction += w * new Vector3(
                MathF.Cos(lat) * MathF.Sin(lng),
                MathF.Sin(lat) * MathF.Sin(lng),
                MathF.Cos(lng));
        }

        float len = direction.Length();
        direction = len > 1e-5f ? direction / len : Vector3.Zero;
    }
}
