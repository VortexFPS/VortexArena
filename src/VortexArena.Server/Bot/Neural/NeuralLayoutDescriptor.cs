using System;
using System.Text;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// A canonical description of the observation and action layout: every section's name and width, in the
/// order the vector lays them out. Exchanged at the trainer handshake so the two ends can prove they mean
/// the same thing by the same numbers.
/// </summary>
/// <remarks>
/// <para><b>Why sizes were not enough.</b> The handshake used to compare the observation and action LENGTHS
/// and nothing else. That cannot see a size-preserving change: swap two equal-width sections, or repurpose
/// the floats inside one, and both ends still agree on 302 while disagreeing about what the 302 numbers
/// mean. Nothing crashes. The network keeps producing plausible actions from misread inputs, and the only
/// symptom is a training run that stops improving for no visible reason — which is the failure
/// <c>va_neural/layout.py</c> in NeuralBotLab was written to guard against and could not, on its own,
/// catch.</para>
///
/// <para><b>Why the whole string travels, not just a hash.</b> A hash reports only THAT two layouts differ,
/// which leaves whoever is holding the failed run to diff eleven constants by hand. Roughly two hundred
/// bytes, once per handshake, buys an error that names the section instead. <see cref="Fingerprint"/> still
/// exists for the compact form that belongs in a log line or a run's config.json.</para>
///
/// <para>Section names match the Python mirror's constants (<c>OBS_PROPRIO</c> is <c>proprio</c>, and so on)
/// so an error message reads the same on both sides of the socket.</para>
/// </remarks>
public static class NeuralLayoutDescriptor
{
    /// <summary>FNV-1a fingerprint of the legacy v1 322-float observation contract (W10_BASE / W12_u3000).</summary>
    public const ulong LegacyFingerprint = 0x0a87e28dc85c9e5eUL;

    /// <summary>FNV-1a fingerprint of the Wave 14-17 v2 576-float observation contract.</summary>
    public const ulong V2Fingerprint = 0xc3ef4af651a12912UL;

    /// <summary>FNV-1a fingerprint of the Wave 18 v3 608-float observation contract.</summary>
    public const ulong CurrentFingerprint = 0xc3e0b62f77802cc3UL;

    /// <summary>
    /// Build the current (608-float) descriptor from the live constants. Deriving it rather than restating
    /// it is the point: a section that changes width cannot change it here and stay silent there.
    /// </summary>
    public static string Build() => BuildCore(includeWave14Sections: true, includeWave18Sections: true);

    /// <summary>Build the exact Wave 14-17 v2 576-float layout descriptor.</summary>
    public static string BuildV2() => BuildCore(includeWave14Sections: true, includeWave18Sections: false);

    /// <summary>Build the exact legacy v1 322-float layout descriptor.</summary>
    public static string BuildLegacy() => BuildCore(includeWave14Sections: false, includeWave18Sections: false);

    /// <summary>Build the canonical layout descriptor for a supported observation width (322, 576, or 608).</summary>
    public static string BuildForSize(int obsSize) => obsSize switch
    {
        NeuralObservation.LegacySize => BuildLegacy(),
        NeuralObservation.V2Size => BuildV2(),
        var s when s == NeuralObservation.Size => Build(),
        _ => throw new ArgumentOutOfRangeException(
            nameof(obsSize), obsSize,
            $"Unsupported observation size {obsSize}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}."),
    };

    /// <summary>Return the validated 64-bit FNV-1a layout fingerprint for a supported observation width (322, 576, or 608).</summary>
    public static ulong FingerprintForSize(int obsSize) => obsSize switch
    {
        NeuralObservation.LegacySize => LegacyFingerprint,
        NeuralObservation.V2Size => V2Fingerprint,
        var s when s == NeuralObservation.Size => Fingerprint(Build()),
        _ => throw new ArgumentOutOfRangeException(
            nameof(obsSize), obsSize,
            $"Unsupported observation size {obsSize}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}."),
    };

