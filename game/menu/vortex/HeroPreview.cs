using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;
using VortexArena.Game.Menu.Stage;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The player on the profile page while a match is on. The menu's own scene (<see cref="MenuStage"/>) lives in the main
/// world and is put away then, so this is a small studio in a world of its own: nothing of the match is in it, and
/// nothing of it is in the match. It belongs to the menu that is open over the match and goes with it.
/// </summary>
/// <remarks>
/// <para>Each picture is asked for with <see cref="SubViewport.UpdateMode.Once"/> when <see cref="HeroPreviewPolicy"/>
/// says so. Hidden, it draws nothing and its node does not process.</para>
/// <para>Models are loaded on another thread by a loader each, as in <see cref="MenuStage"/>, and the last few are kept.
/// It leaves every setting that the renderer shares with the match alone, which is why its lamps throw no shadows.</para>
/// </remarks>
internal sealed partial class HeroPreview : Node, IPosableHero
{
    private const string Weapon = "models/weapons/v_nex.md3";
    // A long lens keeps the proportions honest. The player stands turned a little to the side.
    private const float Lens = 19f, Yaw = 22f, Glow = 2.2f, IdlePace = 0.6f;

    private sealed class Hero
    {
        public required PlayerModel Model;
        public required AssetLoader Loader;
        public required float TauntSeconds;
        public readonly Entity Body = new() { Health = 100f, MaxHealth = 100f };
        public readonly List<ShaderMaterial> Materials = new();
        public List<ShaderMaterial> Worn = new();
        /// <summary>What has to be freed with this model and is not in its loader's caches.</summary>
        public readonly HashSet<Resource> Owned = new();
        public int Color = -1;
        public double Now;
    }

    private readonly HeroPreviewPolicy _policy = new();
    private readonly HeroStanceMachine _stance = new();
    private readonly LatestRequest _request = new();
    private HeroTurntable _turntable = new();

    private readonly SubViewport _view;
    private readonly Camera3D _camera;
    private readonly List<Resource> _studio = new();
    private TextureRect? _screen;                       // the control of the page that shows the picture

    private readonly LruCache<MenuStage.HeroKey, Hero> _heroes;
    private AssetLoader? _spare;                        // emptied, for the next model
    private Hero? _hero;
    private MenuStage.HeroKey _wanted, _loading;
    private Task<MenuStage.HeroLoad>? _work;
    private int _color, _hat, _cape;
    private bool _pending, _released;

    /// <summary>Whether there is a renderer to draw with, and game data to draw.</summary>
    public static bool Possible => MenuState.Vfs is not null && DisplayServer.GetName() != "headless";

    public HeroStance Stance => _stance.Stance;
    public bool HeroHasOwnHat => _hero is { Model.TakesHat: false };

    /// <summary>The player is there to be seen. Until then the page shows the model's still picture.</summary>
    public bool Live => !_released && _hero is not null && _policy.Shown;

    public HeroPreview()
    {
        Name = "HeroPreview";
        _heroes = new(HeroPreviewPolicy.KeptModels, (_, old) => Drop(old));
        _view = new SubViewport
        {
            Name = "Studio",
            OwnWorld3D = true,
            TransparentBg = true,
            Msaa3D = Viewport.Msaa.Msaa4X,
            Scaling3DScale = 1.25f,
            GuiDisableInput = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
        };
        AddChild(_view);

        var sky = Own(new PanoramaSkyMaterial { Panorama = ForgeSkinShader.Studio });
        var env = Own(new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.ClearColor,
            Sky = Own(new Sky { SkyMaterial = sky, RadianceSize = Sky.RadianceSizeEnum.Size128 }),
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 1.1f,
            ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Agx,
            TonemapExposure = 1.25f,
            AdjustmentEnabled = true,
            AdjustmentSaturation = 1.3f, // As in the Player Forge: the soft curve greys strong colors.
        });
        _camera = new Camera3D { Fov = Lens, Near = 8f, Far = 1200f, Environment = env };
        _view.AddChild(_camera);
        Lamp(-40f, 40f, "fff4e6", 2.6f, 0.45f);         // key
        Lamp(-8f, -52f, "c6d3e8", 0.8f, 0.3f);          // fill
        Lamp(-35f, 150f, "cfe4ff", 2.2f, 0.5f);         // rims
        Lamp(-14f, -138f, "dfe8f6", 1.35f, 0.5f);
        _view.AddChild(new MeshInstance3D
        {
            Mesh = Own(new PlaneMesh { Size = new Vector2(150f, 150f) }),
            Position = new Vector3(0f, HeroPreviewFrame.Feet, 0f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = Own(ForgeStage.FloorMaterial()),
        });
    }

