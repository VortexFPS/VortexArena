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
/// The 2D and scene halves are forwarded untouched: a fast-forward never draws (no CSQC_UpdateView runs during it).
/// </summary>
public sealed class LegacyQuietPresentation : ILegacyPresentation
{
    private readonly ILegacyPresentation _inner;
    private readonly QuietSound _sound;
    private readonly QuietEffects _effects;

    public LegacyQuietPresentation(ILegacyPresentation inner, Func<bool> quiet)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        ArgumentNullException.ThrowIfNull(quiet);
        _sound = new QuietSound(inner.Sound, quiet);
        _effects = new QuietEffects(inner.Effects, quiet);
    }

    /// <summary>The presentation underneath.</summary>
    public ILegacyPresentation Inner => _inner;

    public ILegacyScene Scene => _inner.Scene;
    public ILegacyDraw Draw => _inner.Draw;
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
