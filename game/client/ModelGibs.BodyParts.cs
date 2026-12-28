using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Effects;
using VortexArena.Engine.Rendering;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// The victim's own limbs. When the player who burst can be found, the arms, legs, head and torso that fly are cut
/// from the model they wore, in its colours, each starting where the living body had it. Guts, ribs and meat fly
/// with them, and beads of blood. A limb needs its own node, since its colours are per-instance shader values; the
/// loose pieces draw through the shared batches.
/// </summary>
public sealed partial class ModelGibs
{
    internal readonly record struct Victim(PlayerModel Model, SeveredBody[] Pieces, ModelTint.TintCache Tint);

    /// <summary>Who burst at this place, or null.</summary>
    internal Func<NVec3, Victim?>? FindVictim { get; set; }
    /// <summary>A bloody piece struck a surface: place, flight, the surface's normal, how big a mark, whose.</summary>
    internal Action<NVec3, NVec3, NVec3, float, GoreKind>? Smear { get; set; }
    /// <summary>A bloody piece flew from here to there.</summary>
    internal Action<NVec3, NVec3, NVec3, GoreKind>? Bleed { get; set; }

    internal const int MaxBodyParts = 48;
    internal const int MaxDrops = 192;
    private const int SmearsPerFrame = 12, TrailsPerFrame = 16;
    private const byte MarksPerPiece = 4;
    private const float SmearSpeed = 110f, TrailSpeed = 90f, TrailLength = 14f;
    private const float DropTicrate = 0.05f, SettleTime = 0.18f;

    private struct BodyPart
    {
        public SeveredBody Piece;
        public DebrisMotion Motion;
        public Basis Start;            // the piece's pose when the body burst
        public Quaternion Lie;         // turns it onto its side once it rests
        public NVec3 HalfSize, Ground, TrailFrom;
        public double Age;
        public float Lifetime, Settled;
        public GoreKind Kind;
        public byte Marks;
    }

    private readonly RubblePool<BodyPart> _limbs = new();
    private readonly RubblePool<Gib> _drops = new();
    private readonly List<MeshInstance3D> _limbNodes = new();
    private int _smearsLeft, _trailsLeft;

    private static readonly ShaderMaterial?[] s_flesh = new ShaderMaterial?[3], s_coat = new ShaderMaterial?[3];
    private static Shader? s_fleshShader, s_coatShader;

    internal static ShaderMaterial Flesh(GoreKind kind)
        => s_flesh[(int)kind] ??= Gory(s_fleshShader ??= new Shader { Code = GoreShaders.Flesh }, kind);

    private static ShaderMaterial Coat(GoreKind kind)
        => s_coat[(int)kind] ??= Gory(s_coatShader ??= new Shader { Code = GoreShaders.BloodCoat }, kind);

    private static ShaderMaterial Gory(Shader shader, GoreKind kind)
    {
        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("species", (float)kind);
        return material;
    }

    internal static GoreKind KindOf(ModelSpecies species) => species switch
    {
        ModelSpecies.Alien => GoreKind.Alien,
        ModelSpecies.RobotSolid or ModelSpecies.RobotRusty or ModelSpecies.RobotShiny => GoreKind.Machine,
        _ => GoreKind.Blood,
    };

    private bool Gore => Cvar("cl_gore", 1f) != 0f;

    /// <summary>Burst the victim. False when nobody was found, and then the stock limbs fly.</summary>
    private bool TossBody(NVec3 origin, NVec3 velocity, float amount, float floorZ, GoreKind kind)
    {
        if (FindVictim?.Invoke(origin) is not { } victim)
            return false;
        bool any = false;
        foreach (SeveredBody piece in victim.Pieces)
        {
            if (!victim.Model.TryGetSkinPose(piece.Anchor, out Transform3D pose))
                continue;
            any = true;
            // cl_nogibs thins the pieces out, as it does the stock ones.
            if (GibRandom() < amount)
                TossLimb(piece, pose, victim.Tint, origin, velocity, floorZ, kind);
        }
        return any;
    }

