using VortexArena.Common.Gameplay;

namespace VortexArena.Common.Framework
{
    public partial class Entity
    {
        /// <summary>The pushes this player's own explosions gave them lately. Null until the first one.</summary>
        public OwnPushLog? OwnPushes;
    }
}

namespace VortexArena.Common.Gameplay
{
    /// <summary>
    /// The latest pushes a player got from their own shots, such as rocket jumps, each with the shot it came from.
    /// The server sends them to the player, whose client has already moved them by the push it worked out itself and
    /// must know when the server's movement contains it (planning/specs/predicted-weapons.md, section 6).
    /// </summary>
    public sealed class OwnPushLog
    {
        /// <summary>How long a push is listed, in seconds: long enough to outlast a few lost snapshots.</summary>
        public const float Memory = 0.5f;

        /// <summary>The most that are remembered. A salvo of the weapon with the most projectiles fits.</summary>
        public const int Capacity = 32;

        /// <summary>How many pushes of one projectile are told apart. Bouncing ones explode more than once.</summary>
        public const int Repeats = 4;

        private readonly (uint Seq, int Index, int Repeat, float Time)[] _entries = new (uint, int, int, float)[Capacity];
        private int _next;

        public void Add(uint seq, int index, float time)
        {
            int repeat = 0;
            foreach (var entry in _entries)
                if (entry.Seq == seq && entry.Index == index)
                    repeat++;
            _entries[_next] = (seq, index, repeat % Repeats, time);
            _next = (_next + 1) % Capacity;
        }

        /// <summary>
        /// Entry <paramref name="i"/> of <see cref="Capacity"/>, oldest first, or false when it is empty or too old at
        /// <paramref name="now"/>. <paramref name="repeat"/> tells the pushes of one projectile apart.
        /// </summary>
        public bool TryGet(int i, float now, out uint seq, out int index, out int repeat)
        {
            (seq, index, repeat, float time) = _entries[(_next + i) % Capacity];
            return seq != 0 && time <= now && now - time <= Memory;
        }

        public void Clear() => System.Array.Clear(_entries);
    }
}
