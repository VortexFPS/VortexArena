using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Compact, deterministic binary serializer/deserializer (<c>VDEC1</c>) packing a full
/// <see cref="DecorSolution"/> (surfaces, meshes, lights, orphaned overrides, fairness report,
/// effective variant, and SHA-256 solution fingerprint) into a checksummed <see cref="byte"/>[]
/// suitable for storage under <see cref="VmapBakedCache.DecorBlob"/> (<c>"decor"</c>) in P6 <c>baked.vcache</c>.
/// </summary>
public static class DecorCacheCodec
{
    public const int FormatVersion = 25; // Emblems on a few walls, light of the procedural sky, pieces moved and resized by hand.

    private static readonly byte[] Magic = "VDEC1"u8.ToArray();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const int Sha256Bytes = 32;
    private const int MaxStringBytes = 1024 * 1024;
    private const int MaxCollectionCount = 500_000;
    private const int MaxVerticesPerPiece = 1_000_000;
    private const int MaxIndicesPerPiece = 3_000_000;
    private const int MaxMaskBytes = 256 * 256 * 4;
    private const int MaxDecodedBytes = 256 * 1024 * 1024; // Same ceiling as a VmapBuildCache blob.

    /// <summary>
    /// Store an encoded <see cref="DecorSolution"/> into <paramref name="cache"/> under
    /// <see cref="VmapBakedCache.DecorBlob"/> (<c>"decor"</c>).
    /// </summary>
    public static void WriteToBakedCache(VmapBakedCache cache, DecorSolution solution)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(solution);
        byte[] payload = Encode(solution);
        cache.SetBlob(VmapBakedCache.DecorBlob, payload, FormatVersion);
    }

    /// <summary>
    /// Attempt to read and validate a cached <see cref="DecorSolution"/> from <paramref name="cache"/>'s
    /// <see cref="VmapBakedCache.DecorBlob"/> entry.
    /// </summary>
    public static bool TryReadFromBakedCache(
        VmapBakedCache cache,
        [NotNullWhen(true)] out DecorSolution? solution,
        out string? error)
    {
        solution = null;
        if (cache is null)
        {
            error = "Baked cache is null.";
            return false;
        }
        if (!cache.TryGetBlob(VmapBakedCache.DecorBlob, out byte[]? blob))
        {
            error = $"Baked cache does not contain '{VmapBakedCache.DecorBlob}' blob.";
            return false;
        }
        if (cache.GetBlobVersion(VmapBakedCache.DecorBlob) != FormatVersion)
        {
            error = $"Decor blob version mismatch (found v{cache.GetBlobVersion(VmapBakedCache.DecorBlob)}, expected v{FormatVersion}).";
            return false;
        }
        return TryDecode(blob, out solution, out error);
    }

    /// <summary>Encode <paramref name="solution"/> into deterministic <c>VDEC1</c> binary bytes with trailing SHA-256.</summary>
    public static byte[] Encode(DecorSolution solution)
    {
        ArgumentNullException.ThrowIfNull(solution);

        using var ms = new MemoryStream(capacity: 8192);
        using (var w = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true))
        {
            WriteString(w, solution.ThemeId);
            WriteString(w, solution.VariantId);
            w.Write(solution.Seed);
            WriteString(w, solution.InterpretedMapFingerprint);
            WriteString(w, solution.ThemeContentHash);
            WriteString(w, solution.SolutionFingerprint);

            WriteVariant(w, solution.EffectiveVariant);
            WriteVec3(w, solution.Water.Body);
            w.Write(solution.Water.Clarity);
            WriteString(w, solution.Joinery);

            // Surfaces
            w.Write(solution.Surfaces.Count);
            for (int i = 0; i < solution.Surfaces.Count; i++)
                WriteSurface(w, solution.Surfaces[i]);

            w.Write(solution.FloorPlan?.Width ?? 0);
            if (solution.FloorPlan is { } plan)
            {
                w.Write(plan.Height);
                w.Write(plan.Rgba);
            }

            // Pieces
            w.Write(solution.Pieces.Count);
            for (int i = 0; i < solution.Pieces.Count; i++)
                WritePiece(w, solution.Pieces[i]);

            // Lights
            w.Write(solution.Lights.Count);
            for (int i = 0; i < solution.Lights.Count; i++)
                WriteLight(w, solution.Lights[i]);

            // Orphaned overrides
            w.Write(solution.OrphanedOverrides.Count);
            for (int i = 0; i < solution.OrphanedOverrides.Count; i++)
                WriteOrphanedOverride(w, solution.OrphanedOverrides[i]);

            // Fairness report
            WriteFairness(w, solution.Fairness);

            w.Flush();
        }

        // Repeated mesh attributes and mostly empty atlas channels compress well. Feed the
        // encoder a contiguous span, not millions of individual vertex component writes.
        if (ms.Length > MaxDecodedBytes)
            throw new IOException("Decoration exceeds the 256 MiB decoded cache limit.");
        using var encoded = new MemoryStream();
        encoded.Write(Magic);
        using (var header = new BinaryWriter(encoded, Utf8NoBom, leaveOpen: true))
        {
            header.Write(FormatVersion);
            header.Write(checked((int)ms.Length));
        }
        using (var compressor = new BrotliStream(encoded, CompressionLevel.Fastest, leaveOpen: true))
            compressor.Write(ms.GetBuffer().AsSpan(0, (int)ms.Length));
        if (encoded.Length + Sha256Bytes > MaxDecodedBytes)
            throw new IOException("Decoration exceeds the 256 MiB cache blob limit.");
        encoded.Write(SHA256.HashData(encoded.GetBuffer().AsSpan(0, (int)encoded.Length)));
        return encoded.ToArray();
    }

    /// <summary>Decode a <c>VDEC1</c> binary payload or throw <see cref="InvalidDataException"/> on failure.</summary>
    public static DecorSolution Decode(ReadOnlySpan<byte> bytes)
    {
        if (!TryDecode(bytes, out DecorSolution? solution, out string? error))
            throw new InvalidDataException(error ?? "Failed to decode VDEC1 decor cache payload.");
        return solution;
    }

    /// <summary>Try to decode and integrity-verify a <c>VDEC1</c> binary payload.</summary>
    public static bool TryDecode(
        ReadOnlySpan<byte> bytes,
        [NotNullWhen(true)] out DecorSolution? solution,
        out string? error)
    {
        solution = null;
        int headerSize = Magic.Length + 2 * sizeof(int);
        if (bytes.Length < headerSize + Sha256Bytes)
        {
            error = "VDEC1 payload truncated.";
            return false;
        }
        if (!bytes[..Magic.Length].SequenceEqual(Magic))
        {
            error = "Invalid VDEC1 magic header.";
            return false;
        }

        int payloadLen = bytes.Length - Sha256Bytes;
        byte[] expectedHash = SHA256.HashData(bytes[..payloadLen]);
        if (!bytes.Slice(payloadLen, Sha256Bytes).SequenceEqual(expectedHash))
        {
            error = "VDEC1 payload checksum mismatch.";
            return false;
        }

        try
        {
            int version = BinaryPrimitives.ReadInt32LittleEndian(bytes[Magic.Length..]);
            if (version != FormatVersion)
            {
                error = $"Unsupported VDEC1 version {version} (expected {FormatVersion}).";
                return false;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes[(Magic.Length + sizeof(int))..]);
            if (length <= 0 || length > MaxDecodedBytes)
            {
                error = "Invalid VDEC1 uncompressed size.";
                return false;
            }
            var data = GC.AllocateUninitializedArray<byte>(length);
            using var decoder = new BrotliDecoder();
            var compressed = bytes[headerSize..payloadLen];
            if (decoder.Decompress(compressed, data, out int read, out int written) != System.Buffers.OperationStatus.Done
                || read != compressed.Length || written != length)
            {
                error = "Corrupt VDEC1 compressed data.";
                return false;
            }
            using var ms = new MemoryStream(data, writable: false);
            using var r = new BinaryReader(ms, Utf8NoBom, leaveOpen: false);
            if (!TryReadString(r, out string themeId)
                || !TryReadString(r, out string variantId))
            {
                error = "Corrupt VDEC1 header strings.";
                return false;
            }
            int seed = r.ReadInt32();
            if (!TryReadString(r, out string mapFp)
                || !TryReadString(r, out string themeHash)
                || !TryReadString(r, out string storedSolutionFp))
            {
                error = "Corrupt VDEC1 fingerprint strings.";
                return false;
            }

            if (!TryReadVariant(r, out DecorVariantSpec? effectiveVariant))
            {
                error = "Corrupt VDEC1 variant section.";
                return false;
            }
            var water = new DecorWaterSpec { Body = ReadVec3(r), Clarity = r.ReadSingle() };
            if (!TryReadString(r, out string joinery))
            {
                error = "Corrupt VDEC1 workshop.";
                return false;
            }

            int surfaceCount = r.ReadInt32();
            if (surfaceCount < 0 || surfaceCount > MaxCollectionCount)
            {
                error = $"Invalid VDEC1 surface count {surfaceCount}.";
                return false;
            }
            var surfaces = new List<DecorSolvedSurface>(Math.Min(surfaceCount, 256));
            for (int i = 0; i < surfaceCount; i++)
            {
                if (!TryReadSurface(r, out DecorSolvedSurface? s))
                {
                    error = $"Corrupt VDEC1 surface entry {i}.";
                    return false;
                }
                surfaces.Add(s!);
            }

            DecorFloorPlan? floorPlan = null;
            int planWidth = r.ReadInt32();
            if (planWidth != 0)
            {
                int planHeight = r.ReadInt32();
                if (planWidth is < 0 or > DecorFloorPlan.MaxSize || planHeight is <= 0 or > DecorFloorPlan.MaxSize)
                {
                    error = $"Invalid VDEC1 floor plan size {planWidth} x {planHeight}.";
                    return false;
                }
                byte[] texels = r.ReadBytes(planWidth * planHeight * 4);
                if (texels.Length != planWidth * planHeight * 4)
                {
                    error = "Truncated VDEC1 floor plan.";
                    return false;
                }
                floorPlan = new(planWidth, planHeight, texels);
            }

            int pieceCount = r.ReadInt32();
            if (pieceCount < 0 || pieceCount > MaxCollectionCount)
            {
                error = $"Invalid VDEC1 piece count {pieceCount}.";
                return false;
            }
            var pieces = new List<DecorSolvedPiece>(Math.Min(pieceCount, 256));
            for (int i = 0; i < pieceCount; i++)
            {
                if (!TryReadPiece(r, out DecorSolvedPiece? p))
                {
                    error = $"Corrupt VDEC1 piece entry {i}.";
                    return false;
                }
                pieces.Add(p!);
            }

            int lightCount = r.ReadInt32();
            if (lightCount < 0 || lightCount > MaxCollectionCount)
            {
                error = $"Invalid VDEC1 light count {lightCount}.";
                return false;
            }
            var lights = new List<DecorSolvedLight>(Math.Min(lightCount, 64));
            for (int i = 0; i < lightCount; i++)
            {
                if (!TryReadLight(r, out DecorSolvedLight? l))
                {
                    error = $"Corrupt VDEC1 light entry {i}.";
                    return false;
                }
                lights.Add(l!);
            }

            int orphanCount = r.ReadInt32();
            if (orphanCount < 0 || orphanCount > MaxCollectionCount)
            {
                error = $"Invalid VDEC1 orphaned override count {orphanCount}.";
                return false;
            }
            var orphans = new List<DecorOrphanedOverride>(Math.Min(orphanCount, 32));
            for (int i = 0; i < orphanCount; i++)
            {
                if (!TryReadOrphanedOverride(r, out DecorOrphanedOverride? ov))
                {
                    error = $"Corrupt VDEC1 orphaned override entry {i}.";
                    return false;
                }
                orphans.Add(ov!);
            }

            if (!TryReadFairness(r, out DecorFairnessReport? fairness))
            {
                error = "Corrupt VDEC1 fairness report.";
                return false;
            }

            if (ms.Position != ms.Length)
            {
                error = "Unexpected trailing bytes in VDEC1 payload.";
                return false;
            }

            string recomputedFp = DecorSolution.ComputeSolutionFingerprint(
                themeId,
                variantId,
                seed,
                mapFp,
                themeHash,
                effectiveVariant!,
                surfaces,
                pieces,
                lights,
                orphans,
                fairness!,
                floorPlan);

            if (!string.IsNullOrEmpty(storedSolutionFp)
                && !string.Equals(storedSolutionFp, recomputedFp, StringComparison.Ordinal))
            {
                error = "Decoded VDEC1 solution fingerprint mismatch.";
                return false;
            }

            solution = new DecorSolution
            {
                ThemeId = themeId,
                VariantId = variantId,
                Seed = seed,
                InterpretedMapFingerprint = mapFp,
                ThemeContentHash = themeHash,
                Surfaces = surfaces,
                Pieces = pieces,
                Lights = lights,
                OrphanedOverrides = orphans,
                Fairness = fairness!,
                EffectiveVariant = effectiveVariant!,
                Water = water,
                Joinery = joinery,
                SolutionFingerprint = recomputedFp,
                FloorPlan = floorPlan,
            };
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException)
        {
            solution = null;
            error = $"Corrupt VDEC1 stream ({ex.Message}).";
            return false;
        }
    }

    // =============================================================================================
    //  Section Writers
    // =============================================================================================

    private static void WriteVariant(BinaryWriter w, DecorVariantSpec v)
    {
        WriteString(w, v.Id);
        WriteString(w, v.DisplayName);
        WriteGrade(w, v.GlobalGrade);
        WriteFloat(w, v.DirtBias);
        WriteFloat(w, v.WearBias);
        WriteFloat(w, v.GreeneryBias);
        WriteFloat(w, v.LightWarmth);
        WriteFloat(w, v.Brightness);
        WriteVec3(w, v.SunColor);
        WriteVec3(w, v.SunDirection);
        WriteVec3(w, v.AmbientColor);
        WriteVec3(w, v.FogColor);
        WriteFloat(w, v.FogDensity);
        WriteString(w, v.SkyId);
    }

    private static void WriteSurface(BinaryWriter w, DecorSolvedSurface s)
    {
        w.Write(s.SurfaceRunId);
        WriteString(w, s.TargetKey);
        w.Write(s.RoomId);
        w.Write(s.BrushId);
        w.Write(s.FaceIndex);
        w.Write(s.SourceFaces.Count);
        for (int i = 0; i < s.SourceFaces.Count; i++)
        {
            w.Write(s.SourceFaces[i].BrushId);
            w.Write(s.SourceFaces[i].FaceIndex);
        }
        w.Write((int)s.SurfaceRole);
        w.Write(s.PreservedCustomTexture);
        WriteString(w, s.OriginalMaterial);

        WriteRoleMaterial(w, s.ResolvedMaterial);
        WriteGrade(w, s.EffectiveGrade);
        WriteString(w, s.Finish.Profile ?? string.Empty);
        WriteString(w, s.Finish.Texture ?? string.Empty);
        WriteVec3(w, s.Finish.Accent);
        WriteFloat(w, s.Finish.Pitch);
        WriteFloat(w, s.Finish.Detail);
        w.Write((byte)s.Finish.Material);
        WriteString(w, s.Finish.Palette ?? string.Empty);
        WriteVec3(w, s.Finish.Levels);
        WriteFloat(w, s.Finish.Wear);
        w.Write(s.Finish.PipeAxis);
        WriteVec3(w, s.Finish.Wall);
        WriteVec3(w, s.Finish.Apron);
        WriteVec3(w, s.Finish.Edge);
        WriteFloat(w, s.Finish.Rail);
        w.Write((byte)s.Finish.District);
        w.Write((byte)s.Finish.Paving);
        WriteVec3(w, s.Finish.Floor);
        WriteVec3(w, s.Finish.Tile);
        WriteVec3(w, s.Finish.Inlay);
        w.Write(s.Finish.Broad);
        WriteVec2(w, s.Finish.Lay);
        w.Write(s.Plan.Valid);
        if (s.Plan.Valid)
        {
            WriteVec3(w, new(s.Plan.Origin, s.Plan.Angle));
            WriteVec3(w, new(s.Plan.Centre, 0));
        }

        w.Write(s.MaskRes);
        int maskLen = s.BlendMaskRgba?.Length ?? 0;
        w.Write(maskLen);
        if (maskLen > 0)
            w.Write(s.BlendMaskRgba!);
        w.Write(s.LightingRgba?.Length ?? 0);
        if (s.LightingRgba is { } lighting) w.Write(lighting);
        WriteVec3(w, s.MaskProjection.AxisU);
        WriteVec3(w, s.MaskProjection.AxisV);
        w.Write(s.MaskProjection.OffsetU);
        w.Write(s.MaskProjection.OffsetV);
    }

    private static void WriteRoleMaterial(BinaryWriter w, DecorRoleMaterialSpec m)
    {
        w.Write((int)m.Role);
        WriteString(w, m.BaseTexture);
        WriteGrade(w, m.BaseGrade);
        WriteFloat(w, m.TexScale);
        w.Write(m.OverlayLayers.Count);
        for (int i = 0; i < m.OverlayLayers.Count; i++)
        {
            DecorMaterialLayerSpec l = m.OverlayLayers[i];
            WriteString(w, l.Texture);
            w.Write((int)l.Channel);
            w.Write((int)l.BlendMode);
            WriteFloat(w, l.Strength);
            WriteFloat(w, l.Contrast);
            WriteFloat(w, l.Scale);
            WriteFloat(w, l.HeightMin);
            WriteFloat(w, l.HeightMax);
            WriteGrade(w, l.Grade);
        }
    }

    private static void WritePiece(BinaryWriter w, DecorSolvedPiece p)
    {
        WriteString(w, p.PieceId);
        WriteString(w, p.AnchorKey);
        w.Write(p.RoomId);
        w.Write((byte)p.District);
        WriteString(w, p.RuleId);
        w.Write((int)p.LayerKind);
        w.Write((int)p.TargetClass);
        WriteString(w, p.ProfileOrModuleId);
        w.Write((int)p.MaterialRole);
        WriteVec3(w, p.AnchorPos);
        WriteVec3(w, p.AnchorNormal);
        WriteVec3(w, p.BoundsMin);
        WriteVec3(w, p.BoundsMax);

        byte flags = 0;
        if (p.IsSoft) flags |= 1 << 0;
        if (p.IsGlass) flags |= 1 << 1;
        if (p.IsPinned) flags |= 1 << 2;
        if (p.IsUserSwapped) flags |= 1 << 3;
        if (p.EmitsLight) flags |= 1 << 4;
        if (p.PortalReveal.Z > 0) flags |= 1 << 5;
        w.Write(flags);
        if (p.PortalReveal.Z > 0) WriteVec3(w, p.PortalReveal);

        WriteVec3(w, p.LightPos);
        WriteVec3(w, p.LightColor);
        WriteFloat(w, p.LightIntensity);
        WriteFloat(w, p.LightRadius);
        WriteString(w, p.PlainReason);

        WriteMesh(w, p.Mesh);
    }

    private static void WriteMesh(BinaryWriter w, DecorMeshData m)
    {
        WriteString(w, m.MaterialName);
        WriteGrade(w, m.ColorGrade);
        w.Write(m.IsSoft);
        w.Write(m.IsGlass);
        WriteVec3(w, m.BoundsMin);
        WriteVec3(w, m.BoundsMax);

        w.Write(m.Vertices.Count);
        for (int i = 0; i < m.Vertices.Count; i++)
        {
            WriteVec3(w, m.Vertices[i]);
            WriteVec3(w, m.Normals[i]);
            WriteVec2(w, m.Uvs[i]);
            WriteVec4(w, m.Colors[i]);
        }

        w.Write(m.Indices.Count);
        for (int i = 0; i < m.Indices.Count; i++)
            w.Write(m.Indices[i]);
    }

    private static void WriteLight(BinaryWriter w, DecorSolvedLight l)
    {
        WriteString(w, l.LightId);
        WriteString(w, l.SourcePieceId);
        w.Write(l.RoomId);
        w.Write((int)l.SourceKind);
        WriteVec3(w, l.Position);
        WriteVec3(w, l.Direction);
        WriteVec3(w, l.Color);
        WriteFloat(w, l.Intensity);
        WriteFloat(w, l.Radius);
        w.Write(l.IsStainedGlass);
        WriteString(w, l.PlainReason);
    }

    private static void WriteOrphanedOverride(BinaryWriter w, DecorOrphanedOverride o)
    {
        WriteString(w, o.PieceId);
        WriteString(w, o.Reason);
        DecorPieceOverride ov = o.Override;
        WriteString(w, ov.PieceId);
        w.Write(ov.Pinned);
        w.Write(ov.Removed);
        WriteString(w, ov.SwapModuleOrPropId);
        WriteVec3(w, ov.NudgeOffset);
        WriteFloat(w, ov.YawOffsetDeg);
        w.Write(ov.LightIntensityOverride.HasValue);
        if (ov.LightIntensityOverride.HasValue)
            WriteFloat(w, ov.LightIntensityOverride.Value);
        w.Write(ov.MovedTo.HasValue);
        WriteVec3(w, ov.MovedTo ?? default);
        WriteVec3(w, ov.MovedNormal);
        WriteFloat(w, ov.Scale);
    }

    private static void WriteFairness(BinaryWriter w, DecorFairnessReport f)
    {
        w.Write(f.Passed);
        w.Write(f.RemediatedCount);
        w.Write(f.DroppedCount);
        WriteString(w, f.SummaryBadge);
        w.Write(f.Findings.Count);
        for (int i = 0; i < f.Findings.Count; i++)
        {
            DecorFairnessFinding item = f.Findings[i];
            w.Write((int)item.Rule);
            w.Write((int)item.Action);
            WriteString(w, item.PieceId);
            w.Write(item.RoomId);
            WriteVec3(w, item.WorldPos);
            WriteString(w, item.Message);
        }
    }

    // =============================================================================================
    //  Section Readers
    // =============================================================================================

    private static bool TryReadVariant(BinaryReader r, [NotNullWhen(true)] out DecorVariantSpec? variant)
    {
        variant = null;
        if (!TryReadString(r, out string id) || !TryReadString(r, out string displayName))
            return false;
        DecorColorGrade grade = ReadGrade(r);
        float dirt = ReadFloat(r);
        float wear = ReadFloat(r);
        float green = ReadFloat(r);
        float warmth = ReadFloat(r);
        float bright = ReadFloat(r);
        Vector3 sunColor = ReadVec3(r);
        Vector3 sunDir = ReadVec3(r);
        Vector3 ambient = ReadVec3(r);
        Vector3 fogColor = ReadVec3(r);
        float fogDensity = ReadFloat(r);
        if (!TryReadString(r, out string skyId))
            return false;

        variant = new DecorVariantSpec
        {
            Id = id,
            DisplayName = displayName,
            GlobalGrade = grade,
            DirtBias = dirt,
            WearBias = wear,
            GreeneryBias = green,
            LightWarmth = warmth,
            Brightness = bright,
            SunColor = sunColor,
            SunDirection = sunDir,
            AmbientColor = ambient,
            FogColor = fogColor,
            FogDensity = fogDensity,
            SkyId = skyId,
        };
        return true;
    }

    private static bool TryReadSurface(BinaryReader r, [NotNullWhen(true)] out DecorSolvedSurface? surface)
    {
        surface = null;
        int runId = r.ReadInt32();
        if (!TryReadString(r, out string targetKey))
            return false;
        int roomId = r.ReadInt32();
        int brushId = r.ReadInt32();
        int faceIndex = r.ReadInt32();
        int srcCount = r.ReadInt32();
        if (srcCount < 0 || srcCount > MaxCollectionCount)
            return false;
        var sourceFaces = new (int BrushId, int FaceIndex)[srcCount];
        for (int i = 0; i < srcCount; i++)
            sourceFaces[i] = (r.ReadInt32(), r.ReadInt32());

        var role = (SurfaceRole)r.ReadInt32();
        bool preserved = r.ReadBoolean();
        if (!TryReadString(r, out string origMat))
            return false;
        if (!TryReadRoleMaterial(r, out DecorRoleMaterialSpec? resolvedMat))
            return false;
        DecorColorGrade effGrade = ReadGrade(r);
        if (!TryReadString(r, out var profile) || !TryReadString(r, out var texture)) return false;
        var finish = new DecorFinish(profile, texture, ReadVec3(r), ReadFloat(r), ReadFloat(r), (DecorMaterialSet)r.ReadByte());
        if (!TryReadString(r, out var palette)) return false;
        finish = finish with { Palette = palette, Levels = ReadVec3(r), Wear = ReadFloat(r), PipeAxis = r.ReadByte(),
            Wall = ReadVec3(r), Apron = ReadVec3(r), Edge = ReadVec3(r), Rail = ReadFloat(r), District = r.ReadByte(),
            Paving = (DecorPaving)r.ReadByte(), Floor = ReadVec3(r), Tile = ReadVec3(r), Inlay = ReadVec3(r), Broad = r.ReadBoolean(), Lay = ReadVec2(r) };
        var plan = default(DecorPlanFrame);
        if (r.ReadBoolean())
        {
            Vector3 a = ReadVec3(r), b = ReadVec3(r);
            if (!float.IsFinite(a.LengthSquared() + b.LengthSquared())) return false;
            plan = new(new(a.X, a.Y), new(b.X, b.Y), a.Z, true);
        }
        if (!Enum.IsDefined(finish.Paving) || !float.IsFinite(finish.Floor.LengthSquared() + finish.Tile.LengthSquared() + finish.Inlay.LengthSquared())) return false;
        if (!float.IsFinite(finish.Wall.LengthSquared() + finish.Apron.LengthSquared() + finish.Edge.LengthSquared() + finish.Rail)) return false;
        if (!float.IsFinite(finish.Lay.LengthSquared())) return false;
        if (finish.PipeAxis > 3) return false;
        if (!(finish.Wear >= 0 && finish.Wear <= 1)) return false;
        if (!float.IsFinite(finish.Levels.LengthSquared())) return false;
        if (!Enum.IsDefined(finish.Material)) throw new InvalidDataException("Unknown decoration material set.");
        int maskRes = r.ReadInt32();
        int maskLen = r.ReadInt32();
        if (maskRes < 0 || maskRes > 256 || maskLen < 0 || maskLen > MaxMaskBytes
            || (maskLen != 0 && maskLen != maskRes * maskRes * 4))
            return false;
        byte[]? mask = null;
        if (maskLen > 0)
        {
            mask = r.ReadBytes(maskLen);
            if (mask.Length != maskLen)
                return false;
        }

        int numSamples = r.ReadInt32();
        if (numSamples < 0 || numSamples > MaxMaskBytes || (numSamples != 0 && numSamples != maskLen))
            return false;
        byte[]? lighting = numSamples > 0 ? r.ReadBytes(numSamples) : null;
        if (lighting != null && lighting.Length != numSamples) return false;
        var projection = new VmapTexProjection(ReadVec3(r), ReadVec3(r), r.ReadSingle(), r.ReadSingle());
        surface = new DecorSolvedSurface
        {
            SurfaceRunId = runId,
            TargetKey = targetKey,
            RoomId = roomId,
            BrushId = brushId,
            FaceIndex = faceIndex,
            SourceFaces = sourceFaces,
            SurfaceRole = role,
            ResolvedMaterial = resolvedMat!,
            EffectiveGrade = effGrade,
            Finish = finish,
            BlendMaskRgba = mask,
            LightingRgba = lighting,
            MaskProjection = projection,
            MaskRes = maskRes,
            PreservedCustomTexture = preserved,
            OriginalMaterial = origMat,
            Plan = plan,
        };
        return true;
    }

    private static bool TryReadRoleMaterial(BinaryReader r, [NotNullWhen(true)] out DecorRoleMaterialSpec? mat)
    {
        mat = null;
        var role = (SurfaceRole)r.ReadInt32();
        if (!TryReadString(r, out string baseTex))
            return false;
        DecorColorGrade baseGrade = ReadGrade(r);
        float texScale = ReadFloat(r);
        int layerCount = r.ReadInt32();
        if (layerCount < 0 || layerCount > 32)
            return false;
        var layers = new DecorMaterialLayerSpec[layerCount];
        for (int i = 0; i < layerCount; i++)
        {
            if (!TryReadString(r, out string tex))
                return false;
            var channel = (WeatheringChannel)r.ReadInt32();
            var blend = (VmapBlend)r.ReadInt32();
            float strength = ReadFloat(r);
            float contrast = ReadFloat(r);
            float scale = ReadFloat(r);
            float hMin = ReadFloat(r);
            float hMax = ReadFloat(r);
            DecorColorGrade grade = ReadGrade(r);
            layers[i] = new DecorMaterialLayerSpec
            {
                Texture = tex,
                Channel = channel,
                BlendMode = blend,
                Strength = strength,
                Contrast = contrast,
                Scale = scale,
                HeightMin = hMin,
                HeightMax = hMax,
                Grade = grade,
            };
        }

        mat = new DecorRoleMaterialSpec
        {
            Role = role,
            BaseTexture = baseTex,
            BaseGrade = baseGrade,
            TexScale = texScale,
            OverlayLayers = layers,
        };
        return true;
    }

    private static bool TryReadPiece(BinaryReader r, [NotNullWhen(true)] out DecorSolvedPiece? piece)
    {
        piece = null;
        if (!TryReadString(r, out string pieceId) || !TryReadString(r, out string anchorKey))
            return false;
        int roomId = r.ReadInt32();
        int district = r.ReadByte();
        if (!TryReadString(r, out string ruleId))
            return false;
        var layerKind = (DecorKitRuleKind)r.ReadInt32();
        var targetClass = (DecorTargetClass)r.ReadInt32();
        if (!TryReadString(r, out string profileId))
            return false;
        var materialRole = (SurfaceRole)r.ReadInt32();
        Vector3 anchorPos = ReadVec3(r);
        Vector3 anchorNormal = ReadVec3(r);
        Vector3 boundsMin = ReadVec3(r);
        Vector3 boundsMax = ReadVec3(r);
        byte flags = r.ReadByte();
        Vector3 reveal = default;
        if ((flags & (1 << 5)) != 0)
        {
            reveal = ReadVec3(r);
            if (targetClass != DecorTargetClass.Doorway || !(reveal.X is >= 32 and <= 160 &&
                reveal.Y is > 0 and <= 256 && reveal.Z is >= 8 and <= 20)) return false;
        }
        Vector3 lightPos = ReadVec3(r);
        Vector3 lightColor = ReadVec3(r);
        float lightIntensity = ReadFloat(r);
        float lightRadius = ReadFloat(r);
        if (!TryReadString(r, out string plainReason))
            return false;
        if (!TryReadMesh(r, out DecorMeshData? mesh))
            return false;

        piece = new DecorSolvedPiece
        {
            PieceId = pieceId,
            AnchorKey = anchorKey,
            RoomId = roomId,
            District = district,
            RuleId = ruleId,
            LayerKind = layerKind,
            TargetClass = targetClass,
            ProfileOrModuleId = profileId,
            MaterialRole = materialRole,
            Mesh = mesh!,
            AnchorPos = anchorPos,
            AnchorNormal = anchorNormal,
            BoundsMin = boundsMin,
            BoundsMax = boundsMax,
            IsSoft = (flags & (1 << 0)) != 0,
            IsGlass = (flags & (1 << 1)) != 0,
            IsPinned = (flags & (1 << 2)) != 0,
            IsUserSwapped = (flags & (1 << 3)) != 0,
            EmitsLight = (flags & (1 << 4)) != 0,
            LightPos = lightPos,
            LightColor = lightColor,
            LightIntensity = lightIntensity,
            LightRadius = lightRadius,
            PortalReveal = reveal,
            PlainReason = plainReason,
        };
        return true;
    }

    private static bool TryReadMesh(BinaryReader r, [NotNullWhen(true)] out DecorMeshData? mesh)
    {
        mesh = null;
        if (!TryReadString(r, out string matName))
            return false;
        DecorColorGrade grade = ReadGrade(r);
        bool isSoft = r.ReadBoolean();
        bool isGlass = r.ReadBoolean();
        Vector3 bMin = ReadVec3(r);
        Vector3 bMax = ReadVec3(r);

        int vCount = r.ReadInt32();
        if (vCount < 0 || vCount > MaxVerticesPerPiece)
            return false;

        var m = new DecorMeshData
        {
            MaterialName = matName,
            ColorGrade = grade,
            IsSoft = isSoft,
            IsGlass = isGlass,
            BoundsMin = bMin,
            BoundsMax = bMax,
        };
        m.Vertices.Capacity = vCount;
        m.Normals.Capacity = vCount;
        m.Uvs.Capacity = vCount;
        m.Colors.Capacity = vCount;
        for (int i = 0; i < vCount; i++)
        {
            m.Vertices.Add(ReadVec3(r));
            m.Normals.Add(ReadVec3(r));
            m.Uvs.Add(ReadVec2(r));
            m.Colors.Add(ReadVec4(r));
        }

        int iCount = r.ReadInt32();
        if (iCount < 0 || iCount > MaxIndicesPerPiece || iCount % 3 != 0)
            return false;
        m.Indices.Capacity = iCount;
        for (int i = 0; i < iCount; i++)
            m.Indices.Add(r.ReadInt32());

        mesh = m;
        return true;
    }

    private static bool TryReadLight(BinaryReader r, [NotNullWhen(true)] out DecorSolvedLight? light)
    {
        light = null;
        if (!TryReadString(r, out string lightId) || !TryReadString(r, out string sourcePieceId))
            return false;
        int roomId = r.ReadInt32();
        var sourceKind = (DecorLightSourceKind)r.ReadInt32();
        Vector3 pos = ReadVec3(r);
        Vector3 dir = ReadVec3(r);
        Vector3 col = ReadVec3(r);
        float intensity = ReadFloat(r);
        float radius = ReadFloat(r);
        bool isGlass = r.ReadBoolean();
        if (!TryReadString(r, out string reason))
            return false;

        light = new DecorSolvedLight
        {
            LightId = lightId,
            SourcePieceId = sourcePieceId,
            RoomId = roomId,
            SourceKind = sourceKind,
            Position = pos,
            Direction = dir,
            Color = col,
            Intensity = intensity,
            Radius = radius,
            IsStainedGlass = isGlass,
            PlainReason = reason,
        };
        return true;
    }

    private static bool TryReadOrphanedOverride(BinaryReader r, [NotNullWhen(true)] out DecorOrphanedOverride? orphan)
    {
        orphan = null;
        if (!TryReadString(r, out string pieceId)
            || !TryReadString(r, out string reason)
            || !TryReadString(r, out string ovPieceId))
            return false;

        bool pinned = r.ReadBoolean();
        bool removed = r.ReadBoolean();
        if (!TryReadString(r, out string swapId))
            return false;
        Vector3 nudge = ReadVec3(r);
        float yaw = ReadFloat(r);
        bool hasLight = r.ReadBoolean();
        float? lightOv = hasLight ? ReadFloat(r) : null;
        bool moved = r.ReadBoolean();
        Vector3 movedTo = ReadVec3(r);
        Vector3 movedNormal = ReadVec3(r);
        float scale = ReadFloat(r);

        orphan = new DecorOrphanedOverride
        {
            PieceId = pieceId,
            Reason = reason,
            Override = new DecorPieceOverride
            {
                PieceId = ovPieceId,
                Pinned = pinned,
                Removed = removed,
                SwapModuleOrPropId = swapId,
                NudgeOffset = nudge,
                YawOffsetDeg = yaw,
                LightIntensityOverride = lightOv,
                MovedTo = moved ? movedTo : null,
                MovedNormal = movedNormal,
                Scale = scale,
            },
        };
        return true;
    }

    private static bool TryReadFairness(BinaryReader r, [NotNullWhen(true)] out DecorFairnessReport? fairness)
    {
        fairness = null;
        bool passed = r.ReadBoolean();
        int remediated = r.ReadInt32();
        int dropped = r.ReadInt32();
        if (!TryReadString(r, out string badge))
            return false;
        int count = r.ReadInt32();
        if (count < 0 || count > MaxCollectionCount)
            return false;

        var findings = new DecorFairnessFinding[count];
        for (int i = 0; i < count; i++)
        {
            var rule = (DecorFairnessRuleKind)r.ReadInt32();
            var action = (DecorFairnessAction)r.ReadInt32();
            if (!TryReadString(r, out string pieceId))
                return false;
            int roomId = r.ReadInt32();
            Vector3 wp = ReadVec3(r);
            if (!TryReadString(r, out string msg))
                return false;
            findings[i] = new DecorFairnessFinding(rule, action, pieceId, roomId, wp, msg);
        }

        fairness = new DecorFairnessReport
        {
            Passed = passed,
            RemediatedCount = remediated,
            DroppedCount = dropped,
            Findings = findings,
            SummaryBadge = badge,
        };
        return true;
    }

    // =============================================================================================
    //  Primitive Helpers
    // =============================================================================================

    private static void WriteFloat(BinaryWriter w, float v)
    {
        if (v == 0f)
            v = 0f;
        w.Write(BitConverter.SingleToInt32Bits(v));
    }

    private static float ReadFloat(BinaryReader r) => BitConverter.Int32BitsToSingle(r.ReadInt32());

    private static void WriteVec2(BinaryWriter w, Vector2 v) { WriteFloat(w, v.X); WriteFloat(w, v.Y); }
    private static Vector2 ReadVec2(BinaryReader r) => new(ReadFloat(r), ReadFloat(r));

    private static void WriteVec3(BinaryWriter w, Vector3 v) { WriteFloat(w, v.X); WriteFloat(w, v.Y); WriteFloat(w, v.Z); }
    private static Vector3 ReadVec3(BinaryReader r) => new(ReadFloat(r), ReadFloat(r), ReadFloat(r));

    private static void WriteVec4(BinaryWriter w, Vector4 v) { WriteFloat(w, v.X); WriteFloat(w, v.Y); WriteFloat(w, v.Z); WriteFloat(w, v.W); }
    private static Vector4 ReadVec4(BinaryReader r) => new(ReadFloat(r), ReadFloat(r), ReadFloat(r), ReadFloat(r));

    private static void WriteGrade(BinaryWriter w, DecorColorGrade g)
    {
        WriteVec3(w, g.TintRgb);
        WriteFloat(w, g.HueShiftDeg);
        WriteFloat(w, g.Saturation);
        WriteFloat(w, g.Contrast);
        WriteFloat(w, g.Brightness);
    }

    private static DecorColorGrade ReadGrade(BinaryReader r)
        => new(ReadVec3(r), ReadFloat(r), ReadFloat(r), ReadFloat(r), ReadFloat(r));

    private static void WriteString(BinaryWriter w, string? value)
    {
        byte[] bytes = Utf8NoBom.GetBytes(value ?? string.Empty);
        w.Write(bytes.Length);
        if (bytes.Length > 0)
            w.Write(bytes);
    }

    private static bool TryReadString(BinaryReader r, out string value)
    {
        int len = r.ReadInt32();
        if (len < 0 || len > MaxStringBytes)
        {
            value = string.Empty;
            return false;
        }
        if (len == 0)
        {
            value = string.Empty;
            return true;
        }
        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len)
        {
            value = string.Empty;
            return false;
        }
        value = Utf8NoBom.GetString(bytes);
        return true;
    }
}
