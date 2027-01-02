using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>
/// The state of a player's own weapons after one input command: the weapon in hand and the one being switched
/// to, the refire, reload and charge timers, the burst counters and the ammo. The server sends it to the player
/// it belongs to, who compares it with what their own prediction had after the same command
/// (<see cref="WeaponPredictor"/>).
///
/// <para>The values sit in two arrays so that capturing, comparing, copying and sending all walk the same list,
/// and a field added to one cannot be forgotten in another. Most of them are at their usual value most of the
/// time, so only the others are sent. Ammo and owned weapons already travel in <see cref="OwnerInventory"/>;
/// they are part of the comparison but not of this block.</para>
/// </summary>
public sealed class OwnerWeaponState
{
    private enum Whole
    {
        ActiveWeapon, WantedWeapon, HeldWeapon, SlotWantedWeapon, SwitchingWeapon, SelectedWeapon,
        LastWeapon, PreviousWeapon, ComplainIndex, Phase, Think, BurstCounter, BulletCounter, FireFrame,
        ElectroCount, HagarLoad, CrylinkWaitRelease, Flags, ClipLoad, ClipSize, OldClipLoad,
    }

    private const int WholeCount = (int)Whole.OldClipLoad + 1;

    private enum Real
    {
        // Points on the weapon clock. One that passed long ago is stored as 0: it holds nothing back any more.
        AttackFinished, NextThink, ElectroSecondary, ShotgunPrimary, HagarLoadStep, JumpInterval, JumpInterval2,
        ChargeRot, PoolPause,
        SpreadUpdate, Spread, Charge, ChargePool, ReloadMin, ReloadAmount,
        // Not sent: these travel in OwnerInventory.
        Shells, Bullets, Rockets, Cells, Fuel,
    }

    private const int TimerCount = (int)Real.PoolPause + 1;
    private const int WireCount = (int)Real.ReloadAmount + 1;
    private const int RealCount = (int)Real.Fuel + 1;

    private const int LoadBlock = 1, LoadBeep = 2, LoadWarning = 4, RocketHeld = 8, Reloading = 16;

    /// <summary>A step is scheduled, but it belongs to a weapon that cannot name its steps yet.</summary>
    private const int UnnamedThink = 255;

    /// <summary>How long ago a timer must have passed to count as over. Longer than any grace a gate allows.</summary>
    private const float TimerMemory = 1f;

    /// <summary>The largest difference that is still agreement, in seconds and in units of charge and ammo.</summary>
    private const float Tolerance = 0.002f;

    private const short NotSeeded = short.MinValue;

    private readonly int[] _whole = new int[WholeCount];
    private readonly float[] _real = new float[RealCount];
    // Magazines by weapon id, only ever used on a server whose balance has weapons with magazines.
    private readonly short[] _loads = new short[MaxWeapons];
    private const int MaxWeapons = 64;
    // Refire timers of the weapons not in hand, by weapon id. 0 when that weapon is ready.
    private readonly float[] _stowed = new float[MaxWeapons];

    public OwnerWeaponState() => System.Array.Fill(_loads, NotSeeded);

    // --- what the server's rules say right now; not part of the comparison ---

    /// <summary>The server runs this player's weapons once per command, so they can be predicted at all.</summary>
    public bool PerCommand;
    /// <summary>The weapons are running: the player is alive, on foot, and the match is being played.</summary>
    public bool Active;
    /// <summary>Attacks are refused for now, for example before a round starts. Switching is not.</summary>
    public bool FireForbidden;
    /// <summary>The player is frozen: no attacks and no switching.</summary>
    public bool Locked;
    /// <summary>The refire multiplier from powerups and mutators.</summary>
    public float RateFactor = 1f;
    /// <summary>The projectile speed multiplier from powerups and mutators.</summary>
    public float SpeedFactor = 1f;
    /// <summary>What the player's own state makes of the damage they deal, for example Strength.</summary>
    public float DamageFactor = 1f;
    /// <summary>What the player's own state makes of the push of their own explosions.</summary>
    public float SelfForceFactor = 1f;
    /// <summary>What the player's spread is drawn from (<see cref="Entity.WeaponSpreadKey"/>), 0 while the server keeps it to itself.</summary>
    public uint SpreadKey;

