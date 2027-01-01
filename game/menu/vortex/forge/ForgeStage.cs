using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;
using Environment = Godot.Environment;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Isolated studio. Driven by VortexMenu.Tick, so leaving the workshop stops all drawing and posing.</summary>
internal sealed partial class ForgeStage : SubViewportContainer
{
    public readonly SubViewport View = new()
    {
        OwnWorld3D = true,
        TransparentBg = true,
        Msaa3D = Viewport.Msaa.Msaa4X,
        Scaling3DScale = 1.5f,
    };
    // A long lens keeps the proportions honest; the model is about 66 units tall, its soles near -25.
    private const float Lens = 19,
        Middle = 7,
        Whole = 76;
    private readonly Camera3D _camera = new()
    {
        Fov = Lens,
        Near = 8,
        Far = 1200,
    };
    private Vector2 _aim = new(0, Middle);
    private float _span = Whole;
    private readonly Node3D _turntable = new();
    private readonly List<FrameGroup> _groups = FrameGroups.Parse(
        MenuState.Vfs!.ReadText(ForgeMesh.Donor + ".framegroups")
    );
    private Skeleton3D? _skeleton;
    private Node3D? _body,
        _gun;
    private IqmData? _mesh;
    private PlayerModel? _player;
    private bool _restart = true;
    private readonly Entity _who = new() { Health = 100, MaxHealth = 100 };
    private readonly ModelInfo? _info = ModelInfoParser.Parse(
        MenuState.Vfs!.ReadText(ForgeMesh.Donor + "_0.txt")
    );
    private float _yaw = -68,
        _tilt,
        _frame;
    public bool Spin,
        Paused;
    private const int Idle = 7;
    private ForgeStance? _stance;
    private float _clock;
    public int Action = Idle;
    public bool Relaxed = true;
    private readonly List<(int Upper, int Fore, int Hand, float Side)> _arms = [];
    public string Weapon = "";
    public int Frames => _groups[Action].FrameCount;
    public float Frame
    {
        get => _frame;
        set => _frame = Mathf.Clamp(value, 0, Frames - 1);
    }

    public const float DefaultExposure = 1.25f;

    /// <summary>Studio camera tonemap exposure; batch captures can lower it so bright armour keeps panel detail.</summary>
    public float Exposure
    {
        get => _env is not null && IsInstanceValid(_env) ? _env.TonemapExposure : DefaultExposure;
        set
        {
            if (_env is not null && IsInstanceValid(_env))
                _env.TonemapExposure = Mathf.Clamp(value, 0.1f, 4f);
        }
    }

    private static Shader? _floorShader;
    private MeshInstance3D? _floor;
    private Environment? _env;
    private Sky? _sky;
    private PanoramaSkyMaterial? _skyMat;
    private bool _released;

