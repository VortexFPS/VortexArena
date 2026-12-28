using System;
using Godot;
using VortexArena.Formats.Cosmetics;
using VortexArena.Formats.Iqm;
using Matrix4x4 = System.Numerics.Matrix4x4;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// The hat and the cape on one <see cref="PlayerModel"/>. A child of the model's skeleton, so whatever hides, fades,
/// tints or lights the body does the same to what it wears.
/// <para>
/// The hat rides on the head joint as one stiff piece. The cape is cloth (<see cref="CapeCloth"/>) that moves in the
/// world; its nodes are the bones of a small skeleton of its own, kept only in the renderer.
/// </para>
/// </summary>
internal sealed partial class PlayerWear : Node3D
{
    private readonly PlayerModel _owner;
    private readonly IqmData _body;

    private WearCache.Garment? _hatWanted, _hatWorn, _capeWanted, _capeWorn;
    private int _hatId, _capeId;
    private MeshInstance3D? _hat, _cape;
    private Transform3D _fromHead;

    private CapeCloth? _cloth;
    private CapeFit _fit = null!;
    private Matrix4x4[] _unbind = [], _skins = [], _frames = [];
    private Transform3D[] _bones = [];
    private Matrix4x4 _world, _unworld;
    private Rid _skeleton;
    private bool _attach, _coarse;
    private double _last = double.NaN;
    private float _dt;
    private NVec3 _run;
    private Vector3 _boxAt = Vector3.Inf;

    public PlayerWear(PlayerModel owner, IqmData body)
    {
        (_owner, _body) = (owner, body);
        Name = "Wear";
    }

    /// <summary>There is a cape to move.</summary>
    public bool Flows => _cloth is not null;

    /// <summary>Put these on, by number, 0 for none. What is worn stays on until its replacement has been cut. True when
    /// the meshes changed.</summary>
    public bool Choose(int hat, int cape)
    {
        if (!WearCache.TakesHat(_body))
            hat = 0;
        if (hat != _hatId)
            Want(ref _hatWanted, ref _hatId, false, hat);
        if (cape != _capeId)
            Want(ref _capeWanted, ref _capeId, true, cape);

        bool changed = false;
        if (!ReferenceEquals(_hatWanted, _hatWorn) && (_hatWanted is null || WearCache.Settled(_hatWanted)))
        {
            Doff(ref _hat, ref _hatWorn);
            _hatWorn = _hatWanted;
            if (_hatWorn is { Ready: true, Head: { } head })
            {
                _fromHead = ToGodot(head.Bind).AffineInverse();
                _hat = new MeshInstance3D { Name = "Hat", Mesh = _hatWorn.Mesh };
                AddChild(_hat);
                Follow();
            }
            changed = true;
        }
        if (!ReferenceEquals(_capeWanted, _capeWorn) && (_capeWanted is null || WearCache.Settled(_capeWanted)))
        {
            DropCloth();
            Doff(ref _cape, ref _capeWorn);
            _capeWorn = _capeWanted;
            if (_capeWorn is { Ready: true, Back: { } fit, Cloth: { } cut })
                HangCloth(fit, cut);
            changed = true;
        }
        return changed;
    }

    // The one before is still worn, and given back when it comes off. One that was never put on goes back now.
    private void Want(ref WearCache.Garment? wanted, ref int id, bool cape, int next)
    {
        if (wanted is not null && !ReferenceEquals(wanted, cape ? _capeWorn : _hatWorn))
            WearCache.Release(wanted);
        id = next;
        WearCache.Garment? worn = cape ? _capeWorn : _hatWorn;
        wanted = next == 0 ? null : worn is not null && worn.Id == next ? worn : WearCache.Rent(_body, cape, next);
    }

    private static void Doff(ref MeshInstance3D? node, ref WearCache.Garment? worn)
    {
        if (node is not null && IsInstanceValid(node))
        {
            node.Mesh = null;
            node.Free();
        }
        node = null;
        if (worn is not null) WearCache.Release(worn);
        worn = null;
    }

    /// <summary>Take everything off. The node can then go.</summary>
    public void Strip()
    {
        DropCloth();
        if (_hatWanted is not null && !ReferenceEquals(_hatWanted, _hatWorn)) WearCache.Release(_hatWanted);
        if (_capeWanted is not null && !ReferenceEquals(_capeWanted, _capeWorn)) WearCache.Release(_capeWanted);
        Doff(ref _hat, ref _hatWorn);
        Doff(ref _cape, ref _capeWorn);
        (_hatWanted, _capeWanted, _hatId, _capeId) = (null, null, 0, 0);
    }

    // ------------------------------------------------------------------------------------------------------- the hat

    /// <summary>Move the hat with the head. After every new pose.</summary>
    public void Follow()
    {
        if (_hat is not null && _hatWorn?.Head is { } head && _owner.TryGetJoint(head.Joint, out Transform3D pose))
            _hat.Transform = pose * _fromHead;
    }

    // ------------------------------------------------------------------------------------------------------ the cape