    /// <summary>The player's own explosions that lately pushed them, as the server has them (<see cref="OwnPushLog"/>).</summary>
    public int PushCount { get; private set; }
    private readonly (ushort Tag, byte Which)[] _pushes = new (ushort, byte)[OwnPushLog.Capacity];

    /// <summary>
    /// Which shot a push came from: the low bits of its command (<see cref="ShotTag"/>), the projectile, and the
    /// number of that projectile's earlier pushes.
    /// </summary>
    public (ushort Tag, int Index, int Repeat) PushAt(int i)
        => (_pushes[i].Tag, _pushes[i].Which & WeaponShot.MaxProjectiles, _pushes[i].Which >> 6);

    /// <summary>Take the pushes that are still to be listed at <paramref name="now"/>.</summary>
    public void CapturePushes(OwnPushLog? log, float now)
    {
        PushCount = 0;
        if (log is null)
            return;
        for (int i = 0; i < OwnPushLog.Capacity; i++)
            if (log.TryGet(i, now, out uint seq, out int index, out int repeat))
                _pushes[PushCount++] = ((ushort)seq, (byte)(index | repeat << 6));
    }

    // --- compared ---

    /// <summary>The weapon clock (<see cref="WeaponTime"/>).</summary>
    public double Clock;
    public ulong WeaponBits;
    public bool UnlimitedAmmo;
    public int ItemFlags;

    /// <summary>The weapon the player asked for last.</summary>
    public int ActiveWeaponId => _whole[(int)Whole.ActiveWeapon];
    /// <summary>The weapon in hand, which changes when the old one has been lowered.</summary>
    public int HeldWeaponId => _whole[(int)Whole.HeldWeapon];
    public WeaponFireState Phase => (WeaponFireState)_whole[(int)Whole.Phase];
    public float AttackFinished => _real[(int)Real.AttackFinished];
    public float Shells => _real[(int)Real.Shells];
    public float Bullets => _real[(int)Real.Bullets];
    public float Rockets => _real[(int)Real.Rockets];
    public float Cells => _real[(int)Real.Cells];
    public float Fuel => _real[(int)Real.Fuel];

