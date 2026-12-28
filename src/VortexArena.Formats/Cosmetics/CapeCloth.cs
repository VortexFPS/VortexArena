using System.Numerics;

namespace VortexArena.Formats.Cosmetics;

/// <summary>
/// The moving cloth of one worn cape: a grid of weights hung from the shoulders, solved with position-based dynamics.
/// <para>
/// The nodes are kept relative to the wearer's chest with the axes of the world. The wearer's own motion reaches them
/// as wind and as the pull of being sped up or slowed down, both limited, so a rocket jump at 2000 units a second
/// strains the cloth no more than a run does. Time is cut into equal steps whatever the frame rate, and what is drawn
/// lies between the last two.
/// </para>
/// </summary>
public sealed class CapeCloth
{
    public const float Step = 1 / 120f;
    /// <summary>The most time one frame can catch up on. The rest is dropped: cloth that pauses looks better than
    /// cloth that explodes.</summary>
    public const float LongestFrame = .05f;
    /// <summary>No part of the cloth moves faster than this past its wearer.</summary>
    public const float MaxSpeed = 420;
    /// <summary>How far the cloth stays off the body: room for its thickness and pleats.</summary>
    public const float Gap = 1;

    private const float TopWind = 900, Inertia = .5f, InertiaUp = .35f, MaxPull = 3500, Lift = 330;
    private const float FastestTurn = 7; // radians a second the cloth may be left behind by

    private readonly CapeFit _fit;
    private readonly CapeCut _cut;
    private readonly int _columns, _rows, _arms;
    private readonly Vector3[] _at, _was, _speed, _normal, _hang, _hung, _hangs, _rest;
    private readonly bool[] _touch;
    private readonly float[] _tether;
    private readonly (int A, int B, float Long, float Pull, float Push)[] _links;
    private readonly (Vector3 Middle, Vector3 Left, Vector3 Back, Vector3 Down)[] _body;
    private readonly (Vector3 A, Vector3 B, float R)[] _limbs;
    private Vector3 _origin, _velocity, _back;
    private Vector3 _facingX, _facingY;
    private float _floor, _left, _time, _stride = Step;
    private bool _started;

    public CapeCloth(CapeFit fit, CapeCut cut, float phase = 0)
    {
        (_fit, _cut, _columns, _rows, _time) = (fit, cut, cut.Columns, cut.Rows, phase);
        int n = cut.Nodes;
        (_at, _was, _speed, _normal, _rest) = (new Vector3[n], new Vector3[n], new Vector3[n], new Vector3[n], new Vector3[n]);
        (_hang, _hung, _hangs) = (new Vector3[_columns], new Vector3[_columns], new Vector3[_columns]);
        (_touch, _tether) = (new bool[n], new float[n]);
        _body = new (Vector3, Vector3, Vector3, Vector3)[fit.Back.Length];
        _limbs = new (Vector3, Vector3, float)[fit.Limbs.Length];
        _arms = fit.Limbs.Count(l => l.Joint <= CapeJoint.ForearmR);

        for (int c = 0; c < _columns; c++)
            _hangs[c] = fit.Hang(Across(c) * cut.Top);
        for (int r = 0; r < _rows; r++)
        for (int c = 0; c < _columns; c++)
            _rest[r * _columns + c] = Rest(fit, cut, Across(c), r / (_rows - 1f));
        for (int r = 1; r < _rows; r++)
        for (int c = 0; c < _columns; c++)
            _tether[r * _columns + c] = Vector3.Distance(_rest[r * _columns + c], _rest[c]) * 1.01f;

        var links = new List<(int, int, float, float, float)>();
        void Link(int a, int b, float pull, float push) => links.Add((a, b, Vector3.Distance(_rest[a], _rest[b]), pull, push));
        int wide = cut.Wide;
        // From the shoulders down, so one pass carries the weight of the whole cloth.
        for (int r = 0; r < _rows; r++)
        for (int c = 0; c < _columns; c++)
        {
            int at = r * _columns + c, in_ = c % wide;
            if (r > 0)
            {
                Link(at - _columns, at, 1, .7f);
                if (in_ > 0)
                {
                    Link(at - _columns - 1, at, .5f, .3f);
                    Link(at - 1, at, .95f, .6f);
                    Link(at - _columns, at - 1, .5f, .3f);
                }
            }
            // Resistance to folding: over two cells, and only against coming together.
            if (r > 1)
                Link(at - 2 * _columns, at, 0, cut.Stiff);
            if (r > 0 && in_ > 1)
                Link(at - 2, at, 0, cut.Stiff * .5f);
        }
        _links = links.ToArray();
    }

