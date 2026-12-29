// Port of the parts of Base/darkplaces/client.h client_state_t that the client program can observe
// through builtins and engine globals, with the cl_parse.c code that maintains them (CL_ParseServerInfo,
// CL_ParseClientdata, CL_NetworkTimeReceived, the svc_setview / svc_setangle / svc_updatename /
// svc_updatefrags / svc_updatecolors / svc_updatestat cases), cl_main.c CL_LerpPlayer and cl_input.c
// CL_RotateMoves.
using System.Numerics;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;

namespace VortexArena.Legacy.Csqc;

/// <summary>One input command as the program sees it through getinputstate (usercmd_t).</summary>
public struct CsqcUserCommand
{
    /// <summary>The move's sequence number: what getinputstate is asked for.</summary>
    public uint Sequence;
    public QcVector ViewAngles;
    public float ForwardMove, SideMove, UpMove;
    public int Buttons;
    /// <summary>Seconds this command covers (input_timelength).</summary>
    public float FrameTime;
    public bool Crouch;
    /// <summary>usercmd_t.canjump: tracks jump button release between jumps during engine prediction.</summary>
    public bool CanJump;
}

/// <summary>A scoreboard row (scoreboard_t): what getplayerkeyvalue reads.</summary>
public struct CsqcPlayerInfo
{
    public string Name;
    public int Frags, Colors;
    public int Ping, PacketLoss, MovementLoss;
    public float EnterTime;
}

/// <summary>
/// The engine-side client state a client program reads: stats, the scoreboard, the server's precache
/// lists, the clock, the view entity and the recent input commands. It outlives any one program -
/// the server describes the level before the program can be started - so it is a separate object
/// that <see cref="CsqcMessageHandler"/> keeps current and <see cref="CsqcHost"/> reads.
///
/// Every table is fixed-size and every index is checked here, because the indices come from the
/// server or from the program.
/// </summary>
public sealed class CsqcClientState
{
    /// <summary>CL_MAX_USERCMDS: how many input commands are remembered.</summary>
    public const int MaxUserCommands = 128;

    // qstats.h
    public const int StatHealth = 0, StatItems = 15, StatViewHeight = 16, StatViewZoom = 21;

    /// <summary>cl.stats: raw 32-bit values; getstatf reinterprets the bits as a float.</summary>
    public int[] Stats { get; } = new int[DpProtocol.MaxClStats];

    /// <summary>cl.scores, <see cref="MaxClients"/> rows in use.</summary>
    public CsqcPlayerInfo[] Scores { get; } = new CsqcPlayerInfo[DpProtocol.MaxScoreboard];
    public int MaxClients { get; private set; }
    /// <summary>GAME_COOP (0) or GAME_DEATHMATCH (1).</summary>
    public int GameType { get; private set; }

    /// <summary>cl.model_name: the server's model list. Index 0 is unused, 1 is the map.</summary>
    public string?[] ModelNames { get; } = new string?[DpProtocol.MaxModels];
    /// <summary>cl.sound_name.</summary>
    public string?[] SoundNames { get; } = new string?[DpProtocol.MaxSounds];
    /// <summary>cl.csqc_model_precache: models the program precached itself. Entry i is model index -(i+1).</summary>
    public List<string> CsqcModels { get; } = new();

    /// <summary>cl.worldmessage: the map's title.</summary>
    public string WorldMessage { get; private set; } = "";
    /// <summary>cl.worldname: "maps/x.bsp", or empty before a level is known.</summary>
    public string WorldModel { get; private set; } = "";
    /// <summary>Set for a level whose server announced package downloads ahead of svc_serverinfo: the
    /// presentation leaves the world and the precache alone in BeginLevel and loads them in
    /// LevelFilesArrived, when the packages are mounted.</summary>
    public bool LevelLoadDeferred { get; set; }
    /// <summary>cl.worldnamenoextension: "maps/x".</summary>
    public string WorldNameNoExtension { get; private set; } = "";
    /// <summary>cl.worldbasename: "x". The program's mapname global.</summary>
    public string WorldBaseName { get; private set; } = "";

    /// <summary>cl.viewentity: the server entity the view is attached to.</summary>
    public int ViewEntity { get; private set; }
    /// <summary>cl.realplayerentity: the first view entity the server named.</summary>
    public int RealPlayerEntity { get; private set; }
    /// <summary>cl.playerentity: the last view entity that was a player slot.</summary>
    public int PlayerEntity { get; private set; }