    // Not in the constructor: Godot turns processing on for every node that has a _Process when it gets ready.
    public override void _Ready() => SetProcess(_policy.Shown);

    private void Lamp(float x, float y, string color, float energy, float gloss) => _view.AddChild(new DirectionalLight3D
    {
        RotationDegrees = new Vector3(x, y, 0f), LightColor = new Color(color), LightEnergy = energy, LightSpecular = gloss, ShadowEnabled = false,
    });

    private T Own<T>(T resource) where T : Resource
    {
        _studio.Add(resource);
        return resource;
    }

    // ------------------------------------------------------------------------------------------- on the page

    private static CanvasItemMaterial? s_blend;

    /// <summary>A control that shows the picture once it is handed to <see cref="ShowOn"/>.</summary>
    public static TextureRect MakeScreen() => new()
    {
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        StretchMode = TextureRect.StretchModeEnum.Scale,
        MouseFilter = Control.MouseFilterEnum.Ignore,
        // Edges of the transparent view are premultiplied; blending them any other way draws dark fringes.
        Material = s_blend ??= new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha },
    };

    /// <summary>Draw on this control from now on, for as long as it can be seen; null for none.</summary>
    public void ShowOn(TextureRect? screen)
    {
        if (_released) return;
        if (!ReferenceEquals(screen, _screen))
        {
            if (IsInstanceValid(_screen))
            {
                _screen!.VisibilityChanged -= Sync;
                _screen.TreeExiting -= Leave;
                _screen.Texture = null;
            }
            _screen = screen;
            if (screen is not null)
            {
                screen.VisibilityChanged += Sync;
                screen.TreeExiting += Leave;
            }
        }
        Sync();
    }

    private void Leave() => ShowOn(null);

    private void Sync()
    {
        bool on = !_released && IsInsideTree() && IsInstanceValid(_screen) && _screen!.IsVisibleInTree();
        if (!_policy.Show(on)) return;
        SetProcess(on);
        // A picture asked for in this very frame is taken back too.
        if (!on) _view.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
        if (!on) HoldHero(false);
    }

    /// <summary>As the page finds them next time: facing it, at rest.</summary>
    public void Rest()
    {
        ShowOn(null);
        _turntable = new HeroTurntable();
        _stance.Trigger(HeroStance.Idle);
    }

    /// <summary>Another color, hat or cape alone changes the model that is there; nothing is loaded for it.</summary>
    public void SetHeroPreview(string model, int skin, int color, int hat = 0, int cape = 0)
    {
        if (_released) return;
        _color = color;
        if (_hat != hat || _cape != cape)
        {
            _hat = hat;
            _cape = cape;
            _policy.Changed();
        }
        if (_hero is not null) Tint(_hero);
        var key = new MenuStage.HeroKey(model.Length == 0 ? ForgeModels.Default : model, skin);
        if (key == _wanted) return;
        _wanted = key;
        _request.Cancel();                              // what is being loaded for an earlier choice stops at its next step
        _pending = true;
    }

    public void AddHeroYaw(float deltaRadians) => _turntable.Drag(deltaRadians);
    public void GlideHeroYaw(float deltaRadians) => _turntable.Glide(deltaRadians);
    public void HoldHero(bool held) => _turntable.Hold(held);
    public void ResetHeroYaw() => _turntable.Reset();
    public void TriggerHeroStance(HeroStance stance) => _stance.Trigger(stance);

    // ------------------------------------------------------------------------------------------- every frame

    public override void _Process(double delta)
    {
        using var _ = Prof.Sample("heropreview");
        if (!_policy.Shown) return;
        AdvanceLoad();
        bool turning = _turntable.Moving;
        _turntable.Advance((float)delta);
        if (_hero is not { } hero) return;
        Fit();
        if (!_policy.Advance((float)delta, turning, out float step)) return;
        Pose(hero, _stance.Stance == HeroStance.Idle ? step * IdlePace : step);
        _view.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        if (_screen!.Texture is null) _screen.Texture = _view.GetTexture();
    }

    /// <summary>The picture has as many pixels as the control that shows it.</summary>
    private void Fit()
    {
        var size = new Vector2I(Mathf.Max(2, Mathf.RoundToInt(_screen!.Size.X)), Mathf.Max(2, Mathf.RoundToInt(_screen.Size.Y)));
        if (_view.Size == size) return;
        _view.Size = size;
        (float span, float middle) = HeroPreviewFrame.For(size.X / (float)size.Y);
        _camera.Position = new Vector3(0f, middle, span * 0.5f / Mathf.Tan(Mathf.DegToRad(Lens * 0.5f)));
        _policy.Changed();
    }

    private void Pose(Hero hero, float dt)
    {
        if (hero.Model.Wear(_hat, _cape)) DressWear(hero);
        HeroMotion m = _stance.Advance(dt);
        Entity body = hero.Body;
        body.Velocity = m.Velocity;
        body.Flags = m.OnGround ? body.Flags | EntFlags.OnGround : body.Flags & ~EntFlags.OnGround;
        body.UpperAction = (byte)m.Action;
        body.AnimActionTime = m.ActionStart;
        // Player models face +X, the camera looks along -Z.
        hero.Model.Transform = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(Yaw - 90f) + _turntable.Yaw), new Vector3(0f, m.Height, 0f));
        hero.Model.Pose(body, dt, isLocal: true, serverNow: _stance.Clock);
        hero.Model.DriveCape(hero.Now += dt, body.Velocity);
    }

    // ----------------------------------------------------------------------------------------------- loading

    /// <summary>Take the next step towards the wanted model. One is loaded at a time, so a run of clicks costs one load.</summary>
    private void AdvanceLoad()
    {
        if (!_pending) return;
        if (_heroes.TryGet(_wanted, out Hero? kept)) { Present(kept); return; }
        if (_work is { } work)
        {
            if (!work.IsCompleted) return;
            _work = null;
            if (!work.IsCompletedSuccessfully)
            {
                GD.PrintErr($"[HeroPreview] player model '{_loading.Model}' could not be loaded: {work.Exception?.InnerException?.Message}");
                if (_loading == _wanted) _pending = false;
            }
            else if (_loading == _wanted && work.Result is { Stopped: false } load)
            {
                if (Build(load) is { } hero)
                {
                    Present(hero);
                    _heroes.Put(_wanted, hero);
                    return;
                }
                Empty(load.Loader, new HashSet<Resource>());
                _pending = false;
            }
            else
                Empty(work.Result.Loader, new HashSet<Resource>());
            if (!_pending) return;
        }
        if (MenuState.Vfs is not { } vfs) return;
        (AssetLoader? loader, _spare) = (_spare, null);
        MenuStage.HeroKey key = _loading = _wanted;
        int ticket = _request.Begin();
        MenuStage.HeroLoad Load() => MenuStage.LoadHero(vfs, loader, key, () => _request.IsCurrent(ticket), Weapon);
        // Without a renderer that takes textures from another thread the menu waits for it.
        _work = MenuState.SharedAssets is { } shared && !shared.Assets.SupportsParallelTextureUploads
            ? Task.FromResult(Load())
            : MenuStage.TrackWork(_ => Load());
        if (_work is null) _pending = false;            // the game is quitting
    }

    private Hero? Build(MenuStage.HeroLoad load)
    {
        if (load.Parse is not { } parse || load.Loader.BuildSkeletalModel(parse) is not { } parts) return null;
        var pm = new PlayerModel { Name = "Hero", Visible = false };
        _view.AddChild(pm);                             // before Setup: a mesh that enters the tree later drops its skeleton
        pm.Setup(parts.Iqm, parts.Root, parts.Groups, load.Info);
        var hero = new Hero { Model = pm, Loader = load.Loader, TauntSeconds = MenuStage.TauntLength(parts) ?? _stance.TauntSeconds };
        hero.Body.Flags |= EntFlags.OnGround;
        if (pm.TagWeaponMarker is { } hand && load.Loader.LoadModel(Weapon) is { } gun)
        {
            gun.Scale = Vector3.One * MenuState.Cvars.GetFloat("cl_player_weapon_scale");
            hand.AddChild(gun);
            foreach (MeshInstance3D mi in MenuStage.Meshes(gun)) MenuStage.AddMesh(hero.Owned, mi.Mesh);
        }
        hero.Materials.AddRange(MenuStage.DressFigure(pm, MenuStage.PlainSurface));
        hero.Owned.UnionWith(hero.Materials);
        return hero;
    }

    private void Present(Hero hero)
    {
        _pending = false;
        if (_hero is { } before && before != hero) before.Model.Visible = false;
        _hero = hero;
        hero.Now += 1;
        _stance.TauntSeconds = hero.TauntSeconds;
        Tint(hero);
        hero.Model.Visible = true;
        _policy.Changed();
    }

    private void Tint(Hero hero)
    {
        if (hero.Color == _color) return;
        hero.Color = _color;
        MenuStage.TintHero(hero.Materials, _color, Glow);
        MenuStage.TintHero(hero.Worn, _color, Glow);
        _policy.Changed();
    }

    private void DressWear(Hero hero)
    {
        List<ShaderMaterial> before = hero.Worn;
        hero.Worn = new();
        if (hero.Model.WornRoot is { } root)
        {
            foreach (MeshInstance3D mi in MenuStage.Meshes(root))
                for (int s = 0; s < mi.GetSurfaceOverrideMaterialCount(); s++) mi.SetSurfaceOverrideMaterial(s, null);
            hero.Worn = MenuStage.DressFigure(root, MenuStage.PlainSurface);
        }
        foreach (ShaderMaterial m in before) m.Dispose();
        hero.Color = -1;
        Tint(hero);
    }

    // ----------------------------------------------------------------------------------------------- freeing

    /// <summary>Forget all models: the Player Forge may write one of them anew, and needs the memory.</summary>
    public void Clear()
    {
        ShowOn(null);
        _request.Cancel();
        (_hero, _wanted, _loading, _pending) = (null, default, default, false);
        _heroes.Clear();
    }

    private void Drop(Hero hero)
    {
        hero.Model.Visible = false;
        hero.Model.QueueFree();
        hero.Owned.UnionWith(hero.Worn);
        Empty(hero.Loader, hero.Owned);
    }

    /// <summary>Empty a loader once the nodes that use its resources are gone, and keep one for the next model: reading
    /// the game's material scripts again would cost more than the model.</summary>
    private async void Empty(AssetLoader loader, HashSet<Resource> also)
    {
        if (!IsInsideTree()) return;
        SceneTree tree = GetTree();
        for (int i = 0; i < 2; i++) await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        loader.ReleaseResources(also);
        await MenuStage.DisposeAll(tree, also);
        if (!_released) _spare ??= loader;
    }

    /// <summary>The menu closes: stop drawing now, and give everything back over the next frames.</summary>
    public override void _ExitTree()
    {
        if (_released) return;
        ShowOn(null);
        _request.Cancel();
        _released = true;
        _view.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
        _camera.Environment = null;
        var all = new HashSet<Resource>(_studio);
        var loaders = new List<AssetLoader>();
        foreach (Hero hero in _heroes.Values)
        {
            loaders.Add(hero.Loader);
            all.UnionWith(hero.Owned);
            all.UnionWith(hero.Worn);
        }
        (_hero, _spare) = (null, null);
        _studio.Clear();
        FreeAll(GetTree(), all, loaders, _work);
        _work = null;
    }

    private static async void FreeAll(SceneTree tree, HashSet<Resource> all, List<AssetLoader> loaders, Task<MenuStage.HeroLoad>? work)
    {
        // The nodes go at the end of this frame. The other thread may still be filling its loader's caches.
        for (int i = 0; i < 2 || work is { IsCompleted: false }; i++) await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (work is { IsCompletedSuccessfully: true }) loaders.Add(work.Result.Loader);
        foreach (AssetLoader loader in loaders) loader.ReleaseResources(all);
        await MenuStage.DisposeAll(tree, all);
    }
}