    /// <summary>Where a column lies across the shoulders, from -1 to 1.</summary>
    private float Across(int column) => Across(_cut, column);

    internal static float Across(CapeCut cut, int column)
    {
        if (cut.Panels == 1)
            return column * 2f / (cut.Columns - 1) - 1;
        // Tails start side by side with a little air between them.
        int panel = column / cut.Wide;
        float within = column % cut.Wide / (cut.Wide - 1f), width = 2f / cut.Panels;
        return -1 + panel * width + width * float.Lerp(.06f, .94f, within);
    }

    public static float Length(CapeFit fit, CapeCut cut) => (fit.Hang(0).Z - fit.Sole) * cut.Length;

    /// <summary>The cloth lying flat: X across, Z down from the shoulders, its outside towards +Y.</summary>
    internal static Vector3 Rest(CapeFit fit, CapeCut cut, float across, float down) =>
        new(across * float.Lerp(fit.Shoulder * cut.Top, cut.Hem, MathF.Pow(down, .8f)), 0, -down * Length(fit, cut));

    /// <summary>The place in the world that everything is relative to.</summary>
    public Vector3 Origin => _origin;

    public int Nodes => _at.Length;

    /// <summary>Hang the cloth anew at the next frame: the wearer was put somewhere else.</summary>
    public void Reset() => _started = false;

    /// <summary>Move the place the cloth hung from: a wearer who runs on the spot feels the ground go by under them.</summary>
    public void Slide(Vector3 by) => _origin += by;

    /// <summary>Move on by one frame.</summary>
    /// <param name="skins">For each <see cref="CapeJoint"/>, from the bind pose to the world.</param>
    /// <param name="floor">The height the hem cannot go below.</param>
    /// <param name="coarse">Take longer steps, for a wearer far away.</param>
    public void Advance(ReadOnlySpan<Matrix4x4> skins, float dt, float floor, bool coarse = false)
    {
        if (!(dt >= 0) || !float.IsFinite(skins[0].M41 + skins[0].M42 + skins[0].M43))
            return;
        Vector3 origin = Vector3.Transform(_fit.Chest, skins[0]), moved = origin - _origin;
        // Teleporters, respawns and long gaps: nothing about the old place says how cloth should move here.
        if (_started && (dt > .25f || moved.LengthSquared() > 150 * 150 || dt > 0 && moved.Length() > 4500 * dt + 24))
            _started = false;
        Vector3 facingX = Vector3.TransformNormal(Vector3.UnitX, skins[0]), facingY = Vector3.TransformNormal(Vector3.UnitY, skins[0]);
        Pose(skins, origin);
        _floor = floor - origin.Z;
        if (!_started)
        {
            (_origin, _facingX, _facingY, _started, _left, _velocity) = (origin, facingX, facingY, true, 0, default);
            Array.Copy(_hang, _hung, _columns);
            Hang();
            return;
        }
        _origin = origin;
        if (dt <= 0)
            return;
        Turn(facingX, facingY, dt);
        (_facingX, _facingY) = (facingX, facingY);

        // Being sped up leaves the cloth behind. Network corrections and jump pads arrive as single frames of absurd
        // speed; smoothing and the limit make a firm tug of them.
        Vector3 speed = moved / dt, change = (speed - _velocity) * (1 - MathF.Exp(-dt / .05f));
        _velocity += change;
        change = Shorten(change, MaxPull * dt) * new Vector3(Inertia, Inertia, InertiaUp);
        for (int i = _columns; i < _at.Length; i++)
            _speed[i] -= change;

        float step = coarse ? Step * 2 : Step;
        _left += MathF.Min(dt, LongestFrame);
        int steps = (int)(_left / step);
        _left -= steps * step;
        if (steps == 0)
            return;
        for (int s = 1; s <= steps; s++)
        {
            for (int c = 0; c < _columns; c++)
                _at[c] = Vector3.Lerp(_hung[c], _hang[c], s / (float)steps);
            Move(step, coarse ? 3 : 4);
        }
        Array.Copy(_hang, _hung, _columns);
        _stride = step;
    }