    /// <summary>cl.time: the client's clock, in server time.</summary>
    public double Time { get; set; }
    /// <summary>cl.mtime[0] and [1]: the timestamps of the last two server messages.</summary>
    public double ServerTime { get; private set; }
    public double ServerPrevTime { get; private set; }
    /// <summary>cls.signon.</summary>
    public int Signon { get; set; }
    /// <summary>cls.demoplayback.</summary>
    public bool IsDemo { get; set; }
    /// <summary>cls.timedemo: disables network entity interpolation.</summary>
    public bool TimeDemo { get; set; }
    /// <summary>cl_nolerp: disables network entity interpolation.</summary>
    public bool NoLerp { get; set; }
    /// <summary>cl_lerpexcess: extrapolation allowance past 1.0.</summary>
    public float LerpExcess { get; set; }
    /// <summary>sv.active: this process is also the server.</summary>
    public bool IsServer { get; set; }
    /// <summary>cl.islocalgame: a single-player game, the only case setpause acts in.</summary>
    public bool IsLocalGame { get; set; }
    public bool Paused { get; set; }
    public int Intermission { get; set; }

    // svc_clientdata and CL_LerpPlayer endpoints (cl.m*[0] = newest, cl.m*[1] = previous).
    public bool OnGround { get; internal set; }
    public bool InWater { get; private set; }
    /// <summary>cl.movement_predicted: true when engine-side <see cref="DpClientMovement.Replay"/> predicted <see cref="MovementOrigin"/>.</summary>
    public bool MovementPredicted { get; set; }
    /// <summary>cl.movement_replay: dirty flag set on <c>svc_time</c> and new input commands so replay runs once per change.</summary>
    public bool MovementReplay { get; set; }
    /// <summary>cl.movement_origin: predicted local player origin produced by <see cref="DpClientMovement.Replay"/>.</summary>
    public QcVector MovementOrigin { get; set; }
    /// <summary>cl_movement: whether client-side movement prediction is enabled.</summary>
    public bool MovementEnabled { get; set; } = true;
    /// <summary>cl_movement_replay: whether engine-side replay is enabled (Xonotic CSQC sets this to 0 when <c>csqcplayer</c> predicts in QC).</summary>
    public bool MovementReplayEnabled { get; set; } = true;
    /// <summary>cl_movement_minping: minimum unacknowledged command time (ms) before engine prediction engages.</summary>
    public float MovementMinPing { get; set; }
    /// <summary>cl_movement_track_canjump: require releasing jump between hops in engine prediction.</summary>
    public bool MovementTrackCanJump { get; set; } = true;
    /// <summary>
    /// Gentle interpolation grace past 1.0 used when spectating with <c>cl_lerpexcess 0</c>, so minor
    /// packet arrival jitter bridges smoothly instead of freezing the spectated view and spiking CSQC
    /// weapon-sway filters.
    /// </summary>
    public const float SpectateLerpExcess = 0.25f;

    /// <summary>cl.fixangle[0] and [1]: whether svc_setangle arrived in the newest / previous server message.</summary>
    public bool FixAngle0 { get; private set; }
    public bool FixAngle1 { get; private set; }
    /// <summary>
    /// True when the latest <c>svc_setangle</c> represents an actual snap/teleport (entering spectate,
    /// switching spectate target, teleporter cut, or large turn after a gap) rather than a brief single-tick
    /// dropped <c>svc_setangle</c> during continuous spectating.
    /// </summary>
    public bool IsTeleportFixAngle { get; private set; }
    /// <summary>True while actively spectating another entity via server <c>svc_setangle</c>.</summary>
    public bool IsSpectating => FixAngle0 && ViewEntity > 0 && RealPlayerEntity > 0 && ViewEntity != RealPlayerEntity;
    /// <summary>
    /// Effective extrapolation allowance past 1.0: uses <see cref="LerpExcess"/>, or at least
    /// <see cref="SpectateLerpExcess"/> while spectating on a live connection (outside demos and <c>cl_nolerp</c>).
    /// </summary>
    public float EffectiveLerpExcess
    {
        get
        {
            float baseExcess = float.IsFinite(LerpExcess) ? MathF.Max(0f, LerpExcess) : 0f;
            return !NoLerp && !IsDemo && IsSpectating ? MathF.Max(baseExcess, SpectateLerpExcess) : baseExcess;
        }
    }
    private int _consecutiveFixAngles;
    private int _missedFixAngleTicks;
    private int _lastFixAngleViewEntity;
    private double _lastFixAngleTime;
    private bool _viewEntityChanged;
    public QcVector MViewAngles0 { get; private set; }
    public QcVector MViewAngles1 { get; private set; }
    public QcVector MPunchAngle0 { get; private set; }
    public QcVector MPunchAngle1 { get; private set; }
    public QcVector MPunchVector0 { get; private set; }
    public QcVector MPunchVector1 { get; private set; }
    public QcVector MVelocity0 { get; private set; }
    public QcVector MVelocity1 { get; private set; }
    public float MViewZoom0 { get; private set; } = 1f;
    public float MViewZoom1 { get; private set; } = 1f;
    private bool _hasDemoAngles;

