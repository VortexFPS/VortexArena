using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Menu;

namespace VortexArena.Game;

/// <summary>
/// A no-net <b>animation lab</b>: one player model run through a scripted routine
/// (<see cref="PlayerMotionScript"/>) on a gridded floor, seen from the side and from the front at once.
/// Boot it with <c>--model &lt;name&gt; --anim-lab &lt;routine&gt;</c>. Under Godot's
/// <c>--write-movie out.avi --fixed-fps 60</c> every run is frame-for-frame repeatable, so a change to the
/// animation can be judged against the footage from before it. The program quits when the routine ends.
/// <para><c>--anim-lab-csv &lt;file&gt;</c> also writes the joint positions of every frame, for measuring foot
/// slide and jerk.</para>
/// <para>The routine <c>weapons</c> is a picture instead: three guns in the hands of the model, near, further off and
/// far away through the game's own field of view, to judge <c>cl_player_weapon_scale</c>.</para>
/// </summary>
public sealed partial class AnimLab : Control
{
    public string ModelName { get; set; } = "erebus";
    public string Routine { get; set; } = "run";
    public string? CsvPath { get; set; }
    public VirtualFileSystem? SharedVfs { get; set; }

    private static readonly string[] Tracked =
        { "spine1", "head", "lowerleg_L", "lowerleg_R", "foot_L", "foot_R", "toe_L", "toe_R", "bip01 r hand" };

    private readonly Entity _entity = new();
    private readonly List<(Camera3D Camera, Vector3 Offset)> _cameras = new();
    private readonly int[] _bones = new int[Tracked.Length];
    private PlayerMotionScript _script = null!;
    private PlayerModel? _model;
    private Node3D _scene = null!;
    private Label _label = null!;
    private StringBuilder? _csv;
    private float _time, _cameraHeight;
    private Vector3 _focus;
    private bool _routineOfDeaths;
    private int _frame;
    private bool _procedural = true;
    private AssetLoader? _assets;
    private readonly RagdollStage _ragdolls = new();
    private Node3D? _gun;
    private int _gunId = -1;
    private float _gunScale = 1f;

    private static readonly string[] Arsenal = { "vortex", "devastator", "crylink" };

    public override void _Ready()
    {
        GetTree().Root.FindChild("FrameProfiler", recursive: true, owned: false)?.QueueFree();
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _procedural = MenuState.Cvars.GetFloat("cl_player_procedural_motion") != 0f;
        _gunScale = PlayerAnimation.HeldWeaponScale = Mathf.Clamp(MenuState.Cvars.GetFloat("cl_player_weapon_scale"), 0.4f, 1.5f);
        _script = PlayerMotionScript.Named(Routine);
        _script.Arsenal = Array.ConvertAll(Arsenal, name => Weapons.ByName(name)!.RegistryId);
        if (Routine == "weapons" && SharedVfs is not null)
        {
            CompareWeapons(new AssetLoader(SharedVfs));
            return;
        }
        _ragdolls.Trace = _script.Solid;
        _script.Killed = hit => _ragdolls.Hit(_entity.Index, hit);
        if (MenuState.Cvars.GetFloat("cl_ragdoll") == 0f) _ragdolls.Most = 0;
        _script.Advance(0f, _entity);
        _cameraHeight = _entity.Origin.Z;

        _routineOfDeaths = Routine.StartsWith("die", StringComparison.Ordinal);
        World3D world = AddView(null, _routineOfDeaths ? new Vector3(0f, 40f, 190f) : new Vector3(0f, 6f, 235f), 0f);
        AddView(world, _routineOfDeaths ? new Vector3(Routine == "dieplaces" ? -115f : 115f, 95f, 115f) : new Vector3(165f, 45f, 140f), 0.5f);
        _label = new Label { Position = new Vector2(16f, 10f) };
        _label.AddThemeFontSizeOverride("font_size", 26);
        AddChild(_label);

        string path = ModelName.Contains('/') ? ModelName : $"models/player/{ModelName}.iqm";
        _assets = SharedVfs is null ? null : new AssetLoader(SharedVfs);
        if (_assets?.LoadSkeletalModel(path, 0) is not { } parts)
        {
            GD.PrintErr($"[AnimLab] cannot load '{path}'.");
            GetTree().Quit(1);
            return;
        }
        _model = new PlayerModel { Name = "Model" };
        _scene.AddChild(_model); // before Setup: skinning binds to instances that are already in the tree
        _model.Setup(parts.Iqm, parts.Root, parts.Groups, parts.Info);
        if (Loaders.Models.IqmBuilder.FindSkeleton(parts.Root) is { } skeleton)
            for (int i = 0; i < Tracked.Length; i++)
                _bones[i] = skeleton.FindBone(Tracked[i]);
        if (CsvPath is not null)
        {
            _csv = new StringBuilder("frame,time,label,ground,ox,oy,oz,vx,vy,vz,yaw");
            foreach (string bone in Tracked)
                _csv.Append(CultureInfo.InvariantCulture, $",{bone}.x,{bone}.y,{bone}.z");
            _csv.AppendLine();
        }
        CaptureGate.MarkReady();
    }

