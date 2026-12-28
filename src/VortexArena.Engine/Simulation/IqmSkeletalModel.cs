using System.Runtime.CompilerServices;
using System.Numerics;
using System.Threading;
using VortexArena.Formats.Iqm;
using VortexArena.Common.Math;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Adapts a parsed <see cref="IqmData"/> (bone hierarchy + per-frame poses) to <see cref="ISkeletalModel"/>
/// so the <see cref="SkeletonManager"/> <c>skel_*</c> operations can pose it. Caches immutable per-frame
/// <see cref="BoneMatrix"/> tables lazily per <see cref="IqmData"/> so runtime posing avoids repeating
/// quaternion-to-matrix <c>FromTRS</c> conversions every frame.
/// </summary>
public sealed class IqmSkeletalModel : ISkeletalModel
{
    private sealed class FrameCache
    {
        public readonly BoneMatrix[]?[] Frames;
        public readonly BoneMatrix[] Bind;
        public readonly int[] Parents;
        public readonly IqmBonePose[] Rest;

        public FrameCache(IqmData iqm)
        {
            int n = iqm.Joints.Length;
            Frames = new BoneMatrix[iqm.Frames.Length][];
            Bind = new BoneMatrix[n];
            Parents = new int[n];
            Rest = new IqmBonePose[n];
            for (int i = 0; i < n; i++)
            {
                IqmJoint j = iqm.Joints[i];
                Parents[i] = j.Parent;
                Rest[i] = j.Local;
                Bind[i] = BoneMatrix.FromTRS(j.Translate, j.Rotate, j.Scale);
            }
        }
    }

    private static readonly ConditionalWeakTable<IqmData, FrameCache> s_caches = new();

    private readonly IqmData _iqm;
    private readonly FrameCache _cache;

    public IqmSkeletalModel(IqmData iqm)
    {
        _iqm = iqm;
        _cache = s_caches.GetValue(iqm, static data => new FrameCache(data));
    }

    public int BoneCount => _iqm.Joints.Length;
    public string BoneName(int bone) => (bone >= 0 && bone < _iqm.Joints.Length) ? _iqm.Joints[bone].Name : "";
    public int BoneParent(int bone) => (uint)bone < (uint)_cache.Parents.Length ? _cache.Parents[bone] : -1;
    internal int[] Parents => _cache.Parents;

    public BoneMatrix BindRelative(int bone)
        => (uint)bone < (uint)_cache.Bind.Length ? _cache.Bind[bone] : BoneMatrix.Identity;

    public int FrameCount => _iqm.Frames.Length;

    /// <summary>Return the cached per-bone <see cref="BoneMatrix"/> array for <paramref name="frame"/>,
    /// materializing <see cref="BoneMatrix.FromTRS"/> once on first access.</summary>
    internal BoneMatrix[] GetFrameMatrices(int frame)
    {
        if (_cache.Frames.Length == 0)
            return _cache.Bind;
        int f = frame < 0 ? 0 : (frame >= _cache.Frames.Length ? _cache.Frames.Length - 1 : frame);
        BoneMatrix[]? arr = Volatile.Read(ref _cache.Frames[f]);
        if (arr is not null)
            return arr;
        IqmBonePose[] poses = _iqm.Frames[f].Bones;
        int n = _cache.Bind.Length;
        arr = new BoneMatrix[n];
        int copy = poses.Length < n ? poses.Length : n;
        for (int b = 0; b < copy; b++)
        {
            IqmBonePose p = poses[b];
            arr[b] = BoneMatrix.FromTRS(p.Translate, p.Rotate, p.Scale);
        }
        for (int b = copy; b < n; b++)
            arr[b] = _cache.Bind[b];
        Volatile.Write(ref _cache.Frames[f], arr);
        return arr;
    }

    // The feet and hands can turn through nearly 180 degrees in a single transition.
    // Averaging matrix columns collapses those axes. Interpolate each adjacent pair on
    // the short quaternion arc first, then crossfade the two sampled clips the same way.
    internal readonly struct Blend
    {
        private readonly IqmBonePose[] _a, _b, _c, _d, _rest;
        private readonly float _current, _previous, _fade;
        private readonly BoneMatrix[]? _single;
        private readonly IqmBonePose[]? _stance;
        private readonly float _stanceWeight;

        public Blend(IqmSkeletalModel model, in SkeletonAnim anim)
        {
            _rest = model._cache.Rest;
            float w1 = MathF.Max(0, anim.Lerp), w2 = MathF.Max(0, anim.Lerp3), w3 = MathF.Max(0, anim.Lerp4);
            float w0 = MathF.Max(0, 1 - w1 - w2 - w3);
            _current = w1 > 0 ? w1 / (w0 + w1) : 0;
            _previous = anim.Outgoing is null && w3 > 0 ? w3 / (w2 + w3) : 0;
            _fade = (w2 + w3) / (w0 + w1 + w2 + w3);
            _stanceWeight = anim.Stance.Weight;
            if (_stanceWeight > 0)
                _stance = model.Poses(anim.Stance.Frame);
            else if (_fade == 0 && _current == 0)
                _single = model.GetFrameMatrices(anim.Frame);

            _a = model.Poses(anim.Frame);
            _b = model.Poses(anim.Frame2);
            _c = anim.Outgoing ?? model.Poses(anim.Frame3);
            _d = model.Poses(anim.Frame4);
        }

        public BoneMatrix At(int bone)
        {
            if (_single is not null) return _single[bone];
            IqmBonePose p = PoseAt(bone);
            return BoneMatrix.FromTRS(p.Translate, p.Rotate, p.Scale);
        }

        public IqmBonePose PoseAt(int bone)
        {
            if (_fade >= 1) return Pair(_c, _d, bone, _previous);
            IqmBonePose p = Pair(_a, _b, bone, _current);
            if (_stance != null && bone < _stance.Length)
                p = Mix(p, _stance[bone], _stanceWeight);
            if (_fade > 0)
                p = Mix(p, Pair(_c, _d, bone, _previous), _fade);
            return p;
        }

        private IqmBonePose Pair(IqmBonePose[] a, IqmBonePose[] b, int i, float t)
        {
            var first = i < a.Length ? a[i] : _rest[i];
            return t == 0 ? first : Mix(first, i < b.Length ? b[i] : _rest[i], t);
        }

        internal static IqmBonePose Mix(in IqmBonePose a, in IqmBonePose b, float t)
        {
            if (a.Translate == b.Translate && a.Rotate == b.Rotate && a.Scale == b.Scale)
                return a;
            return new(Vector3.Lerp(a.Translate, b.Translate, t), Quaternion.Lerp(a.Rotate, b.Rotate, t),
                Vector3.Lerp(a.Scale, b.Scale, t));
        }
    }

    private IqmBonePose[] Poses(int frame) => FrameCount == 0 ? _cache.Rest
        : _iqm.Frames[System.Math.Clamp(frame, 0, FrameCount - 1)].Bones;

    public BoneMatrix FrameRelative(int frame, int bone)
    {
        BoneMatrix[] arr = GetFrameMatrices(frame);
        return (uint)bone < (uint)arr.Length ? arr[bone] : BindRelative(bone);
    }
}
