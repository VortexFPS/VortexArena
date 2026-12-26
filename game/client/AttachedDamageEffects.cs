using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Net;

namespace VortexArena.Game.Client;

/// <summary>Weapon hit particles emitted from a model's current pose, with the CSQC damage think cadence.</summary>
internal sealed class AttachedDamageEffects
{
    private readonly record struct Pending(AttachedDamageWire Hit, float Expires);
    private sealed class Attachment
    {
        public Entity Owner = null!;
        public Node3D Anchor = null!;
        public PlayerModel? PlayerModel;
        public int Bone;
        public string Effect = "";
        public string Model = "";
        public bool SpawnParity;
        public AttachedDamageSchedule Schedule;

        public void Reset()
        {
            Owner = null!;
            Anchor = null!;
            PlayerModel = null;
            Bone = -1;
            Effect = "";
            Model = "";
            SpawnParity = false;
            Schedule = default;
        }
    }

    private readonly List<Pending> _pending = new();
    private readonly Dictionary<int, List<Attachment>> _active = new();
    private readonly List<int> _empty = new();
    private readonly Dictionary<(string Model, int Skin), string> _species = new();
    private readonly Stack<Attachment> _attachmentPool = new(32);
    private readonly Stack<List<Attachment>> _listPool = new(16);
    private static readonly ConditionalWeakTable<Skeleton3D, int[]> s_validBonesCache = new();
    private float _time;

    // Cvar cache keyed on MenuState.Cvars.ChangeVersion so per-frame Advance and per-hit Queue/Add avoid
    // repeated dictionary lookups and string parses.
    private int _cvarVer = int.MinValue;
    private int _cvMode = 1;
    private bool _cvGentle;
    private float _cvLifeMin = 3f;
    private float _cvLifeMax = 6f;
    private float _cvLifeScale = 0.1f;
    private float _cvTicrate = 0.1f;
    private bool _cvDistribute = true;
    private bool _cvChase;
    private float _cvBonesLimit = 5f;

    private void RefreshCvars()
    {
        int ver = Menu.MenuState.Cvars.ChangeVersion;
        if (ver != 0 && ver == _cvarVer)
            return;
        _cvarVer = ver;
        _cvMode = (int)ClientWorld.CvarF("cl_damageeffect", 1f);
        _cvGentle = ClientWorld.CvarF("cl_gentle", 0f) != 0f || ClientWorld.CvarF("cl_gentle_damage", 0f) != 0f;
        _cvLifeMin = ClientWorld.CvarF("cl_damageeffect_lifetime_min", 3f);
        _cvLifeMax = ClientWorld.CvarF("cl_damageeffect_lifetime_max", 6f);
        _cvLifeScale = ClientWorld.CvarF("cl_damageeffect_lifetime", 0.1f);
        _cvTicrate = ClientWorld.CvarF("cl_damageeffect_ticrate", 0.1f);
        _cvDistribute = ClientWorld.CvarF("cl_damageeffect_distribute", 1f) != 0f;
        _cvChase = ClientWorld.CvarF("chase_active", 0f) != 0f;
        _cvBonesLimit = ClientWorld.CvarF("cl_damageeffect_bones", 5f);
    }

    private Attachment RentAttachment()
        => _attachmentPool.Count > 0 ? _attachmentPool.Pop() : new Attachment();

    private void ReturnAttachment(Attachment a)
    {
        a.Reset();
        if (_attachmentPool.Count < 128)
            _attachmentPool.Push(a);
    }

    private List<Attachment> RentList()
        => _listPool.Count > 0 ? _listPool.Pop() : new List<Attachment>(5);

    private void ReturnList(List<Attachment> list)
    {
        for (int i = 0; i < list.Count; i++)
            ReturnAttachment(list[i]);
        list.Clear();
        if (_listPool.Count < 32)
            _listPool.Push(list);
    }

    public void Queue(AttachedDamageWire hit)
    {
        // A weapon of a server mod this client does not have.
        if (hit.WeaponId >= Weapons.Count)
            return;
        RefreshCvars();
        if (_cvMode == 0 || _cvGentle)
            return;

        float life = AttachedDamageSchedule.Lifetime(hit.Damage, _cvLifeScale, _cvLifeMin, _cvLifeMax);
        if (life > 0f && float.IsFinite(life))
            _pending.Add(new Pending(hit, _time + life));
    }

