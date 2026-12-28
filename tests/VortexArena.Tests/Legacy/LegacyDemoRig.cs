using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Protocol;
using VortexArena.Legacy.Replay;
using VortexArena.QuakeC;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// [T81] One legacy demo playback the way the game builds it, minus the window: the bundled data mounted read-only
/// (data/ of this repository, which carries the two bundled recordings in core.pk3dir/demos), one cvar store and
/// console interpreter shared by every session a timeline starts (as a backward seek's restart shares them in the
/// game), the null presentation, and a virtual frame clock.
/// </summary>
internal sealed class LegacyDemoRig : IDisposable
{
    public static string BundledDemo(string name) => Path.Combine(TestPaths.RepoRoot, "data", "core.pk3dir", "demos", name);

    public readonly VirtualFileSystem Vfs = new();
    public readonly CvarService Cvars = new();
    public readonly ConfigInterpreter Interpreter;
    public readonly LegacyQcHost Services;
    public readonly LegacyDemoTimeline Timeline;
    public readonly NullLegacyPresentation Presentation;
    public readonly LegacyDemoCvarJournal Journal;
    public readonly string WriteRoot = Path.Combine(Path.GetTempPath(), "va-legacytl-" + Guid.NewGuid().ToString("N"));
    public double Now = 1000;
    public int SessionsStarted;
    public readonly List<string> Events = new();

    // Join [0, split) to [resume, end) without a second track header. Repeating the signon starts another
    // level; skipping a few updates leaves a recording gap. Keep the short recording in memory for restarts.
    public static LegacyDemoRig Spliced(string name, int split, int resume, int end)
    {
        using FileStream source = File.OpenRead(BundledDemo(name));
        DpDemoReader reader = new(source);
        int firstEnd = 0, secondStart = 0;
        for (int i = 0; i < end; i++)
        {
            if (i == split) firstEnd = checked((int)source.Position);
            if (i == resume) secondStart = checked((int)source.Position);
            Assert.True(reader.TryReadMessage(out _));
        }
        byte[] bytes = new byte[firstEnd + checked((int)source.Position) - secondStart];
        source.Position = 0;
        source.ReadExactly(bytes.AsSpan(0, firstEnd));
        source.Position = secondStart;
        source.ReadExactly(bytes.AsSpan(firstEnd));
        Stream Open() => new MemoryStream(bytes, writable: false);
        using Stream scan = Open();
        return new LegacyDemoRig(Open, DpDemoIndex.Scan(scan), deterministic: true, holdAtEnd: true, warmupSeconds: 0);
    }

    public LegacyDemoRig(string demoPath, DpDemoIndex? index = null, bool deterministic = true, bool holdAtEnd = true, double warmupSeconds = 1.0)
        : this(() => File.OpenRead(demoPath), index ?? DpDemoIndex.Scan(demoPath), deterministic, holdAtEnd, warmupSeconds)
    {
    }

    private LegacyDemoRig(Func<Stream> openDemo, DpDemoIndex index, bool deterministic, bool holdAtEnd, double warmupSeconds)
    {
        Assert.True(Vfs.MountGameDir(Path.Combine(TestPaths.RepoRoot, "data")));
        Interpreter = new ConfigInterpreter(Cvars, path => Vfs.Exists(path) ? Vfs.ReadText(path) : null);
        CsqcEngineCvars.Register(Cvars);
        Cvars.Register("pr_checkextension", "1");
        Cvars.Register("utf8_enable", "1");
        Cvars.Register("developer", "0");
        Interpreter.ExecuteFile("default.cfg");
        Services = new LegacyQcHost(Cvars, Vfs) { WriteRoot = WriteRoot, PrintSink = _ => { }, WarningSink = _ => { } };
        Presentation = new NullLegacyPresentation { FileExists = Services.FileExists };
        Journal = new LegacyDemoCvarJournal(Cvars);
        Timeline = new LegacyDemoTimeline(index, () =>
            {
                SessionsStarted++;
                LegacyClientSession s = new(Services, Interpreter, Presentation, new LegacyClientOptions());
                s.Event += Events.Add;
                return s;
            },
            openDemo, () => Now)
        { Deterministic = deterministic, HoldAtEnd = holdAtEnd, WarmupSeconds = warmupSeconds, CvarJournal = Journal };
        Timeline.Start();
    }

    public LegacyClientSession Session => Timeline.Session!;

    /// <summary>Play forward in fixed frames of <paramref name="dt"/> real seconds until the timeline reaches
    /// <paramref name="t"/>; returns where it got to (at most one frame past).</summary>
    public double PlayTo(double t, double dt = 1.0 / 60, bool draw = false)
    {
        int guard = 0;
        while (Timeline.Time < t && !Timeline.EndReached && guard++ < 2_000_000)
            Frame(dt, draw);
        return Timeline.Time;
    }

    /// <summary>One game frame: the clock, the recording, the move (which reads the server's time scale), a draw.</summary>
    public void Frame(double dt = 1.0 / 60, bool draw = false)
    {
        Now += dt;
        Timeline.Advance();
        Session.Frame(Now, default);
        if (draw) Session.Draw(dt);
    }

    public void Dispose()
    {
        Timeline.Dispose();
        Journal.Dispose();
        Vfs.Dispose();
        if (Directory.Exists(WriteRoot)) Directory.Delete(WriteRoot, recursive: true);
    }

    // ---- what "the same state" means ------------------------------------------------------------------------

