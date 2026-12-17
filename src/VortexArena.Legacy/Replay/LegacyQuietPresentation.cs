// [T81] Legacy .dem timeline: the presentation as the client program sees it while a seek fast-forwards.
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;

namespace VortexArena.Legacy.Replay;

/// <summary>
/// [T81] Wraps a presentation so that, while <paramref name="quiet"/> holds, what the client program does to the
/// SENSES is dropped and what it ASKS is still answered. A seek fast-forwards a recording through its own client
/// program (planning/specs/demo-replay-and-spectator.md §19): every skipped message is parsed, so every sound,
/// particle burst and temp entity in it would otherwise play at once in the frame the seek lands - seconds of
/// gunfire in one blast. They belong to skipped time (spec §7: events never fire for time that was jumped over).
///
/// What is dropped: one-shot sounds (<see cref="ILegacySound.Start"/>, <see cref="ILegacySound.Local"/>) and every
/// effect. What passes: traces, contents, model bounds, tags, skeletons, precaches, picture sizes - anything whose
/// ANSWER the program reads, because a different answer would send the program down a different branch and the
/// state after the seek would differ from the state after playing (the determinism bar). Persistent world state
/// passes too: ambient sounds (<see cref="ILegacySound.StartStatic"/>), lightstyles, level loading.
/// <see cref="ILegacyEffects.SpawnParticle"/> answers "made" while quiet: in play the answer is "made" unless the
/// pool is full, and a program that counts its particles must count the same way.
/// The scene and 2D halves pass through too, except while the timeline draws its warm-up frames (the last moment
/// before a seek's target is played with the program drawing, so its per-frame state - zoom smoothing, HUD fades,
/// entities it spawns to draw - has run in as it had in play; LegacyDemoTimeline.WarmupSeconds): then nothing is
/// put on screen - no entity, light, polygon or render, no text, picture, fill or line - and the questions
/// (properties, projections, string widths, image sizes, fonts) are still answered.
/// </summary>
public sealed class LegacyQuietPresentation : ILegacyPresentation
{
    private readonly ILegacyPresentation _inner;
    private readonly QuietSound _sound;
    private readonly QuietEffects _effects;
    private readonly QuietScene _scene;
    private readonly QuietDraw _draw;

    /// <param name="quiet">Sounds and effects are dropped while this holds (a seek's fast-forward).</param>
    /// <param name="unseen">The scene and 2D drawing are dropped while this holds (a seek's warm-up frames). Null:
    /// never.</param>
    public LegacyQuietPresentation(ILegacyPresentation inner, Func<bool> quiet, Func<bool>? unseen = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        ArgumentNullException.ThrowIfNull(quiet);
        unseen ??= static () => false;
        _sound = new QuietSound(inner.Sound, quiet);
        _effects = new QuietEffects(inner.Effects, quiet);
        _scene = new QuietScene(inner.Scene, unseen);
        _draw = new QuietDraw(inner.Draw, unseen);
    }

    /// <summary>The presentation underneath.</summary>
    public ILegacyPresentation Inner => _inner;

    public ILegacyScene Scene => _scene;
    public ILegacyDraw Draw => _draw;
    public ILegacySound Sound => _sound;
    public ILegacyWorld World => _inner.World;
    public ILegacyModels Models => _inner.Models;
    public ILegacyEffects Effects => _effects;

    public void Attach(CsqcHost host) => _inner.Attach(host);
    public void BeginLevel(CsqcClientState state) => _inner.BeginLevel(state);
    public void LevelFilesArrived(CsqcClientState state) => _inner.LevelFilesArrived(state);
    public string? WorldLoadError => _inner.WorldLoadError;
    public void EndLevelLoad(CsqcClientState state) => _inner.EndLevelLoad(state);

    private sealed class QuietSound : ILegacySound
    {
        private readonly ILegacySound _inner;
        private readonly Func<bool> _quiet;

        public QuietSound(ILegacySound inner, Func<bool> quiet)
        {
            _inner = inner;
            _quiet = quiet;
        }

        public bool Precache(string sample) => _inner.Precache(sample);

        public void Start(int edict, int channel, string sample, QcVector origin, float volume, float attenuation, float startPosition, int flags, float speed)
        {
            if (!_quiet()) _inner.Start(edict, channel, sample, origin, volume, attenuation, startPosition, flags, speed);
        }

        public void StartStatic(QcVector origin, string sample, float volume, float attenuation) => _inner.StartStatic(origin, sample, volume, attenuation);

        // "Could it be played": the answer in play is yes for a sample that exists, so that is the answer here too.
        public bool Local(string sample, int channel, float volume) => _quiet() ? _inner.Precache(sample) : _inner.Local(sample, channel, volume);

        public void SetListener(QcVector origin, QcVector forward, QcVector right, QcVector up) => _inner.SetListener(origin, forward, right, up);
        public float ChannelPosition(int edict, int channel) => _inner.ChannelPosition(edict, channel);
        public float Length(string sample) => _inner.Length(sample);
    }

    private sealed class QuietScene : ILegacyScene
    {
        private readonly ILegacyScene _inner;
        private readonly Func<bool> _unseen;

        public QuietScene(ILegacyScene inner, Func<bool> unseen)
        {
            _inner = inner;
            _unseen = unseen;
        }

