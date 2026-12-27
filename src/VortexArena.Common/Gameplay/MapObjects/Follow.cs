// Port of qcsrc/common/mapobjects/misc/follow.qc (misc_follow) — SVQC half.
//
// misc_follow attaches one map entity to another at INITPRIO_FINDTARGET. It finds a SOURCE (the entity to
// follow / attach to, by .killtarget) and a DESTINATION (the entity that follows / attaches, by .target),
// then — depending on spawnflags — either parents dst to src with setattachment (FOLLOW_ATTACH) or makes dst
// ride src via MOVETYPE_FOLLOW (no flag). FOLLOW_LOCAL chooses the "local" variant of each. The misc_follow
// edict itself is deleted afterward (so it is useless to CSQC, as the QC header notes), UNLESS .jointtype is
// set (then it persists carrying the src/dst it joined).
//
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;
using VortexArena.Common.Services;

namespace VortexArena.Common.Framework
{
    public partial class Entity
    {
        /// <summary>
        /// QC <c>.v_angle</c> as the MOVETYPE_FOLLOW relative-angle bookkeeping (follow_sameorigin /
        /// dynlight_find_aiment): the followed entity's angle offset, stored so the follower's world angles can
        /// be recomputed each frame. Shared by misc_follow and dynlight (same QC field).
        /// </summary>
        public Vector3 VAngle;

        /// <summary>QC <c>.jointtype</c> — misc_follow joint kind; when set the misc_follow edict persists
        /// (carrying its src in .aiment and dst in .enemy) instead of deleting itself.</summary>
        public float JointType;

        // FOLLOW_ATTACH is a render transform. Unlike MOVETYPE_FOLLOW it does not move the edict.
        public sealed record Attachment(string Tag, BoneMatrix Local);
        public Attachment? MapAttachment;
    }
}

namespace VortexArena.Common.Gameplay
{
    using VortexArena.Common.Framework;

    /// <summary><c>misc_follow</c> — attach/follow one entity to another at spawn. Registered by <see cref="MapObjectsRegistry"/>.</summary>
    public static class Follow
    {
        // ---- spawnflags (follow.qh:4-5) ----
        public const int Attach = 1 << 0; // FOLLOW_ATTACH — parent via setattachment (else MOVETYPE_FOLLOW)
        public const int Local = 1 << 1;  // FOLLOW_LOCAL  — the "local"/same-origin variant

        // The INITPRIO_FINDTARGET deferred-resolve queue (drained by MapObjectsRegistry.RunPostSpawn).
        private static readonly List<Entity> _pendingInit = new();

        internal static void ClearPending() => _pendingInit.Clear();

        /// <summary><c>spawnfunc(misc_follow)</c> (follow.qc:66-69): defer the attach to INITPRIO_FINDTARGET.</summary>
        public static void FollowSetup(Entity this_)
        {
            this_.ClassName = "misc_follow";
            // QC: InitializeEntity(this, follow_init, INITPRIO_FINDTARGET);
            if (!_pendingInit.Contains(this_))
                _pendingInit.Add(this_);
        }

        /// <summary>
        /// Resolve every queued misc_follow — the headless analogue of QC's INITPRIO_FINDTARGET pass (run by
        /// <see cref="MapObjectsRegistry.RunPostSpawn"/> before start-open placement and door linking).
        /// Safe to call repeatedly.
        /// </summary>
        public static void RunDeferredInit()
        {
            if (_pendingInit.Count == 0)
                return;
            Entity[] batch = _pendingInit.ToArray();
            _pendingInit.Clear();
            foreach (Entity e in batch)
                if (!e.IsFreed)
                    FollowInit(e);
        }

        /// <summary>Port of <c>follow_init</c> (follow.qc:5-64).</summary>
        private static void FollowInit(Entity this_)
        {
            // QC: src = find(targetname, killtarget); dst = find(targetname, target);
            Entity? src = !string.IsNullOrEmpty(this_.KillTarget) ? MapMover.FindFirstByTargetName(this_.KillTarget) : null;
            Entity? dst = !string.IsNullOrEmpty(this_.Target) ? MapMover.FindFirstByTargetName(this_.Target) : null;

            // QC: if(!src && !dst) { objerror(...); return; }
            if (src is null && dst is null)
                return;

            if (this_.JointType != 0f)
            {
                // QC: a joint — the misc_follow edict must STAY, carrying src in .aiment and dst in .enemy.
                this_.Aiment = src;
                this_.Enemy = dst;
                return;
            }

            // QC: else if(!src || !dst) { objerror(...); return; }
            if (src is null || dst is null)
                return;

            if ((this_.SpawnFlags & Attach) != 0)
            {
                string tag = this_.Message ?? "";
                var local = WorldMatrix(dst);
                if ((this_.SpawnFlags & Local) == 0)
                {
                    // attach_sameorigin preserves the authored WORLD pose at bind time.
                    var parent = ParentMatrix(src, tag, 0, null);
                    local = BoneMatrix.Concat(parent.InverseOrthonormal(), local);
                }
                dst.MapAttachment = new Entity.Attachment(tag, local);
                dst.Aiment = src;
                if (Api.Services is not null)
                    Api.Models.SetAttachment(dst, src, tag);

                dst.Solid = Solid.Not; // QC: dst.solid = SOLID_NOT; // solid doesn't work with attachment
                MapMover.RemoveEntity(this_); // QC: delete(this);
            }
            else
            {
                // follow (follow.qc:47-63)
                if ((this_.SpawnFlags & Local) != 0)
                {
                    // QC: set_movetype(dst, MOVETYPE_FOLLOW); dst.aiment = src;
                    //     dst.view_ofs = dst.origin; dst.v_angle = dst.angles;
                    dst.MoveType = MoveType.Follow;
                    dst.Aiment = src;
                    // dst.punchangle left unchanged (QC keeps it)
                    dst.ViewOfs = dst.Origin;
                    dst.VAngle = dst.Angles;
                }
                else
                {
                    FollowSameOrigin(dst, src); // QC: follow_sameorigin(dst, src);
                }

                MapMover.RemoveEntity(this_); // QC: delete(this);
            }
        }