    private static string BuildCore(bool includeWave14Sections, bool includeWave18Sections)
    {
        var sb = new StringBuilder(340);

        sb.Append("obs:");
        Section(sb, "proprio", NeuralObservation.ProprioFloats, first: true);
        Section(sb, "weapon", NeuralObservation.WeaponFloats);
        Section(sb, "goal", NeuralObservation.GoalFloats);
        Section(sb, "aim", NeuralObservation.AimFloats);
        Section(sb, "history", NeuralObservation.HistoryFloats);
        Section(sb, "prev_action", NeuralObservation.PrevActionFloats);
        Section(sb, "navfield", NavField.ProbeFloats);
        Section(sb, "navfield_up", NavField.UpperProbeFloats);
        Section(sb, "route", NeuralObservation.RouteFloats);
        Section(sb, "features", MapFeatures.ObservationFloats);
        Section(sb, "trace_fan", NeuralObservation.TraceFanFloats);
        Section(sb, "orientation", NeuralObservation.OrientationFloats);
        Section(sb, "phys_extra", NeuralObservation.PhysExtraFloats);
        Section(sb, "tactical", NeuralObservation.TacticalFloats);
        if (includeWave14Sections)
        {
            Section(sb, "patch", NeuralObservation.PatchFloats);
            Section(sb, "ribbon_extra", NeuralObservation.RibbonExtraFloats);
            Section(sb, "context", NeuralObservation.ContextFloats);
        }
        if (includeWave18Sections)
        {
            Section(sb, "landing", NeuralObservation.LandingFloats);
        }

        sb.Append("|act:");
        Section(sb, "move", ActionSpace.MoveCount, first: true);
        Section(sb, "jump", ActionSpace.JumpCount);
        Section(sb, "crouch", ActionSpace.CrouchCount);
        Section(sb, "attack1", ActionSpace.Attack1Count);
        Section(sb, "attack2", ActionSpace.Attack2Count);
        Section(sb, "weapon", ActionSpace.WeaponCount);
        // The two continuous heads are one float each and sit after every categorical block. Naming them
        // here keeps a reordering of yaw/pitch visible, which their equal width would otherwise hide.
        Section(sb, "yaw", 1);
        Section(sb, "pitch", 1);

        // The wire action is the ENCODED form (six chosen indices then two continuous values), which is a
        // different number from the logit count and has skewed independently of it before.
        sb.Append("|wire=").Append(ActionEncoding.Size);

        return sb.ToString();
    }

    /// <summary>
    /// True ONLY for the three validated <c>.vxpw</c> v2 contracts: current 608-float (<c>0xc3e0b62f77802cc3</c>),
    /// v2 576-float (<c>0xc3ef4af651a12912</c>), and legacy v1 322-float (<c>0x0a87e28dc85c9e5e</c>).
    /// Every other <c>(inputSize, fingerprint)</c> pair is rejected.
    /// </summary>
    public static bool IsSupportedV2Contract(int inputSize, ulong fingerprint)
        => (inputSize == NeuralObservation.Size && fingerprint == Fingerprint(Build()))
           || (inputSize == NeuralObservation.V2Size && fingerprint == V2Fingerprint)
           || (inputSize == NeuralObservation.LegacySize && fingerprint == LegacyFingerprint);

    /// <summary>True when <paramref name="inputSize"/> matches a supported layout (608, 576, or 322).</summary>
    public static bool IsSupportedInputSize(int inputSize)
        => inputSize == NeuralObservation.Size
           || inputSize == NeuralObservation.V2Size
           || inputSize == NeuralObservation.LegacySize;

    /// <summary>True when <paramref name="net"/> matches a validated input/output contract supported by this build.</summary>
    public static bool IsSupportedPolicyShape(PolicyNetwork net)
    {
        if (net.OutputSize != ActionSpace.Size) return false;
        return net.IsRecurrent
            ? IsSupportedV2Contract(net.InputSize, net.LayoutFingerprint)
            : IsSupportedInputSize(net.InputSize);
    }

    private static void Section(StringBuilder sb, string name, int width, bool first = false)
    {
        if (!first) sb.Append(',');
        sb.Append(name).Append('=').Append(width);
    }

    /// <summary>
    /// FNV-1a over the descriptor's UTF-8 bytes: the compact form for logs and run manifests.
    /// </summary>
    /// <remarks>
    /// Hand-rolled on purpose. .NET's <c>string.GetHashCode</c> is randomised per process and Python's
    /// <c>hash()</c> is salted per interpreter, so neither can agree with the other or with itself across
    /// runs. FNV-1a is eight lines in both languages and gives the same number everywhere, forever.
    /// </remarks>
    public static ulong Fingerprint(string descriptor)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;
        foreach (byte b in Encoding.UTF8.GetBytes(descriptor))
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }

    /// <summary>The current layout's fingerprint as sixteen hex digits.</summary>
    public static string ShortForm => Fingerprint(Build()).ToString("x16");
}