        // Nothing of a warm-up frame reaches the renderer: not even the clear (the next real frame clears).
        public void ClearScene() { if (!_unseen()) _inner.ClearScene(); }
        public void AddEngineEntities(int drawMask) { if (!_unseen()) _inner.AddEngineEntities(drawMask); }
        // "Added": in play an entity with a model is added unless the scene is full; the program may count.
        public bool AddEntity(in LegacyRenderEntity entity) => _unseen() ? !string.IsNullOrEmpty(entity.Model) : _inner.AddEntity(entity);
        public bool SetProperty(int property, QcVector a, QcVector b) => _inner.SetProperty(property, a, b);
        public bool GetProperty(int property, out QcVector value) => _inner.GetProperty(property, out value);
        public void RenderScene() { if (!_unseen()) _inner.RenderScene(); }
        public void AddDynamicLight(in LegacyDynamicLight light) { if (!_unseen()) _inner.AddDynamicLight(light); }
        public void DrawPolygon(string texture, int drawFlags, bool is2D, ReadOnlySpan<LegacyPolygonVertex> vertices) { if (!_unseen()) _inner.DrawPolygon(texture, drawFlags, is2D, vertices); }
        public QcVector Unproject(QcVector screen) => _inner.Unproject(screen);
        public QcVector Project(QcVector world) => _inner.Project(world);
        public void CalcRefdef(in LegacyRefdefInput input) => _inner.CalcRefdef(input);
        public void SetLightStyle(int style, string map) => _inner.SetLightStyle(style, map);
        public QcVector GetLight(QcVector point, int flags, out QcVector ambient, out QcVector diffuse, out QcVector direction) => _inner.GetLight(point, flags, out ambient, out diffuse, out direction);
    }

    private sealed class QuietDraw : ILegacyDraw
    {
        private readonly ILegacyDraw _inner;
        private readonly Func<bool> _unseen;

        public QuietDraw(ILegacyDraw inner, Func<bool> unseen)
        {
            _inner = inner;
            _unseen = unseen;
        }

        public bool PictureExists(string name) => _inner.PictureExists(name);
        public void DefinePicture(string name, ReadOnlySpan<byte> jpeg) => _inner.DefinePicture(name, jpeg);
        public QcVector ImageSize(string name) => _inner.ImageSize(name);
        public void FreePicture(string name) => _inner.FreePicture(name);
        public void Line(float width, QcVector from, QcVector to, QcVector color, float alpha, int flags) { if (!_unseen()) _inner.Line(width, from, to, color, alpha, flags); }
        // The colour at the end of the text: the one it starts with, as for text without colour codes.
        public QcVector Text(in LegacyText text) => _unseen() ? text.Color : _inner.Text(text);
        public void Picture(in LegacyPicture picture) { if (!_unseen()) _inner.Picture(picture); }
        public void Fill(QcVector position, QcVector size, QcVector color, float alpha, int flags) { if (!_unseen()) _inner.Fill(position, size, color, alpha, flags); }
        public void SetClipArea(float x, float y, float width, float height) { if (!_unseen()) _inner.SetClipArea(x, y, width, height); }
        public void ResetClipArea() { if (!_unseen()) _inner.ResetClipArea(); }
        public float StringWidth(string text, bool ignoreColorCodes, QcVector scale, int font, QcVector fontScale) => _inner.StringWidth(text, ignoreColorCodes, scale, font, fontScale);
        public int FindFont(string name) => _inner.FindFont(name);
        public int LoadFont(string name, string files, string sizes, int slot, float scale, float verticalOffset) => _inner.LoadFont(name, files, sizes, slot, scale, verticalOffset);
    }

    private sealed class QuietEffects : ILegacyEffects
    {
        private readonly ILegacyEffects _inner;
        private readonly Func<bool> _quiet;

        public QuietEffects(ILegacyEffects inner, Func<bool> quiet)
        {
            _inner = inner;
            _quiet = quiet;
        }

        public bool SpawnParticle(in LegacySpawnParticle particle) => _quiet() || _inner.SpawnParticle(particle);

        public void ParticleEffect(int effect, float count, QcVector originMin, QcVector originMax, QcVector velocityMin, QcVector velocityMax, int paletteColor)
        {
            if (!_quiet()) _inner.ParticleEffect(effect, count, originMin, originMax, velocityMin, velocityMax, paletteColor);
        }

        public void ParticleTrail(int effect, float count, QcVector start, QcVector end, QcVector velocityMin, QcVector velocityMax, int paletteColor, in LegacyParticleTint tint)
        {
            if (!_quiet()) _inner.ParticleTrail(effect, count, start, end, velocityMin, velocityMax, paletteColor, tint);
        }

        public void ParticleBox(int effect, float count, QcVector originMin, QcVector originMax, QcVector velocityMin, QcVector velocityMax, in LegacyParticleTint tint)
        {
            if (!_quiet()) _inner.ParticleBox(effect, count, originMin, originMax, velocityMin, velocityMax, tint);
        }

        public void TempEntity(in DpTempEntity effect)
        {
            if (!_quiet()) _inner.TempEntity(effect);
        }

        public void SpriteEffect(QcVector origin, string model, int startFrame, int frameCount, float frameRate)
        {
            if (!_quiet()) _inner.SpriteEffect(origin, model, startFrame, frameCount, frameRate);
        }
    }
}
