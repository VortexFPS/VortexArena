using System.Numerics;

namespace VortexArena.Common.Framework;

public partial class Entity
{
    /// <summary>
    /// The ragdoll of a dead player as the server last had it (<c>EntityField.Ragdoll</c>), or null when there is none and
    /// clients have to make do with their own. Never written into: a changed body is a new array.
    /// </summary>
    public byte[]? RagdollPose;

    /// <summary>The server's simulation behind <see cref="RagdollPose"/>. It stays with the body when its player respawns.</summary>
    public object? RagdollBody;

    /// <summary>Where the last damage since the last look at the ragdoll went in, in the world.</summary>
    public Vector3? RagdollHit;

    /// <summary>What a player was doing at the end of the last tick they lived through, until their death has used it.</summary>
    public Vector3 LiveVelocity;
    public bool LiveOnGround, LiveKnown;

    public void ClearRagdoll()
    {
        RagdollPose = null;
        RagdollBody = null;
        RagdollHit = null;
    }
}