    // A gun to hold on to, so that the grip can be judged too.
    private void Arm()
    {
        int id = _entity.DisplayWeaponId;
        if (id == _gunId || _model?.TagWeaponMarker is not { } hand || _assets is null) return;
        _gunId = id;
        _gun?.QueueFree();
        _gun = _assets.LoadModel($"models/weapons/{Weapons.ById(id).WorldModel}");
        if (_gun is null) return;
        _gun.Scale = Vector3.One * _gunScale;
        hand.AddChild(_gun);
    }

    // One row for each gun: its holder from the side and close by, then turned toward the viewer at two distances.
    // Every box shows as much as the same piece of a full screen does in the game, so sizes are what a player sees.
    private void CompareWeapons(AssetLoader assets)
    {
        SetProcess(false);
        var world = new World3D();
        for (int row = 0; row < Arsenal.Length; row++)
        {
            Weapon weapon = Weapons.ByName(Arsenal[row])!;
            for (int column = 0; column < 3; column++)
            {
                float left = column / 3f, top = row / (float)Arsenal.Length;
                var box = new SubViewportContainer
                {
                    Stretch = true, AnchorLeft = left, AnchorRight = left + 1f / 3f, AnchorTop = top,
                    AnchorBottom = top + 1f / Arsenal.Length, OffsetRight = -3f, OffsetBottom = -3f,
                };
                var view = new SubViewport { Msaa3D = Viewport.Msaa.Msaa4X, World3D = world };
                box.AddChild(view);
                AddChild(box);
                if (row + column == 0)
                {
                    _scene = new Node3D { Name = "Scene" };
                    view.AddChild(_scene);
                    BuildStage();
                }
                var at = new Vector3(column * 1600f, 24f, row * -1700f);
                float distance = column switch { 0 => 150f, 1 => 300f, _ => 600f };
                if (assets.LoadSkeletalModel($"models/player/{ModelName}.iqm", 0) is { } parts)
                {
                    var player = new PlayerModel();
                    _scene.AddChild(player);
                    player.Setup(parts.Iqm, parts.Root, parts.Groups, parts.Info);
                    player.Position = at;
                    player.Rotation = new Vector3(0f, column switch { 0 => 0f, 1 => -0.9f, _ => -0.6f }, 0f);
                    var body = new Entity { ActiveWeaponId = weapon.RegistryId, SwitchingWeapon = -1, Health = 100f, MaxHealth = 100f };
                    body.Flags |= EntFlags.OnGround;
                    for (int i = 0; i < 30; i++) player.Pose(body, 1f / 60f, isLocal: true, serverNow: i / 60f, proceduralLegs: _procedural);
                    if (assets.LoadModel($"models/weapons/{weapon.WorldModel}") is { } gun && player.TagWeaponMarker is { } hand)
                    {
                        gun.Scale = Vector3.One * _gunScale;
                        hand.AddChild(gun);
                    }
                }
                var camera = new Camera3D { Fov = 28f, Near = 4f, Far = 1500f, Current = true };
                view.AddChild(camera);
                camera.LookAtFromPosition(at + new Vector3(column == 0 ? 14f : 0f, 0.12f * distance, distance), at + new Vector3(column == 0 ? 14f : 0f, 7f, 0f), Vector3.Up);
                var label = new Label
                {
                    Text = string.Format(CultureInfo.InvariantCulture, "{0}, {1:0} units away, size {2:0.00}", weapon.NetName.Capitalize(), distance, _gunScale),
                    AnchorLeft = left, AnchorRight = left, AnchorTop = top, AnchorBottom = top + 1f / Arsenal.Length, OffsetLeft = 10f,
                    OffsetBottom = -8f, VerticalAlignment = VerticalAlignment.Bottom,
                };
                label.AddThemeFontSizeOverride("font_size", 20);
                label.AddThemeConstantOverride("outline_size", 8);
                label.AddThemeColorOverride("font_outline_color", Colors.Black);
                AddChild(label);
            }
        }
        CaptureGate.MarkReady();
    }