    public QcVector PunchAngle { get; private set; }
    public QcVector PunchVector { get; private set; }
    /// <summary>cl.movement_velocity: uninterpolated server velocity fed to CSQC <c>pmove_vel</c>.</summary>
    public QcVector Velocity { get; set; }
    /// <summary>cl.velocity: velocity interpolated between the last two <c>svc_clientdata</c> messages.</summary>
    public QcVector InterpolatedVelocity { get; private set; }
    /// <summary>cl.viewzoom: view zoom factor interpolated between the last two <c>svc_clientdata</c> messages.</summary>
    public float ViewZoom { get; private set; } = 1f;

    /// <summary>cl.viewangles.</summary>
    public QcVector ViewAngles { get; set; }
    /// <summary>The view entity's origin as the engine has it (the origin of its render matrix).</summary>
    public QcVector ViewEntityOrigin { get; set; }

    /// <summary>cls.servermovesequence: the last input command the server acknowledged.</summary>
    public uint ServerMoveSequence { get; set; }
    /// <summary>cl.movecmd: newest first, as DarkPlaces keeps it.</summary>
    public CsqcUserCommand[] MoveCommands { get; } = new CsqcUserCommand[MaxUserCommands];

    // cl.playerstandmins and friends (CL_ClearState).
    public QcVector PlayerStandMins { get; set; } = new(-16, -16, -24);
    public QcVector PlayerStandMaxs { get; set; } = new(16, 16, 24);
    public QcVector PlayerCrouchMins { get; set; } = new(-16, -16, -24);
    public QcVector PlayerCrouchMaxs { get; set; } = new(16, 16, 24);

    /// <summary>cl.qw_serverinfo: an info string serverkey reads. A DP7 server never fills it.</summary>
    public string ServerInfoString { get; set; } = "";

    // Mouse state behind setcursormode / getmousepos / setsensitivityscale.
    public bool WantsMouseMove { get; set; }
    public float SensitivityScale { get; set; } = 1;
    /// <summary>The pointer in virtual-screen pixels, as getmousepos reports it.</summary>
    public QcVector MousePosition { get; set; }
    /// <summary>key_dest == key_game and the console is closed: getmousepos answers zero otherwise.</summary>
    public bool GameHasKeyFocus { get; set; } = true;

    /// <summary>cl.movevars_gravity, for tracetoss.</summary>
    public float Gravity { get; set; } = 800;

    /// <summary>cl.entities, as far as getentity (#504) needs it. Null until something supplies one.</summary>
    public DpEntityTable? NetworkEntities { get; set; }

    /// <summary>Peer address of the active legacy connection (e.g. "192.0.2.1:26000"), for crypto_get* lookups.</summary>
    public string PeerAddress { get; set; } = "";

    /// <summary>Live negotiated crypto state for the active connection, or null when unauthenticated/disconnected.</summary>
    public PeerCryptoInfo? ActivePeerCrypto { get; set; }

    public CsqcClientState()
    {
        ResetMoveCommands();
    }

    private void ResetMoveCommands()
    {
        Array.Clear(MoveCommands);
        for (int i = 0; i < MoveCommands.Length; i++) MoveCommands[i].CanJump = true;
    }