    /// <summary>Read the state off <paramref name="p"/>. The rule fields are left alone.</summary>
    public void Capture(Entity p)
    {
        WeaponSlotState st = p.WeaponState(new WeaponSlot(0));
        Clock = p.HasWeaponClock ? p.WeaponClock : WeaponTime.Now(p);
        WeaponBits = p.OwnedWeaponSet.Bits;
        UnlimitedAmmo = p.UnlimitedAmmo;
        ItemFlags = p.Items;

        int[] w = _whole;
        w[(int)Whole.ActiveWeapon] = p.ActiveWeaponId;
        w[(int)Whole.WantedWeapon] = p.SwitchWeaponId;
        w[(int)Whole.HeldWeapon] = st.CurrentWeaponId;
        w[(int)Whole.SlotWantedWeapon] = st.SwitchWeaponId;
        w[(int)Whole.SwitchingWeapon] = st.SwitchingWeaponId;
        w[(int)Whole.SelectedWeapon] = st.SelectWeapon;
        w[(int)Whole.LastWeapon] = p.LastWeaponId;
        w[(int)Whole.PreviousWeapon] = st.PrevWeaponId;
        w[(int)Whole.ComplainIndex] = st.WeaponComplainIndex;
        w[(int)Whole.Phase] = (int)st.State;
        w[(int)Whole.Think] = st.WeaponThink is null ? 0 : st.ThinkTag == WeaponThinkTag.None ? UnnamedThink : st.ThinkTag;
        w[(int)Whole.BurstCounter] = st.MiscBulletCounter;
        w[(int)Whole.BulletCounter] = st.BulletCounter;
        w[(int)Whole.FireFrame] = st.FireAnimFrame;
        w[(int)Whole.ElectroCount] = st.ElectroCount;
        w[(int)Whole.HagarLoad] = st.HagarLoad;
        w[(int)Whole.CrylinkWaitRelease] = st.CrylinkWaitRelease;
        w[(int)Whole.Flags] = (st.HagarLoadBlock ? LoadBlock : 0) | (st.HagarLoadBeep ? LoadBeep : 0)
            | (st.HagarWarning ? LoadWarning : 0) | (st.RlRelease ? 0 : RocketHeld) | (st.Reloading ? Reloading : 0);
        w[(int)Whole.ClipLoad] = st.ClipLoad;
        w[(int)Whole.ClipSize] = st.ClipSize;
        w[(int)Whole.OldClipLoad] = st.OldClipLoad;

        float[] r = _real;
        r[(int)Real.AttackFinished] = st.AttackFinished;
        r[(int)Real.NextThink] = st.WeaponThink is null ? 0f : st.WeaponNextThink;
        r[(int)Real.ElectroSecondary] = st.ElectroSecondaryTime;
        r[(int)Real.ShotgunPrimary] = st.ShotgunPrimaryTime;
        r[(int)Real.HagarLoadStep] = st.HagarLoadStep;
        r[(int)Real.JumpInterval] = st.JumpInterval;
        r[(int)Real.JumpInterval2] = st.JumpInterval2;
        r[(int)Real.ChargeRot] = st.VortexChargeRotTime;
        r[(int)Real.PoolPause] = p.VortexChargepoolPauseRegenFinished;
        float over = (float)Clock - TimerMemory;
        for (int i = 0; i < TimerCount; i++)
            if (r[i] < over)
                r[i] = 0f;
        // The spread that built up is forgotten with time, so the moment it was last updated matters while any is left.
        r[(int)Real.Spread] = st.MachinegunSpreadAccumulation;
        r[(int)Real.SpreadUpdate] = st.MachinegunSpreadAccumulation == 0f ? 0f : st.SpreadUpdateTime;
        r[(int)Real.Charge] = st.VortexCharge;
        r[(int)Real.ChargePool] = st.VortexChargePoolAmmo;
        r[(int)Real.ReloadMin] = st.ReloadAmmoMin;
        r[(int)Real.ReloadAmount] = st.ReloadAmmoAmount;
        r[(int)Real.Shells] = p.AmmoShells;
        r[(int)Real.Bullets] = p.AmmoBullets;
        r[(int)Real.Rockets] = p.AmmoRockets;
        r[(int)Real.Cells] = p.AmmoCells;
        r[(int)Real.Fuel] = p.AmmoFuel;

        float[] stowed = st.StowedAttackFinished;
        for (int i = 0; i < MaxWeapons; i++)
            _stowed[i] = i < stowed.Length && stowed[i] >= over ? stowed[i] : 0f;

        int loads = System.Math.Min(st.WeaponLoad.Length, MaxWeapons);
        for (int i = 0; i < MaxWeapons; i++)
            _loads[i] = i < loads && st.WeaponLoadSeeded is { } seeded && seeded.Contains(i)
                ? (short)st.WeaponLoad[i] : NotSeeded;
    }

