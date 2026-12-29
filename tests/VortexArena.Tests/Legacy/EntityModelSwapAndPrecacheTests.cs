using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Presentation;
using VortexArena.Legacy.Protocol;
using VortexArena.Legacy.Server;
using VortexArena.QuakeC;
using VortexArena.Tests.QuakeC;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// Regression tests for Legacy entity recycling (<c>_serverToCsqc</c> dangling mappings),
/// presentation proxy release on edict free, LOD-only deferred swap classification, late
/// <c>svc_precache</c> handling on client and server, and VFS negative-cache invalidation.
/// </summary>
public class EntityModelSwapAndPrecacheTests
{
    private readonly record struct Arg(int Offset, bool IsVector)
    {
        public static implicit operator Arg(int offset) => new(offset, false);
    }

    private sealed class Asm
    {
        public readonly ProgsBuilder B = new();
        private readonly Dictionary<int, int> _builtins = new();
        public readonly int Self, Time;

        public Asm()
        {
            Self = B.Int(0, "self", QcType.Entity);
            Time = B.Float(0, "time");
        }

        public int F(string name, float value = 0) => B.Float(value, name);
        public int S(string name) => B.Int(0, name, QcType.String);
        public int E(string name) => B.Int(0, name, QcType.Entity);
        public int Const(float value) => B.Float(value);
        public int Text(string text) => B.Int(B.String(text), null, QcType.String);

        public void Begin(string function) => B.Function(function);
        public void End() => B.Emit(QcOp.Done);
        public void Return(int global) => B.Emit(QcOp.Return, global);
        public void Parm(int index, int destination) => B.Emit(QcOp.StoreF, ProgsFile.OfsParm0 + index * 3, destination);

        public void Call(int builtin, params Arg[] args)
        {
            if (!_builtins.TryGetValue(builtin, out int function))
                _builtins[builtin] = function = B.Builtin("builtin" + builtin, builtin);
            for (int i = 0; i < args.Length; i++)
                B.Emit(args[i].IsVector ? QcOp.StoreV : QcOp.StoreF, args[i].Offset, ProgsFile.OfsParm0 + i * 3);
            B.EmitRaw((int)QcOp.Call0 + args.Length, function);
        }

        public void Get(int builtin, int result, params Arg[] args)
        {
            Call(builtin, args);
            B.Emit(QcOp.StoreF, ProgsFile.OfsReturn, result);
        }

        public byte[] Build() => B.Build();
    }

    /// <summary>Wraps <see cref="HeadlessLegacyPresentation"/> and records every <see cref="ILegacyScene.ReleaseEdict"/> call.</summary>
    private sealed class RecordingPresentation : ILegacyPresentation
    {
        private readonly HeadlessLegacyPresentation _inner;
        private readonly RecordingScene _scene;

        public RecordingPresentation(VirtualFileSystem files)
        {
            _inner = new HeadlessLegacyPresentation(files);
            _scene = new RecordingScene(_inner.Scene);
        }

        public FormatLegacyModels ModelData => _inner.ModelData;
        public List<int> ReleasedEdicts => _scene.ReleasedEdicts;

        public ILegacyWorld World => _inner.World;
        public ILegacyModels Models => _inner.Models;
        public ILegacyScene Scene => _scene;
        public ILegacyDraw Draw => _inner.Draw;
        public ILegacySound Sound => _inner.Sound;
        public ILegacyEffects Effects => _inner.Effects;
        public void Attach(CsqcHost host) => _inner.Attach(host);
        public void BeginLevel(CsqcClientState state) => _inner.BeginLevel(state);
        public void LevelFilesArrived(CsqcClientState state) => _inner.LevelFilesArrived(state);
        public string? WorldLoadError => _inner.WorldLoadError;
        public void EndLevelLoad(CsqcClientState state) => ((ILegacyPresentation)_inner).EndLevelLoad(state);

        private sealed class RecordingScene : ILegacyScene
        {
            private readonly ILegacyScene _inner;
            public List<int> ReleasedEdicts { get; } = new();