    private World3D AddView(World3D? shared, Vector3 offset, float left)
    {
        var box = new SubViewportContainer
        {
            Stretch = true, AnchorLeft = left, AnchorRight = left + 0.5f, AnchorBottom = 1f,
            OffsetRight = left == 0f ? -2f : 0f,
        };
        var view = new SubViewport { Msaa3D = Viewport.Msaa.Msaa4X, World3D = shared ?? new World3D() };
        box.AddChild(view);
        AddChild(box);
        var camera = new Camera3D { Fov = 30f, Near = 4f, Far = 4000f, Current = true };
        view.AddChild(camera);
        _cameras.Add((camera, offset));
        if (shared is null)
        {
            _scene = new Node3D { Name = "Scene" };
            view.AddChild(_scene);
            BuildStage();
        }
        return view.World3D;
    }

    public override void _Process(double delta)
    {
        if (_model is null) return;
        float dt = (float)delta;
        if (_frame > 0) { _script.Advance(dt, _entity); _time += dt; }
        _ragdolls.NextFrame(dt);
        Arm();
        if (_gun is not null) _gun.Visible = _entity.DeadState == DeadFlag.No; // the dead drop theirs
        var origin = _entity.Origin;
        _model.Position = new Vector3(origin.X, origin.Z, -origin.Y);
        _model.Rotation = new Vector3(0f, Mathf.DegToRad(_entity.Angles.Y), 0f);
        _model.Pose(_entity, _frame > 0 ? dt : 0f, serverNow: _time, proceduralLegs: _procedural, ground: _script.Trace, ragdolls: _ragdolls);

        var watch = new Vector3(origin.X, origin.Z, -origin.Y);
        if (_entity.DeadState != DeadFlag.No && _model.TryGetBoneGlobalPose(_bones[0], out Transform3D hips))
            watch = _model.Transform * hips.Origin + new Vector3(0f, 8f, 0f); // the body may land some way from its corpse
        // Trails a dying body smoothly, but never by so much that a fast one leaves the picture.
        _focus = _frame == 0 || !_routineOfDeaths ? watch : watch + (_focus.Lerp(watch, 1f - Mathf.Exp(-9f * dt)) - watch).LimitLength(18f);
        _cameraHeight = Mathf.Lerp(_cameraHeight, watch.Y, 1f - Mathf.Exp(-(_routineOfDeaths ? 6f : 14f) * dt));
        if (_routineOfDeaths) _cameraHeight = Mathf.Clamp(_cameraHeight, watch.Y - 14f, watch.Y + 14f);
        var focus = new Vector3(_focus.X, _cameraHeight + 1f, _focus.Z);
        foreach (var (camera, offset) in _cameras)
            camera.LookAtFromPosition(focus + offset, focus, Vector3.Up);
        _label.Text = string.Format(CultureInfo.InvariantCulture, "{0}  {1:F2}s  {2}  {3:F0} u/s  {4}",
            Routine, _time, _script.Current.Label, new Vector2(_entity.Velocity.X, _entity.Velocity.Y).Length(),
            _model.LegsAreProcedural ? "procedural" : "clips only");
        Record();
        _frame++;
        if (_script.Finished) Finish();
    }