    /// <summary>Put the state onto <paramref name="p"/>, which must not be a player the server owns.</summary>
    public void Apply(Entity p)
    {
        WeaponSlotState st = p.WeaponState(new WeaponSlot(0));
        p.HasWeaponClock = true;
        p.WeaponClock = Clock;
        WepSet owned = p.OwnedWeaponSet;
        owned.Bits = WeaponBits;
        p.OwnedWeaponSet = owned;
        p.UnlimitedAmmo = UnlimitedAmmo;
        p.Items = ItemFlags;

        int[] w = _whole;
        p.ActiveWeaponId = w[(int)Whole.ActiveWeapon];
        p.SwitchWeaponId = w[(int)Whole.WantedWeapon];
        p.LastWeaponId = w[(int)Whole.LastWeapon];
        st.CurrentWeaponId = w[(int)Whole.HeldWeapon];
        st.SwitchWeaponId = w[(int)Whole.SlotWantedWeapon];
        st.SwitchingWeaponId = w[(int)Whole.SwitchingWeapon];
        st.SelectWeapon = w[(int)Whole.SelectedWeapon];
        st.PrevWeaponId = w[(int)Whole.PreviousWeapon];
        st.WeaponComplainIndex = w[(int)Whole.ComplainIndex];
        st.State = (WeaponFireState)w[(int)Whole.Phase];
        st.MiscBulletCounter = w[(int)Whole.BurstCounter];
        st.BulletCounter = w[(int)Whole.BulletCounter];
        st.FireAnimFrame = w[(int)Whole.FireFrame];
        st.ElectroCount = w[(int)Whole.ElectroCount];
        st.HagarLoad = w[(int)Whole.HagarLoad];
        st.CrylinkWaitRelease = w[(int)Whole.CrylinkWaitRelease];
        int flags = w[(int)Whole.Flags];
        st.HagarLoadBlock = (flags & LoadBlock) != 0;
        st.HagarLoadBeep = (flags & LoadBeep) != 0;
        st.HagarWarning = (flags & LoadWarning) != 0;
        st.RlRelease = (flags & RocketHeld) == 0;
        st.Reloading = (flags & Reloading) != 0;
        st.ClipLoad = w[(int)Whole.ClipLoad];
        st.ClipSize = w[(int)Whole.ClipSize];
        st.OldClipLoad = w[(int)Whole.OldClipLoad];

        float[] r = _real;
        st.AttackFinished = r[(int)Real.AttackFinished];
        st.WeaponNextThink = r[(int)Real.NextThink];
        st.ElectroSecondaryTime = r[(int)Real.ElectroSecondary];
        st.ShotgunPrimaryTime = r[(int)Real.ShotgunPrimary];
        st.HagarLoadStep = r[(int)Real.HagarLoadStep];
        st.JumpInterval = r[(int)Real.JumpInterval];
        st.JumpInterval2 = r[(int)Real.JumpInterval2];
        st.VortexChargeRotTime = r[(int)Real.ChargeRot];
        p.VortexChargepoolPauseRegenFinished = r[(int)Real.PoolPause];
        st.SpreadUpdateTime = r[(int)Real.SpreadUpdate];
        st.MachinegunSpreadAccumulation = r[(int)Real.Spread];
        st.VortexCharge = r[(int)Real.Charge];
        st.VortexChargePoolAmmo = r[(int)Real.ChargePool];
        st.ReloadAmmoMin = r[(int)Real.ReloadMin];
        st.ReloadAmmoAmount = r[(int)Real.ReloadAmount];
        p.AmmoShells = r[(int)Real.Shells];
        p.AmmoBullets = r[(int)Real.Bullets];
        p.AmmoRockets = r[(int)Real.Rockets];
        p.AmmoCells = r[(int)Real.Cells];
        p.AmmoFuel = r[(int)Real.Fuel];

        if (st.StowedAttackFinished.Length < Registry<Weapon>.Count)
            System.Array.Resize(ref st.StowedAttackFinished, Registry<Weapon>.Count);
        for (int i = 0; i < st.StowedAttackFinished.Length; i++)
            st.StowedAttackFinished[i] = i < MaxWeapons ? _stowed[i] : 0f;

        st.RunningThinkDue = null;
        int think = w[(int)Whole.Think];
        Weapon? held = st.CurrentWeaponId >= 0 && st.CurrentWeaponId < Registry<Weapon>.Count
            ? Registry<Weapon>.ById(st.CurrentWeaponId) : null;
        // An unnamed step belongs to a weapon the client does not run. Ending its animation is close enough
        // until the server's next word.
        st.ThinkTag = think == UnnamedThink ? WeaponThinkTag.None : (byte)think;
        st.WeaponThink = think == 0 ? null
            : think == UnnamedThink ? WeaponFireDriver.FireDone
            : held?.ResolveThink((byte)think) ?? WeaponFireDriver.FireDone;

        for (int i = 0; i < MaxWeapons; i++)
        {
            if (_loads[i] == NotSeeded)
            {
                st.WeaponLoadSeeded?.Remove(i);
                continue;
            }
            if (st.WeaponLoad.Length <= i)
                System.Array.Resize(ref st.WeaponLoad, System.Math.Max(Registry<Weapon>.Count, i + 1));
            st.WeaponLoad[i] = _loads[i];
            (st.WeaponLoadSeeded ??= new System.Collections.Generic.HashSet<int>()).Add(i);
        }
    }

