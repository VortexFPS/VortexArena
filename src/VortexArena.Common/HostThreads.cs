using System;

namespace VortexArena.Common;

/// <summary>
/// Whether this build may start threads. In a browser it may not: the runtime is built with one thread, so
/// <c>Thread.Start</c> throws and a wait on anything another thread was to finish never returns. Work that has a
/// thread of its own on a desktop then runs on the frame thread, in pieces where it is long.
/// <para>VORTEX_ONE_THREAD=1 turns the same paths on in a desktop build, so they can be tested without a browser.</para>
/// </summary>
public static class HostThreads
{
    /// <summary>True in a browser.</summary>
    public static readonly bool Browser = OperatingSystem.IsBrowser();

    /// <summary>True where no thread may be started.</summary>
    public static readonly bool Single = Browser || Environment.GetEnvironmentVariable("VORTEX_ONE_THREAD") == "1";
}
