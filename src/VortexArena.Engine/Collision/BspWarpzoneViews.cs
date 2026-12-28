using System.Globalization;
using System.Security.Cryptography;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;

namespace VortexArena.Engine.Collision;

/// <summary>What the warpzone views need to know about a map, whichever format it is mounted from.</summary>
/// <param name="Entities">The entities the game spawns.</param>
/// <param name="EmbeddedEntities">The entities the map was built with, when a side file replaces them.</param>
/// <param name="Bounds">Bounds of each inline model, by its number N in <c>"*N"</c>.</param>
public sealed record WarpzoneMap(
    IReadOnlyList<IReadOnlyDictionary<string, string>> Entities,
    IReadOnlyList<IReadOnlyDictionary<string, string>> EmbeddedEntities,
    IReadOnlyDictionary<int, (Vector3 Mins, Vector3 Maxs)> Bounds)
{
    public static WarpzoneMap From(BspData bsp)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        return new WarpzoneMap(bsp.Entities, bsp.EmbeddedEntities ?? bsp.Entities,
            Enumerable.Range(0, bsp.Models.Length).ToDictionary(i => i, i => (bsp.Models[i].Mins, bsp.Models[i].Maxs)));
    }

    /// <summary>Call after the collision build, which names the inline models of entities that had none.</summary>
    public static WarpzoneMap From(VmapDocument doc, IEnumerable<BspCollisionBuilder.Submodel> submodels)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(submodels);
        IReadOnlyDictionary<string, string>[] entities = doc.Entities.Select(e => e.Fields).ToArray();
        var bounds = new Dictionary<int, (Vector3, Vector3)>();
        foreach (BspCollisionBuilder.Submodel submodel in submodels)
            if (BspWarpzoneViews.TryInlineModel(submodel.Name, out int index))
                bounds[index] = (submodel.Mins, submodel.Maxs);
        return new WarpzoneMap(entities, entities, bounds);
    }

    public bool HasWarpzones => Entities.Any(entity => entity.TryGetValue("classname", out string? name)
        && name == "trigger_warpzone");
}

/// <summary>View data derivable from mounted map entities, without spawning gameplay entities.</summary>
public static class BspWarpzoneViews
{
    public static Dictionary<int, WarpzoneCamera.Pose> StaticCameras(
        BspData bsp, MapEntityFilter.GametypeContext gametype) => StaticCameras(WarpzoneMap.From(bsp), gametype);

    /// <param name="gametype">The mode whose entities spawn; null keeps those of every mode.</param>
    public static Dictionary<int, WarpzoneCamera.Pose> StaticCameras(
        WarpzoneMap map, MapEntityFilter.GametypeContext? gametype)
    {
        ArgumentNullException.ThrowIfNull(map);
        var entities = map.EmbeddedEntities
            .Where(entity => gametype is not { } mode || MapEntityFilter.ShouldKeepEntity(entity, mode)).ToArray();
        var targets = entities.ToLookup(entity => Field(entity, "targetname"), StringComparer.Ordinal);
        var cameras = new Dictionary<int, WarpzoneCamera.Pose>();
        foreach (var entity in entities)
        {
            if (Field(entity, "classname") is not ("func_camera" or "func_warpzone_camera")
                || !TryInlineModel(Field(entity, "model"), out int model) || !map.Bounds.ContainsKey(model)
                || IsMoving(entity) || Field(entity, "target") is not { Length: > 0 } name)
                continue;

            var candidates = targets[name].ToArray();
            if (candidates.Length != 1 || Field(candidates[0], "classname") is not ("target_position" or "info_notnull"))
                continue;

            Vector3 origin = Vector(candidates[0], "origin");
            Vector3 angles = Angles(candidates[0]);
            if (IsFinite(origin) && IsFinite(angles))
                cameras[model] = new WarpzoneCamera.Pose(origin, angles);
        }
        return cameras;
    }

    public static WarpzoneManager StaticZones(BspData bsp, MapEntityFilter.GametypeContext gametype,
        ISurfaceService surfaces) => StaticZones(WarpzoneMap.From(bsp), gametype, surfaces);