    /// <summary>Take the ammo and weapons from the inventory block that travels beside this one.</summary>
    public void SetInventory(in OwnerInventory inventory)
    {
        WeaponBits = inventory.WeaponBits;
        UnlimitedAmmo = inventory.UnlimitedAmmo;
        ItemFlags = inventory.ItemFlags;
        _real[(int)Real.Shells] = inventory.Shells;
        _real[(int)Real.Bullets] = inventory.Bullets;
        _real[(int)Real.Rockets] = inventory.Rockets;
        _real[(int)Real.Cells] = inventory.Cells;
        _real[(int)Real.Fuel] = inventory.Fuel;
    }

    /// <summary>The ammo and weapons of this state, in the form the HUD reads.</summary>
    public OwnerInventory ToInventory() => new()
    {
        WeaponBits = WeaponBits, UnlimitedAmmo = UnlimitedAmmo, ItemFlags = ItemFlags,
        Shells = Shells, Bullets = Bullets, Rockets = Rockets, Cells = Cells, Fuel = Fuel,
    };

    public void CopyFrom(OwnerWeaponState other)
    {
        PerCommand = other.PerCommand;
        Active = other.Active;
        FireForbidden = other.FireForbidden;
        Locked = other.Locked;
        RateFactor = other.RateFactor;
        SpeedFactor = other.SpeedFactor;
        DamageFactor = other.DamageFactor;
        SelfForceFactor = other.SelfForceFactor;
        SpreadKey = other.SpreadKey;
        PushCount = other.PushCount;
        System.Array.Copy(other._pushes, _pushes, PushCount);
        Clock = other.Clock;
        WeaponBits = other.WeaponBits;
        UnlimitedAmmo = other.UnlimitedAmmo;
        ItemFlags = other.ItemFlags;
        System.Array.Copy(other._whole, _whole, _whole.Length);
        System.Array.Copy(other._real, _real, _real.Length);
        System.Array.Copy(other._loads, _loads, _loads.Length);
        System.Array.Copy(other._stowed, _stowed, _stowed.Length);
    }

    /// <summary>Whether both describe the same weapons, give or take the rounding of a sum of small times.</summary>
    public bool Matches(OwnerWeaponState other) => FirstDifference(other) is null;