            public RecordingScene(ILegacyScene inner) => _inner = inner;

            public void ClearScene() => _inner.ClearScene();
            public void AddEngineEntities(int drawMask) => _inner.AddEngineEntities(drawMask);
            public bool AddEntity(in LegacyRenderEntity entity) => _inner.AddEntity(in entity);
            public void ReleaseEdict(int edict)
            {
                ReleasedEdicts.Add(edict);
                _inner.ReleaseEdict(edict);
            }
            public bool SetProperty(int property, QcVector a, QcVector b) => _inner.SetProperty(property, a, b);
            public bool GetProperty(int property, out QcVector value) => _inner.GetProperty(property, out value);
            public void RenderScene() => _inner.RenderScene();
            public void AddDynamicLight(in LegacyDynamicLight light) => _inner.AddDynamicLight(in light);
            public void DrawPolygon(string texture, int drawFlags, bool is2D, ReadOnlySpan<LegacyPolygonVertex> vertices)
                => _inner.DrawPolygon(texture, drawFlags, is2D, vertices);
            public QcVector Unproject(QcVector screen) => _inner.Unproject(screen);
            public QcVector Project(QcVector world) => _inner.Project(world);
            public void CalcRefdef(in LegacyRefdefInput input) => _inner.CalcRefdef(in input);
            public void SetLightStyle(int style, string map) => _inner.SetLightStyle(style, map);
            public QcVector GetLight(QcVector point, int flags, out QcVector ambient, out QcVector diffuse, out QcVector direction)
                => _inner.GetLight(point, flags, out ambient, out diffuse, out direction);
        }
    }

