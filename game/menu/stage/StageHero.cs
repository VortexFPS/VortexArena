using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Client;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// The player in the middle of the scene: whoever the player of the game is, in their colors. The model is loaded on
/// another thread while the one before it stays up, and the last few are kept, so that going back to one is instant. The
/// profile page turns them and has them move; everywhere else they stand still.
/// </summary>
/// <remarks>Every model has a loader of its own, because that is what can be emptied: when a model falls out of the kept
/// ones, everything its loader made is its alone and is freed with it. Emptied loaders are used again.</remarks>
public sealed partial class MenuStage : IPosableHero
{
    private const int HeroesKept = 6, TauntGroup = 12;
    private const string ModelCvar = "_cl_playermodel", SkinCvar = "_cl_playerskin", ColorCvar = "_cl_color";

    internal readonly record struct HeroKey(string Model, int Skin);

    private sealed class Hero
    {
        public required HeroKey Key;
        public required PlayerModel Model;
        public required AssetLoader Loader;
        public required float TauntSeconds;
        public readonly Entity Body = new() { Health = 100f, MaxHealth = 100f };
        public readonly List<ShaderMaterial> Materials = new();
        public int Color = -1;
        /// <summary>What the scene's lamps light the hat and the cape with. Made again when either changes.</summary>
        public List<ShaderMaterial> Worn = new();
        /// <summary>The cape's clock. Cloth falls at its real speed, also where the player hardly moves.</summary>
        public double Now;
    }

    /// <param name="Stopped">Another model was wanted before this one was ready.</param>
    internal sealed record HeroLoad(AssetLoader Loader, AssetLoader.SkeletalModelParse? Parse, ModelInfo? Info, bool Stopped = false);

    private LruCache<HeroKey, Hero>? _heroes;
    private readonly Stack<AssetLoader> _heroLoaders = new();
    private readonly HashSet<AssetLoader> _recycling = new();
    private readonly LatestRequest _heroRequest = new();
    private readonly HeroStanceMachine _stance = new();
    private HeroTurntable _turntable = new();
    private Hero? _hero;                            // the one on screen
    private HeroKey _heroWanted;
    private int _heroColor, _heroHat, _heroCape;
    private bool _heroPreview, _heroPending;
    private int _heroCvars = int.MinValue;
    private Task<HeroLoad>? _heroWork;
    private HeroKey _heroWorkKey;
    private float _frameX, _frameWanted;

    /// <summary>What the player is doing. One-time stances fall back to Idle by themselves.</summary>
    public HeroStance Stance => _stance.Stance;
    public float HeroYaw => _turntable.Yaw;
    /// <summary>The scene is, or is about to be, a real one with the player in it rather than a picture.</summary>
    public bool Live => _building || _quality > Still;
    /// <summary>A model is being loaded; the one before it is still on screen.</summary>
    public bool HeroLoading => _heroPending;
    /// <summary>The player is really there: not a picture of the scene, and not a scene that is still being made.</summary>
    /// <summary>The character on screen was made in the Player Forge with a hat of its own, so no other goes on it.</summary>
    public bool HeroHasOwnHat => _hero is { Model.TakesHat: false };
    public bool HeroOnScreen => _built && _quality > Still && !_paused && _hero is not null;

    // ---------------------------------------------------------------------------------------- for the pages

    /// <summary>Show this player instead of the one in the settings, until <see cref="ClearHeroPreview"/>. Another color
    /// alone changes the materials of the model that is there.</summary>
    /// <param name="color">As in <c>_cl_color</c>.</param>
    /// <param name="hat">A number from <see cref="PlayerCosmetics.Hats"/>, 0 for none.</param>
    /// <param name="cape">The same for a cape.</param>
    public void SetHeroPreview(string model, int skin, int color, int hat = 0, int cape = 0)
    {
        _heroPreview = true;
        (_heroHat, _heroCape) = (hat, cape);
        WantHero(model, skin, color);
    }

    /// <summary>Back to the player's own model and colors.</summary>
    public void ClearHeroPreview()
    {
        _heroPreview = false;
        _heroCvars = int.MinValue;
        FollowSettings();
    }

    /// <summary>Turn the player now, as a drag does: they keep turning a little.</summary>
    public void AddHeroYaw(float deltaRadians) => _turntable.Drag(deltaRadians);
    /// <summary>Turn the player over the next moments, as a button does.</summary>
    public void GlideHeroYaw(float deltaRadians) => _turntable.Glide(deltaRadians);
    /// <summary>Whether the player is held by the mouse.</summary>
    public void HoldHero(bool held) => _turntable.Hold(held);
    public void ResetHeroYaw() => _turntable.Reset();
    public void TriggerHeroStance(HeroStance stance) => _stance.Trigger(stance);