    /// <param name="gametype">The mode whose entities spawn; null keeps those of every mode.</param>
    public static WarpzoneManager StaticZones(WarpzoneMap map, MapEntityFilter.GametypeContext? gametype,
        ISurfaceService surfaces)
    {
        ArgumentNullException.ThrowIfNull(map);
        var manager = new WarpzoneManager();
        var entities = map.Entities
            .Where(entity => gametype is not { } mode || MapEntityFilter.ShouldKeepEntity(entity, mode)).ToArray();
        var zones = entities.Where(entity => Field(entity, "classname") == "trigger_warpzone").ToArray();
        var zonesByName = zones.ToLookup(entity => Field(entity, "targetname"), StringComparer.Ordinal);
        var zonesByTarget = zones.ToLookup(entity => Field(entity, "target"), StringComparer.Ordinal);
        var targetsByName = entities.ToLookup(entity => Field(entity, "targetname"), StringComparer.Ordinal);
        var positions = entities.Where(entity => Field(entity, "classname")
            is "trigger_warpzone_position" or "misc_warpzone_position")
            .ToLookup(entity => Field(entity, "target"), StringComparer.Ordinal);

        foreach (var entity in zones)
        {
            string name = Field(entity, "targetname");
            string target = Field(entity, "target");
            // A named zone can be the destination of a one-sided link, as on Stormkeep.
            var partners = target.Length > 0 ? zonesByName[target] : zonesByTarget[name];
            if ((name.Length == 0 && target.Length == 0) || name == target || IsMoving(entity)
                || (name.Length > 0 && zonesByName[name].Count() != 1) || partners.Count() != 1
                || IsMoving(partners.First())
                || !TryInlineModel(Field(entity, "model"), out int model)
                || !map.Bounds.TryGetValue(model, out var bounds))
                continue;

            Entity brush = ReadEntity(entity);
            brush.Mins = Vector(entity, "mins");
            brush.Maxs = Vector(entity, "maxs");
            if (brush.Mins == Vector3.Zero && brush.Maxs == Vector3.Zero)
                (brush.Mins, brush.Maxs) = (bounds.Mins, bounds.Maxs);
            float scale = Number(Field(entity, "scale"));
            if (scale == 0f)
                scale = Number(Field(entity, "modelscale"));
            if (scale != 0f && float.IsFinite(scale))
            {
                brush.Mins *= scale;
                brush.Maxs *= scale;
            }

            brush.AbsMin = brush.Origin + brush.Mins;
            brush.AbsMax = brush.Origin + brush.Maxs;

            string explicitTarget = Field(entity, "killtarget");
            var aim = (explicitTarget.Length > 0 ? targetsByName[explicitTarget].FirstOrDefault() : null)
                ?? positions[name].FirstOrDefault();
            var (origin, angles, valid) = manager.DerivePlaneFromBrush(brush, aim is null ? null : ReadEntity(aim), surfaces);
            if (valid && IsFinite(origin) && IsFinite(angles))
                manager.Add(new Warpzone { InOrigin = origin, InAngles = angles, Trigger = brush, TargetName = name, Target = target });
        }
        manager.Link();
        return manager;
    }

    /// <summary>Fingerprint the inputs to movement prediction on both peers. Moving and map-relinked
    /// zones use the authoritative WarpzoneState control message instead.</summary>
    public static string PredictionKey(BspData? bsp, WarpzoneManager manager) => PredictionKey(bsp?.Entities, manager);

    public static string PredictionKey(IEnumerable<IReadOnlyDictionary<string, string>>? entities, WarpzoneManager manager)
    {
        if (entities is null || entities.Any(entity => Field(entity, "classname")
            is "trigger_warpzone_reconnect" or "target_warpzone_reconnect"))
            return "";

        var zones = manager.Zones.Where(zone => zone.Owner is null)
            .OrderBy(zone => zone.Trigger?.Model, StringComparer.Ordinal).ToArray();
        if (zones.Length == 0)
            return "";

        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (Warpzone zone in zones)
        {
            if (zone.Moving || !zone.Linked || zone.Trigger is not { IsFreed: false } brush
                || zone.Partner?.Trigger is not { } destination || !TryInlineModel(brush.Model, out _))
                return "";

            writer.Write(brush.Model);
            writer.Write(destination.Model);
            Write(brush.AbsMin);
            Write(brush.AbsMax);
            Write(zone.InOrigin);
            Write(zone.InAngles);
            Write(zone.OutOrigin);
            Write(zone.OutAngles);
        }
        return Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));

        void Write(Vector3 vector)
        {
            writer.Write(vector.X == 0f ? 0f : vector.X);
            writer.Write(vector.Y == 0f ? 0f : vector.Y);
            writer.Write(vector.Z == 0f ? 0f : vector.Z);
        }
    }

    public static bool EnablePrediction(BspData bsp, WarpzoneManager manager, string serverKey)
        => EnablePrediction(bsp.Entities, manager, serverKey);

    public static bool EnablePrediction(IEnumerable<IReadOnlyDictionary<string, string>> entities,
        WarpzoneManager manager, string serverKey)
    {
        if (serverKey.Length == 0 || PredictionKey(entities, manager) != serverKey)
            return false;
        foreach (Warpzone zone in manager.Zones)
            zone.Trigger!.Solid = Solid.Trigger;
        return true;
    }

    public static bool TryInlineModel(string model, out int index)
    {
        index = 0;
        return model.StartsWith('*')
            && int.TryParse(model.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out index)
            && index > 0;
    }

    private static Entity ReadEntity(IReadOnlyDictionary<string, string> entity) => new()
    {
        Model = Field(entity, "model"), Origin = Vector(entity, "origin"), Angles = Angles(entity),
    };

    private static bool IsMoving(IReadOnlyDictionary<string, string> entity) =>
        int.TryParse(Field(entity, "spawnflags"), out int flags) && (flags & 1) != 0;

    private static string Field(IReadOnlyDictionary<string, string> entity, string key) =>
        entity.TryGetValue(key, out string? field) ? field : "";

    private static Vector3 Angles(IReadOnlyDictionary<string, string> entity)
    {
        Vector3 angles = Vector(entity, "angles");
        return angles == Vector3.Zero ? new Vector3(0f, Number(Field(entity, "angle")), 0f) : angles;
    }

    private static Vector3 Vector(IReadOnlyDictionary<string, string> entity, string key)
    {
        string[] parts = Field(entity, key).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 3 ? Vector3.Zero : new Vector3(Number(parts[0]), Number(parts[1]), Number(parts[2]));
    }

    private static float Number(string value) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float result) ? result : 0f;

    public static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
