using System.Globalization;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Vmap;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Spawns ambient client-side trigger and destination edicts (<c>trigger_teleport</c>,
/// <c>info_teleport_destination</c>, <c>misc_teleporter_dest</c>, <c>target_teleporter</c>,
/// <c>trigger_push</c>, <c>trigger_push_velocity</c>, <c>target_push</c>, <c>target_position</c>,
/// <c>info_notnull</c>) into a pure <c>--connect</c> client's <see cref="EngineServices"/> so
/// <see cref="TriggerTouch.PredictTeleportsAmbient"/> and <see cref="TriggerTouch.PredictJumppadsAmbient"/>
/// predict teleporters and jumppads in lockstep with server authority.
///
/// <para>On a listen server those entities already exist in the shared server world. A pure remote client
/// only mirrors solid brushes via <c>RemoteBrushCollision</c> and never runs <c>GameWorld.SpawnMapEntities</c>,
/// leaving <c>PredictTeleportsAmbient</c> and <c>PredictJumppadsAmbient</c> with zero triggers to hit.</para>
/// </summary>
public static class ClientMapTriggers
{
    /// <summary>True when <paramref name="className"/> participates in client-side teleport/jumppad prediction.</summary>
    public static bool IsPredictedTriggerOrDest(string? className) => className is
        "trigger_teleport" or
        "info_teleport_destination" or
        "misc_teleporter_dest" or
        "target_teleporter" or
        "trigger_push" or
        "trigger_push_velocity" or
        "target_push" or
        "target_position" or
        "info_notnull";

    /// <summary>
    /// Spawn ambient trigger and destination entities from a parsed BSP entity lump into the active
    /// <see cref="Api.Services"/> and run deferred target linking (<see cref="Teleporters.RunDeferredInit"/>
    /// and <see cref="Jumppads.RunDeferredInit"/>). Call after registering inline submodels on the model service.
    /// </summary>
    public static List<Entity> Spawn(
        IReadOnlyList<IReadOnlyDictionary<string, string>> entities,
        MapEntityFilter.GametypeContext gtContext)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var spawned = new List<Entity>();
        if (Api.Services is null)
            return spawned;

        MapMover.ClearIndex();
        Teleporters.ClearPending();
        Jumppads.ClearPending();

        for (int i = 0; i < entities.Count; i++)
        {
            IReadOnlyDictionary<string, string> fields = entities[i];
            if (!fields.TryGetValue("classname", out string? cls) || !IsPredictedTriggerOrDest(cls))
                continue;
            if (!MapEntityFilter.ShouldKeepEntity(fields, gtContext))
                continue;

            Entity e = SpawnOne(cls!, fields);
            spawned.Add(e);
        }

        Teleporters.RunDeferredInit();
        Jumppads.RunDeferredInit();
        return spawned;
    }

    /// <summary>
    /// <see cref="VmapDocument"/> counterpart of
    /// <see cref="Spawn(IReadOnlyList{IReadOnlyDictionary{string, string}}, MapEntityFilter.GametypeContext)"/>.
    /// Call after <see cref="VmapCollisionBuilder.Build(VmapDocument, IReadOnlySet{int}?)"/> assigns <c>"*N"</c>
    /// model keys and registers submodels.
    /// </summary>
    public static List<Entity> Spawn(VmapDocument doc, MapEntityFilter.GametypeContext gtContext)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var spawned = new List<Entity>();
        if (Api.Services is null)
            return spawned;

        MapMover.ClearIndex();
        Teleporters.ClearPending();
        Jumppads.ClearPending();

        for (int i = 0; i < doc.Entities.Count; i++)
        {
            VmapEntity ve = doc.Entities[i];
            string cls = ve.ClassName;
            if (!IsPredictedTriggerOrDest(cls))
                continue;
            if (!MapEntityFilter.ShouldKeepEntity(ve.Fields, gtContext))
                continue;

            Entity e = SpawnOne(cls, ve.Fields);
            spawned.Add(e);
        }

        Teleporters.RunDeferredInit();
        Jumppads.RunDeferredInit();
        return spawned;
    }

    /// <summary>Remove previously spawned client prediction trigger/destination entities and unindex them.</summary>
    public static void Remove(IList<Entity>? entities)
    {
        if (entities is null)
            return;
        for (int i = 0; i < entities.Count; i++)
        {
            Entity e = entities[i];
            if (e is not null && !e.IsFreed)
                MapMover.RemoveEntity(e);
        }
        entities.Clear();
        Teleporters.ClearPending();
        Jumppads.ClearPending();
    }

    private static Entity SpawnOne(string cls, IReadOnlyDictionary<string, string> f)
    {
        Entity e = Api.Entities.Spawn();
        e.ClassName = cls;

        if (TryParseVec(f, "origin", out Vector3 origin))
        {
            e.Origin = origin;
            e.OldOrigin = origin;
        }
        if (TryParseVec(f, "angles", out Vector3 angles))
            e.Angles = angles;

        if (f.TryGetValue("targetname", out string? tn)) e.TargetName = tn;
        if (f.TryGetValue("target", out string? tg)) e.Target = tg;
        if (f.TryGetValue("model", out string? mdl)) e.Model = mdl;
        if (f.TryGetValue("spawnflags", out string? sf) && int.TryParse(sf, out int sfi)) e.SpawnFlags = sfi;
        if (TryParseFloat(f, "team", out float team)) e.Team = team;
        if (TryParseFloat(f, "speed", out float speed)) e.Speed = speed;
        if (TryParseFloat(f, "height", out float height)) e.Height = height;

        // Shared extra-field parser: anglehack ("angle" -> yaw), -1/-2 vertical sentinels, "mangle",
        // "movedir", "mins"/"maxs", "count", "cnt", "noise".
        MapObjectFieldsExtra.Apply(e, f);
        Api.Entities.SetOrigin(e, e.Origin);

        switch (cls)
        {
            case "trigger_teleport":
                Teleporters.TeleportSetup(e);
                break;
            case "info_teleport_destination":
            case "misc_teleporter_dest":
                Teleporters.TeleportDestSetup(e);
                break;
            case "target_teleporter":
                Teleporters.TargetTeleporterSetup(e);
                break;
            case "trigger_push":
                Jumppads.PushSetup(e);
                break;
            case "trigger_push_velocity":
                Jumppads.PushVelocitySetup(e);
                break;
            case "target_push":
                Jumppads.TargetPushSetup(e);
                break;
            case "target_position":
            case "info_notnull":
                Jumppads.TargetPositionSetup(e);
                break;
        }

        return e;
    }

    private static bool TryParseFloat(IReadOnlyDictionary<string, string> f, string key, out float value)
    {
        value = 0f;
        return f.TryGetValue(key, out string? s)
            && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseVec(IReadOnlyDictionary<string, string> f, string key, out Vector3 value)
    {
        value = Vector3.Zero;
        if (!f.TryGetValue(key, out string? s) || string.IsNullOrWhiteSpace(s))
            return false;
        string[] p = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 3)
            return false;
        bool ok = float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x);
        ok &= float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y);
        ok &= float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z);
        if (!ok)
            return false;
        value = new Vector3(x, y, z);
        return true;
    }
}