    private void Record()
    {
        if (_csv is null) return;
        var o = _entity.Origin;
        var v = _entity.Velocity;
        _csv.Append(CultureInfo.InvariantCulture, $"{_frame},{_time:F4},{_script.Current.Label},{(_entity.OnGround ? 1 : 0)}");
        _csv.Append(CultureInfo.InvariantCulture, $",{o.X:F3},{o.Y:F3},{o.Z:F3},{v.X:F2},{v.Y:F2},{v.Z:F2},{_entity.Angles.Y:F2}");
        foreach (int bone in _bones)
        {
            _model!.TryGetBoneGlobalPose(bone, out Transform3D pose);
            Vector3 p = _model.Transform * pose.Origin; // IQM player scenes add no transform of their own
            _csv.Append(CultureInfo.InvariantCulture, $",{p.X:F3},{-p.Z:F3},{p.Y:F3}");
        }
        _csv.AppendLine();
    }

    private void Finish()
    {
        if (_csv is not null) File.WriteAllText(CsvPath!, _csv.ToString());
        SetProcess(false);
        GetTree().Quit();
    }

    // A floor strip following the routine's height profile, with a 16-unit grid fixed to the world so that a
    // sliding foot shows against it.
    private void BuildStage()
    {
        float half = Routine == "weapons" ? 6000f : 1600f;
        const float from = -2400f, to = 4000f, cell = 4f;
        var tool = new SurfaceTool();
        tool.Begin(Mesh.PrimitiveType.Triangles);
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
        {
            foreach (Vector3 p in new[] { a, b, c, a, c, d }) { tool.SetNormal(normal); tool.AddVertex(p); }
        }
        float start = from; // first X not covered yet; everything from here to the current cell is level
        for (float x = from; x < to; x += cell)
        {
            float h = _script.Height(x + 0.01f), end = _script.Height(x + cell - 0.01f), next = _script.Height(x + cell + 0.01f);
            if (h == end && end == next && x + cell < to) continue;
            if (x > start)
                Quad(new(start, h, -half), new(x, h, -half), new(x, h, half), new(start, h, half), Vector3.Up);
            Quad(new(x, h, -half), new(x + cell, end, -half), new(x + cell, end, half), new(x, h, half),
                new Vector3(-(end - h) / cell, 1f, 0f).Normalized());
            if (Mathf.Abs(next - end) > 0.5f)
                Quad(new(x + cell, end, -half), new(x + cell, next, -half), new(x + cell, next, half), new(x + cell, end, half),
                    next > end ? Vector3.Left : Vector3.Right);
            start = x + cell;
        }
        var shader = new Shader
        {
            Code = """
                shader_type spatial;
                render_mode cull_disabled;
                varying vec3 at;
                void vertex() { at = VERTEX; }
                void fragment() {
                    vec2 cell = at.xz / 16.0;
                    vec2 line = smoothstep(vec2(0.0), fwidth(cell) * 1.5, abs(fract(cell - 0.5) - 0.5));
                    float check = mod(floor(cell.x) + floor(cell.y), 2.0);
                    ALBEDO = mix(vec3(0.16, 0.17, 0.19), mix(vec3(0.34, 0.36, 0.40), vec3(0.42, 0.44, 0.47), check),
                        min(line.x, line.y));
                    ROUGHNESS = 0.95;
                }
                """,
        };
        _scene.AddChild(new MeshInstance3D { Mesh = tool.Commit(), MaterialOverride = new ShaderMaterial { Shader = shader } });
        _scene.AddChild(new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-58f, 25f, 0f), ShadowEnabled = true, LightEnergy = 1.2f,
            DirectionalShadowMaxDistance = 700f,
        });
        _scene.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-20f, 150f, 0f), LightEnergy = 0.35f });
        _scene.AddChild(new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color,
                BackgroundColor = new Color(0.62f, 0.68f, 0.76f),
                AmbientLightSource = Godot.Environment.AmbientSource.Color,
                AmbientLightColor = new Color(0.75f, 0.78f, 0.85f),
                AmbientLightEnergy = 1.3f,
                TonemapMode = Godot.Environment.ToneMapper.Linear,
            },
        });
    }
}