    private void TossLimb(SeveredBody piece, Transform3D pose, in ModelTint.TintCache tint, NVec3 origin, NVec3 velocity,
        float floorZ, GoreKind kind)
    {
        int limit = Math.Min(RubblePool<BodyPart>.ReadLimit(Cvars, "cl_gibs_maxcount", MaxGibs), MaxBodyParts);
        if (!_limbs.TrySpawn(limit, out int slot))
            return;

        NVec3 half = new(Math.Clamp(piece.Thickness, 1.5f, 8f));
        NVec3 start = Coords.ToQuake(pose * piece.Center);
        NVec3 away = start - origin;
        away = away.LengthSquared() > 1f ? NVec3.Normalize(away) : NVec3.UnitZ;
        if (WorldTrace is not null)
            start = WorldTrace(origin, start, half).EndPos;

        // The blast carries all of the body one way; what was on the left still flies further left.
        float scatter = Cvar("cl_gibs_velocity_random", 2f) * 0.5f;
        NVec3 flight = velocity * Cvar("cl_gibs_velocity_scale", 0.5f)
            + (away * (70f + GibRandom() * 110f) + RandomVec() * 90f) * scatter
            + NVec3.UnitZ * (Cvar("cl_gibs_velocity_up", 1f) * (110f + GibRandom() * 130f));
        NVec3 spin = RandomVec() * ((160f + 0.9f * flight.Length()) * Cvar("cl_gibs_avelocity_scale", 1f));
        if (piece.Part == GorePart.Torso)
            (flight, spin) = (flight * 0.7f, spin * 0.5f);

        _limbs[slot] = new BodyPart
        {
            Piece = piece, Motion = new DebrisMotion(start, flight, spin), Start = pose.Basis, Lie = Quaternion.Identity,
            HalfSize = half, Ground = NVec3.UnitZ, TrailFrom = start, Kind = kind,
            Lifetime = Cvar("cl_gibs_lifetime", GibLifetime) * (1.25f + GibRandom() * 0.35f),
        };

        MeshInstance3D node = LimbNode(slot);
        node.Mesh = piece.Mesh;
        for (int s = 0; s < node.GetSurfaceOverrideMaterialCount(); s++)
            node.SetSurfaceOverrideMaterial(s, s == piece.FleshSurface ? Flesh(kind) : null);
        node.MaterialOverlay = Coat(kind);
        if (tint.Valid)
            ModelTint.Apply(node, tint.Colormod, tint.Glowmod, tint.Shirt, tint.Pants);
        else
            ModelTint.Apply(node, ModelTint.White, ModelTint.White, ModelTint.Black, ModelTint.Black);
        node.Transform = new Transform3D(pose.Basis, Coords.ToGodot(start));
        node.Visible = true;
    }

    private MeshInstance3D LimbNode(int slot)
    {
        while (_limbNodes.Count <= slot)
        {
            var node = new MeshInstance3D
            {
                Name = "limb" + _limbNodes.Count,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                Visible = false,
            };
            AddChild(node);
            ModelTint.EnableGridLight(node, true);
            _limbNodes.Add(node);
        }
        return _limbNodes[slot];
    }

    // What a body holds, and how many of each at full strength.
    private static readonly (GoreOrgan Organ, int Count)[] Insides =
    {
        (GoreOrgan.Gut, 2), (GoreOrgan.Entrails, 2), (GoreOrgan.Rib, 3), (GoreOrgan.BoneShard, 2),
        (GoreOrgan.Meat, 4), (GoreOrgan.Gristle, 3), (GoreOrgan.Organ, 1),
    };

    private void TossInsides(NVec3 origin, NVec3 velocity, float amount, float floorZ, GoreKind kind)
    {
        foreach ((GoreOrgan organ, int count) in Insides)
            for (int i = 0; i < count; i++)
                if (GibRandom() < amount)
                    TossOrgan(organ, origin + RandomVec() * new NVec3(8f, 8f, 14f), origin, velocity,
                        RandomVec() * (90f + GibRandom() * 130f) + NVec3.UnitZ * (60f + GibRandom() * 160f), floorZ, kind);
        Beads(origin, velocity * 0.5f + NVec3.UnitZ * 140f, 260f, (int)(26f * MathF.Min(amount, 2f)), kind);
    }

