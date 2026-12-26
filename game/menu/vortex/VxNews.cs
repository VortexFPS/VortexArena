using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The game's own releases, for the home page: the public list at <c>menu_news_url</c> (GitHub's release feed), asked
/// for at most once an hour, off the main thread, and kept on disk so the page has something to say offline. The
/// request says nothing about the player. An empty address turns it off.
/// </summary>
public static partial class VxNews
{
    public const string UrlCvar = "menu_news_url";
    private const string CachePath = "user://menu_news.json";
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);

    public sealed record Item(string Version, DateTime When, IReadOnlyList<string> Points, string Intro, string Url);

    private static volatile IReadOnlyList<Item> _items = Array.Empty<Item>();
    private static volatile int _revision;
    private static bool _started;

    public static IReadOnlyList<Item> Items => _items;
    public static int Revision => _revision;

    public static void RegisterDefaults(CvarService c) => c.Register(UrlCvar, "https://api.github.com/repos/VortexFPS/VortexArena/releases?per_page=30",
        CvarFlags.Save, "where the menu's home page reads release news from; empty to never ask");

    public static void Start()
    {
        string url = MenuState.Cvars.GetString(UrlCvar);
        if (_started || !url.StartsWith("https://", StringComparison.Ordinal))
            return;
        _started = true;
        string file = ProjectSettings.GlobalizePath(CachePath);
        _ = Task.Run(async () =>
        {
            try
            {
                var disk = new System.IO.FileInfo(file);
                if (disk.Exists)
                    Take(await System.IO.File.ReadAllTextAsync(file).ConfigureAwait(false));
                if (disk.Exists && DateTime.UtcNow - disk.LastWriteTimeUtc < Fresh)
                    return;
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4 << 20 };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("VortexArena-menu");
                http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                string text = await http.GetStringAsync(url).ConfigureAwait(false);
                if (Take(text))
                    await System.IO.File.WriteAllTextAsync(file, text).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Info($"[menu] release news not available: {e.Message}");
            }
        });
    }

    private static bool Take(string json)
    {
        IReadOnlyList<Item> read = Parse(json);
        if (read.Count == 0) return false;
        _items = read;
        _revision++;
        return true;
    }

    /// <summary>Reads GitHub's release list. Engine builds are published there too; only the game's own ("v1.2.3") count.</summary>
    public static IReadOnlyList<Item> Parse(string json)
    {
        var list = new List<Item>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (JsonElement r in doc.RootElement.EnumerateArray())
            {
                string tag = Str(r, "tag_name");
                if (!GameTag().IsMatch(tag) || r.TryGetProperty("draft", out JsonElement d) && d.ValueKind == JsonValueKind.True) continue;
                if (!DateTime.TryParse(Str(r, "published_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime when)) continue;
                string body = Str(r, "body");
                string url = Str(r, "html_url");
                list.Add(new Item(tag[1..].Replace('-', ' '), when, Points(body), Intro(body), url.StartsWith("https://github.com/", StringComparison.Ordinal) ? url : ""));
            }
        }
        catch (JsonException) { }
        list.Sort((a, b) => b.When.CompareTo(a.When));
        return list;
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static List<string> Points(string body)
    {
        var points = new List<string>();
        foreach (string raw in body.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length < 3 || line[0] is not ('*' or '-') || line[1] != ' ') continue;
            string p = Plain(Credit().Replace(line[2..], ""));
            if (p.Length > 3) points.Add(p);
        }
        return points;
    }

    private static string Intro(string body)
    {
        foreach (string para in body.Replace("\r", "").Split("\n\n"))
        {
            string p = Plain(Regex.Replace(para, @"(?m)^\s*>\s?", "").Replace('\n', ' ').Trim());
            if (p.Length > 20 && para.TrimStart()[0] is not ('#' or '*' or '-' or '|' or '<')) return p;
        }
        return "";
    }

    private static string Plain(string md) => Marks().Replace(Link().Replace(md, "$1"), "").Trim();

    [GeneratedRegex(@"^v\d+\.\d+")] private static partial Regex GameTag();
    [GeneratedRegex(@"\s+by @\S+( in \S+)?\s*$")] private static partial Regex Credit();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")] private static partial Regex Link();
    [GeneratedRegex(@"[*_`]{1,3}")] private static partial Regex Marks();

    /// <summary>"Today", "Yesterday" or "18 Dec", in the player's own time zone.</summary>
    public static string Day(DateTime utc)
    {
        DateTime d = utc.ToLocalTime().Date, now = DateTime.Now.Date;
        if (d == now) return Localization.Tr("Today");
        if (d == now.AddDays(-1)) return Localization.Tr("Yesterday");
        return d.ToString(d.Year == now.Year ? "d MMM" : "MMM yyyy", CultureInfo.InvariantCulture);
    }
}
