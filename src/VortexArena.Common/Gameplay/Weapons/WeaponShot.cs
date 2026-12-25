using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;

namespace VortexArena.Common.Framework
{
    public partial class Entity
    {
        /// <summary>
        /// The secret this player's spread is drawn from, 0 for none. The server picks it and tells only the
        /// player it belongs to, whose client then draws the same spread for the same command. With 0 the
        /// ordinary random stream is used, which nobody outside the server can follow.
        /// </summary>
        public uint WeaponSpreadKey;
    }
}

namespace VortexArena.Common.Gameplay
{
    using VortexArena.Common.Framework;

    /// <summary>
    /// The input command whose weapon step is running on this thread, if any. It names everything the step
    /// produces: the server tags the effects and sounds it sends to the shooter with it, so that their client
    /// can tell which of them it has already shown, and both sides seed the shot's spread from it.
    /// </summary>
    public static class WeaponShot
    {
        [System.ThreadStatic] private static Entity? _actor;
        [System.ThreadStatic] private static uint _seq;
        [System.ThreadStatic] private static uint _draws;
        [System.ThreadStatic] private static bool _drewSecretly;
        [System.ThreadStatic] private static PrandomContext? _random;

        /// <summary>The player whose weapons are being stepped, or null outside a weapon step.</summary>
        public static Entity? Actor => _actor;

        /// <summary>The input command being stepped, 0 outside a weapon step.</summary>
        public static uint Seq => _seq;

        /// <summary>
        /// The step has used random numbers that the other side cannot know, because the server keeps the spread
        /// secret (<c>sv_predict_spread 0</c>). What a client predicts after that is only a likely picture.
        /// </summary>
        public static bool DrewSecretly => _drewSecretly;

        internal static void Begin(Entity actor, uint seq)
        {
            _actor = actor;
            _seq = seq;
            _draws = 0;
            _drewSecretly = false;
        }

        internal static void End()
        {
            _actor = null;
            _seq = 0;
        }

        /// <summary>
        /// Use the shot's own random stream until the result is disposed. Every call within a command gets the
        /// next stream, so the server and the client agree as long as they ask in the same order. Only wrap
        /// draws that both sides make: a draw for something only the server does would shift those after it.
        /// </summary>
        public static Prandom.OverrideScope SeededDraw()
        {
            if (_actor is not { WeaponSpreadKey: not 0 } actor)
            {
                _drewSecretly = true;
                return Prandom.Use(Prandom.Active);
            }
            PrandomContext random = _random ??= new PrandomContext();
            random.SeedShot(Mix(actor.WeaponSpreadKey, _seq, _draws++));
            return Prandom.Use(random);
        }

        /// <summary>One uniform value in [0,1) from the shot's own stream.</summary>
        public static float SeededFloat()
        {
            using var random = SeededDraw();
            return Prandom.Float();
        }

        /// <summary>Stir the key, the command and the draw into one seed (the finishing step of splitmix64).</summary>
        private static uint Mix(uint key, uint seq, uint draw)
        {
            ulong z = ((ulong)key << 32 | seq) + (draw + 1UL) * 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return (uint)((z ^ (z >> 31)) >> 32);
        }
    }
}