    public bool HasTarget(int id)
    {
        if (_active.ContainsKey(id))
            return true;
        for (int i = 0; i < _pending.Count; i++)
            if (_pending[i].Hit.TargetId == id)
                return true;
        return false;
    }

    public void Remove(int id)
    {
        if (_active.Remove(id, out List<Attachment>? list))
            ReturnList(list);
        for (int i = _pending.Count - 1; i >= 0; i--)
            if (_pending[i].Hit.TargetId == id)
                _pending.RemoveAt(i);
    }

    public void Clear()
    {
        foreach (List<Attachment> list in _active.Values)
            ReturnList(list);
        _active.Clear();
        _pending.Clear();
        _time = 0f;
    }

    public void Advance(ClientWorld world, float delta, float serverTime, int localId, int firstPersonId)
    {
        _time += delta;
        if (_pending.Count == 0 && _active.Count == 0)
            return;

        RefreshCvars();

        // A normal death keeps its effects until expiry. An invisible/gibbed model, a removed model or
        // a dead-to-live transition ends its existing attachments before any new hit can be admitted.
        _empty.Clear();
        foreach (var (id, list) in _active)
        {
            bool? spawnParity = world.DamageSpawnParity?.Invoke(id);
            for (int i = list.Count - 1; i >= 0; i--)
            {
                Attachment a = list[i];
                bool dead = a.Owner.DeadState != DeadFlag.No;
                if (a.Schedule.IsFinished(_time, dead) || spawnParity != a.SpawnParity
                    || a.Owner.IsFreed || a.Owner.Alpha <= 0f
                    || a.Owner.Model != a.Model || !GodotObject.IsInstanceValid(a.Anchor)
                    || !a.Anchor.IsInsideTree())
                {
                    ReturnAttachment(a);
                    list.RemoveAt(i);
                }
            }
            if (list.Count == 0)
                _empty.Add(id);
        }
        for (int i = 0; i < _empty.Count; i++)
        {
            int id = _empty[i];
            if (_active.Remove(id, out List<Attachment>? emptyList))
                ReturnList(emptyList);
        }

        int consumed = 0;
        for (int i = 0; i < _pending.Count; i++)
        {
            Pending item = _pending[i];
            if (_time >= item.Expires)
                continue;

            // The snapshot may arrive on a different ENet channel. The model can also be streaming,
            // especially the local body in first person. Both waits consume the original lifetime.
            if (serverTime >= item.Hit.SnapshotTime)
            {
                if (world.DamageSpawnParity?.Invoke(item.Hit.TargetId) != item.Hit.SpawnParity)
                    continue;
                if (world.TryGetDamageTarget(item.Hit.TargetId, out Entity owner, out Node3D root))
                {
                    Add(world, item, owner, root);
                    continue;
                }
            }
            _pending[consumed++] = item;
        }
        if (consumed < _pending.Count)
            _pending.RemoveRange(consumed, _pending.Count - consumed);

        float ticrate = _cvTicrate;
        bool distribute = _cvDistribute;
        bool chase = _cvChase;
        foreach (var (id, list) in _active)
        {
            for (int i = 0; i < list.Count; i++)
            {
                Attachment a = list[i];
                if (!a.Schedule.Tick(_time, ticrate, list.Count, distribute))
                    continue;
                if (id == firstPersonId || (id == localId && !chase) || !a.Anchor.IsVisibleInTree())
                    continue;

                Vector3 position = a.Anchor.GlobalPosition;
                if (a.Anchor is Skeleton3D skeleton)
                {
                    Vector3 boneOrigin = a.PlayerModel is { } pm && GodotObject.IsInstanceValid(pm)
                        && pm.TryGetBoneGlobalPose(a.Bone, out Transform3D pose)
                        ? pose.Origin
                        : skeleton.GetBoneGlobalPose(a.Bone).Origin;
                    position = skeleton.ToGlobal(boneOrigin);
                }
                world.Effects.SpawnCatalogPoint(a.Effect, Coords.ToQuake(position));
            }
        }
    }

