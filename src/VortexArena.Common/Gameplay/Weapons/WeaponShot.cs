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

        /// <summary>The player whose input command fired this projectile. Unlike <see cref="Owner"/> it stays the
        /// same when the projectile bounces or is reflected. Null for one that no command fired.</summary>
        public Entity? ShotOwner;

        /// <summary>The input command that fired this projectile.</summary>
        public uint ShotSeq;

        /// <summary>Which of that command's projectiles this is, from 1. 0 for one that no command fired.</summary>
        public int ShotIndex;

        /// <summary>The time on the side's own clock at which this projectile was fired.</summary>
        public float ShotBorn;

        /// <summary>Where this projectile goes was drawn from the server's secret random numbers.</summary>
        public bool ShotDrewSecretly;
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
        [System.ThreadStatic] private static int _index;
        [System.ThreadStatic] private static int _projectiles;
        [System.ThreadStatic] private static System.Collections.Generic.List<Entity>? _fired;
        [System.ThreadStatic] private static uint _draws;
        [System.ThreadStatic] private static bool _drewSecretly;
        [System.ThreadStatic] private static PrandomContext? _random;

        /// <summary>The player whose weapons are being stepped, or null outside a weapon step.</summary>
        public static Entity? Actor => _actor;

        /// <summary>The input command being stepped, 0 outside a weapon step. While a projectile acts, the
        /// command that fired it.</summary>
        public static uint Seq => _seq;

        /// <summary>The projectile that is acting, as its command counted them from 1; 0 while the command itself
        /// is being stepped.</summary>
        public static int Index => _index;

        /// <summary>The most projectiles of one command that get a number. The core weapons fire up to ten.</summary>
        public const int MaxProjectiles = 63;

        /// <summary>The projectiles of the last command that was stepped on this thread, until the next one begins.</summary>
        public static System.Collections.Generic.IReadOnlyList<Entity> Fired => _fired ??= new();

        /// <summary>
        /// The step has used random numbers that the other side cannot know, because the server keeps the spread
        /// secret (<c>sv_predict_spread 0</c>). What a client predicts after that is only a likely picture.
        /// </summary>
        public static bool DrewSecretly => _drewSecretly;

        internal static void Begin(Entity actor, uint seq)
        {
            _actor = actor;
            _seq = seq;
            _index = 0;
            _projectiles = 0;
            _fired?.Clear();
            _draws = 0;
            _drewSecretly = false;
        }

        internal static void End()
        {
            _actor = null;
            _seq = 0;
        }

        /// <summary>
        /// Give a projectile the identity by which the server and the shooter's client recognise it: the command
        /// being stepped and the place among the projectiles it fires. Without a command there is none to give.
        /// </summary>
        internal static void Number(Entity projectile)
        {
            if (_actor is null || _index != 0 || projectile.ShotIndex != 0 || _projectiles >= MaxProjectiles)
                return;
            projectile.ShotOwner = _actor;
            projectile.ShotSeq = _seq;
            projectile.ShotIndex = ++_projectiles;
            projectile.ShotBorn = Services.Api.Clock.Time;
            projectile.ShotDrewSecretly = _drewSecretly;
            (_fired ??= new()).Add(projectile);
        }

        /// <summary>
        /// Make <paramref name="projectile"/> older by <paramref name="seconds"/>, as if it had been fired that much
        /// earlier: everything it is still going to do comes sooner.
        /// </summary>
        public static void Age(Entity projectile, float seconds)
        {
            projectile.ShotBorn -= seconds;
            projectile.ProjectileExpires -= seconds;
            projectile.LTime -= seconds;
            if (projectile.NextThink > 0f)
                projectile.NextThink -= seconds;
            if (projectile.ProjectileDetonateTime >= 0f)
                projectile.ProjectileDetonateTime = System.MathF.Max(projectile.ProjectileDetonateTime - seconds, 0f);
            if (projectile.ClassName == "spike")
                projectile.MaxHealth -= seconds; // when a Crylink spike begins to fade
        }

        /// <summary>
        /// Everything that happens until the result is disposed is the doing of <paramref name="projectile"/>, so
        /// it belongs to the command that fired it. Wrap a projectile's touch and think in this. For an entity
        /// that no command fired it changes nothing.
        /// </summary>
        public static ProjectileScope Enter(Entity projectile) => new(projectile);

        /// <summary>
        /// What happens until the result is disposed belongs to no command: a weapon the client does not predict
        /// fires, and the shooter must be shown it like anybody else's shot.
        /// </summary>
        public static ProjectileScope Leave() => new(null);

        /// <summary>See <see cref="Enter"/> and <see cref="Leave"/>.</summary>
        public readonly ref struct ProjectileScope
        {
            private readonly bool _entered;
            private readonly Entity? _outerActor;
            private readonly uint _outerSeq, _outerDraws;
            private readonly int _outerIndex;
            private readonly bool _outerSecret;

            internal ProjectileScope(Entity? projectile)
            {
                if (projectile is { ShotIndex: 0 })
                    return;
                _entered = true;
                (_outerActor, _outerSeq, _outerIndex, _outerDraws, _outerSecret) = (_actor, _seq, _index, _draws, _drewSecretly);
                if (projectile is null)
                {
                    (_actor, _seq, _index) = (null, 0, 0);
                    return;
                }
                (_actor, _seq, _index, _draws, _drewSecretly) = (projectile.ShotOwner, projectile.ShotSeq,
                    projectile.ShotIndex, (uint)projectile.ShotIndex * 1000, projectile.ShotDrewSecretly);
            }

            public void Dispose()
            {
                if (_entered)
                    (_actor, _seq, _index, _draws, _drewSecretly) = (_outerActor, _outerSeq, _outerIndex, _outerDraws, _outerSecret);
            }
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

        /// <summary>
        /// One uniform value in [0,1) that both sides get for the same shot, outside its stream, so only one side
        /// may ask for it too. For something the shot does now and then. When the client cannot know the server's
        /// value it gets 1, and leaves it to the server.
        /// </summary>
        public static float Chance()
        {
            if (_actor is { WeaponSpreadKey: not 0 } actor)
                return (Mix(actor.WeaponSpreadKey, _seq, uint.MaxValue - 1 - (uint)_index) >> 8) / 16777216f;
            return PredictionContext.Current is null ? Prandom.Float() : 1f;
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