    private static Vector3 Shorten(Vector3 v, float most) => v.Length() is var l && l > most ? v * (most / l) : v;

    private void Pose(ReadOnlySpan<Matrix4x4> skins, Vector3 origin)
    {
        for (int k = 0; k < _body.Length; k++)
        {
            CapeFit.Row row = _fit.Back[k];
            Matrix4x4 m = row.Share <= 0 ? skins[(int)row.Upper] : Matrix4x4.Lerp(skins[(int)row.Upper], skins[(int)row.Lower], row.Share);
            Vector3 left = CosmeticMesh.Unit(Vector3.TransformNormal(Vector3.UnitX, m), Vector3.UnitX);
            Vector3 back = Vector3.TransformNormal(Vector3.UnitY, m);
            back = CosmeticMesh.Unit(back - left * Vector3.Dot(back, left), Vector3.UnitY);
            _body[k] = (Vector3.Transform(row.Middle, m) - origin, left, back, default);
        }
        for (int k = 0; k + 1 < _body.Length; k++)
            _body[k].Down = _body[k + 1].Middle - _body[k].Middle;
        for (int i = 0; i < _limbs.Length; i++)
        {
            CapeFit.Limb limb = _fit.Limbs[i];
            Matrix4x4 m = skins[(int)limb.Joint];
            _limbs[i] = (Vector3.Transform(limb.From, m) - origin, Vector3.Transform(limb.To, m) - origin, limb.Radius);
        }
        _back = _body[^1].Back;
        for (int c = 0; c < _columns; c++)
        {
            Vector3 p = Vector3.Transform(_hangs[c], skins[0]);
            // The ends lie on the shoulders, which rise a little with the arms.
            float x = Across(c) * _cut.Top, arm = Math.Clamp((MathF.Abs(x) - .6f) / .4f, 0, 1) * .3f;
            if (arm > 0)
                p = Vector3.Lerp(p, Vector3.Transform(_hangs[c], skins[(int)(x > 0 ? CapeJoint.UpperArmL : CapeJoint.UpperArmR)]), arm);
            _hang[c] = p - origin;
        }
    }

    // Lay the cloth down the back.
    private void Hang()
    {
        for (int i = 0; i < _at.Length; i++)
        {
            if (i < _columns)
                _at[i] = _hang[i];
            else
            {
                float down = _rest[i - _columns].Z - _rest[i].Z, wide = _rest[i].X - _rest[i % _columns].X;
                Vector3 p = _at[i - _columns] - Vector3.UnitZ * down;
                Vector3 flat = _hang[i % _columns] + _body[0].Left * (wide * .6f);
                (p.X, p.Y) = (float.Lerp(p.X, flat.X, .5f), float.Lerp(p.Y, flat.Y, .5f));
                _at[i] = p;
                Collide(i);
            }
            _speed[i] = default;
        }
        for (int s = 0; s < 8; s++)
        {
            Move(Step, 4);
            Array.Clear(_speed);
        }
        Array.Copy(_at, _was, _at.Length);
    }