    /// <summary>The name of the first field that differs from <paramref name="other"/>, or null (for tests and traces).</summary>
    public string? FirstDifference(OwnerWeaponState other)
    {
        if (System.Math.Abs(Clock - other.Clock) > Tolerance) return nameof(Clock);
        if (WeaponBits != other.WeaponBits) return nameof(WeaponBits);
        if (UnlimitedAmmo != other.UnlimitedAmmo) return nameof(UnlimitedAmmo);
        if (ItemFlags != other.ItemFlags) return nameof(ItemFlags);
        for (int i = 0; i < _whole.Length; i++)
            if (_whole[i] != other._whole[i])
                return ((Whole)i).ToString();
        // Right at the edge of being forgotten one side may still remember a timer.
        float edge = (float)Clock - TimerMemory + Tolerance * 2f;
        for (int i = 0; i < _real.Length; i++)
        {
            float a = _real[i], b = other._real[i];
            if (System.MathF.Abs(a - b) <= Tolerance)
                continue;
            if (i < TimerCount && a <= edge && b <= edge)
                continue;
            return ((Real)i).ToString();
        }
        for (int i = 0; i < _stowed.Length; i++)
        {
            float a = _stowed[i], b = other._stowed[i];
            if (System.MathF.Abs(a - b) > Tolerance && (a > edge || b > edge))
                return "StowedAttackFinished";
        }
        for (int i = 0; i < _loads.Length; i++)
            if (_loads[i] != other._loads[i])
                return "WeaponLoad";
        return null;
    }

    private const byte FlagPerCommand = 1, FlagActive = 2, FlagForbidden = 4, FlagLocked = 8, FlagFactors = 16,
        FlagLoads = 32, FlagSpreadKey = 64, FlagPushes = 128;

    /// <summary>In the mask of whole numbers, above the last of them: refire timers of stowed weapons follow.</summary>
    private const uint StowedFollow = 1u << 31;

    /// <summary>Append the block. One byte while the server does not run this player's weapons per command.</summary>
    public void Write(BitWriter w)
    {
        if (!PerCommand)
        {
            w.WriteByte(0);
            return;
        }
        int loads = 0;
        foreach (short load in _loads)
            if (load != NotSeeded)
                loads++;
        bool factors = RateFactor != 1f || SpeedFactor != 1f || DamageFactor != 1f || SelfForceFactor != 1f;
        w.WriteByte(FlagPerCommand | (Active ? FlagActive : 0) | (FireForbidden ? FlagForbidden : 0)
            | (Locked ? FlagLocked : 0) | (factors ? FlagFactors : 0) | (loads != 0 ? FlagLoads : 0)
            | (SpreadKey != 0 ? FlagSpreadKey : 0) | (PushCount != 0 ? FlagPushes : 0));
        ulong clock = (ulong)System.BitConverter.DoubleToInt64Bits(Clock);
        w.WriteULong((uint)clock);
        w.WriteULong((uint)(clock >> 32));
        if (factors)
        {
            w.WriteFloat(RateFactor);
            w.WriteFloat(SpeedFactor);
            w.WriteFloat(DamageFactor);
            w.WriteFloat(SelfForceFactor);
        }
        if (SpreadKey != 0)
            w.WriteULong(SpreadKey);

        uint wholeMask = 0, realMask = 0;
        for (int i = 0; i < _whole.Length; i++)
            if (_whole[i] != UsualWhole(i))
                wholeMask |= 1u << i;
        for (int i = 0; i < WireCount; i++)
            if (_real[i] != UsualReal(i))
                realMask |= 1u << i;
        int stowed = 0;
        foreach (float timer in _stowed)
            if (timer != 0f)
                stowed++;
        if (stowed != 0)
            wholeMask |= StowedFollow;
        w.WriteULong(wholeMask);
        w.WriteUShort((int)realMask);
        for (int i = 0; i < _whole.Length; i++)
            if ((wholeMask & (1u << i)) != 0)
                w.WriteShort(System.Math.Clamp(_whole[i], short.MinValue, short.MaxValue));
        for (int i = 0; i < WireCount; i++)
            if ((realMask & (1u << i)) != 0)
                w.WriteFloat(_real[i]);
        if (stowed != 0)
        {
            w.WriteByte(stowed);
            for (int i = 0; i < _stowed.Length; i++)
                if (_stowed[i] != 0f)
                {
                    w.WriteByte(i);
                    w.WriteFloat(_stowed[i]);
                }
        }

        if (PushCount != 0)
        {
            w.WriteByte(PushCount);
            for (int i = 0; i < PushCount; i++)
            {
                w.WriteUShort(_pushes[i].Tag);
                w.WriteByte(_pushes[i].Which);
            }
        }
        if (loads == 0)
            return;
        w.WriteByte(loads);
        for (int i = 0; i < _loads.Length; i++)
            if (_loads[i] != NotSeeded)
            {
                w.WriteByte(i);
                w.WriteShort(_loads[i]);
            }
    }

