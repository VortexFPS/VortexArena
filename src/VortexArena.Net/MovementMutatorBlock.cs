using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// Server→client: which of wall jump, dodging and multijump this server has on, and with which settings.
///
/// The client runs the same movement code as the server to predict its own player, and these three are part of it.
/// Base sends them as stats (<c>STAT(WALLJUMP)</c>, <c>STAT(MULTIJUMP)</c>, the <c>PHYS_DODGING_*</c> ones). A client
/// that guessed from its own settings instead would be pulled back at every such jump.
///
/// The values come from the running mutators, not from the cvars: a mutator reads its cvars when it is switched on,
/// so a cvar changed since then is not in force yet. Sent on join and when one of them changes.
/// </summary>
public static class MovementMutatorBlock
{
    /// <summary>The <c>NetControl</c> byte, mirrored in <c>game/net/NetProtocol.cs</c>.</summary>
    public const byte Control = 57;

    private const int Wall = 0, Dodge = 5, Multi = 23; // where each one's numbers start: on or off, then its settings

    /// <summary>How many numbers the message holds.</summary>
    public const int Count = 30;

    /// <summary>Read what is in force into <paramref name="v"/>, which holds <see cref="Count"/> numbers.</summary>
    public static void Capture(scoped Span<float> v)
    {
        v[..Count].Clear();
        foreach (MutatorBase mutator in Mutators.All)
            if (mutator.Added)
                Store(mutator, v);
    }

    public static void Write(BitWriter w, ReadOnlySpan<float> v)
    {
        for (int i = 0; i < Count; i++)
            w.WriteFloat(v[i]);
    }

    /// <summary>False when the message is cut short or holds something that is not a number.</summary>
    public static bool TryRead(ref BitReader r, scoped Span<float> v)
    {
        for (int i = 0; i < Count; i++)
        {
            v[i] = r.ReadFloat();
            if (!float.IsFinite(v[i]))
                return false;
        }
        return !r.BadRead;
    }

    /// <summary>Run the three in this process as the server does. The player's own cvars stay as they are.</summary>
    public static void Apply(scoped ReadOnlySpan<float> v)
    {
        // All off first, then on in registry order: the jump hooks run in the order they were added.
        RemoveAll();
        foreach (MutatorBase mutator in Mutators.All)
        {
            int at = Start(mutator);
            if (at < 0 || v[at] == 0f)
                continue;
            MutatorActivation.Add(mutator); // reads this player's own cvars, so the server's values go in after it
            Load(mutator, v);
        }
    }

    /// <summary>Switch the three off, as on a client that has not heard from its server yet.</summary>
    public static void RemoveAll()
    {
        foreach (MutatorBase mutator in Mutators.All)
            if (Start(mutator) >= 0)
                MutatorActivation.Remove(mutator);
    }

    /// <summary>
    /// The connection is over: switch the three off and give them back the values a new process starts with. A mutator
    /// keeps a value whose cvar is unset, so the server's would otherwise stay for a match this player hosts later.
    /// </summary>
    public static void Reset()
    {
        RemoveAll();
        Span<float> initial = stackalloc float[Count];
        Store(new WalljumpMutator(), initial);
        Store(new DodgingMutator(), initial);
        Store(new MultijumpMutator(), initial);
        foreach (MutatorBase mutator in Mutators.All)
            Load(mutator, initial);
    }

    private static int Start(MutatorBase mutator) => mutator switch
    {
        WalljumpMutator => Wall,
        DodgingMutator => Dodge,
        MultijumpMutator => Multi,
        _ => -1,
    };

    private static void Store(MutatorBase mutator, Span<float> all)
    {
        int at = Start(mutator);
        if (at < 0)
            return;
        Span<float> v = all[at..];
        v[0] = 1f;
        switch (mutator)
        {
            case WalljumpMutator m:
                v[1] = m.WallForce;
                v[2] = m.XyFactor;
                v[3] = m.ZFactor;
                v[4] = m.Delay;
                break;
            case DodgingMutator m:
                v[1] = m.RampTime;
                v[2] = m.UpSpeed;
                v[3] = m.Delay;
                v[4] = m.HorizForceSlowest;
                v[5] = m.HorizForce;
                v[6] = m.HorizForceFrozen;
                v[7] = m.HorizSpeedMin;
                v[8] = m.HorizSpeedMax;
                v[9] = m.HeightThreshold;
                v[10] = m.WallDistanceThreshold;
                v[11] = m.WallDodging ? 1f : 0f;
                v[12] = m.AirDodging ? 1f : 0f;
                v[13] = m.MaxSpeed;
                v[14] = m.AirMaxSpeed;
                v[15] = m.FrozenDodging ? 1f : 0f;
                v[16] = m.FrozenDoubletap ? 1f : 0f;
                v[17] = m.ClientSelect ? 1f : 0f;
                break;
            case MultijumpMutator m:
                v[1] = m.MaxJumps;
                v[2] = m.MinSpeed;
                v[3] = m.Add ? 1f : 0f;
                v[4] = m.MaxSpeed;
                v[5] = m.Dodging ? 1f : 0f;
                v[6] = m.ClientDefault;
                break;
        }
    }

    private static void Load(MutatorBase mutator, ReadOnlySpan<float> all)
    {
        int at = Start(mutator);
        if (at < 0)
            return;
        ReadOnlySpan<float> v = all[at..];
        switch (mutator)
        {
            case WalljumpMutator m:
                m.WallForce = v[1];
                m.XyFactor = v[2];
                m.ZFactor = v[3];
                m.Delay = v[4];
                break;
            case DodgingMutator m:
                m.RampTime = v[1];
                m.UpSpeed = v[2];
                m.Delay = v[3];
                m.HorizForceSlowest = v[4];
                m.HorizForce = v[5];
                m.HorizForceFrozen = v[6];
                m.HorizSpeedMin = v[7];
                m.HorizSpeedMax = v[8];
                m.HeightThreshold = v[9];
                m.WallDistanceThreshold = v[10];
                m.WallDodging = v[11] != 0f;
                m.AirDodging = v[12] != 0f;
                m.MaxSpeed = v[13];
                m.AirMaxSpeed = v[14];
                m.FrozenDodging = v[15] != 0f;
                m.FrozenDoubletap = v[16] != 0f;
                m.ClientSelect = v[17] != 0f;
                break;
            case MultijumpMutator m:
                m.MaxJumps = (int)v[1];
                m.MinSpeed = v[2];
                m.Add = v[3] != 0f;
                m.MaxSpeed = v[4];
                m.Dodging = v[5] != 0f;
                m.ClientDefault = (int)v[6];
                break;
        }
    }
}