    private void TossOrgan(GoreOrgan organ, NVec3 origin, NVec3 safeOrigin, NVec3 baseVel, NVec3 random, float floorZ,
        GoreKind kind)
    {
        if (!_pool.TrySpawn(RubblePool<Gib>.ReadLimit(Cvars, "cl_gibs_maxcount", MaxGibs), out int slot))
            return;
        NVec3 half = new(GoreMeshes.RestHeight(organ));
        if (WorldTrace is not null)
            origin = WorldTrace(safeOrigin, origin, half).EndPos;
        NVec3 velocity = baseVel * Cvar("cl_gibs_velocity_scale", 0.5f)
            + random * (Cvar("cl_gibs_velocity_random", 2f) * 0.5f);
        _pool[slot] = new Gib
        {
            BatchIdx = EnsureBatch(OrganPrefix + organ, (int)kind),
            Motion = new DebrisMotion(origin, velocity,
                RandomVec() * ((200f + velocity.Length()) * Cvar("cl_gibs_avelocity_scale", 1f))),
            Lifetime = Cvar("cl_gibs_lifetime", GibLifetime) * (1.1f + GibRandom() * 0.5f),
            FloorZ = floorZ, GravityScale = 1f, HalfSize = half, Size = 0.75f + 0.5f * GibRandom(), Flat = true,
            Bloody = true, Kind = kind, TrailFrom = origin,
        };
    }

    /// <summary>Beads of blood that shine as they arc and burst into a mark where they land.</summary>
    internal void Beads(NVec3 origin, NVec3 velocity, float spread, int count, GoreKind kind)
    {
        for (int i = 0; i < count; i++)
        {
            if (!_drops.TrySpawn(MaxDrops, out int slot))
                return;
            float size = GibRandom();
            NVec3 flight = velocity * (0.6f + 0.6f * GibRandom()) + RandomVec() * spread;
            _drops[slot] = new Gib
            {
                BatchIdx = EnsureBatch(OrganPrefix + GoreOrgan.Drop, (int)kind),
                Motion = new DebrisMotion(origin, flight, RandomVec() * 300f),
                Lifetime = 2.5f, FloorZ = float.NegativeInfinity, GravityScale = 1f, DestroyOnTouch = true,
                Size = 0.6f + 1.7f * size * size * size, Bloody = true, Kind = kind,
                HalfSize = NVec3.Zero, Marks = MarksPerPiece - 1,
            };
        }
    }

    private const string OrganPrefix = "gore:";

    private static (Mesh, Material?, Transform3D) ResolveOrgan(string key, int kind)
    {
        var organ = Enum.Parse<GoreOrgan>(key.AsSpan(OrganPrefix.Length));
        if (s_organs[(int)organ] is not { } mesh)
        {
            s_organs[(int)organ] = mesh = new ArrayMesh { ResourceName = key };
            SeveredBody.AddSurface(mesh, GoreMeshes.Build(organ));
        }
        return (mesh, Flesh((GoreKind)kind), Transform3D.Identity);
    }

    private static readonly ArrayMesh?[] s_organs = new ArrayMesh?[GoreMeshes.Count];