    public ForgeStage()
    {
        Stretch = true;
        AddChild(View);
        // Edges of the transparent view are premultiplied; blending them any other way draws dark fringes.
        Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha };
        View.AddChild(_camera);
        View.AddChild(_turntable);
        _skyMat = new PanoramaSkyMaterial { Panorama = ForgeSkinShader.Studio };
        _sky = new Sky
        {
            SkyMaterial = _skyMat,
            RadianceSize = Sky.RadianceSizeEnum.Size256,
        };
        _env = new Environment
        {
            BackgroundMode = Environment.BGMode.ClearColor,
            Sky = _sky,
            AmbientLightSource = Environment.AmbientSource.Sky,
            AmbientLightEnergy = 1.15f,
            ReflectedLightSource = Environment.ReflectionSource.Sky,
            // Keeps paint at its own hue where light is strong; the sharper curves turn blue coats electric.
            TonemapMode = Environment.ToneMapper.Agx,
            TonemapExposure = DefaultExposure,
            AdjustmentEnabled = true,
            // The soft curve above also greys strong colors; a match, which has no such curve, shows them deep.
            AdjustmentSaturation = 1.3f,
            SsaoEnabled = true,
            SsaoRadius = 2.2f,
            SsaoIntensity = 1.5f,
            SsaoPower = 1.4f,
            // Only lamps are bright enough for it.
            GlowEnabled = true,
            GlowNormalized = false,
            GlowIntensity = .55f,
            GlowStrength = .9f,
            GlowBloom = 0,
            GlowBlendMode = Environment.GlowBlendModeEnum.Additive,
            GlowHdrThreshold = 1.6f,
            GlowHdrLuminanceCap = 6,
        };
        _camera.Environment = _env;
        void Light(float x, float y, string hex, float power, bool shadow = false, float gloss = 1) =>
            View.AddChild(
                new DirectionalLight3D
                {
                    RotationDegrees = new(x, y, 0),
                    LightColor = new Color(hex),
                    LightEnergy = power,
                    LightSpecular = gloss,
                    ShadowEnabled = shadow,
                    ShadowBlur = 3, // less, and a slanting edge shows the shadow map's steps
                    ShadowOpacity = .92f,
                    DirectionalShadowMode = DirectionalLight3D.ShadowMode.Orthogonal,
                    DirectionalShadowPancakeSize = 60,
                    LightAngularDistance = .6f, // wider lights leave visible grain in the soft edge
                }
            );
        Light(-40, 40, "fff4e6", 2.7f, true, .45f); // key
        Light(-8, -52, "c6d3e8", .85f, gloss: .3f); // fill
        Light(-35, 150, "cfe4ff", 2.2f, true, .5f); // rims
        Light(-14, -138, "dfe8f6", 1.35f, gloss: .5f); // the shadow side's edge, down to the boots
        _floor = new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = new(150, 150) },
            Position = new(0, Floor, 0),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = FloorMaterial(),
        };
        View.AddChild(_floor);
        Frame3D();
    }

    // One figure in a small view can afford the best shadow filter and a large map; both are shared with the game.
    private bool _own;

    private void Shadows(bool own)
    {
        if (_own == own)
            return;
        _own = own;
        if (!own)
        {
            ShadowSettings.Reapply();
            return;
        }
        RenderingServer.DirectionalSoftShadowFilterSetQuality(RenderingServer.ShadowQuality.SoftUltra);
        RenderingServer.DirectionalShadowAtlasSetSize(8192, true); // half of it for each lamp that throws one
    }

    // A test match hides the studio behind it and wants its own.
    public override void _Notification(int what)
    {
        if (what == NotificationVisibilityChanged || what == NotificationEnterTree)
            Shadows(IsVisibleInTree());
        else if (what == NotificationExitTree)
            Shadows(false);
        else if (what == NotificationPredelete)
            ReleaseResources();
    }

    /// <summary>
    /// Deterministically release the studio's skinned <see cref="ArrayMesh"/>es, <see cref="SubViewport"/>
    /// render targets, environment, and temporary materials on leaving Player Forge so uncollected C# mesh
    /// wrappers never keep ~500 MB of 4K ForgePaint textures pinned in VRAM across visits.
    /// </summary>
    public void ReleaseResources()
    {
        if (_released)
            return;
        _released = true;
        Shadows(false);
        // Release the attached weapon (and its per-instance Relight overrides) BEFORE tearing down _body,
        // because _gun is parented under _player.TagWeaponMarker inside _body's Skeleton3D subtree.
        ReleaseGun();
        Undress();
        DisposeBodyMeshes(_body);
        if (_player is not null && IsInstanceValid(_player))
            _player.Free();
        _player = null;
        _body = null;
        _mesh = null;
        _skeleton = null;
        if (_floor is not null && IsInstanceValid(_floor))
        {
            Mesh? floorMesh = _floor.Mesh;
            Material? floorMat = _floor.MaterialOverride;
            _floor.Mesh = null;
            _floor.MaterialOverride = null;
            if (floorMesh is not null && IsInstanceValid(floorMesh)) floorMesh.Dispose();
            if (floorMat is not null && IsInstanceValid(floorMat)) floorMat.Dispose();
        }
        if (IsInstanceValid(_camera))
            _camera.Environment = null;
        if (_env is not null && IsInstanceValid(_env))
        {
            _env.Sky = null;
            _env.Dispose();
        }
        if (_sky is not null && IsInstanceValid(_sky))
        {
            _sky.SkyMaterial = null;
            _sky.Dispose();
        }
        if (_skyMat is not null && IsInstanceValid(_skyMat))
        {
            // Never dispose ForgeSkinShader.Studio (shared process-lifetime studio reflection texture).
            _skyMat.Panorama = null;
            _skyMat.Dispose();
        }
        (_env, _sky, _skyMat) = (null, null, null);
        if (Material is { } canvasMat)
        {
            Material = null;
            if (IsInstanceValid(canvasMat)) canvasMat.Dispose();
        }
        // Disable Stretch before shrinking the child SubViewport so Godot accepts Size = Zero
        // and frees its 1.5x 4x-MSAA render target without a Stretch-enabled resize error.
        Stretch = false;
        if (IsInstanceValid(View))
        {
            View.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
            View.Size = Vector2I.Zero;
        }
    }

    // What is worn over the character: a choice beside it, never a part of it.
    public int Hat,
        Cape;
    private double _wearClock;
    private readonly List<ShaderMaterial> _wearLit = [];

    /// <summary>The character on the stage has a hat of its own, so no other goes on it.</summary>
    public bool HasOwnHat => _player is { TakesHat: false };

    private void Wear(float dt)
    {
        if (_player!.Wear(Hat, Cape))
        {
            // The match lights these from the map's light grid as well.
            DropWearLights();
            foreach (var node in _player.WornRoot?.FindChildren("*", nameof(MeshInstance3D), true, false) ?? [])
            {
                var mesh = (MeshInstance3D)node;
                for (int i = 0; i < mesh.GetSurfaceOverrideMaterialCount(); i++)
                {
                    if (mesh.GetActiveMaterial(i) is not ShaderMaterial old)
                        continue;
                    var lit = new ShaderMaterial { Shader = _cloth ??= new Shader { Code = Cloth } };
                    foreach (string map in new[] { "albedo_tex", "gloss_tex", "glow_tex", "pants_mask" })
                        if (old.GetShaderParameter(map).AsGodotObject() is Texture2D image)
                            lit.SetShaderParameter(map, image);
                    mesh.SetSurfaceOverrideMaterial(i, lit);
                    _wearLit.Add(lit);
                }
            }
            Tint();
        }
        _player.DriveCape(_wearClock += dt, _who.Velocity);
    }

    private void DropWearLights()
    {
        foreach (var node in _player?.WornRoot?.FindChildren("*", nameof(MeshInstance3D), true, false) ?? [])
        {
            var mesh = (MeshInstance3D)node;
            for (int i = 0; i < mesh.GetSurfaceOverrideMaterialCount(); i++)
                mesh.SetSurfaceOverrideMaterial(i, null);
        }
        foreach (var lit in _wearLit)
            lit.Dispose();
        _wearLit.Clear();
    }

    /// <summary>Take hat and cape off before the character goes: their meshes are shared with the game.</summary>
    private void Undress()
    {
        if (_player is null || !IsInstanceValid(_player))
            return;
        DropWearLights();
        _player.TakeOffWear();
    }

    private static Shader? _cloth;
    private const string Cloth = """
        shader_type spatial;
        uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
        uniform sampler2D gloss_tex : hint_default_black, filter_linear_mipmap_anisotropic;
        uniform sampler2D glow_tex : source_color, hint_default_black, filter_linear_mipmap;
        uniform sampler2D pants_mask : source_color, hint_default_black, filter_linear_mipmap;
        uniform vec3 tint : source_color = vec3(1.0);
        void fragment() {
            float gloss = dot(texture(gloss_tex, UV).rgb, vec3(0.333));
            ALBEDO = texture(albedo_tex, UV).rgb + texture(pants_mask, UV).rgb * tint;
            ROUGHNESS = mix(0.85, 0.3, smoothstep(0.05, 0.6, gloss));
            METALLIC = 0.5 * smoothstep(0.35, 0.8, gloss);
            EMISSION = texture(glow_tex, UV).rgb * tint * 1.6;
        }
        """;

    private void ReleaseGun()
    {
        DisposeGunOverrides(_gun);
        if (_gun is not null && IsInstanceValid(_gun))
        {
            _gun.GetParent()?.RemoveChild(_gun);
            _gun.Free();
        }
        _gun = null;
    }

    private static void DisposeBodyMeshes(Node3D? body)
    {
        if (body is null || !IsInstanceValid(body))
            return;
        foreach (Node node in body.FindChildren("*", nameof(MeshInstance3D), true, false))
        {
            var mi = (MeshInstance3D)node;
            if (!IsInstanceValid(mi))
                continue;
            Mesh? m = mi.Mesh;
            Skin? skin = mi.Skin;
            mi.Mesh = null;
            mi.Skin = null;
            if (m is not null && IsInstanceValid(m) && !IqmBuilder.IsShared(m)) m.Dispose();
            if (skin is not null && IsInstanceValid(skin) && !IqmBuilder.IsShared(skin)) skin.Dispose();
        }
    }

    private static void DisposeGunOverrides(Node3D? gun)
    {
        if (gun is null || !IsInstanceValid(gun))
            return;
        foreach (Node node in gun.FindChildren("*", nameof(MeshInstance3D), true, false))
        {
            var mi = (MeshInstance3D)node;
            if (!IsInstanceValid(mi))
                continue;
            int count = mi.GetSurfaceOverrideMaterialCount();
            int meshSurfaces = mi.Mesh is { } mesh && IsInstanceValid(mesh) ? mesh.GetSurfaceCount() : 0;
            for (int i = 0; i < count; i++)
            {
                Material? ov = mi.GetSurfaceOverrideMaterial(i);
                if (ov is not null)
                {
                    if (i < meshSurfaces)
                        mi.SetSurfaceOverrideMaterial(i, null);
                    if (IsInstanceValid(ov)) ov.Dispose();
                }
            }
        }
    }

    // Where the soles rest in the animations.
    private const float Floor = -24.6f;

    /// <summary>The dark disc a figure stands on, which fades out to nothing.</summary>
    internal static ShaderMaterial FloorMaterial() => new() { Shader = _floorShader ??= new Shader { Code = FloorCode } };

    private const string FloorCode =
        """
        shader_type spatial;
        render_mode blend_mix, depth_draw_never, specular_disabled, ambient_light_disabled;
        void fragment() {
            float r = length(UV - 0.5) * 2.0;
            ALBEDO = vec3(0.010, 0.011, 0.0125);
            ROUGHNESS = 0.6;
            // Gone before the near and the far plane would cut it off.
            ALPHA = 1.0 - smoothstep(0.10, 0.44, r);
        }
        """;

    /// <summary>How far the figure gets from the middle of the stage: a tail reaches further than a bent knee.</summary>
    private float _reach = 34;

    private void Frame3D()
    {
        float away = _span * .5f / MathF.Tan(Mathf.DegToRad(Lens * .5f));
        _camera.Position = new(_aim.X, _aim.Y, away);
        // The shadow map is spread over everything between the near and the far plane: keep them close to the figure.
        _camera.Near = MathF.Max(away - _reach, 2);
        _camera.Far = away + _reach;
        foreach (var node in View.GetChildren())
            if (node is DirectionalLight3D light)
                light.DirectionalShadowMaxDistance = _camera.Far;
    }

    private Color _team = Colors.White;

    /// <summary>The player's colour as a match would hand it to the kit materials.</summary>
    public Color Team
    {
        get => _team;
        set
        {
            _team = value;
            Tint();
        }
    }

    private static readonly StringName ShirtColor = "shirt_color",
        PantsColor = "pants_color",
        GlowMod = "glowmod";

    private void Tint()
    {
        if (_body == null)
            return;
        foreach (Node node in _body.FindChildren("*", "MeshInstance3D", true, false))
        {
            var mesh = (MeshInstance3D)node;
            mesh.SetInstanceShaderParameter(ShirtColor, _team);
            mesh.SetInstanceShaderParameter(PantsColor, _team);
            mesh.SetInstanceShaderParameter(GlowMod, _team);
        }
        if (_wearLit.Count == 0)
            return;
        // These always carry the player's colour, also while the outfit shows its own paint.
        var glow = _team;
        if (_team == Colors.White)
        {
            int value = PlayerColors.Unpack((int)MenuState.Cvars.GetFloat("_cl_color")).Glow;
            (float r, float g, float b) = CsqcModelAppearance.ColormapPaletteColor(value, true, 0);
            glow = new Color(r, g, b);
        }
        foreach (var lit in _wearLit)
            lit.SetShaderParameter("tint", glow);
    }

    /// <summary>The current view with a transparent background.</summary>
    public Image Shot()
    {
        var image = View.GetTexture().GetImage();
        image.Convert(Image.Format.Rgba8);
        var data = image.GetData();
        for (int i = 0; i < data.Length; i += 4)
        {
            int a = data[i + 3];
            if (a is 0 or 255)
                continue;
            for (int k = 0; k < 3; k++)
                data[i + k] = (byte)Math.Min(255, data[i + k] * 255 / a);
        }
        image.SetData(image.GetWidth(), image.GetHeight(), false, Image.Format.Rgba8, data);
        return image;
    }

    public void ShowModel(IqmData mesh, Dictionary<string, Material> materials)
    {
        var body = IqmBuilder.Build(
            mesh,
            MenuState.SharedAssets!.Assets,
            skipAnimations: true,
            previewMaterial: id => materials[id]
        );
        // Each change makes a new mesh of some twenty megabytes: let the old one go now, not when memory is next swept.
        // Release _gun BEFORE DisposeBodyMeshes(_body) because _gun is a descendant of _body (under TagWeaponMarker);
        // clearing _body's meshes first would strip _gun's Mesh and dispose the shared MD3 ArrayMesh, causing
        // DisposeGunOverrides to call SetSurfaceOverrideMaterial on a 0-surface instance.
        ReleaseGun();
        Undress();
        DisposeBodyMeshes(_body);
        if (_player is not null && IsInstanceValid(_player))
            _player.Free();
        _player = null;
        _mesh = mesh;
        _body = body;
        _reach = Math.Clamp(6 + mesh.Positions.Max(p => new System.Numerics.Vector2(p.X, p.Y).Length()), 34, 50);
        Frame3D();
        // The game's own poser: the same clips, weapon grip, legs and blending as in a match.
        _player = new PlayerModel { KeepSkeleton = true };
        _turntable.AddChild(_player);
        _player.Setup(mesh, _body, _groups, _info);
        _skeleton = IqmBuilder.FindSkeleton(_body);
        _stance = null;
        _restart = true;
        Tint();
        Arm(Weapon);
        _arms.Clear();
        foreach (string suffix in new[] { "_L", "_R" })
            _arms.Add(
                (
                    _skeleton!.FindBone("upperarm" + suffix),
                    _skeleton.FindBone("forearm" + suffix),
                    _skeleton.FindBone("hand" + suffix),
                    suffix == "_L" ? 1 : -1
                )
            );
        Advance(0, "");
    }

    /// <summary>glTF knows no custom shaders, so the file gets the model with standard materials.</summary>
    public void ExportGlb(string path, Dictionary<string, Material> materials)
    {
        if (_mesh == null)
            throw new IOException("Could not export the studio model.");
        using var exporter = new GltfDocument();
        using var state = new GltfState();
        var body = IqmBuilder.Build(
            _mesh,
            MenuState.SharedAssets!.Assets,
            skipAnimations: true,
            previewMaterial: id => materials[id]
        );
        try
        {
            if (
                exporter.AppendFromScene(body, state) != Error.Ok
                || exporter.WriteToFilesystem(state, path) != Error.Ok
            )
                throw new IOException("Could not export the studio model.");
        }
        finally
        {
            body.Free();
        }
    }

    public void Arm(string weapon)
    {
        ReleaseGun();
        Weapon = weapon;
        _gun =
            weapon == ""
                ? null
                : MenuState.SharedAssets!.LoadModel($"models/weapons/v_{weapon}.md3");
        _who.ActiveWeaponId = -1;
        for (int i = 0; i < Weapons.Count && _gun != null; i++)
            if (Weapons.ById(i).WorldModel == $"v_{weapon}.md3")
                _who.ActiveWeaponId = i;
        if (_gun != null)
        {
            _gun.Scale = Vector3.One * MenuState.Cvars.GetFloat("cl_player_weapon_scale");
            _player?.TagWeaponMarker?.AddChild(_gun);
            Relight(_gun);
        }
        _restart = true;
    }

    // The match lights a weapon from the map's light grid; here it takes the studio's lamps.
    private static Shader? _steel;

    private static void Relight(Node3D gun)
    {
        foreach (var node in gun.FindChildren("*", nameof(MeshInstance3D), true, false))
        {
            var mesh = (MeshInstance3D)node;
            if (mesh.Mesh is not { } m)
                continue;
            for (int i = 0; i < m.GetSurfaceCount(); i++)
            {
                if (mesh.GetActiveMaterial(i) is not ShaderMaterial old)
                    continue;
                var lit = new ShaderMaterial { Shader = _steel ??= new Shader { Code = Steel } };
                foreach (string map in new[] { "albedo_tex", "normal_tex", "gloss_tex", "glow_tex", "shirt_mask" })
                    if (old.GetShaderParameter(map).AsGodotObject() is Texture2D image)
                        lit.SetShaderParameter(map, image);
                mesh.SetSurfaceOverrideMaterial(i, lit);
            }
        }
    }

    private const string Steel = """
        shader_type spatial;
        uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
        uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap_anisotropic;
        uniform sampler2D gloss_tex : hint_default_black, filter_linear_mipmap_anisotropic;
        uniform sampler2D glow_tex : source_color, hint_default_black, filter_linear_mipmap;
        uniform sampler2D shirt_mask : hint_default_black, filter_linear_mipmap;
        void fragment() {
            vec3 skin = texture(albedo_tex, UV).rgb;
            float gloss = dot(texture(gloss_tex, UV).rgb, vec3(0.333));
            float light = dot(skin, vec3(0.299, 0.587, 0.114));
            // Skins made for the flat lights of a map carry their own shine; take most of it back out.
            ALBEDO = skin * mix(0.5, 0.62, light) + texture(shirt_mask, UV).rgb * vec3(0.20, 0.09, 0.012);
            METALLIC = smoothstep(0.6, 0.2, light) * 0.35;
            ROUGHNESS = mix(0.58, 0.26, smoothstep(0.05, 0.6, gloss));
            NORMAL_MAP = texture(normal_tex, UV).xyz;
            EMISSION = texture(glow_tex, UV).rgb * 1.6;
        }
        """;

    // Player speed, by movement clip of the donor's list: forward, left.
    private static readonly Dictionary<int, (float Ahead, float Left)> Going = new()
    {
        [4] = (150, 0),
        [13] = (360, 0),
        [14] = (-360, 0),
        [15] = (0, 360),
        [16] = (0, -360),
    };
    private static readonly Dictionary<int, AnimDecide.AnimUpperAction> Acting = new()
    {
        [0] = AnimDecide.AnimUpperAction.Die1,
        [1] = AnimDecide.AnimUpperAction.Die2,
        [2] = AnimDecide.AnimUpperAction.Draw,
        [9] = AnimDecide.AnimUpperAction.Pain1,
        [11] = AnimDecide.AnimUpperAction.Shoot,
        [12] = AnimDecide.AnimUpperAction.Taunt,
        [23] = AnimDecide.AnimUpperAction.Melee,
    };

    public void Advance(float dt, string moves, string stance = "")
    {
        Approach(dt);
        if (_mesh == null || _skeleton == null || _player == null)
            return;
        if (Spin)
            _yaw += dt * 32;
        _turntable.RotationDegrees = new(_tilt, _yaw, 0);
        var group = _groups[Action];
        float tempo = ForgeExport.Tempo(moves, Action);
        Acting.TryGetValue(Action, out var act);
        if (!Paused)
        {
            float next = _frame + dt * group.Fps * tempo;
            if (next >= Frames && !group.Loop)
                _restart = true;
            _frame = next % Frames;
        }
        var (ahead, left) = Going.GetValueOrDefault(Action);
        _who.Velocity = new(ahead, left, 0);
        _who.IsDucked = Action is 4 or 5 or 6;
        _who.Flags = Action is 5 or 8 ? 0 : EntFlags.OnGround;
        _who.Health = act is AnimDecide.AnimUpperAction.Die1 or AnimDecide.AnimUpperAction.Die2 ? 0 : 100;
        _who.UpperAction = (byte)act;
        _who.AnimActionTime = 0;
        float at = _frame / group.Fps;
        if (Paused || _restart)
        {
            // One exact moment, with nothing left of the pose before it.
            _player.Pose(_who, 0, isLocal: true, serverNow: at, blendTime: 0, moveBlend: 0);
            _player.Seek(at);
            _player.Pose(_who, 0, isLocal: true, serverNow: at, blendTime: 0, moveBlend: 0);
            _restart = false;
        }
        else
            _player.Pose(_who, dt * tempo, isLocal: true, serverNow: at);
        if (Relaxed && _gun == null && Action == Idle)
            (_stance ??= new(_skeleton)).Apply(Paused ? at : _clock += dt, stance == "" ? moves : stance);
        else if (Relaxed && _gun == null)
            RestArms(_skeleton);
        Wear(dt);
    }

    /// <summary>How far every joint is from the rest pose, one line each: its name, then a 3x4 matrix by rows.
    /// The armour tools keep cloth under its plates in this pose too (tools/playerforge/kit/clear.py).</summary>
    public void WritePose(string file)
    {
        if (_skeleton is not { } s)
            return;
        var lines = new List<string>();
        for (int i = 0; i < s.GetBoneCount(); i++)
        {
            var m = s.GetBoneGlobalPose(i) * s.GetBoneGlobalRest(i).AffineInverse();
            var at = s.GetBoneGlobalRest(i).Origin;
            lines.Add(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{s.GetBoneName(i)} {at.X} {at.Y} {at.Z} {m.Basis.X.X} {m.Basis.Y.X} {m.Basis.Z.X} {m.Origin.X} {m.Basis.X.Y} {m.Basis.Y.Y} {m.Basis.Z.Y} {m.Origin.Y} {m.Basis.X.Z} {m.Basis.Y.Z} {m.Basis.Z.Z} {m.Origin.Z}"
                )
            );
        }
        File.WriteAllLines(file, lines);
    }

    // The donor idle is a two-handed gun hold. For inspecting clothes, swing each
    // segment from its bind axis while retaining the animated shoulder and leg poses.
    private void RestArms(Skeleton3D skeleton)
    {
        var facing = new Basis(Vector3.Up, Mathf.Pi / 2);
        float breath = Mathf.Sin(_frame * Mathf.Tau / Frames) * .024f;
        foreach (var (upper, fore, hand, side) in _arms)
        {
            var shoulder = skeleton.GetBoneGlobalPose(upper).Origin;
            var u = skeleton.GetBoneGlobalRest(upper);
            var f = skeleton.GetBoneGlobalRest(fore);
            var h = skeleton.GetBoneGlobalRest(hand);
            Vector3 a = facing * (f.Origin - u.Origin),
                b = facing * (h.Origin - f.Origin);
            Vector3 aim = new Vector3(-.13f + breath, -1, -.32f * side).Normalized();
            Vector3 reach = new Vector3(.26f + breath, -1, -.055f * side).Normalized();
            Basis first = new Basis(new Quaternion(a.Normalized(), aim)) * facing;
            Basis second = new Basis(new Quaternion(b.Normalized(), reach)) * facing;
            Vector3 elbow = shoulder + aim * a.Length();
            skeleton.SetBoneGlobalPose(upper, new Transform3D(first * u.Basis, shoulder));
            skeleton.SetBoneGlobalPose(fore, new Transform3D(second * f.Basis, elbow));
            skeleton.SetBoneGlobalPose(
                hand,
                new Transform3D(second * h.Basis, elbow + reach * b.Length())
            );
        }
    }

    // Where the camera is on its way to: the turn of the figure, and the height and span of what is seen.
    private (float Yaw, float Y, float Span)? _way;

    /// <summary>Move to a view instead of jumping there. Any hand on the camera stops it.</summary>
    public void Glide(float yaw, float y = Middle, float span = Whole)
    {
        Spin = false;
        _way = (yaw - 90, y, span);
    }

    /// <summary>Turn the figure and keep the distance.</summary>
    public void Turn(float yaw) => Glide(yaw, _way?.Y ?? _aim.Y, _way?.Span ?? _span);

    /// <summary>Be where the camera is going, for a picture.</summary>
    public void Arrive()
    {
        Approach(10);
        _turntable.RotationDegrees = new(_tilt, _yaw, 0);
    }

    private void Approach(float dt)
    {
        if (_way is not { } way || dt <= 0)
            return;
        float near = 1 - MathF.Exp(-9 * dt),
            turn = MathF.IEEERemainder(way.Yaw - _yaw, 360);
        bool there = MathF.Abs(turn) < .2f && MathF.Abs(way.Y - _aim.Y) + MathF.Abs(way.Span - _span) + MathF.Abs(_aim.X) + MathF.Abs(_tilt) < .1f;
        if (there)
            near = 1;
        _yaw += turn * near;
        _tilt *= 1 - near;
        _aim = _aim.Lerp(new(0, way.Y), near);
        _span = Mathf.Lerp(_span, way.Span, near);
        Frame3D();
        if (there)
            _way = null;
    }

    public void Look(float yaw, float tilt = 0)
    {
        Spin = false;
        _way = null;
        _yaw = yaw - 90;
        _tilt = tilt;
    }

    /// <summary>Draw at a fixed size instead of the size on screen.</summary>
    public void Resolution(int width, int height)
    {
        Stretch = false;
        View.Size = new(width, height);
        View.Scaling3DScale = 2;
    }

    public void FocusOn(float y = Middle, float span = Whole, float x = 0)
    {
        _way = null;
        _aim = new(x, y);
        _span = span;
        Frame3D();
    }

    public override void _GuiInput(InputEvent input)
    {
        if (input is InputEventMouseMotion m)
        {
            if (m.ButtonMask.HasFlag(MouseButtonMask.Left) || m.ButtonMask.HasFlag(MouseButtonMask.Right))
                _way = null;
            if (m.ButtonMask.HasFlag(MouseButtonMask.Left))
            {
                Spin = false;
                _yaw += m.Relative.X * .42f;
                _tilt = Math.Clamp(_tilt + m.Relative.Y * .26f, -65, 65);
            }
            if (m.ButtonMask.HasFlag(MouseButtonMask.Right))
            {
                _aim += new Vector2(-m.Relative.X, m.Relative.Y) * _span / Math.Max(Size.Y, 1);
                Frame3D();
            }
        }
        if (input is InputEventMouseButton { Pressed: true } button)
        {
            if (button.DoubleClick)
            {
                FocusOn();
                Look(0);
            }
            if (button.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
            {
                _way = null;
                _span = Math.Clamp(
                    _span * (button.ButtonIndex == MouseButton.WheelUp ? .88f : 1.14f),
                    8,
                    132
                );
                Frame3D();
            }
        }
    }
}