    private void HangCloth(CapeFit fit, CapeCut cut)
    {
        _fit = fit;
        // Two players side by side do not flutter in step.
        _cloth = new CapeCloth(fit, cut, GetInstanceId() % 997 * .1f);
        _unbind = new Matrix4x4[fit.Bind.Length];
        for (int i = 0; i < _unbind.Length; i++)
            Matrix4x4.Invert(fit.Bind[i], out _unbind[i]);
        _skins = new Matrix4x4[fit.Bind.Length];
        _frames = new Matrix4x4[cut.Nodes];
        _bones = new Transform3D[cut.Nodes + 1]; // the last one is the chest, for the collar and the clasps
        _cape = new MeshInstance3D { Name = "Cape", Mesh = _capeWorn!.Mesh };
        _skeleton = PlayerModel.RentSkeleton(_bones.Length);
        _attach = true;
        _boxAt = Vector3.Inf;
        _last = double.NaN;
        AddChild(_cape);
    }

    private void DropCloth()
    {
        if (_skeleton.IsValid)
        {
            if (_cape is not null && IsInstanceValid(_cape)) PlayerModel.DetachSkeleton(_cape);
            PlayerModel.ReturnSkeleton(_bones.Length, _skeleton);
        }
        _skeleton = default;
        _cloth = null;
    }

    // The engine forgets a mesh's skeleton each time the mesh enters the scene, which is after this.
    public override void _EnterTree() => _attach = true;

    /// <summary>Before <see cref="Move"/>, on the main thread: read where the body is.</summary>
    /// <param name="now">A clock that runs with the animation. What passed since the last call is caught up on.</param>
    /// <param name="coarse">Far away: less exact cloth.</param>
    /// <param name="run">How fast the body runs on the spot, in its own directions, where a menu shows it running.</param>
    public bool Prepare(double now, bool coarse, NVec3 run)
    {
        if (_cloth is null || !_skeleton.IsValid || !IsInsideTree())
            return false;
        _dt = double.IsNaN(_last) ? 0 : (float)Math.Max(now - _last, 0);
        (_last, _coarse, _run) = (now, coarse, run);
        // Menus draw their players in metres. The cloth is always that of a full-sized player.
        Transform3D world = GlobalTransform;
        float scale = world.Basis.Column0.Length();
        if (!(scale > 1e-6f))
            return false;
        _world = ToQuake(new Transform3D(world.Basis.Orthonormalized(), world.Origin / scale));
        for (int i = 0; i < _skins.Length; i++)
        {
            if (!_owner.TryGetJoint(_fit.Joints[i], out Transform3D pose))
                return false;
            _skins[i] = _unbind[i] * ToQuake(pose) * _world;
        }
        return true;
    }

    /// <summary>Move the cloth on. Touches nothing of the engine: any thread will do, one for each cape.</summary>
    public void Move()
    {
        CapeCloth cloth = _cloth!;
        if (_run != default)
            cloth.Slide(NVec3.TransformNormal(_run, _world) * -_dt);
        cloth.Advance(_skins, _dt, _world.M43 + PlayerSoles, _coarse);
        cloth.Frames(_frames);
        Matrix4x4.Invert(_world, out _unworld);
        Matrix4x4 back = Matrix4x4.CreateTranslation(cloth.Origin) * _unworld;
        for (int i = 0; i < _frames.Length; i++)
            _bones[i] = ToGodot(_frames[i] * back);
        _bones[^1] = ToGodot(_skins[0] * _unworld);
    }

    /// <summary>After <see cref="Move"/>, on the main thread: hand the new shape to the renderer.</summary>
    public void Upload()
    {
        for (int i = 0; i < _bones.Length; i++)
            RenderingServer.SkeletonBoneSetTransform(_skeleton, i, _bones[i]);
        if (_attach)
        {
            PlayerModel.AttachSkeleton(_cape!, _skeleton);
            _attach = false;
        }
        // The renderer cannot see how far bones it did not pose reach. A roomy box, moved only when it has to be.
        Vector3 at = _bones[^1] * Coords.ToGodot(_fit.Chest);
        if ((at - _boxAt).LengthSquared() > 64)
        {
            float reach = CapeCloth.Length(_fit, _capeWorn!.Cloth!) + 24;
            _boxAt = at;
            _cape!.CustomAabb = new Aabb(at - Vector3.One * reach, Vector3.One * (2 * reach));
        }
    }

    /// <summary>The soles of a standing player, below their origin.</summary>
    private const float PlayerSoles = -24.5f;

    // Godot's columns are where its axes go: X is Quake's X, Y its Z, and Z its Y backwards.
    private static Matrix4x4 ToQuake(in Transform3D t)
    {
        NVec3 x = Coords.ToQuake(t.Basis.Column0), y = -Coords.ToQuake(t.Basis.Column2), z = Coords.ToQuake(t.Basis.Column1),
            o = Coords.ToQuake(t.Origin);
        return new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, o.X, o.Y, o.Z, 1);
    }

    private static Transform3D ToGodot(in Matrix4x4 m) => new(
        Coords.ToGodot(new NVec3(m.M11, m.M12, m.M13)),
        Coords.ToGodot(new NVec3(m.M31, m.M32, m.M33)),
        -Coords.ToGodot(new NVec3(m.M21, m.M22, m.M23)),
        Coords.ToGodot(new NVec3(m.M41, m.M42, m.M43)));
}