    private void TryMark(in DebrisImpact? touch, ref byte marks, float half, float size, GoreKind kind)
    {
        if (touch is not { } hit || hit.Speed < SmearSpeed || marks >= MarksPerPiece || _smearsLeft <= 0 || Smear is null)
            return;
        marks++;
        _smearsLeft--;
        // The touch is where the middle of its box was. The mark belongs on the surface.
        NVec3 n = hit.Normal;
        NVec3 at = hit.Origin - n * (half * (MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z)));
        Smear(at, hit.Velocity, hit.Normal, size * (0.8f + 0.5f * GibRandom()), kind);
    }

    private void TryBleed(in DebrisMotion motion, ref NVec3 from, GoreKind kind)
    {
        if (motion.Resting || _trailsLeft <= 0 || Bleed is null || motion.Velocity.LengthSquared() < TrailSpeed * TrailSpeed)
            return;
        NVec3 to = motion.LastDrawn;
        float length = NVec3.DistanceSquared(from, to);
        if (length < TrailLength * TrailLength)
            return;
        _trailsLeft--;
        if (length < 256f * 256f)
            Bleed(from, to, motion.Velocity, kind);
        from = to;
    }

    private void TickLimbs(double dt, DebrisTiming timing)
    {
        for (int i = 0; i < _limbNodes.Count; i++)
        {
            if (i >= _limbs.Length || !_limbs.IsActive(i))
            {
                HideLimb(i);
                continue;
            }
            ref BodyPart limb = ref _limbs[i];
            limb.Age += dt;
            bool alive = limb.Age < limb.Lifetime;
            int steps = limb.Motion.Schedule(dt, timing.Ticrate, out double step, out double remainder);
            for (int j = 0; alive && j < steps && !limb.Motion.Resting; j++)
            {
                alive = limb.Motion.Step((float)step, timing.Gravity, BounceFactor * 0.8f, float.NegativeInfinity,
                    limb.HalfSize, WorldTrace, removeOnTouch: false, removeOnNoImpact: true, removeInSolid: false,
                    out DebrisImpact? touch);
                if (touch is { } hit)
                {
                    limb.Ground = hit.Normal;
                    // Every knock takes some of the spin.
                    limb.Motion.AngularVelocity *= 0.65f;
                    TryMark(touch, ref limb.Marks, limb.HalfSize.X, 6f + 1.6f * limb.HalfSize.X, limb.Kind);
                }
            }
            if (!alive)
            {
                _limbs.Remove(i);
                HideLimb(i);
                continue;
            }

            float left = (float)(limb.Lifetime - limb.Age);
            float sink = (1f - Math.Clamp(left, 0f, 1f)) * (limb.HalfSize.X * 2f + 4f);
            Transform3D turned = limb.Motion.Draw((float)remainder, timing.Gravity, timing.Sloppy,
                float.NegativeInfinity, limb.HalfSize, WorldTrace, flattenOnGround: false, sink, out _);
            Basis basis = turned.Basis * limb.Start;
            if (limb.Motion.Resting)
            {
                if (limb.Settled == 0f)
                    limb.Lie = Down(basis * limb.Piece.LongAxis, Coords.ToGodot(limb.Ground),
                        limb.Piece.HalfLength > limb.Piece.Thickness * 1.4f);
                limb.Settled = MathF.Min(limb.Settled + (float)dt / SettleTime, 1f);
                basis = new Basis(Quaternion.Identity.Slerp(limb.Lie, limb.Settled)) * basis;
            }
            else
                TryBleed(limb.Motion, ref limb.TrailFrom, limb.Kind);
            _limbNodes[i].Transform = new Transform3D(basis, turned.Origin);
        }
    }

    private void HideLimb(int i)
    {
        MeshInstance3D node = _limbNodes[i];
        if (node.Mesh is null)
            return;
        node.Visible = false;
        node.Mesh = null; // the model cache may free it on the next map
    }

    /// <summary>The turn that lays something long flat on the ground. Something round lies as it fell.</summary>
    internal static Quaternion Down(Vector3 axis, Vector3 ground, bool isLong)
    {
        if (!isLong || axis.LengthSquared() < 1e-8f || ground.LengthSquared() < 1e-8f)
            return Quaternion.Identity;
        axis = axis.Normalized();
        ground = ground.Normalized();
        Vector3 flat = axis - ground * axis.Dot(ground);
        // It stood exactly on end, so any way down will do.
        flat = flat.LengthSquared() > 1e-4f ? flat.Normalized()
            : ground.Cross(MathF.Abs(ground.X) < 0.9f ? Vector3.Right : Vector3.Up).Normalized();
        return new Quaternion(axis, flat);
    }

    private void AddGoreWarmups(List<Node3D> list, Action<string, int> addBatch)
    {
        foreach (GoreOrgan organ in Enum.GetValues<GoreOrgan>())
            foreach (GoreKind kind in Enum.GetValues<GoreKind>())
                if (kind != GoreKind.Machine)
                    addBatch(OrganPrefix + organ, (int)kind);

        LimbNode(11); // two players' worth, so the first one to burst adds no nodes

        // Skin with a vertex colour is a vertex layout of its own, and so a pipeline of its own. Once per material.
        var seen = new HashSet<ulong>();
        foreach (SeveredBody[] body in IqmBuilder.AllSevered())
            foreach (SeveredBody piece in body)
            {
                if (!GodotObject.IsInstanceValid(piece.Mesh))
                    break;
                bool news = false;
                for (int s = 0; s < piece.SkinSurfaces; s++)
                    news |= piece.Mesh.SurfaceGetMaterial(s) is { } material && seen.Add(material.GetInstanceId());
                if (!news)
                    continue;
                var node = new MeshInstance3D
                {
                    Name = "limb_warm", Mesh = piece.Mesh, MaterialOverlay = Coat(GoreKind.Blood),
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                };
                if (piece.FleshSurface >= 0)
                    node.SetSurfaceOverrideMaterial(piece.FleshSurface, Flesh(GoreKind.Blood));
                ModelTint.EnableGridLight(node, true);
                list.Add(node);
            }
    }
}