    /// <summary>
    /// CL_ParseServerInfo: a level starts. Clears what CL_ClearState clears (stats, scoreboard, the
    /// precache lists, the view entity) and records the new lists.
    /// </summary>
    public void ApplyServerInfo(DpServerInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        Array.Clear(Stats);
        Array.Clear(Scores);
        Array.Clear(ModelNames);
        Array.Clear(SoundNames);
        ResetMoveCommands();
        CsqcModels.Clear();
        // CL_ClearState: "set up the float version of the stats array for easier access to float stats"
        // has no counterpart here; viewzoom starts at 255 (no zoom) and the items at zero.
        Stats[StatViewZoom] = 255;
        ViewEntity = RealPlayerEntity = PlayerEntity = 0;
        Intermission = 0;
        WantsMouseMove = false; // The previous level's CSQC cursor request ends with that level.
        OnGround = InWater = false;
        MovementPredicted = false;
        MovementReplay = false;
        MovementOrigin = default;
        FixAngle0 = FixAngle1 = IsTeleportFixAngle = false;
        _consecutiveFixAngles = 0;
        _missedFixAngleTicks = 0;
        _lastFixAngleViewEntity = 0;
        _lastFixAngleTime = 0;
        _viewEntityChanged = false;
        MViewAngles0 = MViewAngles1 = default;
        MPunchAngle0 = MPunchAngle1 = default;
        MPunchVector0 = MPunchVector1 = default;
        MVelocity0 = MVelocity1 = default;
        MViewZoom0 = MViewZoom1 = ViewZoom = 1f;
        _hasDemoAngles = false;
        PunchAngle = PunchVector = Velocity = InterpolatedVelocity = default;
        ServerTime = ServerPrevTime = Time = 0;
        Signon = 0;

        MaxClients = Math.Clamp(info.MaxClients, 0, DpProtocol.MaxScoreboard);
        GameType = info.GameType;
        WorldMessage = info.WorldMessage;
        for (int i = 1; i < info.Models.Count && i < ModelNames.Length; i++) ModelNames[i] = info.Models[i];
        for (int i = 1; i < info.Sounds.Count && i < SoundNames.Length; i++) SoundNames[i] = info.Sounds[i];

        // "set the base name for level-specific things": strip the extension, then the directory.
        WorldModel = info.WorldModel;
        int dot = WorldModel.LastIndexOf('.');
        int slash = WorldModel.LastIndexOf('/');
        WorldNameNoExtension = dot > slash ? WorldModel[..dot] : WorldModel;
        WorldBaseName = WorldNameNoExtension[(WorldNameNoExtension.LastIndexOf('/') + 1)..];
    }

    /// <summary>svc_precache: a model or sound the server added after the level started.</summary>
    public void ApplyPrecache(int index, bool isSound, string name)
    {
        string?[] table = isSound ? SoundNames : ModelNames;
        if (index > 0 && index < table.Length) table[index] = name;
    }

    /// <summary>svc_updatestat / svc_updatestatubyte.</summary>
    public void SetStat(int index, int value)
    {
        if ((uint)index < (uint)Stats.Length) Stats[index] = value;
    }

    /// <summary>svc_setview.</summary>
    public void SetView(int entity)
    {
        if ((uint)entity >= DpProtocol.MaxEdicts) return;
        if (ViewEntity != 0 && entity != ViewEntity)
        {
            _consecutiveFixAngles = 0;
            _missedFixAngleTicks = 0;
            _lastFixAngleViewEntity = 0;
            _viewEntityChanged = true;
        }
        ViewEntity = entity;
        // "assume first setview recieved is the real player entity"
        if (RealPlayerEntity == 0) RealPlayerEntity = entity;
        // "update cl.playerentity to this one if it is a valid player"
        if (entity >= 1 && entity <= MaxClients) PlayerEntity = entity;
    }

    /// <summary>
    /// svc_time (CL_NetworkTimeReceived) when no external <see cref="DpClientClock"/> owns the clock:
    /// updates timestamps, shifts <c>cl.fixangle</c>/<c>cl.mviewangles</c>, and clears stale entity
    /// extrapolation deltas when <see cref="LerpExcess"/> is positive.
    /// </summary>
    public void NetworkTimeReceived(double newTime)
    {
        ServerPrevTime = ServerTime;
        ServerTime = newTime;
        if (ServerPrevTime == ServerTime || Signon < DpProtocol.Signons || (IsDemo && TimeDemo))
            Time = ServerPrevTime = newTime;
        else if (IsDemo)
        {
            // "when time falls behind during demo playback it means the cl.mtime[1] was altered due to a
            // large time gap, so treat it as an instant change in time"
            if (Time < newTime - 0.1) ServerPrevTime = Time = newTime;
        }
        else
            ServerPrevTime = Math.Max(ServerPrevTime, ServerTime - 0.1);
        OnNetworkTimeShifted();
    }