    // The cloth is dragged round with its wearer. Half of a turn it follows at once and the rest it catches up with;
    // of a turn faster than cloth can follow, all of the excess, so a flick of the mouse cannot wind it round the body.
    private void Turn(Vector3 x, Vector3 y, float dt)
    {
        float turn = MathF.Atan2(
            _facingX.X * x.Y - _facingX.Y * x.X + _facingY.X * y.Y - _facingY.Y * y.X,
            _facingX.X * x.X + _facingX.Y * x.Y + _facingY.X * y.X + _facingY.Y * y.Y);
        float own = Math.Clamp(turn * .5f, -FastestTurn * dt, FastestTurn * dt), carried = turn - own;
        if (MathF.Abs(carried) < 1e-6f)
            return;
        (float sin, float cos) = MathF.SinCos(carried);
        Vector3 Round(Vector3 v) => new(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos, v.Z);
        for (int i = _columns; i < _at.Length; i++)
            (_at[i], _was[i], _speed[i]) = (Round(_at[i]), Round(_was[i]), Round(_speed[i]));
    }

    private void Move(float h, int passes)
    {
        _time += h;
        Normals();
        Array.Copy(_at, _was, _at.Length);
        Vector3 wind = -_velocity * new Vector3(1, 1, .6f);
        float airy = MathF.Min(_velocity.Length(), 600);
        float keep = MathF.Exp(-1.3f * h);
        for (int i = _columns; i < _at.Length; i++)
        {
            int c = i % _columns, r = i / _columns;
            Vector3 v = _speed[i], n = _normal[i];
            // Slow broad waves that travel down the cloth, growing with speed. At rest there are none.
            float wave = MathF.Sin(_time * 5.1f - r * .75f + c * .35f) + .6f * MathF.Sin(_time * 8.3f - r * 1.1f - c * .6f);
            Vector3 air = wind - v;
            float through = Vector3.Dot(air, n);
            float hold = _cut.Drag / (1 + air.Length() / TopWind);
            Vector3 pull = (n * (through * .65f) + air * .35f) * hold + n * (wave * airy * .22f);
            pull.Z = MathF.Min(pull.Z, Lift) - _cut.Weight;
            v = (v + pull * h) * keep;
            _speed[i] = Shorten(v, MaxSpeed);
            _at[i] += _speed[i] * h;
            _touch[i] = false;
        }
        var links = _links;
        for (int pass = 0; pass < passes; pass++)
        {
            for (int l = 0; l < links.Length; l++)
            {
                ref readonly var link = ref links[l];
                (int a, int b) = (link.A, link.B);
                Vector3 d = _at[b] - _at[a];
                float far = d.Length(), off = far - link.Long;
                float share = off > 0 ? link.Pull : link.Push;
                if (share == 0 || far < 1e-4f)
                    continue;
                d *= off / far * share;
                if (a < _columns)
                    _at[b] -= d;
                else
                {
                    d *= .5f;
                    _at[a] += d;
                    _at[b] -= d;
                }
            }
            if (pass % 2 == 0 && pass != passes - 1)
                continue;
            for (int i = _columns; i < _at.Length; i++)
            {
                // However hard it is pulled, the cloth is no longer than it was cut.
                Vector3 from = _at[i % _columns];
                _at[i] = from + Shorten(_at[i] - from, _tether[i]);
                Collide(i);
            }
        }
        float per = 1 / h;
        for (int i = _columns; i < _at.Length; i++)
        {
            Vector3 v = Shorten((_at[i] - _was[i]) * per, MaxSpeed);
            _speed[i] = _touch[i] ? v * .8f : v;
        }
        // Heavy cloth moves in one piece: neighbours share a little of their speed, which also ends any shivering.
        for (int i = _at.Length - 1; i >= 2 * _columns; i--)
        {
            int c = i % _columns, wide = _cut.Wide;
            Vector3 near = _speed[i - _columns];
            int count = 1;
            if (c % wide > 0) { near += _speed[i - 1]; count++; }
            if (c % wide < wide - 1) { near += _speed[i + 1]; count++; }
            _speed[i] = Vector3.Lerp(_speed[i], near / count, .1f);
        }
    }

