using System;
using System.Collections.Generic;

namespace VortexArena.Common.Loading;

/// <summary>The steps of a load, in the order they are shown.</summary>
public enum LoadingStage { Connect, Download, Map, Assets, Shaders, Ready }

public enum LoadingStageState { Pending, Current, Done }

/// <summary>
/// Which steps a load has, which one it is at and which are behind it. The owner of the load says what it is doing with
/// <see cref="Enter"/>; downloads come and go on top of that with <see cref="BeginDownload"/> and
/// <see cref="EndDownload"/>, because a server may hand out files at almost any moment.
///
/// <para>A step that was passed stays passed: the game connects to a server after it has loaded its own files, and the row
/// must not run backwards when it does. Only <see cref="Restart"/> starts over.</para>
/// </summary>
public sealed class LoadingStageTracker
{
    private const int Count = (int)LoadingStage.Ready + 1;
    private readonly bool[] _planned = new bool[Count];
    private readonly List<LoadingStage> _shown = new(Count);

    public LoadingStageTracker() => Restart(LoadingStage.Connect, LoadingStage.Map, LoadingStage.Assets, LoadingStage.Shaders, LoadingStage.Ready);

    /// <summary>What the load itself is at, whether or not a download is on top of it.</summary>
    public LoadingStage Stage { get; private set; }
    public bool Downloading { get; private set; }
    /// <summary>What the row of steps points at.</summary>
    public LoadingStage Current => Downloading ? LoadingStage.Download : Stage;
    /// <summary>The steps to show. <see cref="LoadingStage.Download"/> is among them once something was downloaded.</summary>
    public IReadOnlyList<LoadingStage> Shown => _shown;

    /// <summary>Starts over with these steps. <see cref="LoadingStage.Ready"/> is always one of them.</summary>
    public void Restart(params LoadingStage[] planned)
    {
        Array.Clear(_planned);
        foreach (LoadingStage s in planned) _planned[(int)s] = true;
        _planned[(int)LoadingStage.Ready] = true;
        Downloading = false;
        Refresh();
        Stage = _shown[0];
    }

    /// <summary>The load has come to a step. A step behind the present one changes nothing. True when something changed.</summary>
    public bool Enter(LoadingStage stage)
    {
        // Downloads have their own pair of calls, which know when the files are done.
        if (stage == LoadingStage.Download || stage <= Stage) return false;
        Stage = stage;
        if (!_planned[(int)stage])
        {
            _planned[(int)stage] = true;
            Refresh();
        }
        return true;
    }

    public bool BeginDownload()
    {
        if (Downloading) return false;
        Downloading = true;
        if (!_planned[(int)LoadingStage.Download])
        {
            _planned[(int)LoadingStage.Download] = true;
            Refresh();
        }
        return true;
    }

    public bool EndDownload()
    {
        if (!Downloading) return false;
        Downloading = false;
        return true;
    }

    public LoadingStageState StateOf(LoadingStage stage)
    {
        if (stage == LoadingStage.Download)
            return Downloading ? LoadingStageState.Current : _planned[(int)stage] ? LoadingStageState.Done : LoadingStageState.Pending;
        if (stage < Stage) return LoadingStageState.Done;
        if (stage > Stage) return LoadingStageState.Pending;
        // Files are asked for once the connection stands; any other step waits for them.
        return !Downloading ? LoadingStageState.Current
            : stage == LoadingStage.Connect ? LoadingStageState.Done : LoadingStageState.Pending;
    }

    public static string Label(LoadingStage stage) => stage switch
    {
        LoadingStage.Connect => "Connect",
        LoadingStage.Download => "Download",
        LoadingStage.Map => "Map",
        LoadingStage.Assets => "Assets",
        LoadingStage.Shaders => "Shaders",
        _ => "Ready",
    };

    private void Refresh()
    {
        _shown.Clear();
        for (int i = 0; i < Count; i++)
            if (_planned[i]) _shown.Add((LoadingStage)i);
    }
}
