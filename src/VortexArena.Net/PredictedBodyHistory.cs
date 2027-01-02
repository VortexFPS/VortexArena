using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using Vector3 = System.Numerics.Vector3;

namespace VortexArena.Net;

/// <summary>
/// What the movement code remembers on the player's body from one command to the next (when they last stood on the
/// ground, whether jump is held, a dodge in progress), and the time each command first ran at. A snapshot carries
/// none of it, and prediction runs the same commands again after every snapshot. Without this, a repeated command
/// would start from what the newest command left behind: a jump pressed in it would look as if it was held already.
/// </summary>
public sealed class PredictedBodyHistory
{
    private const EntFlags RememberedFlags = EntFlags.JumpReleased | EntFlags.WaterJump;
    /// <summary>The clock went back this far: the server restarted its match, so the old times mean nothing.</summary>
    private const float RestartSeconds = 1f;

    private readonly Entity _body;
    private readonly ISettableClock? _clock;
    private readonly Slot[] _slots = new Slot[PredictionBuffer.Capacity];
    private uint _last;
    private float _commandTime;
    private float _frameTime;

    /// <param name="body">The predicted player's body.</param>
    /// <param name="clock">The clock the movement code reads, when prediction may set it. Null on a listen server,
    /// where it is the running world's own clock.</param>
    public PredictedBodyHistory(Entity body, ISettableClock? clock)
    {
        _body = body;
        _clock = clock;
    }

    /// <summary>Call before the command runs: puts the body and the clock where they were for it.</summary>
    public void Begin(uint seq)
    {
        if (seq == 0)
            return;
        ref Slot before = ref _slots[(seq - 1) % PredictionBuffer.Capacity];
        bool known = before.Seq == seq - 1 && before.Seq != 0;
        if (known && _last != seq - 1)
            before.Restore(_body);

        if (_clock is null)
            return;
        _frameTime = _clock.Time;
        ref Slot own = ref _slots[seq % PredictionBuffer.Capacity];
        _commandTime = own.Seq == seq ? own.Time : _frameTime;
        if (known && _commandTime < before.Time - RestartSeconds)
            ForgetTimes(_body);
        _clock.Time = _commandTime;
    }

    /// <summary>Call after the command ran: remembers what it left behind and gives the clock back to the frame.</summary>
    public void End(uint seq)
    {
        if (seq == 0)
            return;
        _slots[seq % PredictionBuffer.Capacity].Capture(_body, seq, _commandTime);
        _last = seq;
        if (_clock is not null)
            _clock.Time = _frameTime;
    }

    private static void ForgetTimes(Entity e)
    {
        e.LastGroundTime = float.NegativeInfinity;
        e.TeleportTime = 0f;
        e.PauseRegenFinished = 0f;
        e.LastWallJumpTime = 0f;
        e.LastDodgingTime = 0f;
        e.DodgeLastForwardTime = e.DodgeLastBackwardTime = e.DodgeLastLeftTime = e.DodgeLastRightTime = 0f;
    }

    private struct Slot
    {
        public uint Seq;
        public float Time;
        private EntFlags _flags, _lastFlags;
        private float _lastGround, _teleport, _pauseRegen, _forwardOld;
        private Vector3 _moveDir;
        private bool _onSlick, _jetpackStopped;
        private int _jumpPads;
        private int _pressedKeys, _multijumpCount;
        private bool _multijumpReady;
        private float _wallJump;
        private float _dodgeAction, _dodgeSingle, _dodgeTime, _dodgeTotal, _dodgeRemaining;
        private float _tapForward, _tapBackward, _tapLeft, _tapRight;
        private Vector3 _dodgeDirection;

        public void Capture(Entity e, uint seq, float time)
        {
            Seq = seq;
            Time = time;
            _flags = e.Flags & RememberedFlags;
            _lastFlags = e.LastFlags;
            _lastGround = e.LastGroundTime;
            _teleport = e.TeleportTime;
            _pauseRegen = e.PauseRegenFinished;
            _forwardOld = e.MovementForwardOld;
            _moveDir = e.MoveDir;
            _onSlick = e.OnSlick;
            _jetpackStopped = e.JetpackStopped;
            _jumpPads = e.JumpPadCount;
            _pressedKeys = e.PressedKeys;
            _multijumpCount = e.MultijumpCount;
            _multijumpReady = e.MultijumpReady;
            _wallJump = e.LastWallJumpTime;
            _dodgeAction = e.DodgingAction;
            _dodgeSingle = e.DodgingSingleAction;
            _dodgeTime = e.LastDodgingTime;
            _dodgeTotal = e.DodgingForceTotal;
            _dodgeRemaining = e.DodgingForceRemaining;
            _dodgeDirection = e.DodgingDirection;
            _tapForward = e.DodgeLastForwardTime;
            _tapBackward = e.DodgeLastBackwardTime;
            _tapLeft = e.DodgeLastLeftTime;
            _tapRight = e.DodgeLastRightTime;
        }

        public readonly void Restore(Entity e)
        {
            e.Flags = (e.Flags & ~RememberedFlags) | _flags;
            e.LastFlags = _lastFlags;
            e.LastGroundTime = _lastGround;
            e.TeleportTime = _teleport;
            e.PauseRegenFinished = _pauseRegen;
            e.MovementForwardOld = _forwardOld;
            e.MoveDir = _moveDir;
            e.OnSlick = _onSlick;
            e.JetpackStopped = _jetpackStopped;
            e.JumpPadCount = _jumpPads;
            e.PressedKeys = _pressedKeys;
            e.MultijumpCount = _multijumpCount;
            e.MultijumpReady = _multijumpReady;
            e.LastWallJumpTime = _wallJump;
            e.DodgingAction = _dodgeAction;
            e.DodgingSingleAction = _dodgeSingle;
            e.LastDodgingTime = _dodgeTime;
            e.DodgingForceTotal = _dodgeTotal;
            e.DodgingForceRemaining = _dodgeRemaining;
            e.DodgingDirection = _dodgeDirection;
            e.DodgeLastForwardTime = _tapForward;
            e.DodgeLastBackwardTime = _tapBackward;
            e.DodgeLastLeftTime = _tapLeft;
            e.DodgeLastRightTime = _tapRight;
        }
    }
}
