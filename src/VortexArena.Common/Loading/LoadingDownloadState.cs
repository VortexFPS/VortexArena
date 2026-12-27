using System;
using System.Collections.Generic;
using System.Globalization;

namespace VortexArena.Common.Loading;

/// <summary>What sort of file a server is handing out.</summary>
public enum LoadingDownloadKind
{
    Other,
    /// <summary>The WebAssembly module of a server's client mod.</summary>
    WasmMod,
    /// <summary>A package with a level in it, or a bare level.</summary>
    MapPack,
    /// <summary>The client program of a Xonotic server (csprogs.dat, or a package that carries one).</summary>
    Csprogs,
    /// <summary>A package of pictures, sounds and models.</summary>
    AssetPack,
}

/// <summary>
/// One file on its way from a server, as the loading screen shows it. Names and texts in it come from the server: whoever
/// fills it in passes them through its own printable filter first.
/// </summary>
public sealed record LoadingDownloadState
{
    public string FileName { get; init; } = "";
    public LoadingDownloadKind Kind { get; init; }
    public long BytesReceived { get; init; }
    /// <summary>0 or less while the size is not known.</summary>
    public long TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }
    /// <summary>Counted from 1. 0 while it is not known how many files there are.</summary>
    public int CurrentFileIndex { get; init; }
    public int TotalFiles { get; init; }
    /// <summary>Where it comes from: a host name or the server's own name, never an address with a password in it.</summary>
    public string SourceUrlOrServer { get; init; } = "";
    /// <summary>Anything else worth a line, such as "2 more at the same time". May be empty.</summary>
    public string StatusText { get; init; } = "";

    public bool HasTotal => TotalBytes > 0;
    /// <summary>0 to 1; 0 while the size is not known.</summary>
    public float Fraction => HasTotal ? (float)System.Math.Clamp((double)BytesReceived / TotalBytes, 0.0, 1.0) : 0f;

    /// <summary>Seconds left at the present speed, or null when that cannot be told.</summary>
    public double? SecondsLeft =>
        HasTotal && BytesPerSecond >= 1.0 && double.IsFinite(BytesPerSecond) ? System.Math.Max(0L, TotalBytes - BytesReceived) / BytesPerSecond : null;
}

/// <summary>Tells the kind of a file from its name and from what the server said it is for.</summary>
public static class LoadingDownloadKinds
{
    // Words that name a package of anything but a level. Whole words only: "sound" must not match "soundscape_ctf".
    private static readonly HashSet<string> AssetWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "asset", "assets", "data", "effects", "font", "fonts", "gfx", "hud", "model", "models", "music", "particles",
        "playermodels", "skin", "skins", "sound", "sounds", "texture", "textures", "weapons",
    };

    /// <param name="name">A file name, with or without folders in front of it.</param>
    /// <param name="neededFor">The game files the server named the package for ("maps/x.bsp"), when it named any.</param>
    /// <param name="map">The level being loaded, when it is known.</param>
    public static LoadingDownloadKind Classify(string? name, IReadOnlyList<string>? neededFor = null, string? map = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return LoadingDownloadKind.Other;
        string file = name.Trim().Replace('\\', '/').ToLowerInvariant();
        file = file[(file.LastIndexOf('/') + 1)..];
        int dot = file.LastIndexOf('.');
        if (dot < 0) return LoadingDownloadKind.Other;
        string stem = file[..dot], extension = file[dot..];
        switch (extension)
        {
            case ".wasm":
                return LoadingDownloadKind.WasmMod;
            case ".dat":
                return IsProgram(stem) ? LoadingDownloadKind.Csprogs : LoadingDownloadKind.Other;
            case ".bsp":
                return LoadingDownloadKind.MapPack;
            case ".pk3" or ".dpk":
                break;
            default:
                return LoadingDownloadKind.Other;
        }
        if (IsProgram(stem)) return LoadingDownloadKind.Csprogs;
        if (neededFor is { Count: > 0 })
        {
            // The server's own word is better than any guess from the name.
            foreach (string wanted in neededFor)
                if (wanted.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)) return LoadingDownloadKind.MapPack;
            foreach (string wanted in neededFor)
                if (Classify(wanted) == LoadingDownloadKind.Csprogs) return LoadingDownloadKind.Csprogs;
            return LoadingDownloadKind.AssetPack;
        }
        if (!string.IsNullOrEmpty(map) && stem.Contains(map, StringComparison.OrdinalIgnoreCase)) return LoadingDownloadKind.MapPack;
        foreach (string word in stem.Split('-', '_', '.', ' ', '+'))
            if (AssetWords.Contains(word)) return LoadingDownloadKind.AssetPack;
        // What servers hand out without saying more is, nearly always, the level they play.
        return LoadingDownloadKind.MapPack;
    }

    private static bool IsProgram(string stem) =>
        stem == "csprogs" || stem.StartsWith("csprogs-", StringComparison.Ordinal) || stem.StartsWith("csprogs_", StringComparison.Ordinal)
        || stem.StartsWith("csprogs.", StringComparison.Ordinal);

    /// <summary>The tag on the download card.</summary>
    public static string Badge(LoadingDownloadKind kind) => kind switch
    {
        LoadingDownloadKind.WasmMod => "WASM MOD",
        LoadingDownloadKind.MapPack => "MAP PK3",
        LoadingDownloadKind.Csprogs => "LEGACY CSPROGS",
        LoadingDownloadKind.AssetPack => "ASSET PACK",
        _ => "SERVER FILE",
    };
}