    /// <summary>Read what <see cref="Write"/> wrote. Ammo and owned weapons follow through <see cref="SetInventory"/>.</summary>
    public void Read(ref BitReader r)
    {
        int flags = r.ReadByte();
        PerCommand = (flags & FlagPerCommand) != 0;
        Active = (flags & FlagActive) != 0;
        FireForbidden = (flags & FlagForbidden) != 0;
        Locked = (flags & FlagLocked) != 0;
        PushCount = 0;
        if (!PerCommand)
            return;
        ulong clock = r.ReadULong();
        clock |= (ulong)r.ReadULong() << 32;
        Clock = System.BitConverter.Int64BitsToDouble((long)clock);
        bool factors = (flags & FlagFactors) != 0;
        RateFactor = factors ? r.ReadFloat() : 1f;
        SpeedFactor = factors ? r.ReadFloat() : 1f;
        DamageFactor = factors ? r.ReadFloat() : 1f;
        SelfForceFactor = factors ? r.ReadFloat() : 1f;
        SpreadKey = (flags & FlagSpreadKey) != 0 ? r.ReadULong() : 0u;

        uint wholeMask = r.ReadULong();
        uint realMask = (uint)r.ReadUShort();
        for (int i = 0; i < _whole.Length; i++)
            _whole[i] = (wholeMask & (1u << i)) != 0 ? (short)r.ReadShort() : UsualWhole(i);
        for (int i = 0; i < WireCount; i++)
            _real[i] = (realMask & (1u << i)) != 0 ? r.ReadFloat() : UsualReal(i);

        System.Array.Clear(_stowed);
        int stowed = (wholeMask & StowedFollow) != 0 ? r.ReadByte() : 0;
        for (int i = 0; i < stowed && !r.BadRead; i++)
        {
            int id = r.ReadByte();
            float timer = r.ReadFloat();
            if (id < MaxWeapons)
                _stowed[id] = timer;
        }

        int pushes = (flags & FlagPushes) != 0 ? r.ReadByte() : 0;
        for (int i = 0; i < pushes && !r.BadRead; i++)
        {
            (ushort, byte) push = ((ushort)r.ReadUShort(), (byte)r.ReadByte());
            if (PushCount < _pushes.Length)
                _pushes[PushCount++] = push;
        }

        System.Array.Fill(_loads, NotSeeded);
        if ((flags & FlagLoads) == 0)
            return;
        int loads = r.ReadByte();
        for (int i = 0; i < loads && !r.BadRead; i++)
        {
            int id = r.ReadByte();
            short load = (short)r.ReadShort();
            if (id < MaxWeapons)
                _loads[id] = load;
        }
    }

    // The value a field has while nothing special goes on. Read and Write both go up the list, so a field may
    // refer to one before it.
    private int UsualWhole(int field) => (Whole)field switch
    {
        Whole.ActiveWeapon or Whole.LastWeapon => -1,
        Whole.WantedWeapon or Whole.HeldWeapon or Whole.SlotWantedWeapon or Whole.SwitchingWeapon
            or Whole.SelectedWeapon => _whole[(int)Whole.ActiveWeapon],
        Whole.PreviousWeapon => _whole[(int)Whole.LastWeapon],
        Whole.Phase => (int)WeaponFireState.Ready,
        _ => 0,
    };

    private static float UsualReal(int field) => (Real)field == Real.ChargePool ? 1f : 0f;
}