    /// <summary>
    /// svc_time (CL_NetworkTimeReceived) when <see cref="DpClientClock"/> owns the clock: copies its
    /// already-clamped timestamps and shifts <c>cl.fixangle</c>/<c>cl.mviewangles</c> in the exact order
    /// DarkPlaces uses before <c>CSQC_UpdateNetworkTimes</c> runs.
    /// </summary>
    public void SyncNetworkTime(double serverTime, double serverPrevTime, double time)
    {
        ServerTime = serverTime;
        ServerPrevTime = serverPrevTime;
        Time = time;
        OnNetworkTimeShifted();
    }

    private void OnNetworkTimeShifted()
    {
        // cl_parse.c CL_NetworkTimeReceived (lines 3393-3420)
        bool clearLerp = EffectiveLerpExcess > 0;
        bool hadFix = FixAngle0;
        MovementReplay = true;
        OnGround = false;
        FixAngle1 = FixAngle0;
        FixAngle0 = false;
        IsTeleportFixAngle = false;
        if (!hadFix && _consecutiveFixAngles > 0)
        {
            _missedFixAngleTicks++;
            if (_missedFixAngleTicks > 1)
                _consecutiveFixAngles = 0;
        }
        if (!IsDemo) MViewAngles1 = MViewAngles0;
        if (clearLerp) NetworkEntities?.ClearLerpDeltaTimes();
    }

    /// <summary>
    /// svc_setangle (cl_parse.c:3992-4003): sets <see cref="ViewAngles"/> and records the target for
    /// <see cref="LerpPlayer"/>. A first-frame fixangle (teleporter, newly starting to spectate, or
    /// switching spectate target) snaps both endpoints so the camera never interpolates across the cut;
    /// consecutive fixangles (spectating) interpolate smoothly between server updates, tolerating a
    /// brief single-tick dropped <c>svc_setangle</c> on the same spectated entity without snapping.
    /// </summary>
    public void ApplySetAngle(QcVector angles)
    {
        ViewAngles = angles;
        if (!IsDemo)
        {
            bool spectatingSameTarget = ViewEntity > 0 && RealPlayerEntity > 0 && ViewEntity != RealPlayerEntity
                && !_viewEntityChanged && ViewEntity == _lastFixAngleViewEntity;
            bool briefGapWhileSpectating = spectatingSameTarget
                && _consecutiveFixAngles >= 2
                && _missedFixAngleTicks == 1
                && (ServerTime - _lastFixAngleTime) <= 0.25
                && MaxAngleDelta(MViewAngles0, angles) < 90f;

            FixAngle0 = true;
            MViewAngles0 = angles;
            bool shouldSnap = _viewEntityChanged || (!FixAngle1 && !briefGapWhileSpectating);
            if (shouldSnap) MViewAngles1 = angles;
            IsTeleportFixAngle = shouldSnap;

            _viewEntityChanged = false;
            _missedFixAngleTicks = 0;
            _lastFixAngleViewEntity = ViewEntity;
            _lastFixAngleTime = ServerTime;
            _consecutiveFixAngles = shouldSnap ? 1 : _consecutiveFixAngles + 1;
        }

        static float MaxAngleDelta(QcVector a, QcVector b)
        {
            static float AxisDelta(float x, float y)
            {
                float d = (y - x) % 360f;
                if (d > 180f) d -= 360f;
                else if (d < -180f) d += 360f;
                return MathF.Abs(d);
            }
            return MathF.Max(AxisDelta(a.X, b.X), MathF.Max(AxisDelta(a.Y, b.Y), AxisDelta(a.Z, b.Z)));
        }
    }

    /// <summary>
    /// CL_ReadDemoMessage (cl_demo.c:269-274): shifts the recorded demo view angles into
    /// <c>cl.mviewangles[1]</c> and stores the new message's angles in <c>cl.mviewangles[0]</c>.
    /// </summary>
    public void ApplyDemoAngles(QcVector angles)
    {
        MViewAngles1 = _hasDemoAngles ? MViewAngles0 : angles;
        MViewAngles0 = angles;
        _hasDemoAngles = true;
    }