    /// <summary>Where on the screen the player stands: 0 is the middle, -1 and 1 the edges. For pages that leave a window
    /// open for them.</summary>
    public void FrameHero(float x, bool instant = false)
    {
        _frameWanted = x;
        if (instant) _frameX = x;
    }

    /// <summary>As every page but the profile has them: the player's own looks, in the middle, facing the page, at rest.</summary>
    /// <param name="instant">Nobody saw them before: there is nothing to turn back from.</param>
    public void RestHero(bool instant = false)
    {
        ClearHeroPreview();
        TriggerHeroStance(HeroStance.Idle);
        FrameHero(0f, instant);
        if (instant) _turntable = new HeroTurntable(); else ResetHeroYaw();
    }

    // --------------------------------------------------------------------------------------------- choosing

    private void FollowSettings()
    {
        int version = MenuState.Cvars.ChangeVersion;
        if (_heroPreview || version == _heroCvars && version != 0) return;
        _heroCvars = version;
        _heroHat = PlayerCosmetics.HatId(MenuState.Cvars.GetString(PlayerCosmetics.HatCvar));
        _heroCape = PlayerCosmetics.CapeId(MenuState.Cvars.GetString(PlayerCosmetics.CapeCvar));
        WantHero(MenuState.Cvars.GetString(ModelCvar), (int)MenuState.Cvars.GetFloat(SkinCvar), (int)MenuState.Cvars.GetFloat(ColorCvar));
    }

    private void WantHero(string model, int skin, int color)
    {
        _heroColor = color;
        if (_hero is not null) Tint(_hero);
        var key = new HeroKey(model.Length == 0 ? ForgeModels.Default : model, skin);
        if (key == _heroWanted) return;
        _heroWanted = key;
        // Whatever is being loaded for an earlier choice stops at its next step.
        _heroRequest.Cancel();
        _heroPending = true;
        AdvanceHeroLoad();
    }

    /// <summary>Take the next step towards the wanted model: show it when it is kept, build it when it has been loaded, or
    /// start to load it. One is loaded at a time, so a run of clicks costs one load and not ten.</summary>
    private void AdvanceHeroLoad()
    {
        if (!_heroPending || _released || _paused || _assets is null) return;
        if (_quality <= Still && !_building) return;                    // pictures have no player to dress
        if (_heroes is not null && _heroes.TryGet(_heroWanted, out Hero? kept)) { ShowHero(kept); return; }
        if (_heroWork is { } work)
        {
            if (!work.IsCompleted) return;
            // The weapon and the materials' noise come from the scene, which another thread may still be preparing.
            if (_heroWorkKey == _heroWanted && _noise is null) return;
            _heroWork = null;
            if (!work.IsCompletedSuccessfully)
            {
                GD.PrintErr($"[MenuStage] player model '{_heroWorkKey.Model}' could not be loaded: {work.Exception?.InnerException?.Message}");
                if (_heroWorkKey == _heroWanted) _heroPending = false;
            }
            else if (_heroWorkKey == _heroWanted && work.Result is { Stopped: false } load)
            {
                if (load.Parse is { } parse && BuildHero(_heroWanted, load, parse) is { } hero)
                {
                    ShowHero(hero);
                    (_heroes ??= new(HeroesKept, (_, old) => DropHero(old))).Put(_heroWanted, hero);
                    return;
                }
                Recycle(load.Loader);
                _heroPending = false;
            }
            else
                Recycle(work.Result.Loader);
            if (!_heroPending) return;
        }
        StartHeroLoad();
    }

    private void StartHeroLoad()
    {
        // Another thread and the scene's own work both need the graphics card's memory: without a real one, wait for this one.
        bool parallel = _assets.Assets.SupportsParallelTextureUploads;
        if (!_heroLoaders.TryPop(out AssetLoader? loader) && !parallel) loader = new AssetLoader(SharedVfs!);
        HeroKey key = _heroWorkKey = _heroWanted;
        int ticket = _heroRequest.Begin();
        _heroWork = parallel
            ? Track(_ => LoadHero(SharedVfs!, loader, key, () => _heroRequest.IsCurrent(ticket)))
            : Task.FromResult(LoadHero(SharedVfs!, loader, key, () => _heroRequest.IsCurrent(ticket)));
        if (_heroWork is null) _heroPending = false;    // the game is quitting
    }