/// <summary>Sizes, speeds and times as text. The words are templates so a caller can hand in translated ones.</summary>
public static class LoadingDownloadFormat
{
    public const string CounterTemplate = "File {0} of {1}";
    public const string LeftTemplate = "{0} left";

    /// <summary>"512 B", "340 KB", "1.8 MB", "1.25 GB"; 1024 to a step, as the rest of the game counts.</summary>
    public static string Bytes(double bytes)
    {
        if (!double.IsFinite(bytes) || bytes < 0) bytes = 0;
        // The limits are where the rounded number would read "1024": it belongs to the next unit from there on.
        if (bytes < 1023.5) return string.Create(CultureInfo.InvariantCulture, $"{bytes:0} B");
        double kb = bytes / 1024.0;
        if (kb < 1023.5) return string.Create(CultureInfo.InvariantCulture, $"{kb:0} KB");
        double mb = kb / 1024.0;
        if (mb < 1023.95) return string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{mb / 1024.0:0.00} GB");
    }

    /// <summary>"1.8 MB / 4.2 MB", or only what has arrived while the size is not known.</summary>
    public static string Progress(LoadingDownloadState s) =>
        s.HasTotal ? Bytes(System.Math.Min(s.BytesReceived, s.TotalBytes)) + " / " + Bytes(s.TotalBytes) : Bytes(s.BytesReceived);

    /// <summary>"3.4 MB/s"; empty while nothing moves.</summary>
    public static string Speed(double bytesPerSecond) =>
        double.IsFinite(bytesPerSecond) && bytesPerSecond >= 1.0 ? Bytes(bytesPerSecond) + "/s" : "";

    /// <summary>"8 s", "2:05" or "1:02:05"; empty when it cannot be told. Rounded up, so it never says 0 with data to come.</summary>
    public static string Duration(double? seconds)
    {
        if (seconds is not { } s || !double.IsFinite(s) || s < 0 || s >= 100 * 3600) return "";
        int whole = (int)System.Math.Ceiling(s);
        if (whole < 60) return string.Create(CultureInfo.InvariantCulture, $"{whole} s");
        return whole < 3600
            ? string.Create(CultureInfo.InvariantCulture, $"{whole / 60}:{whole % 60:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{whole / 3600}:{whole / 60 % 60:00}:{whole % 60:00}");
    }

    public static string TimeLeft(LoadingDownloadState s, string template = LeftTemplate)
    {
        string time = Duration(s.SecondsLeft);
        return time.Length == 0 ? "" : Fill(template, time);
    }

    /// <summary>"File 2 of 4"; empty for a single file or an unknown number of them.</summary>
    public static string Counter(LoadingDownloadState s, string template = CounterTemplate) =>
        s.CurrentFileIndex < 1 || s.TotalFiles < 2 ? ""
        : Fill(template, System.Math.Min(s.CurrentFileIndex, s.TotalFiles).ToString(CultureInfo.InvariantCulture), s.TotalFiles.ToString(CultureInfo.InvariantCulture));

    // Not string.Format: a translation with a stray brace must not stop a load.
    private static string Fill(string template, string a, string b = "") => template.Replace("{0}", a).Replace("{1}", b);
}

/// <summary>
/// The speed of a transfer over the last seconds, from how much has arrived so far. Network data comes in lumps; an
/// average over a window reads steadily where the difference between two frames would jump about.
/// </summary>
public sealed class DownloadSpeedMeter
{
    private const double Window = 2.0, Step = 0.1;
    private readonly Queue<(double At, long Bytes)> _samples = new();
    private (double At, long Bytes) _last;

    public double BytesPerSecond { get; private set; }

    public void Reset()
    {
        _samples.Clear();
        BytesPerSecond = 0;
    }

    /// <param name="received">Everything received so far. Less than before means another transfer began.</param>
    /// <param name="now">Seconds, on any clock that only goes forward.</param>
    public double Update(long received, double now)
    {
        if (_samples.Count > 0 && (received < _last.Bytes || now < _last.At)) Reset();
        if (_samples.Count > 0 && now - _last.At < Step) return BytesPerSecond;
        _last = (now, received);
        _samples.Enqueue(_last);
        while (_samples.Count > 2 && now - _samples.Peek().At > Window) _samples.Dequeue();
        (double at, long bytes) = _samples.Peek();
        if (now > at) BytesPerSecond = (received - bytes) / (now - at);
        return BytesPerSecond;
    }
}