    /// <summary>svc_clientdata (CL_ParseClientdata, cl_parse.c:2143-2258). For DP7 only the view height,
    /// items and zoom stats travel here; the rest of the stats come as svc_updatestat.</summary>
    public void ApplyClientData(in DpClientData data)
    {
        MPunchAngle1 = MPunchAngle0;
        MPunchVector1 = MPunchVector0;
        MVelocity1 = MVelocity0;
        MViewZoom1 = MViewZoom0;

        if (data.HasViewHeight) Stats[StatViewHeight] = data.ViewHeight;
        if (data.HasItems) Stats[StatItems] = data.Items;
        if (data.HasViewZoom) Stats[StatViewZoom] = data.ViewZoom;
        OnGround = data.OnGround;
        InWater = data.InWater;

        MPunchAngle0 = new QcVector(data.PunchAngle.X, data.PunchAngle.Y, data.PunchAngle.Z);
        MPunchVector0 = new QcVector(data.PunchVector.X, data.PunchVector.Y, data.PunchVector.Z);
        MVelocity0 = new QcVector(data.Velocity.X, data.Velocity.Y, data.Velocity.Z);
        // viewzoom interpolation
        MViewZoom0 = Math.Max(Stats[StatViewZoom], 2) * (1f / 255f);

        // Keep newest values immediately visible for callers that inspect state before CL_LerpPlayer.
        PunchAngle = MPunchAngle0;
        PunchVector = MPunchVector0;
        Velocity = MVelocity0; // cl.movement_velocity (uninterpolated, fed to CSQC pmove_vel)
        InterpolatedVelocity = MVelocity0;
        ViewZoom = MViewZoom0;
    }

    /// <summary>
    /// CL_LerpPlayer (cl_main.c:1994-2020): interpolates viewzoom, punchangle, punchvector, velocity,
    /// and — while spectating (<see cref="FixAngle0"/>) or playing a demo (<see cref="IsDemo"/>) —
    /// <see cref="ViewAngles"/> along the shortest angular arc.
    /// </summary>
    public void LerpPlayer(float frac)
    {
        ViewZoom = MViewZoom1 + frac * (MViewZoom0 - MViewZoom1);
        PunchAngle = LerpVector(MPunchAngle1, MPunchAngle0, frac);
        PunchVector = LerpVector(MPunchVector1, MPunchVector0, frac);
        InterpolatedVelocity = LerpVector(MVelocity1, MVelocity0, frac);

        // interpolate the angles if playing a demo or spectating someone
        if (IsDemo || FixAngle0)
        {
            ViewAngles = new QcVector(
                LerpAngle(MViewAngles1.X, MViewAngles0.X, frac),
                LerpAngle(MViewAngles1.Y, MViewAngles0.Y, frac),
                LerpAngle(MViewAngles1.Z, MViewAngles0.Z, frac));
        }

        static QcVector LerpVector(QcVector from, QcVector to, float t) => new(
            from.X + t * (to.X - from.X),
            from.Y + t * (to.Y - from.Y),
            from.Z + t * (to.Z - from.Z));

        static float LerpAngle(float from, float to, float t)
        {
            float d = to - from;
            if (d > 180f) d -= 360f;
            else if (d < -180f) d += 360f;
            return from + t * d;
        }
    }

    /// <summary>
    /// Evaluates the interpolated (or engine-predicted) origin and angles of networked entity
    /// <paramref name="number"/> at the client's current <see cref="Time"/> (CL_UpdateNetworkEntity,
    /// cl_main.c:1171-1208). Uses <see cref="MovementOrigin"/> for <see cref="PlayerEntity"/> when
    /// engine prediction is active and not continuously fixangled (spectating/cutscene).
    /// </summary>
    public void GetNetworkEntityPose(int number, out Vector3 origin, out Vector3 angles)
    {
        if (number == PlayerEntity && PlayerEntity > 0 && MovementPredicted && !IsSpectating && (!FixAngle1 || !FixAngle0))
        {
            origin = new Vector3(MovementOrigin.X, MovementOrigin.Y, MovementOrigin.Z);
            angles = new Vector3(0f, ViewAngles.Y, 0f);
            return;
        }
        if (NetworkEntities is not { } entities)
        {
            origin = default;
            angles = default;
            return;
        }
        entities.EvaluatePose(number, Time, NoLerp || (IsDemo && TimeDemo), EffectiveLerpExcess, out origin, out angles);
    }