    /// <summary>Another thread: read the model, or the default one when it cannot be read, and its textures.</summary>
    /// <param name="wanted">Whether this is still the model to load; asked between the steps.</param>
    /// <param name="weapon">A weapon model to have ready as well, for a hero whose weapon comes from the same loader.</param>
    internal static HeroLoad LoadHero(VirtualFileSystem vfs, AssetLoader? loader, HeroKey key, Func<bool> wanted, string? weapon = null)
    {
        loader ??= new AssetLoader(vfs);
        if (!wanted()) return new HeroLoad(loader, null, null, Stopped: true);
        (string path, int skin) = (key.Model, key.Skin);
        AssetLoader.SkeletalModelParse? parse = loader.ParseSkeletalModel(path, skin);
        if (parse is null && path != ForgeModels.Default)
        {
            GD.Print($"[MenuStage] no player model '{path}', showing the default one");
            (path, skin) = (ForgeModels.Default, 0);
            parse = loader.ParseSkeletalModel(path, skin);
        }
        if (parse is null) return new HeroLoad(loader, null, null);
        // Alternate skins ship without the bone table, which names the weapon hand: take the first skin's.
        ModelInfo? info = parse.Info ?? loader.LoadModelInfo(path);
        AssetSystem assets = loader.Assets;
        IReadOnlyList<string> armed = weapon is null ? Array.Empty<string>() : loader.PrepareModel(weapon);
        if (assets.SupportsParallelTextureUploads)
            foreach (string material in AssetLoader.EffectiveMaterials(parse).Concat(armed))
                foreach (string texture in assets.EnumerateMaterialTextureNames(material))
                {
                    if (!wanted()) return new HeroLoad(loader, null, null, Stopped: true);
                    assets.WarmTextureOffThread(texture);
                }
        return new HeroLoad(loader, parse, info);
    }

    private Hero? BuildHero(HeroKey key, HeroLoad load, AssetLoader.SkeletalModelParse parse)
    {
        if (load.Loader.BuildSkeletalModel(parse) is not { } parts) return null;
        StageDef.Figure f = _def.Hero;
        var pm = new PlayerModel { Name = "Hero", Visible = false };
        AddChild(pm);                               // before Setup, as in AddFigure
        pm.Setup(parts.Iqm, parts.Root, parts.Groups, load.Info);
        var hero = new Hero
        {
            Key = key,
            Model = pm,
            Loader = load.Loader,
            TauntSeconds = TauntLength(parts) ?? _stance.TauntSeconds,
        };
        hero.Body.ViewPitch = f.AimPitch;
        hero.Body.Flags |= EntFlags.OnGround;
        ArmFigure(pm, f);
        // What Relight makes is freed with this model and not with the scene.
        int owned = _owned.Count;
        hero.Materials.AddRange(DressFigure(pm));
        _owned.RemoveRange(owned, _owned.Count - owned);
        return hero;
    }

    private void ShowHero(Hero hero)
    {
        _heroPending = false;
        if (_hero is { } before && before != hero) before.Model.Visible = false;
        _hero = hero;
        hero.Now += 1;                              // a cape does not swing from where it hung last time
        _stance.TauntSeconds = hero.TauntSeconds;
        Tint(hero);
        PoseHero(hero, _stance.Advance(0f), 0f);
        hero.Model.Visible = true;
    }

    /// <summary>The player's two colors, on the parts they paint and on the lights. Nothing is loaded for this.</summary>
    private void Tint(Hero hero)
    {
        if (hero.Color == _heroColor) return;
        hero.Color = _heroColor;
        TintHero(hero.Materials, _heroColor, _def.Hero.Glow);
        TintHero(hero.Worn, _heroColor, _def.Hero.Glow);
    }

    /// <summary>How long the model's taunt is, or null when it has none.</summary>
    internal static float? TauntLength(AssetLoader.SkeletalModelParts parts) =>
        parts.Groups is { } g && g.Count > TauntGroup && g[TauntGroup].Fps > 0f ? g[TauntGroup].FrameCount / g[TauntGroup].Fps : null;

    /// <param name="color">As in <c>_cl_color</c>.</param>
    /// <param name="strength">How bright the lights on the armor are.</param>
    internal static void TintHero(IEnumerable<ShaderMaterial> materials, int color, float strength)
    {
        PlayerColors colors = PlayerColors.Unpack(color);
        (float r, float g, float b) = CsqcModelAppearance.ColormapPaletteColor(colors.Details, false, 0f);
        var details = new Color(r, g, b);
        (r, g, b) = CsqcModelAppearance.ColormapPaletteColor(colors.Glow, true, 0f);
        var lights = new Color(r, g, b);
        // White has three times the light of red; keep the bright ones from drowning the armor.
        Vector3 glow = new Vector3(r, g, b) * strength * (1.6f / Mathf.Max(1.6f, r + g + b));
        foreach (ShaderMaterial m in materials)
        {
            m.SetShaderParameter("shirt_color", details);
            m.SetShaderParameter("pants_color", lights);
            m.SetShaderParameter("glow_tint", glow);
        }
    }