    private void Add(ClientWorld world, Pending item, Entity owner, Node3D root)
    {
        AttachedDamageWire hit = item.Hit;
        int mode = _cvMode;
        if (mode == 0 || owner.Alpha <= 0f || string.IsNullOrEmpty(owner.Model))
            return;

        PlayerModel? pm = FindPlayerModel(root);
        Skeleton3D? skeleton = FindSkeleton(root);
        int bone = skeleton is null ? -1 : NearestBone(skeleton, pm, Coords.ToGodot(owner.Origin + hit.HitOffset));
        float limit = bone >= 0 ? _cvBonesLimit : mode >= 2 ? 1f : 0f;
        _active.TryGetValue(hit.TargetId, out var list);
        if ((list?.Count ?? 0) >= limit)
            return;

        Weapon weapon = Weapons.ById(hit.WeaponId);
        bool playerModel = owner.ClassName is "player" or PlayerBody.ClassName;
        string species = "";
        if (playerModel && (weapon.SpawnFlags & WeaponFlags.Bleed) != 0)
        {
            var key = (Model: owner.Model, Skin: (int)owner.Skin);
            if (!_species.TryGetValue(key, out species!))
            {
                species = world.DamageModelSpecies?.Invoke(key.Model, key.Skin) ?? "";
                _species[key] = species;
            }
        }
        string? effect = AttachedDamageHit.EffectName(weapon, playerModel, species);
        if (effect is null || !world.Effects.HasCatalogEffect(effect))
            return;

        float life = item.Expires - _time;
        if (list is null)
            _active[hit.TargetId] = list = RentList();
        Attachment a = RentAttachment();
        a.Owner = owner;
        a.Anchor = bone >= 0 ? skeleton! : root;
        a.PlayerModel = pm;
        a.Bone = bone;
        a.Effect = effect;
        a.Model = owner.Model;
        a.SpawnParity = hit.SpawnParity;
        a.Schedule = new AttachedDamageSchedule(_time, life, owner.DeadState != DeadFlag.No);
        list.Add(a);
    }

    private static PlayerModel? FindPlayerModel(Node node)
    {
        if (node is PlayerModel pm)
            return pm;
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++)
            if (FindPlayerModel(node.GetChild(i)) is { } childPm)
                return childPm;
        return null;
    }

    private static Skeleton3D? FindSkeleton(Node node)
    {
        if (node is Skeleton3D skeleton)
            return skeleton;
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++)
            if (FindSkeleton(node.GetChild(i)) is { } childSkeleton)
                return childSkeleton;
        return null;
    }

    private static int[] GetValidBoneIndices(Skeleton3D skeleton)
    {
        if (s_validBonesCache.TryGetValue(skeleton, out int[]? cached))
            return cached;
        int boneCount = skeleton.GetBoneCount();
        var valid = new List<int>(boneCount);
        for (int i = 0; i < boneCount; i++)
        {
            string name = skeleton.GetBoneName(i);
            if (name is "" or "master" or "knee_L" or "knee_R" or "leg_L" or "leg_R")
                continue;
            valid.Add(i);
        }
        int[] arr = valid.ToArray();
        s_validBonesCache.AddOrUpdate(skeleton, arr);
        return arr;
    }

    private static int NearestBone(Skeleton3D skeleton, PlayerModel? pm, Vector3 hit)
    {
        int[] validBones = GetValidBoneIndices(skeleton);
        if (validBones.Length == 0)
            return -1;
        // Convert hit once into skeleton local space instead of calling skeleton.ToGlobal per bone.
        Transform3D skelGlobal = skeleton.GlobalTransform;
        int nearest = -1;
        float distance = float.PositiveInfinity;
        for (int k = 0; k < validBones.Length; k++)
        {
            int i = validBones[k];
            Vector3 boneOrigin = pm is not null && pm.TryGetBoneGlobalPose(i, out Transform3D pose)
                ? pose.Origin
                : skeleton.GetBoneGlobalPose(i).Origin;
            float squared = hit.DistanceSquaredTo(skelGlobal * boneOrigin);
            if (squared <= distance)
            {
                distance = squared;
                nearest = i;
            }
        }
        return nearest;
    }
}