    /// <summary>
    /// Everything a seek must reproduce, as one line per item so a mismatch names itself: the engine's entity
    /// frames (current and previous state of every networked entity), the client state the program reads (stats,
    /// clock, view, scores, precache tables) and the client program's memory - every named global and every field
    /// of every live entity, strings by their text.
    /// </summary>
    public static List<string> Fingerprint(LegacyClientSession s, bool programMemory = true, CvarService? cvars = null)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        List<string> lines = new();
        DpEntityTable entities = s.Client.Parser.Entities;
        lines.Add($"entities.count {entities.Count}");
        for (int e = 0; e < entities.Count; e++)
        {
            lines.Add("ent " + e + " cur " + Describe(entities.Current(e)));
            lines.Add("ent " + e + " prev " + Describe(entities.Previous(e)));
        }
        CsqcClientState st = s.State;
        lines.Add(string.Create(inv, $"time {st.Time:F6} server {st.ServerTime:R} prev {st.ServerPrevTime:R} clock {s.Clock.Time:F6}"));
        lines.Add($"view {st.ViewEntity} player {st.PlayerEntity} signon {st.Signon} intermission {st.Intermission} angles {st.ViewAngles.X:R} {st.ViewAngles.Y:R} {st.ViewAngles.Z:R}");
        for (int i = 0; i < st.Stats.Length; i++) if (st.Stats[i] != 0) lines.Add($"stat {i} {st.Stats[i]}");
        for (int i = 0; i < st.Scores.Length; i++)
            if (st.Scores[i].Name is { Length: > 0 } || st.Scores[i].Frags != 0) lines.Add($"score {i} {st.Scores[i].Name} {st.Scores[i].Frags} {st.Scores[i].Colors}");
        for (int i = 0; i < st.ModelNames.Length; i++) if (st.ModelNames[i] is { } m) lines.Add($"model {i} {m}");
        for (int i = 0; i < st.SoundNames.Length; i++) if (st.SoundNames[i] is { } m) lines.Add($"sound {i} {m}");
        lines.Add($"messages {s.DemoMessages} frames {s.EntityFrames}");
        if (cvars is not null)
        {
            // The cvar store the program reads (cvar, cvar_string, autocvars): what the recording set must be undone
            // by a backward seek, and nothing else may differ.
            List<string> names = new(cvars.Names);
            names.Sort(StringComparer.Ordinal);
            foreach (string name in names) lines.Add("cvar " + name + " \"" + cvars.GetString(name) + "\"");
        }
        if (programMemory && s.Host is { } host)
        {
            QcVm vm = host.Vm;
            for (int e = 0; e < DpProtocol.MaxEdicts; e++)
                if (host.EdictForServerEntity(e) is int edict and > 0) lines.Add($"csqc server {e} -> {edict}");
            foreach (QcDef def in Sorted(vm.GlobalDefs))
                lines.Add("global " + def.Name + " " + Value(vm, def, g => vm.GlobalInt(def.Offset + g)));
            List<QcDef> fields = Sorted(vm.FieldDefs);
            for (int e = 0; e < vm.NumEdicts; e++)
            {
                if (vm.IsFree(e)) { lines.Add($"edict {e} free"); continue; }
                foreach (QcDef def in fields)
                    lines.Add($"edict {e} {def.Name} " + Value(vm, def, c => vm.PeekField(e, def.Offset + c)));
            }
        }
        return lines;

        static List<QcDef> Sorted(IEnumerable<QcDef> defs)
        {
            List<QcDef> list = new(defs);
            list.Sort((a, b) => a.Offset != b.Offset ? a.Offset.CompareTo(b.Offset) : string.CompareOrdinal(a.Name, b.Name));
            return list;
        }

        static string Value(QcVm vm, QcDef def, Func<int, int> cell)
        {
            switch (def.Type)
            {
                case QcType.String:
                    return "\"" + vm.GetString(cell(0)) + "\"";
                case QcType.Vector:
                    return $"{cell(0):X8} {cell(1):X8} {cell(2):X8}";
                case QcType.Void:
                    return "";
                default:
                    return cell(0).ToString("X8", CultureInfo.InvariantCulture);
            }
        }

        static string Describe(in EntityState e) =>
            string.Create(CultureInfo.InvariantCulture, $"{e.Active} m{e.ModelIndex} f{e.Frame} s{e.Skin} fx{e.Effects} fl{e.Flags} a{e.Alpha} o{e.Origin.X:R},{e.Origin.Y:R},{e.Origin.Z:R} r{e.Angles.X:R},{e.Angles.Y:R},{e.Angles.Z:R} t{e.TagEntity}/{e.TagIndex} c{e.Colormap}");
    }

    /// <summary>The first differences between two fingerprints, for an assertion message.</summary>
    public static string Diff(List<string> expected, List<string> actual, int max = 12)
    {
        StringBuilder text = new();
        int shown = 0, n = Math.Max(expected.Count, actual.Count);
        for (int i = 0; i < n && shown < max; i++)
        {
            string? a = i < expected.Count ? expected[i] : null, b = i < actual.Count ? actual[i] : null;
            if (a == b) continue;
            text.Append("  line ").Append(i).Append(":\n    expected ").Append(a ?? "<none>").Append("\n    actual   ").Append(b ?? "<none>").Append('\n');
            shown++;
        }
        return shown == 0 ? "" : $"{expected.Count} vs {actual.Count} lines; first differences:\n" + text;
    }
}