    private sealed class CsqcRig : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "va-swap-" + Guid.NewGuid().ToString("N"));
        public List<string> ExtraRoots { get; } = new();
        public CvarService Cvars { get; } = new();
        public VirtualFileSystem Vfs { get; } = new();
        public ConfigInterpreter Interpreter { get; }
        public LegacyQcHost Services { get; }
        public CsqcConsole Console { get; }
        public RecordingPresentation Presentation { get; }
        public CsqcClientState State { get; } = new();
        public CsqcMessageHandler Handler { get; }
        public DpServerMessageParser Parser { get; }
        public List<string> Warnings { get; } = new();
        public CsqcHost? Host { get; private set; }
        private int _messages;

        public CsqcRig(params (string Path, byte[] Data)[] files)
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "placeholder.txt"), "x");
            foreach ((string path, byte[] data) in files)
            {
                string full = Path.Combine(Root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, data);
            }
            Assert.True(Vfs.Mount(Root));
            Interpreter = new ConfigInterpreter(Cvars, path => Vfs.Exists(path) ? Vfs.ReadText(path) : null);
            Services = new LegacyQcHost(Cvars, Vfs) { WarningSink = Warnings.Add };
            Console = new CsqcConsole(Interpreter, Services);
            Presentation = new RecordingPresentation(Vfs);
            Handler = new CsqcMessageHandler(State, Console, Presentation);
            Parser = new DpServerMessageParser(Handler);
            State.ApplyServerInfo(new DpServerInfo
            {
                Protocol = DpProtocol.ProtocolNumberDp7,
                MaxClients = 8,
                GameType = 1,
                WorldMessage = "Test",
                Models = new[] { "", "maps/test.bsp", "models/crate.md3", "models/rocket.md3" },
                Sounds = new[] { "" },
            });
            State.SetView(1);
        }

        public CsqcHost Load(Asm program)
        {
            byte[] bytes = program.Build();
            Host = new CsqcHost(bytes, bytes.Length, Crc16.Block(bytes), Services, Console, Presentation, State);
            Handler.Host = Host;
            Console.Host = Host;
            Assert.True(Host.Init(), Host.FaultMessage);
            return Host;
        }

        public DpParseResult Message(Action<DpMessageWriter> write)
        {
            DpMessageWriter w = new();
            write(w);
            DpMessageReader reader = new(w.ToArray());
            Handler.BeginMessage(reader, _messages++);
            DpParseResult result = Parser.Parse(reader);
            Handler.EndMessage();
            return result;
        }

        public static void CsqcEntities(DpMessageWriter w, Action<DpMessageWriter> payload)
        {
            w.WriteByte((int)Svc.CsqcEntities);
            payload(w);
            w.WriteShort(0);
        }

        public float Global(string name) => Host!.Vm.GlobalFloat(Host.Vm.FindGlobal(name)!.Offset);
        public int GlobalInt(string name) => Host!.Vm.GlobalInt(Host.Vm.FindGlobal(name)!.Offset);

        public string MountAdditionalDir(params (string Path, byte[] Data)[] files)
        {
            string dir = Path.Combine(Path.GetTempPath(), "va-swap-late-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            foreach ((string path, byte[] data) in files)
            {
                string full = Path.Combine(dir, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, data);
            }
            ExtraRoots.Add(dir);
            Assert.True(Vfs.Mount(dir));
            return dir;
        }

        public void Dispose()
        {
            Host?.Dispose();
            Vfs.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            foreach (string extra in ExtraRoots)
                if (Directory.Exists(extra)) Directory.Delete(extra, recursive: true);
        }
    }

    [Fact]
    public void LocalRemove_ClearsServerToCsqcMapping_SoRecycledEdictSlotIsNotHijackedByEntUpdate()
    {
        // Program:
        // - CSQC_Ent_Update(isnew): records last_self/last_isnew, increments updates, reads 1 byte;
        //   if byte == 99, calls remove(self) locally (simulating a projectile freeing itself before server EntRemove).
        // - CSQC_UpdateView: if want_crate != 0, spawns a local crate entity, gives it modelindex 2, and clears want_crate.
        Asm a = new();
        int isNew = a.F("last_isnew"), lastSelf = a.E("last_self"), updates = a.F("updates");
        int cmd = a.F("cmd"), eq = a.F("eq"), one = a.Const(1), zero = a.Const(0), removeCode = a.Const(99);
        int wantCrate = a.F("want_crate"), crateEnt = a.E("crate_ent"), crateModel = a.Const(2);

        a.Begin("CSQC_UpdateView");
        int skipCrate = a.B.Emit(QcOp.IfNot, wantCrate, 0);
        a.Get(14, crateEnt);                    // spawn()
        a.Call(333, crateEnt, crateModel);      // setmodelindex(crate_ent, 2)
        a.B.Emit(QcOp.StoreF, zero, wantCrate);
        a.B.PatchJump(skipCrate, a.B.NextStatement);
        a.End();

        a.Begin("CSQC_Ent_Update");
        a.Parm(0, isNew);
        a.B.Emit(QcOp.StoreEnt, a.Self, lastSelf);
        a.B.Emit(QcOp.AddF, updates, one, updates);
        a.Get(360, cmd);                        // ReadByte()
        a.B.Emit(QcOp.EqF, cmd, removeCode, eq);
        int skipRemove = a.B.Emit(QcOp.IfNot, eq, 0);
        a.Call(15, a.Self);                     // remove(self)
        a.B.PatchJump(skipRemove, a.B.NextStatement);
        a.End();

        a.Begin("CSQC_Ent_Remove");
        a.Call(15, a.Self);
        a.End();

        using CsqcRig rig = new();
        CsqcHost host = rig.Load(a);

        // 1. Server creates entity 300 (e.g., a projectile).
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(300); m.WriteByte(1); })).Status);
        int projectileEdict = host.EdictForServerEntity(300);
        Assert.True(projectileEdict > 0);
        Assert.Equal(1f, rig.Global("last_isnew"));
        Assert.Equal(projectileEdict, rig.GlobalInt("last_self"));

        // 2. Program frees the projectile locally via remove(self) without a server EntRemove.
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(300); m.WriteByte(99); })).Status);
        Assert.Equal(0, host.EdictForServerEntity(300));
        Assert.True(host.Vm.IsFree(projectileEdict));
        Assert.Contains(projectileEdict, rig.Presentation.ReleasedEdicts);

        // 3. Advance past PRVM_ED_CanAlloc's 0.1s same-frame reuse guard, then CSQC_UpdateView allocates
        // a local crate prop via spawn(); QcVm recycles the freed slot!
        System.Threading.Thread.Sleep(150);
        host.Vm.GlobalFloat(host.Vm.FindGlobal("want_crate")!.Offset) = 1f;
        Assert.True(host.UpdateView(800, 600, 2.0));
        int crateEdict = rig.GlobalInt("crate_ent");
        Assert.Equal(projectileEdict, crateEdict);
        Assert.Equal(2f, host.Vm.FieldFloat(crateEdict, host.Fields.ModelIndex));

        // 4. Server sends another EntUpdate for server entity 300: MUST allocate a fresh edict (isnew == 1)
        // and MUST NOT hijack the recycled crate edict!
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(300); m.WriteByte(2); })).Status);
        int respawnedEdict = host.EdictForServerEntity(300);
        Assert.True(respawnedEdict > 0);
        Assert.NotEqual(crateEdict, respawnedEdict);
        Assert.Equal(1f, rig.Global("last_isnew"));
        Assert.Equal(respawnedEdict, rig.GlobalInt("last_self"));
        // The local crate edict is completely untouched.
        Assert.False(host.Vm.IsFree(crateEdict));
        Assert.Equal(2f, host.Vm.FieldFloat(crateEdict, host.Fields.ModelIndex));
        Assert.False(host.Faulted);
    }

    [Fact]
    public void EntUpdateAndEntRemove_HardenAgainstMismatchedEntNumOnMappedSlot()
    {
        Asm a = new();
        int isNew = a.F("last_isnew"), lastSelf = a.E("last_self"), removedWho = a.E("removed_who"), removes = a.F("removes");
        int cmd = a.F("cmd"), one = a.Const(1);

        a.Begin("CSQC_UpdateView");
        a.End();

        a.Begin("CSQC_Ent_Update");
        a.Parm(0, isNew);
        a.B.Emit(QcOp.StoreEnt, a.Self, lastSelf);
        a.Get(360, cmd);
        a.End();

        a.Begin("CSQC_Ent_Remove");
        a.B.Emit(QcOp.StoreEnt, a.Self, removedWho);
        a.B.Emit(QcOp.AddF, removes, one, removes);
        a.Call(15, a.Self);
        a.End();

        using CsqcRig rig = new();
        CsqcHost host = rig.Load(a);

        // Spawn entity 300 -> edict E1, and entity 301 -> edict E2.
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m =>
        {
            m.WriteShort(300); m.WriteByte(1);
            m.WriteShort(301); m.WriteByte(2);
        })).Status);
        int e300 = host.EdictForServerEntity(300);
        int e301 = host.EdictForServerEntity(301);
        Assert.True(e300 > 0 && e301 > 0 && e300 != e301);

        // Tamper with .entnum on e300 to simulate an unrelated occupant in that slot.
        host.Vm.FieldFloat(e300, host.Fields.EntNum) = 999f;
        Assert.Equal(0, host.EdictForServerEntity(300));

        // EntRemove(300) MUST NOT call CSQC_Ent_Remove on e300 and MUST clear the stale mapping.
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(300 | 0x8000); })).Status);
        Assert.Equal(0f, rig.Global("removes"));
        Assert.Equal(0, rig.GlobalInt("removed_who"));
        Assert.False(host.Vm.IsFree(e300));

        // Now tamper with .entnum on e301 and send EntUpdate(301): MUST spawn a fresh edict with isnew == 1
        // instead of mutating e301!
        host.Vm.FieldFloat(e301, host.Fields.EntNum) = 888f;
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(301); m.WriteByte(5); })).Status);
        int fresh301 = host.EdictForServerEntity(301);
        Assert.True(fresh301 > 0);
        Assert.NotEqual(e301, fresh301);
        Assert.Equal(1f, rig.Global("last_isnew"));
        Assert.Equal(fresh301, rig.GlobalInt("last_self"));
        Assert.Equal(888f, host.Vm.FieldFloat(e301, host.Fields.EntNum));
        Assert.False(host.Faulted);
    }

    [Fact]
    public void EntSpawnLeavingEntNumZero_LocalRemoveStillClearsReverseMappingAndReleasesEdict()
    {
        Asm a = new();
        int made = a.E("made"), isNew = a.F("last_isnew"), cmd = a.F("cmd"), eq = a.F("eq"), removeCode = a.Const(99);

        a.Begin("CSQC_UpdateView");
        a.End();

        a.Begin("CSQC_Ent_Spawn");
        a.Get(14, made);
        a.Return(made);

        a.Begin("CSQC_Ent_Update");
        a.Parm(0, isNew);
        a.Get(360, cmd);
        a.B.Emit(QcOp.EqF, cmd, removeCode, eq);
        int skipRemove = a.B.Emit(QcOp.IfNot, eq, 0);
        a.Call(15, a.Self);
        a.B.PatchJump(skipRemove, a.B.NextStatement);
        a.End();

        using CsqcRig rig = new();
        CsqcHost host = rig.Load(a);

        // CSQC_Ent_Spawn leaves .entnum == 0; mapping still works via reverse map.
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(42); m.WriteByte(1); })).Status);
        int e = rig.GlobalInt("made");
        Assert.Equal(e, host.EdictForServerEntity(42));
        Assert.Equal(0f, host.Vm.FieldFloat(e, host.Fields.EntNum));

        // Local remove(self) clears _serverToCsqc[42] even though .entnum is 0, and releases the edict from scene.
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(42); m.WriteByte(99); })).Status);
        Assert.Equal(0, host.EdictForServerEntity(42));
        Assert.Contains(e, rig.Presentation.ReleasedEdicts);
        Assert.False(host.Faulted);
    }

    [Fact]
    public void LegacySceneLedger_IsSameModelLodVariant_DistinguishesLodsFromUnrelatedModels()
    {
        Assert.True(LegacySceneLedger.IsSameModelLodVariant("models/weapons/g_vortex.md3", "models/weapons/g_vortex.md3"));
        Assert.True(LegacySceneLedger.IsSameModelLodVariant("models/weapons/g_vortex.md3", "models/weapons/g_vortex_lod1.md3"));
        Assert.True(LegacySceneLedger.IsSameModelLodVariant("models/weapons/g_vortex_lod2.md3", "models/weapons/g_vortex_lod0.md3"));
        Assert.True(LegacySceneLedger.IsSameModelLodVariant("models\\items\\g_a25.md3", "MODELS/ITEMS/G_A25_LOD1.MD3"));

        Assert.False(LegacySceneLedger.IsSameModelLodVariant("models/weapons/g_vortex.md3", "models/props/crate.md3"));
        Assert.False(LegacySceneLedger.IsSameModelLodVariant("models/weapons/g_vortex.md3", "models/weapons/g_electro.md3"));
        Assert.False(LegacySceneLedger.IsSameModelLodVariant("models/weapons/g_vortex.md3", "models/weapons/g_vortex.iqm"));
        Assert.False(LegacySceneLedger.IsSameModelLodVariant("models/weapons/g_vortex.md3", ""));
        Assert.False(LegacySceneLedger.IsSameModelLodVariant("", "models/weapons/g_vortex.md3"));
    }

    [Fact]
    public void SetModelIndex_BeforeLateSvcPrecache_PreservesModelIndexAndResolvesWhenPrecacheArrives()
    {
        // Program calls setmodelindex(self, idx) where idx is read via ReadShort/ReadByte in CSQC_Ent_Update.
        Asm a = new();
        int idx = a.F("idx"), oob = a.Const(DpProtocol.MaxModels + 5), badEnt = a.E("bad_ent"), runOob = a.F("run_oob"), zero = a.Const(0);

        a.Begin("CSQC_UpdateView");
        int skipOob = a.B.Emit(QcOp.IfNot, runOob, 0);
        a.Get(14, badEnt);
        a.Call(333, badEnt, oob);       // setmodelindex(bad_ent, MaxModels + 5) -> must clear to 0
        a.B.Emit(QcOp.StoreF, zero, runOob);
        a.B.PatchJump(skipOob, a.B.NextStatement);
        a.End();

        a.Begin("CSQC_Ent_Update");
        a.Get(360, idx);                // ReadByte() -> server model index
        a.Call(333, a.Self, idx);       // setmodelindex(self, idx)
        a.End();

        byte[] lateMd3 = HeadlessPresentationTests.BuildMd3(1, "tag_a");
        using CsqcRig rig = new(("models/late_pickup.md3", lateMd3));
        CsqcHost host = rig.Load(a);

        // 1. Entity receives modelindex 10 BEFORE svc_precache for index 10 has arrived.
        Assert.Equal(DpParseStatus.Complete, rig.Message(w => CsqcRig.CsqcEntities(w, m => { m.WriteShort(310); m.WriteByte(10); })).Status);
        int edict = host.EdictForServerEntity(310);
        Assert.True(edict > 0);
        // CRITICAL: .modelindex must remain 10 (NOT wiped to 0!).
        Assert.Equal(10f, host.Vm.FieldFloat(edict, host.Fields.ModelIndex));
        Assert.Equal("", host.Vm.GetString(host.Vm.FieldInt(edict, host.Fields.Model)));
        Assert.Null(host.ModelNameOf(edict));

        // 2. Late svc_precache arrives for index 10 -> CsqcMessageHandler updates state and notifies host.OnModelPrecached.
        Assert.Equal(DpParseStatus.Complete, rig.Message(w =>
        {
            w.WriteByte((int)Svc.Precache);
            w.WriteShort(10);
            w.WriteString("models/late_pickup.md3");
        }).Status);

        Assert.Equal("models/late_pickup.md3", rig.State.ModelNameForIndex(10));
        Assert.Equal(10f, host.Vm.FieldFloat(edict, host.Fields.ModelIndex));
        Assert.Equal("models/late_pickup.md3", host.Vm.GetString(host.Vm.FieldInt(edict, host.Fields.Model)));
        Assert.Equal("models/late_pickup.md3", host.ModelNameOf(edict));
        // Bounds from BuildMd3 (-8,-8,0)..(8,8,4) were applied once the late precache resolved.
        QcVector mins = host.Vm.FieldVector(edict, host.Fields.Mins);
        QcVector maxs = host.Vm.FieldVector(edict, host.Fields.Maxs);
        Assert.Equal(new QcVector(-8, -8, 0), mins);
        Assert.Equal(new QcVector(8, 8, 4), maxs);

        // 3. Truly out-of-range modelindex (>= MaxModels) still clears .modelindex to 0 and warns.
        host.Vm.GlobalFloat(host.Vm.FindGlobal("run_oob")!.Offset) = 1f;
        Assert.True(host.UpdateView(800, 600, 1.0));
        int bad = rig.GlobalInt("bad_ent");
        Assert.Equal(0f, host.Vm.FieldFloat(bad, host.Fields.ModelIndex));
        Assert.False(host.Faulted);
    }

    [Fact]
    public void NegativeModelCaches_InvalidateAutomaticallyWhenLateVfsPackIsMounted()
    {
        Asm a = new();
        int step = a.F("step"), ent = a.E("ent"), modelStr = a.Text("models/late_pack.md3"), zero = a.Const(0);

        a.Begin("CSQC_UpdateView");
        int skip = a.B.Emit(QcOp.IfNot, step, 0);
        a.Get(14, ent);
        a.Call(20, modelStr);           // precache_model("models/late_pack.md3")
        a.Call(3, ent, modelStr);       // setmodel(ent, "models/late_pack.md3")
        a.B.Emit(QcOp.StoreF, zero, step);
        a.B.PatchJump(skip, a.B.NextStatement);
        a.End();

        using CsqcRig rig = new();
        CsqcHost host = rig.Load(a);

        // Before the late pack is mounted, both FormatLegacyModels and CsqcHost.ModelBounds miss.
        int v0 = rig.Vfs.MountVersion;
        Assert.Null(rig.Presentation.ModelData.Load("models/late_pack.md3"));
        host.Vm.GlobalFloat(host.Vm.FindGlobal("step")!.Offset) = 1f;
        Assert.True(host.UpdateView(800, 600, 1.0));
        int eBefore = rig.GlobalInt("ent");
        Assert.Equal(default, host.Vm.FieldVector(eBefore, host.Fields.Maxs));

        // Mount an additional VFS root containing models/late_pack.md3 (without calling ClearCache).
        rig.MountAdditionalDir(("models/late_pack.md3", HeadlessPresentationTests.BuildMd3(1, "tag_late")));
        Assert.True(rig.Vfs.MountVersion > v0);

        // FormatLegacyModels drops its negative cache entry automatically and loads the MD3.
        Assert.NotNull(rig.Presentation.ModelData.Load("models/late_pack.md3"));

        // CsqcHost.ModelBounds also drops its negative entry so setmodel now populates MD3 bounds!
        host.Vm.GlobalFloat(host.Vm.FindGlobal("step")!.Offset) = 1f;
        Assert.True(host.UpdateView(800, 600, 1.0));
        int eAfter = rig.GlobalInt("ent");
        Assert.Equal(new QcVector(-8, -8, 0), host.Vm.FieldVector(eAfter, host.Fields.Mins));
        Assert.Equal(new QcVector(8, 8, 4), host.Vm.FieldVector(eAfter, host.Fields.Maxs));
    }

    [Fact]
    public void SvqcHost_LateModelIndexAfterLoading_WritesReliableSvcPrecacheAndTracksLateRange()
    {
        // Build a minimal valid server progs.dat containing required globals and entry points.
        ProgsBuilder b = new();
        b.Int(0, "self", QcType.Entity);
        b.Int(0, "other", QcType.Entity);
        b.Int(0, "world", QcType.Entity);
        b.Float(0, "time");
        b.Float(0, "frametime");
        b.Float(0, "force_retouch");
        b.Int(0, "mapname", QcType.String);
        b.Float(0, "deathmatch");
        b.Float(0, "coop");
        b.Float(0, "teamplay");
        b.Float(0, "serverflags");
        b.Float(0, "total_secrets");
        b.Float(0, "total_monsters");
        b.Float(0, "found_secrets");
        b.Float(0, "killed_monsters");
        for (int p = 1; p <= 16; p++) b.Float(0, "parm" + p);
        b.Vector(0, 0, 0, "v_forward");
        b.Vector(0, 0, 0, "v_up");
        b.Vector(0, 0, 0, "v_right");
        b.Float(0, "trace_allsolid");
        b.Float(0, "trace_startsolid");
        b.Float(0, "trace_fraction");
        b.Vector(0, 0, 0, "trace_endpos");
        b.Vector(0, 0, 0, "trace_plane_normal");
        b.Float(0, "trace_plane_dist");
        b.Int(0, "trace_ent", QcType.Entity);
        b.Float(0, "trace_inopen");
        b.Float(0, "trace_inwater");
        b.Int(0, "msg_entity", QcType.Entity);

        foreach (string fn in new[] { "ClientConnect", "ClientDisconnect", "ClientKill", "PlayerPostThink",
            "PlayerPreThink", "PutClientInServer", "SetChangeParms", "SetNewParms", "StartFrame" })
        {
            b.Function(fn);
            b.Emit(QcOp.Done);
        }

        byte[] progs = b.Build();
        string root = Path.Combine(Path.GetTempPath(), "va-svlate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "placeholder.txt"), "x");
        try
        {
            using VirtualFileSystem vfs = new();
            Assert.True(vfs.Mount(root));
            CvarService cvars = new();
            ConfigInterpreter interp = new(cvars, _ => null);
            LegacyQcHost services = new(cvars, vfs);
            using SvqcHost host = new(progs, services, cvars, interp, vfs);

            // State != SvState.Loading -> precaching writes Svc.Precache to ReliableDatagram and records range.
            int idx1 = host.ModelIndex("models/late_a.md3", precacheMode: 2);
            int idx2 = host.ModelIndex("models/late_b.md3", precacheMode: 2);
            Assert.True(idx1 > 0 && idx2 == idx1 + 1);
            Assert.True(host.ReliableDatagram.Length > 0);

            // Verify ReliableDatagram decodes cleanly into two Svc.Precache records.
            List<(int Index, string Name)> precached = new();
            DpServerMessageParser parser = new(new PrecacheSpy(precached));
            DpParseResult parsed = parser.Parse(host.ReliableDatagram.ToArray());
            Assert.Equal(DpParseStatus.Complete, parsed.Status);
            Assert.Equal(new[] { (idx1, "models/late_a.md3"), (idx2, "models/late_b.md3") }, precached);

            // ConsumeLateModelPrecache reports the first new index and total ModelCount once, then resets.
            Assert.True(host.ConsumeLateModelPrecache(out int firstIndex, out int modelCount));
            Assert.Equal(idx1, firstIndex);
            Assert.Equal(host.ModelCount, modelCount);
            Assert.False(host.ConsumeLateModelPrecache(out _, out _));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SvServer_LateModelPrecache_DefersEntityUntilClientAcksAndDeliversPrecache()
    {
        if (!ServerTestRig.HaveData) return;
        using ServerTestRig rig = new(4, ("bot_number", "0"));
        Assert.True(rig.Server.Start("stormkeep"));
        SvLoopbackClient client = rig.AddClient("precache_tester");
        Assert.True(rig.Until(() => client.InGame, 60), ServerTestRig.Summary(client));
        rig.Run(0.5);

        SvqcHost host = rig.Host;
        SvClient slot = client.ServerSlot!;
        // Precache a brand-new model name AFTER the level is active and the client is in-game.
        const string lateModel = "models/test_late_precache_prop.md3";
        int lateIndex = host.ModelIndex(lateModel, precacheMode: 2);
        Assert.True(lateIndex > 0);
        Assert.Null(client.Session.State.ModelNameForIndex(lateIndex));

        // Spawn a visible entity right beside the player using that late-precached model.
        int prop = host.Vm.AllocEdict();
        QcVector playerOrigin = host.Vm.FieldVector(slot.Edict, host.F.Origin);
        host.Vm.FieldVector(prop, host.F.Origin) = new QcVector(playerOrigin.X + 48, playerOrigin.Y, playerOrigin.Z);
        host.Vm.FieldInt(prop, host.F.Model) = host.Vm.EngineString(lateModel);
        host.Vm.FieldFloat(prop, host.F.ModelIndex) = lateIndex;
        host.LinkEdict(prop);

        // Immediately after flushing the server frame (before the client ACKs the reliable svc_precache),
        // the client receives the svc_precache, ACKs it, and then sees the entity with the valid model!
        Assert.True(rig.Until(() => client.Session.State.ModelNameForIndex(lateIndex) == lateModel, 5),
            "client did not receive late svc_precache");
        Assert.True(rig.Until(() => rig.Server.WouldSendEntity(slot, prop), 5),
            "server did not send entity after client acknowledged late svc_precache");
        Assert.True(ServerTestRig.Clean(client), ServerTestRig.Summary(client));
    }

    private sealed class PrecacheSpy : IDpClientHandler
    {
        private readonly List<(int Index, string Name)> _precached;
        public PrecacheSpy(List<(int Index, string Name)> precached) => _precached = precached;
        public void OnPrecache(int index, bool isSound, string name)
        {
            if (!isSound) _precached.Add((index, name));
        }
    }
}