    /// <summary>
    /// Updates <see cref="ViewEntityOrigin"/> from the interpolated pose of <see cref="ViewEntity"/>
    /// (the origin of <c>cl.entities[cl.viewentity].render.matrix</c> computed in CL_UpdateWorld).
    /// </summary>
    public void UpdateViewEntityOrigin()
    {
        if (NetworkEntities is { } entities && ViewEntity > 0 && ViewEntity < entities.Count)
        {
            GetNetworkEntityPose(ViewEntity, out Vector3 origin, out _);
            ViewEntityOrigin = new QcVector(origin.X, origin.Y, origin.Z);
        }
    }

    public void SetPlayerName(int client, string name)
    {
        if ((uint)client < (uint)MaxClients) Scores[client].Name = name;
    }

    public void SetPlayerFrags(int client, int frags)
    {
        if ((uint)client < (uint)MaxClients) Scores[client].Frags = frags;
    }

    public void SetPlayerColors(int client, int colors)
    {
        if ((uint)client < (uint)MaxClients) Scores[client].Colors = colors;
    }

    /// <summary>
    /// Sbar_SortFrags + Sbar_GetSortedPlayerIndex: the scoreboard row of the player in
    /// <paramref name="rank"/>th place (0 best), or -1. Rows without a name are not ranked.
    /// </summary>
    public int SortedPlayerIndex(int rank)
    {
        if (rank < 0) return -1;
        Span<int> order = stackalloc int[DpProtocol.MaxScoreboard];
        int count = 0;
        for (int i = 0; i < MaxClients; i++)
            if (!string.IsNullOrEmpty(Scores[i].Name)) order[count++] = i;
        if (rank >= count) return -1;
        // The C is a bubble sort that swaps only when the earlier row has strictly fewer frags, so
        // equal scores keep slot order. An insertion sort with the same comparison is equivalent.
        for (int i = 1; i < count; i++)
        {
            int row = order[i];
            int j = i - 1;
            while (j >= 0 && Scores[order[j]].Frags < Scores[row].Frags) { order[j + 1] = order[j]; j--; }
            order[j + 1] = row;
        }
        return order[rank];
    }

    /// <summary>CL_GetModelByIndex: the name behind a model index (negative: the program's own
    /// precaches), or null.</summary>
    public string? ModelNameForIndex(int index)
    {
        if (index == 0) return null;
        if (index < 0)
        {
            int slot = -(index + 1);
            return slot >= 0 && slot < CsqcModels.Count ? CsqcModels[slot] : null;
        }
        return index < ModelNames.Length ? ModelNames[index] : null;
    }

    /// <summary>
    /// Records a new input command at the head of the ring (what CL_Input does with cl.movecmd), so
    /// that getinputstate can replay it.
    /// </summary>
    public void PushMoveCommand(in CsqcUserCommand command)
    {
        Array.Copy(MoveCommands, 0, MoveCommands, 1, MoveCommands.Length - 1);
        MoveCommands[0] = command;
    }

    /// <summary>
    /// CL_RotateMoves: turns the view angles of every command the server has not yet acknowledged by
    /// the rotation whose axes are <paramref name="forward"/>, <paramref name="left"/> and
    /// <paramref name="up"/> - how a warpzone keeps predicted movement continuous through a portal.
    /// </summary>
    public void RotateMoves(QcVector forward, QcVector left, QcVector up)
    {
        for (int i = 0; i < MoveCommands.Length; i++)
        {
            if (MoveCommands[i].Sequence <= ServerMoveSequence) continue;
            QcCoreBuiltins.AngleVectors(MoveCommands[i].ViewAngles, out QcVector f, out _, out QcVector u);
            QcVector newForward = Transform(f), newUp = Transform(u);
            // The shared helper is AnglesFromVectors with flippitch set (what vectoangles wants); this
            // caller passes false, so undo the flip: both forms are normalised to [0, 360).
            QcVector angles = QcCoreBuiltins.AnglesFromVectors(newForward, newUp);
            if (angles.X != 0) angles.X = 360 - angles.X;
            MoveCommands[i].ViewAngles = angles;
        }

        // Matrix4x4_Transform with a zero translation: the vector's components along the three axes.
        QcVector Transform(QcVector v) => new(
            v.X * forward.X + v.Y * left.X + v.Z * up.X,
            v.X * forward.Y + v.Y * left.Y + v.Z * up.Y,
            v.X * forward.Z + v.Y * left.Z + v.Z * up.Z);
    }
}