    /// <summary>The hat or the cape was changed: the scene's lamps have to reach the new one.</summary>
    private void DressWear(Hero hero)
    {
        List<ShaderMaterial> before = hero.Worn;
        hero.Worn = new();
        if (hero.Model.WornRoot is { } root)
        {
            // Back to their own materials first: those are what the lit ones are made from.
            foreach (MeshInstance3D mi in Meshes(root))
                for (int s = 0; s < mi.GetSurfaceOverrideMaterialCount(); s++) mi.SetSurfaceOverrideMaterial(s, null);
            int owned = _owned.Count;
            hero.Worn = DressFigure(root);
            _owned.RemoveRange(owned, _owned.Count - owned);
        }
        foreach (ShaderMaterial m in before) m.Dispose();
        hero.Color = -1;
        Tint(hero);
    }

    // ---------------------------------------------------------------------------------------------- moving

    private void MoveHero(float dt)
    {
        FollowSettings();
        AdvanceHeroLoad();
        _turntable.Advance(dt);
        if (_hero is not { } hero) return;
        // Standing around belongs to the frozen battle, which hardly moves. Whoever is asked to do something does it at speed.
        float step = _stance.Stance == HeroStance.Idle ? dt * 0.45f : dt;
        // Before the pose, which puts the hat on the head.
        if (hero.Model.Wear(_heroHat, _heroCape)) DressWear(hero);
        PoseHero(hero, _stance.Advance(step), step);
        hero.Model.DriveCape(hero.Now += dt, hero.Body.Velocity);
    }

    private void PoseHero(Hero hero, HeroMotion m, float dt)
    {
        StageDef.Figure f = _def.Hero;
        Entity body = hero.Body;
        body.Velocity = m.Velocity;
        body.Flags = m.OnGround ? body.Flags | EntFlags.OnGround : body.Flags & ~EntFlags.OnGround;
        body.UpperAction = (byte)m.Action;
        body.AnimActionTime = m.ActionStart;
        hero.Model.Transform = FigureTransform(f, _turntable.Yaw, m.Height);
        hero.Model.Pose(body, dt, isLocal: true, serverNow: _stance.Clock);
    }

    // --------------------------------------------------------------------------------------------- freeing

    /// <summary>A model fell out of the kept ones.</summary>
    private void DropHero(Hero hero)
    {
        hero.Model.Visible = false;
        hero.Model.QueueFree();
        hero.Materials.AddRange(hero.Worn);
        Recycle(hero.Loader, hero.Materials);
    }

    /// <summary>Evict every cached preview hero except the one currently on screen (called when the stage is
    /// paused for a match or Player Forge so up to 5 extra private hero loaders / ~400 MB of VRAM are reclaimed
    /// while returning to the menu stays instant for the active hero).</summary>
    private void TrimInactiveHeroes()
    {
        if (_heroes is null || _heroes.Count <= (_hero is not null ? 1 : 0))
            return;
        if (_hero is { } active)
            _heroes.TrimKeeping(active.Key);
        else
            _heroes.Clear();
    }

    /// <summary>Empty a loader and keep it for the next model. Reading the game's material scripts again would cost more
    /// than the model.</summary>
    private async void Recycle(AssetLoader loader, IEnumerable<Resource>? more = null)
    {
        SceneTree tree = GetTree();
        _recycling.Add(loader);
        // The nodes that use them go at the end of this frame.
        for (int i = 0; i < 2; i++) await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        if (_released)
        {
            // ReleaseHeroes() already took ownership of `loader` from `_recycling`; dispose only any extra
            // dress materials owned exclusively by this eviction.
            _recycling.Remove(loader);
            if (more is not null)
                await DisposeAll(tree, new HashSet<Resource>(more));
            return;
        }
        var all = more is null ? new HashSet<Resource>() : new HashSet<Resource>(more);
        loader.ReleaseResources(all);
        await DisposeAll(tree, all);
        _recycling.Remove(loader);
        if (!_released && StageCachePolicy.ShouldKeepPooledLoader(_heroLoaders.Count))
            _heroLoaders.Push(loader);
    }

    /// <summary>Everything of the kept models that has to be freed with the scene. Their nodes go with it.</summary>
    private List<AssetLoader> ReleaseHeroes(HashSet<Resource> into)
    {
        _heroRequest.Cancel();
        var loaders = new List<AssetLoader>(_recycling);
        if (_heroes is not null)
            foreach (Hero hero in _heroes.Values)
            {
                loaders.Add(hero.Loader);
                foreach (ShaderMaterial m in hero.Materials) into.Add(m);
                foreach (ShaderMaterial m in hero.Worn) into.Add(m);
            }
        _heroes = null;
        _hero = null;
        _heroPending = false;
        _heroLoaders.Clear();                       // empty, nothing to free
        return loaders;
    }
}
