using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// Catches the effects and sounds of the client's own predicted shots. They are noted in the ledger, so that the
/// server's copies are left out, and wait here until the screen's side of the client plays them: the weapon code
/// runs in the middle of the input step, inside a <see cref="PredictionContext"/> that drawing must not see.
/// </summary>
public sealed class PredictedShotOutput : IEffectSink, ISoundService
{
    /// <summary>A sound to play. <see cref="FromPlayer"/>: at the player's own gun rather than at a place.</summary>
    public readonly record struct Sound(string Sample, Vector3 Origin, float Volume, float Attenuation,
        SoundChannel Channel, bool FromPlayer, float Pitch);

    private readonly PredictedShotLedger _ledger;
    private readonly Entity _player;

    public PredictedShotOutput(PredictedShotLedger ledger, Entity player)
    {
        _ledger = ledger;
        _player = player;
    }

    /// <summary>What to draw, oldest first. An effect whose <see cref="EffectRequest.Except"/> is the player is their own muzzle flash.</summary>
    public List<EffectRequest> Effects { get; } = new();

    /// <summary>What to play, oldest first.</summary>
    public List<Sound> Sounds { get; } = new();

    public bool IsEmpty => Effects.Count == 0 && Sounds.Count == 0;

    /// <summary>Whether <paramref name="request"/> is the player's own muzzle flash.</summary>
    public bool IsOwnFlash(in EffectRequest request) => ReferenceEquals(request.Except, _player);

    public void Clear()
    {
        Effects.Clear();
        Sounds.Clear();
    }

    void IEffectSink.Emit(in EffectRequest request)
    {
        // The guards the server applies before it sends an effect.
        if (request.Count == 0 && !request.IsTrail)
            return;
        _ledger.Showed(WeaponShot.Seq, PredictedShotLedger.EffectKey(request.Effect, request.EffectName));
        Effects.Add(request);
    }

    // Neither comes out of a weapon step: both belong to what the server decides about a hit.
    void IEffectSink.Emit(FireballBlastEffect effect) { }
    void IEffectSink.Emit(AttachedDamageHit hit) { }

    void ISoundService.Play(Entity e, SoundChannel channel, string sample, float volume, float attenuation, bool loop, float pitch)
    {
        // What a projectile sounds like travels with the projectile.
        if (loop || !ReferenceEquals(e, _player))
            return;
        Add(new Sound(sample, e.Origin, volume, attenuation, channel, true, pitch));
    }

    void ISoundService.PlayAt(Vector3 point, SoundChannel channel, string sample, float volume, float attenuation)
        => Add(new Sound(sample, point, volume, attenuation, channel, false, 1f));

    void ISoundService.Stop(Entity e, SoundChannel channel) { }

    private void Add(in Sound sound)
    {
        _ledger.Showed(WeaponShot.Seq, PredictedShotLedger.SoundKey((int)sound.Channel, sound.FromPlayer));
        Sounds.Add(sound);
    }
}