        /// <summary>Port of <c>follow_sameorigin</c> (util.qc:2110-2117): MOVETYPE_FOLLOW + relative origin/angles.</summary>
        private static void FollowSameOrigin(Entity e, Entity to)
        {
            e.MoveType = MoveType.Follow;        // QC: set_movetype(e, MOVETYPE_FOLLOW);
            e.Aiment = to;                       // QC: e.aiment = to;
            e.PunchAngle = to.Angles;            // QC: e.punchangle = to.angles;
            e.ViewOfs = e.Origin - to.Origin;    // QC: e.view_ofs = e.origin - to.origin;
            e.VAngle = e.Angles - to.Angles;     // QC: e.v_angle = e.angles - to.angles;
        }

        private const int MaxAttachmentDepth = 16;

        private static BoneMatrix ModelMatrix(Entity e)
        {
            EntityRenderAxes.Axes(e.Angles, EntityRenderAxes.ReversesPitch(e.Model), out var f, out var l, out var u);
            return new BoneMatrix(f, l, u, e.Origin);
        }

        private static BoneMatrix WorldMatrix(Entity e, int depth = 0, HashSet<Entity>? visited = null)
        {
            if (e.MapAttachment is not { } attachment || e.Aiment is not { IsFreed: false } parent)
                return ModelMatrix(e);
            if (depth >= MaxAttachmentDepth)
                return ModelMatrix(e);
            if (depth == 0)
            {
                // Zero-alloc fast path for single-level attachments (common case): only track cycles when nested.
                if (parent.MapAttachment is null || parent.Aiment is not { IsFreed: false })
                    return BoneMatrix.Concat(ParentMatrix(parent, attachment.Tag, 1, null), attachment.Local);
                if (ReferenceEquals(parent, e))
                    return ModelMatrix(e);
                visited = new HashSet<Entity>(ReferenceEqualityComparer.Instance) { e };
            }
            else
            {
                visited ??= new HashSet<Entity>(ReferenceEqualityComparer.Instance);
                if (!visited.Add(e))
                    return ModelMatrix(e);
            }
            return BoneMatrix.Concat(ParentMatrix(parent, attachment.Tag, depth + 1, visited), attachment.Local);
        }

        private static BoneMatrix ParentMatrix(Entity parent, string tag, int depth, HashSet<Entity>? visited)
        {
            BoneMatrix parentWorld = WorldMatrix(parent, depth, visited);
            if (tag.Length != 0 && Api.Services is not null
                && Api.Models.TryGetTag(parent, tag, out var origin, out var f, out var r, out var u))
            {
                var tagWorld = new BoneMatrix(f, -r, u, origin);
                if (parent.MapAttachment is null)
                    return tagWorld;
                // TryGetTag computes the tag relative to parent's own Origin/Angles; lift it onto parentWorld
                // when the parent itself rides a FOLLOW_ATTACH ancestor.
                var tagLocal = BoneMatrix.Concat(ModelMatrix(parent).InverseOrthonormal(), tagWorld);
                return BoneMatrix.Concat(parentWorld, tagLocal);
            }
            return parentWorld;
        }

        /// <summary>Sample attachments after all movers advance, including parents later in the BSP lump and
        /// nested FOLLOW_ATTACH chains. Compose axes before converting back to wire angles. Darkzone mounts a
        /// yawed gear on a pitch axis.</summary>
        public static (Vector3 Origin, Vector3 Angles) RenderPose(Entity e)
        {
            if (e.MapAttachment is null || e.Aiment is not { IsFreed: false })
                return (e.Origin, e.Angles);
            var world = WorldMatrix(e);
            var angles = world.ToAngles();
            if (EntityRenderAxes.ReversesPitch(e.Model))
                angles.X = -angles.X;
            return (world.Origin, angles);
        }
    }
}