    private void Collide(int i)
    {
        Vector3 p = _at[i];
        // The back: how far out it is at this height and this far across.
        int k = 0, last = _body.Length - 1;
        while (k < last - 1 && Vector3.Dot(p - _body[k + 1].Middle, _body[k].Down) > 0)
            k++;
        ref readonly var upper = ref _body[k];
        ref readonly var lower = ref _body[k + 1];
        float t = Vector3.Dot(p - upper.Middle, upper.Down) / MathF.Max(upper.Down.LengthSquared(), 1e-4f);
        if (t > -.5f || k > 0)
        {
            t = Math.Clamp(t, 0, 1);
            Vector3 back = Vector3.Lerp(upper.Back, lower.Back, t), d = p - Vector3.Lerp(upper.Middle, lower.Middle, t);
            float x = (Vector3.Dot(d, upper.Left) + CapeFit.HalfSpan) / (2 * CapeFit.HalfSpan) * (CapeFit.Across - 1);
            x = Math.Clamp(x, 0, CapeFit.Across - 1.001f);
            int c = (int)x;
            float[] over = _fit.Back[k].Depth, under = _fit.Back[k + 1].Depth;
            float depth = float.Lerp(float.Lerp(over[c], over[c + 1], x - c), float.Lerp(under[c], under[c + 1], x - c), t) + Gap;
            float inside = depth - Vector3.Dot(d, back);
            if (inside > 0)
            {
                p += back * inside;
                _touch[i] = true;
            }
        }
        // The upper half can only meet arms and the lower part only legs.
        int row = i / _columns;
        for (int limb = row * 5 < _rows * 3 ? 0 : _arms, end = row * 3 < _rows ? _arms : _limbs.Length; limb < end; limb++)
        {
            ref readonly var one = ref _limbs[limb];
            (Vector3 a, Vector3 b, float radius) = (one.A, one.B, one.R);
            Vector3 along = b - a, d = p - a;
            float s = Math.Clamp(Vector3.Dot(d, along) / along.LengthSquared(), 0, 1), r = radius + Gap * .8f;
            d -= along * s;
            if (d.LengthSquared() >= r * r)
                continue;
            // Always out towards the back: cloth caught by a leg must not come out at the shin.
            float behind = Vector3.Dot(d, _back);
            d += _back * MathF.Max(0, r * .5f - behind);
            // Over a few steps rather than at once: a kicked cape swells, it does not jump.
            p = Vector3.Lerp(p, a + along * s + CosmeticMesh.Unit(d, _back) * r, .5f);
            _touch[i] = true;
        }
        if (p.Z < _floor)
        {
            p.Z = _floor;
            _touch[i] = true;
        }
        _at[i] = p;
    }

    private void Normals()
    {
        for (int i = _columns; i < _at.Length; i++)
        {
            (Vector3 across, Vector3 down) = Lines(_at, i);
            _normal[i] = CosmeticMesh.Unit(Vector3.Cross(across, down), _back);
        }
    }

    // Towards the wearer's left and towards the hem.
    private (Vector3 Across, Vector3 Down) Lines(Vector3[] at, int i)
    {
        int c = i % _columns, r = i / _columns, wide = _cut.Wide, within = c % wide;
        return (at[within < wide - 1 ? i + 1 : i] - at[within > 0 ? i - 1 : i],
            at[r < _rows - 1 ? i + _columns : i] - at[r > 0 ? i - _columns : i]);
    }

    /// <summary>Where a node is now, relative to <see cref="Origin"/>.</summary>
    public Vector3 Node(int i) => i < _columns ? _hang[i] : Vector3.Lerp(_was[i], _at[i], _left / _stride);

    /// <summary>For every node, from the flat cloth to its place relative to <see cref="Origin"/>.</summary>
    public void Frames(Span<Matrix4x4> into)
    {
        Vector3[] at = _normal; // free between steps
        for (int i = 0; i < at.Length; i++)
            at[i] = Node(i);
        for (int i = 0; i < at.Length; i++)
        {
            (Vector3 x, Vector3 z) = Lines(at, i);
            z = CosmeticMesh.Unit(-z, Vector3.UnitZ);
            x = CosmeticMesh.Unit(x - z * Vector3.Dot(x, z), Vector3.UnitX);
            Vector3 y = Vector3.Cross(z, x), rest = _rest[i];
            Vector3 to = at[i] - x * rest.X - y * rest.Y - z * rest.Z;
            into[i] = new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, to.X, to.Y, to.Z, 1);
        }
    }
}
