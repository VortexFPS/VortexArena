using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>Local muzzle flashes for Electro's private secondary timer (Electro.WrThink and CheckAttack).</summary>
public struct PredictedElectroBurst
{
    private float? _lastOrb;
    private int _remaining;

    // Releasing cancels the stream, but does not shorten either cooldown.
    public void Cancel() => _remaining = 0;

    public readonly bool PrimaryReady(Electro weapon, float now)
        => _lastOrb is not float last || now >= last + weapon.Secondary.Refire2;

    /// <summary>Called while secondary is held. Returns true once per predicted orb.</summary>
    public bool TryFire(Electro weapon, float now, bool hasAmmo)
    {
        float interval = _remaining > 0 ? weapon.Secondary.Animtime : weapon.Secondary.Refire;
        if (_lastOrb is float last && now < last + interval)
            return false;
        if (!hasAmmo)
        {
            Cancel();
            return false;
        }

        _lastOrb = now;
        if (_remaining == 0)
            _remaining = Math.Max(1, weapon.Secondary.Count);
        --_remaining;
        return true;
    }
}
