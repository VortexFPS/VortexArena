// Lazy on-demand QuakeC-to-CLR IL compiler (DynamicMethod, skipVisibility: true).
//
// At program load (Prepare), runs a single O(N) global analysis pass (~15 ms on 319k statements)
// to identify compile-time constant globals, constant function/field targets, and escaped local
// slots. Individual QuakeC functions are then compiled lazily on demand into DynamicMethods only
// when executed, eliminating multi-second startup cost and avoiding JIT stalls on rare cold code.
//
// Emitted IL provides:
//   - Direct Ldfld access to QcVm._globals, _fields, _maxEdicts, _currentStatement, _jumpCount
//   - Direct array loads/stores (ldelem.i4 / stelem.i4 / ldelema + ldind.r4 / stind.r4)
//   - Private function locals in CLR locals / CPU registers (zero _localStack save/restore)
//   - Compile-time constant immediates, function targets, entity field offsets, and entity stride
//   - Direct OpCodes.Call(DynamicMethod) between compiled functions (allowing RyuJIT inlining)
//   - Fused compare + conditional branch (exact IEEE-754 NaN semantics)
//   - Fused OP_ADDRESS + OP_STOREP_* direct entity writes (zero division, compile-time watch/mirror)
//   - Inline fast paths for entity reads/writes and pure math builtins
//   - Exact stack-trace, unwind, runaway-loop, and memory-digest parity with the interpreter.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace VortexArena.QuakeC;

internal sealed class QcCompiledProgram
{
    private const int MaxReachableStatements = 16384;
    private const int MaxPrivateLocals = 384;
    private const int EagerCalleeStmtLimit = 256;
    private const int EagerCalleeMaxDepth = 4;

    // Reflected private fields and helpers on QcVm (cached once per process).
    private static readonly FieldInfo F_Globals = typeof(QcVm).GetField("_globals", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo F_Fields = typeof(QcVm).GetField("_fields", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo F_HotFields = typeof(QcVm).GetField("_hotFields", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo F_MaxEdicts = typeof(QcVm).GetField("_maxEdicts", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo F_CurrentStatement = typeof(QcVm).GetField("_currentStatement", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo F_JumpCount = typeof(QcVm).GetField("_jumpCount", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo M_Enter = typeof(QcVm).GetMethod(nameof(QcVm.JitEnter))!;
    private static readonly MethodInfo M_Leave = typeof(QcVm).GetMethod(nameof(QcVm.JitLeave))!;
    private static readonly MethodInfo M_EnterWithLocals = typeof(QcVm).GetMethod(nameof(QcVm.JitEnterWithLocals))!;
    private static readonly MethodInfo M_LeaveWithLocals = typeof(QcVm).GetMethod(nameof(QcVm.JitLeaveWithLocals))!;
    private static readonly MethodInfo M_Runaway = typeof(QcVm).GetMethod("Runaway", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo M_ThrowBadEdict = typeof(QcVm).GetMethod("ThrowBadEdict", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo M_Load1Const = typeof(QcVm).GetMethod(nameof(QcVm.JitLoad1Const))!;
    private static readonly MethodInfo M_LoadFConst = typeof(QcVm).GetMethod(nameof(QcVm.JitLoadFConst))!;
    private static readonly MethodInfo M_FieldIndexConst = typeof(QcVm).GetMethod(nameof(QcVm.JitFieldIndexConst))!;
    private static readonly MethodInfo M_FieldIndexDyn = typeof(QcVm).GetMethod(nameof(QcVm.JitFieldIndexDyn))!;
    private static readonly MethodInfo M_Load1Dyn = typeof(QcVm).GetMethod(nameof(QcVm.JitLoad1Dyn))!;
    private static readonly MethodInfo M_LoadVDyn = typeof(QcVm).GetMethod(nameof(QcVm.JitLoadVDyn))!;
    private static readonly MethodInfo M_AddressConst = typeof(QcVm).GetMethod(nameof(QcVm.JitAddressConst))!;
    private static readonly MethodInfo M_AddressDyn = typeof(QcVm).GetMethod(nameof(QcVm.JitAddressDyn))!;
    private static readonly MethodInfo M_Store1Plain = typeof(QcVm).GetMethod(nameof(QcVm.JitStore1ConstPlain))!;
    private static readonly MethodInfo M_Store1Watched = typeof(QcVm).GetMethod(nameof(QcVm.JitStore1ConstWatched))!;
    private static readonly MethodInfo M_Store1Mirrored = typeof(QcVm).GetMethod(nameof(QcVm.JitStore1ConstMirrored))!;
    private static readonly MethodInfo M_Store1Role = typeof(QcVm).GetMethod(nameof(QcVm.JitStore1ConstRole))!;
    private static readonly MethodInfo M_StoreVPlain = typeof(QcVm).GetMethod(nameof(QcVm.JitStoreVConstPlain))!;
    private static readonly MethodInfo M_Storep1 = typeof(QcVm).GetMethod(nameof(QcVm.JitStorep1))!;
    private static readonly MethodInfo M_StorepV = typeof(QcVm).GetMethod(nameof(QcVm.JitStorepV))!;
    private static readonly MethodInfo M_CallBuiltin = typeof(QcVm).GetMethod(nameof(QcVm.JitCallBuiltin))!;
    private static readonly MethodInfo M_CallQc = typeof(QcVm).GetMethod(nameof(QcVm.JitCallQc))!;
    private static readonly MethodInfo M_CallIndirect = typeof(QcVm).GetMethod(nameof(QcVm.JitCallIndirect))!;
    private static readonly MethodInfo M_EqS = typeof(QcVm).GetMethod(nameof(QcVm.JitEqS))!;
    private static readonly MethodInfo M_NeS = typeof(QcVm).GetMethod(nameof(QcVm.JitNeS))!;
    private static readonly MethodInfo M_NotS = typeof(QcVm).GetMethod(nameof(QcVm.JitNotS))!;
    private static readonly MethodInfo M_State = typeof(QcVm).GetMethod(nameof(QcVm.JitState))!;
    private static readonly MethodInfo M_FloatToInt = typeof(QcVm).GetMethod(nameof(QcVm.FloatToInt))!;
    private static readonly MethodInfo M_IntToFloat = typeof(BitConverter).GetMethod(nameof(BitConverter.Int32BitsToSingle))!;
    private static readonly MethodInfo M_FloatToBits = typeof(BitConverter).GetMethod(nameof(BitConverter.SingleToInt32Bits))!;

    private static readonly MethodInfo M_MakeVectors = typeof(QcVm).GetMethod(nameof(QcVm.JitMathMakeVectors))!;
    private static readonly MethodInfo M_VecToAngles1 = typeof(QcVm).GetMethod(nameof(QcVm.JitMathVecToAngles1))!;
    private static readonly MethodInfo M_VecToAngles2 = typeof(QcVm).GetMethod(nameof(QcVm.JitMathVecToAngles2))!;
    private static readonly MethodInfo M_GetStatF = typeof(QcVm).GetMethod(nameof(QcVm.JitGetStatF))!;
    private static readonly MethodInfo M_GetStatI1 = typeof(QcVm).GetMethod(nameof(QcVm.JitGetStatI1))!;
    private static readonly MethodInfo M_GetStatI2 = typeof(QcVm).GetMethod(nameof(QcVm.JitGetStatI2))!;
    private static readonly MethodInfo M_GetStatI3 = typeof(QcVm).GetMethod(nameof(QcVm.JitGetStatI3))!;
    private static readonly MethodInfo M_Min3 = typeof(QcVm).GetMethod(nameof(QcVm.JitMathMin3))!;
    private static readonly MethodInfo M_Max3 = typeof(QcVm).GetMethod(nameof(QcVm.JitMathMax3))!;
    private static readonly MethodInfo M_Substring = typeof(QcVm).GetMethod(nameof(QcVm.JitSubstring))!;
    private static readonly MethodInfo M_Stof1 = typeof(QcVm).GetMethod(nameof(QcVm.JitStof1))!;
    private static readonly MethodInfo M_BufStrGet = typeof(QcVm).GetMethod(nameof(QcVm.JitBufStrGet))!;
    private static readonly MethodInfo? M_CoreMakeVectors = typeof(QcCoreBuiltins).GetMethod("MakeVectors", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? M_CoreVecToAngles = typeof(QcCoreBuiltins).GetMethod("VecToAngles", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? M_CoreMin = typeof(QcCoreBuiltins).GetMethod("Min", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? M_CoreMax = typeof(QcCoreBuiltins).GetMethod("Max", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? M_StrSubstring = typeof(QcStringBuiltins).GetMethod("Substring", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? M_StrStof = typeof(QcStringBuiltins).GetMethod("Stof", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? M_StrBufStrGet = typeof(QcStringBuiltins).GetMethod("BufStrGet", BindingFlags.Instance | BindingFlags.NonPublic);

    // Matched by registered QcBuiltin.Method so math inlining is sound across CSQC/SVQC/MenuQC/tests.
    private static readonly Dictionary<MethodInfo, (MethodInfo Target, int ExpectedArgs)> s_mathInlines = BuildMathInlines();

    private static Dictionary<MethodInfo, (MethodInfo, int)> BuildMathInlines()
    {
        Dictionary<MethodInfo, (MethodInfo, int)> map = new();
        void Add(string coreName, string vmName, int args)
        {
            MethodInfo? core = typeof(QcCoreBuiltins).GetMethod(coreName, BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo? vm = typeof(QcVm).GetMethod(vmName, BindingFlags.Instance | BindingFlags.Public);
            if (core is not null && vm is not null) map[core] = (vm, args);
        }
        Add("Bound", nameof(QcVm.JitMathBound), 3);
        Add("Floor", nameof(QcVm.JitMathFloor), 1);
        Add("Ceil", nameof(QcVm.JitMathCeil), 1);
        Add("Rint", nameof(QcVm.JitMathRint), 1);
        Add("FAbs", nameof(QcVm.JitMathFAbs), 1);
        Add("Sin", nameof(QcVm.JitMathSin), 1);
        Add("Cos", nameof(QcVm.JitMathCos), 1);
        Add("Sqrt", nameof(QcVm.JitMathSqrt), 1);
        Add("Pow", nameof(QcVm.JitMathPow), 2);
        Add("Min", nameof(QcVm.JitMathMin2), 2);
        Add("Max", nameof(QcVm.JitMathMax2), 2);
        Add("VLen", nameof(QcVm.JitMathVLen), 1);
        Add("Normalize", nameof(QcVm.JitMathNormalize), 1);
        Add("VecToYaw", nameof(QcVm.JitMathVecToYaw), 1);
        Add("FToE", nameof(QcVm.JitFToE), 1);
        Add("EToF", nameof(QcVm.JitEToF), 1);
        return map;
    }

    // Shared immutable program analysis built once by Prepare().
    private readonly ProgsFile _progs;
    private readonly int[] _constValues;
    private readonly bool[] _isConstGlobal;
    private readonly bool[] _usedOutsideOwnLocals;
    private readonly bool[] _namedGlobal;
    private readonly int[] _stmtCounts;
    private readonly int _entityFields;
    private readonly bool _recordTouches;
    private readonly byte[]? _refRoles;
    private readonly byte[]? _mirrorOf;
    private readonly int _ofsForward, _ofsRight, _ofsUp;

    // Lazy per-function compiled state.
    private readonly Action<QcVm>?[] _entries;
    private readonly DynamicMethod?[] _dynMethods;
    private readonly bool[] _pureLeaf;
    private readonly int[] _callCounts;
    private readonly bool[] _cantCompile;
    private readonly bool[] _compiling;

    // Reusable scratch for per-function BFS during lazy compile.
    private readonly int[] _visitedStamp;
    private readonly int[] _bfsQueue;
    private int _stamp;

    internal int CompiledCount { get; private set; }
    internal int PrivateLocalCount { get; private set; }
    internal int PureLeafCount { get; private set; }
    private static readonly bool s_jitStats = Environment.GetEnvironmentVariable("VORTEX_QC_JIT_STATS") == "1";
    private int _failOutside, _failNamed, _failUninit, _failTooMany, _directCalls, _lazyCalls;

    internal QcCompiledProgram(
        ProgsFile progs,
        int[] constValues,
        bool[] isConstGlobal,
        bool[] usedOutsideOwnLocals,
        bool[] namedGlobal,
        int[] stmtCounts,
        int entityFields,
        bool recordTouches,
        byte[]? refRoles,
        byte[]? mirrorOf)
    {
        _progs = progs;
        _constValues = constValues;
        _isConstGlobal = isConstGlobal;
        _usedOutsideOwnLocals = usedOutsideOwnLocals;
        _namedGlobal = namedGlobal;
        _stmtCounts = stmtCounts;
        _entityFields = entityFields;
        _recordTouches = recordTouches;
        _refRoles = refRoles;
        _mirrorOf = mirrorOf;
        _ofsForward = progs.GlobalDefs.FirstOrDefault(d => d.Name == "v_forward")?.Offset ?? -1;
        _ofsRight = progs.GlobalDefs.FirstOrDefault(d => d.Name == "v_right")?.Offset ?? -1;
        _ofsUp = progs.GlobalDefs.FirstOrDefault(d => d.Name == "v_up")?.Offset ?? -1;

        int n = progs.Functions.Length;
        _entries = new Action<QcVm>?[n];
        _dynMethods = new DynamicMethod?[n];
        _pureLeaf = new bool[n];
        _callCounts = new int[n];
        _cantCompile = new bool[n];
        _compiling = new bool[n];
        _visitedStamp = new int[progs.Statements.Length];
        _bfsQueue = new int[Math.Min(progs.Statements.Length, MaxReachableStatements + 16)];
    }

    private MethodInfo?[]? _builtinMethods;
    private bool _fastStats, _fastStrings;

    // DynamicMethods take the VM as their argument. Only their code can cross a restart: never
    // builtin targets (which close over the old host), globals, entity data or compiler scratch.
    // Prepare has already resolved this VM's constants. The same program fixes the slab layout;
    // any extra engine fields append to the cold slab. Check all other inputs folded into the IL.
    internal void ReuseCode(QcVm vm, QcCompiledProgram? previous)
    {
        _builtinMethods = new MethodInfo?[vm.BuiltinSlots];
        for (int i = 0; i < _builtinMethods.Length; i++)
            _builtinMethods[i] = vm.GetRegisteredBuiltin(i)?.Method;
        _fastStats = vm.FastStats is not null;
        _fastStrings = vm.FastStrings is not null;

        if (previous is null || !ReferenceEquals(_progs, previous._progs)
            || _entityFields != previous._entityFields || _recordTouches != previous._recordTouches
            || _fastStats != previous._fastStats || _fastStrings != previous._fastStrings
            || !_builtinMethods.AsSpan().SequenceEqual(previous._builtinMethods)
            || !_refRoles.AsSpan().SequenceEqual(previous._refRoles)
            || !_mirrorOf.AsSpan().SequenceEqual(previous._mirrorOf)
            || !_isConstGlobal.AsSpan().SequenceEqual(previous._isConstGlobal)
            || !_constValues.AsSpan().SequenceEqual(previous._constValues)) return;

        previous._entries.CopyTo(_entries, 0);
        previous._dynMethods.CopyTo(_dynMethods, 0);
        previous._pureLeaf.CopyTo(_pureLeaf, 0);
        CompiledCount = previous.CompiledCount;
        PrivateLocalCount = previous.PrivateLocalCount;
        PureLeafCount = previous.PureLeafCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetOrCompile(QcVm vm, int function, [NotNullWhen(true)] out Action<QcVm>? entry)
    {
        if ((uint)function < (uint)_entries.Length)
        {
            Action<QcVm>? found = _entries[function];
            if (found is not null)
            {
                entry = found;
                return true;
            }
            if (!vm.DeferCompilation && !_cantCompile[function])
            {
                int count = _stmtCounts[function];
                if (count > 0)
                {
                    // Compile functions once called a few times so everything hot compiles early in
                    // warmup while cold 1-shot functions stay interpreted with zero compile stalls.
                    int threshold = count <= 128 ? 2 : (count <= 1024 ? 4 : 8);
                    if (++_callCounts[function] >= threshold)
                    {
                        entry = CompileFunction(vm, function, eagerDepth: 0);
                        return entry is not null;
                    }
                }
            }
        }
        entry = null;
        return false;
    }

    private int[]? CollectReachable(int firstStatement)
    {
        QcStatement[] sts = _progs.Statements;
        _stamp++;
        if (_stamp == 0) { Array.Clear(_visitedStamp); _stamp = 1; }
        int stamp = _stamp;
        int head = 0, tail = 0;
        _visitedStamp[firstStatement] = stamp;
        _bfsQueue[tail++] = firstStatement;
        while (head < tail)
        {
            int pc = _bfsQueue[head++];
            QcStatement st = sts[pc];
            switch ((QcOp)st.Op)
            {
                case QcOp.Done:
                case QcOp.Return:
                    break;
                case QcOp.Goto:
                    if (!Enqueue(pc + st.A)) return null;
                    break;
                case QcOp.If:
                case QcOp.IfNot:
                    if (!Enqueue(pc + st.B) || !Enqueue(pc + 1)) return null;
                    break;
                default:
                    if (!Enqueue(pc + 1)) return null;
                    break;
            }
        }
        if (tail == 0) return null;
        int[] pcs = new int[tail];
        Array.Copy(_bfsQueue, pcs, tail);
        Array.Sort(pcs);
        return pcs;

        bool Enqueue(int target)
        {
            if ((uint)target >= (uint)sts.Length) return false;
            if (_visitedStamp[target] == stamp) return true;
            if (tail >= MaxReachableStatements) return false;
            _visitedStamp[target] = stamp;
            _bfsQueue[tail++] = target;
            return true;
        }
    }

    private Action<QcVm>? CompileFunction(QcVm vm, int fnIndex, int eagerDepth)
    {
        if (_entries[fnIndex] is { } existing) return existing;
        if (_cantCompile[fnIndex] || _compiling[fnIndex]) return null;

        QcFunction[] funcs = _progs.Functions;
        QcStatement[] sts = _progs.Statements;
        QcFunction fn = funcs[fnIndex];
        if (fn.FirstStatement <= 0) { _cantCompile[fnIndex] = true; return null; }

        int[]? pcs = CollectReachable(fn.FirstStatement);
        if (pcs is null) { _cantCompile[fnIndex] = true; return null; }

        _compiling[fnIndex] = true;
        try
        {
            // Eagerly compile small constant callees first so we can emit direct OpCodes.Call(DynamicMethod).
            if (eagerDepth < EagerCalleeMaxDepth)
            {
                for (int i = 0; i < pcs.Length; i++)
                {
                    QcStatement st = sts[pcs[i]];
                    QcOp op = (QcOp)st.Op;
                    if (op is >= QcOp.Call0 and <= QcOp.Call8 && _isConstGlobal[st.A])
                    {
                        int targetFn = _constValues[st.A];
                        if ((uint)(targetFn - 1) < (uint)(funcs.Length - 1)
                            && funcs[targetFn].FirstStatement > 0
                            && _dynMethods[targetFn] is null
                            && !_cantCompile[targetFn]
                            && !_compiling[targetFn]
                            && _stmtCounts[targetFn] is > 0 and <= EagerCalleeStmtLimit)
                        {
                            CompileFunction(vm, targetFn, eagerDepth + 1);
                        }
                    }
                }
            }

            // Decide PrivateLocals (strictly per-function uninit check!).
            bool priv = true;
            string failReason = "";
            if (fn.Locals > MaxPrivateLocals) { priv = false; _failTooMany++; failReason = $"tooMany({fn.Locals})"; }
            else if (fn.Locals > 0)
            {
                for (int i = 0; i < fn.Locals; i++)
                {
                    int slot = fn.ParmStart + i;
                    if (_usedOutsideOwnLocals[slot])
                    {
                        priv = false; _failOutside++; failReason = $"outside(slot={slot},idx={i}/{fn.Locals})";
                        break;
                    }
                    if (_namedGlobal[slot])
                    {
                        priv = false; _failNamed++; failReason = $"named(slot={slot},idx={i}/{fn.Locals})";
                        break;
                    }
                }
                if (priv && QcCompiler.HasUninitLocalRead(fn, pcs, sts))
                {
                    priv = false; _failUninit++; failReason = $"uninit(locals={fn.Locals})";
                }
            }
            long t0 = s_jitStats ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            bool[]? floatLocal = null;
            int[]? readCounts = null;
            if (fn.Locals > 0)
            {
                bool[] nonFloat = new bool[fn.Locals];
                bool[] hasFloat = new bool[fn.Locals];
                readCounts = new int[fn.Locals];
                int lo = fn.ParmStart, hi = lo + fn.Locals;
                for (int i = 0; i < pcs.Length; i++)
                    QcCompiler.ClassifyLocalUses(sts[pcs[i]], lo, hi, hasFloat, nonFloat, readCounts);
                if (priv)
                {
                    floatLocal = new bool[fn.Locals];
                    for (int i = 0; i < fn.Locals; i++)
                        floatLocal[i] = hasFloat[i] && !nonFloat[i];
                }
            }

            // PureLeaf: private locals, no calls, no entity loads/stores, no backward jumps, no touch recording.
            bool effectiveRecordTouches = _recordTouches && !vm.UseHotSlab;
            bool pureLeaf = priv && !effectiveRecordTouches;
            if (pureLeaf)
            {
                for (int i = 0; i < pcs.Length; i++)
                {
                    int pc = pcs[i];
                    QcStatement st = sts[pc];
                    QcOp op = (QcOp)st.Op;
                    if (op is >= QcOp.Call0 and <= QcOp.Call8
                        or QcOp.State
                        or >= QcOp.LoadF and <= QcOp.Address
                        or >= QcOp.StorepF and <= QcOp.StorepFnc)
                    {
                        pureLeaf = false;
                        break;
                    }
                    if ((op == QcOp.Goto && pc + st.A <= pc)
                        || ((op == QcOp.If || op == QcOp.IfNot) && pc + st.B <= pc))
                    {
                        pureLeaf = false;
                        break;
                    }
                }
            }
            _pureLeaf[fnIndex] = pureLeaf;

            DynamicMethod dm = new($"Qc_F{fnIndex}", typeof(void), new[] { typeof(QcVm) }, typeof(QcVm), skipVisibility: true);
            EmitFunction(vm, dm.GetILGenerator(), fnIndex, fn, pcs, priv, pureLeaf, floatLocal, readCounts);

            Action<QcVm> del = (Action<QcVm>)dm.CreateDelegate(typeof(Action<QcVm>));
            _dynMethods[fnIndex] = dm;
            _entries[fnIndex] = del;
            CompiledCount++;
            if (priv) PrivateLocalCount++;
            if (pureLeaf) PureLeafCount++;
            if (s_jitStats)
            {
                double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (ms > 1.0 || (!priv && pcs.Length > 20) || CompiledCount % 200 == 0)
                    Console.Error.WriteLine($"[QcJit:{vm.Name}] #{CompiledCount} {fn.Name} stmts={pcs.Length} locals={fn.Locals} priv={priv}({failReason}) leaf={pureLeaf} compile={ms:F2}ms (priv={PrivateLocalCount}/{CompiledCount} fail:out={_failOutside},nam={_failNamed},uni={_failUninit},big={_failTooMany} calls:dir={_directCalls},lazy={_lazyCalls})");
            }
            return del;
        }
        finally
        {
            _compiling[fnIndex] = false;
        }
    }

    private void EmitFunction(
        QcVm vm,
        ILGenerator il,
        int fnIndex,
        QcFunction fn,
        int[] pcs,
        bool priv,
        bool pureLeaf,
        bool[]? floatLocal,
        int[]? readCounts)
    {
        QcStatement[] sts = _progs.Statements;
        QcFunction[] funcs = _progs.Functions;
        int[] constValues = _constValues;
        bool[] isConstGlobal = _isConstGlobal;
        byte[]? refRoles = _refRoles;
        byte[]? mirrorOf = _mirrorOf;
        int entityFields = _entityFields;
        bool recordTouches = _recordTouches && !vm.UseHotSlab;
        int lo = fn.ParmStart, hi = lo + fn.Locals;

        Dictionary<int, int> pcToIdx = new(pcs.Length);
        Label[] labels = new Label[pcs.Length];
        bool[] isTarget = new bool[pcs.Length];
        for (int i = 0; i < pcs.Length; i++)
        {
            pcToIdx[pcs[i]] = i;
            labels[i] = il.DefineLabel();
        }
        for (int i = 0; i < pcs.Length; i++)
        {
            int pc = pcs[i];
            QcStatement st = sts[pc];
            QcOp op = (QcOp)st.Op;
            if (op == QcOp.Goto) isTarget[pcToIdx[pc + st.A]] = true;
            else if (op == QcOp.If || op == QcOp.IfNot) isTarget[pcToIdx[pc + st.B]] = true;
        }

        // Local 0: int[] g = vm._globals (cached once on entry; _globals is never reallocated).
        LocalBuilder locG = il.DeclareLocal(typeof(int[]));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, F_Globals);
        il.Emit(OpCodes.Stloc, locG);

        // Scratch locals.
        LocalBuilder? tmpI0 = null, tmpI1 = null, tmpI2 = null, tmpIdx = null, tmpEnt = null;
        LocalBuilder? tmpF0 = null, tmpF1 = null, tmpF2 = null, tmpF3 = null;
        LocalBuilder? tmpFields = null;

        LocalBuilder GetTmpI0() => tmpI0 ??= il.DeclareLocal(typeof(int));
        LocalBuilder GetTmpI1() => tmpI1 ??= il.DeclareLocal(typeof(int));
        LocalBuilder GetTmpI2() => tmpI2 ??= il.DeclareLocal(typeof(int));
        LocalBuilder GetTmpIdx() => tmpIdx ??= il.DeclareLocal(typeof(int));
        LocalBuilder GetTmpEnt() => tmpEnt ??= il.DeclareLocal(typeof(int));
        LocalBuilder GetTmpF0() => tmpF0 ??= il.DeclareLocal(typeof(float));
        LocalBuilder GetTmpF1() => tmpF1 ??= il.DeclareLocal(typeof(float));
        LocalBuilder GetTmpF2() => tmpF2 ??= il.DeclareLocal(typeof(float));
        LocalBuilder GetTmpF3() => tmpF3 ??= il.DeclareLocal(typeof(float));
        LocalBuilder GetTmpFields() => tmpFields ??= il.DeclareLocal(typeof(int[]));

        // Private CLR locals for [ParmStart .. ParmStart + Locals).
        LocalBuilder[]? privLocs = null;
        if (priv && fn.Locals > 0)
        {
            privLocs = new LocalBuilder[fn.Locals];
            for (int i = 0; i < fn.Locals; i++)
                privLocs[i] = il.DeclareLocal(floatLocal![i] ? typeof(float) : typeof(int));
        }

        if (!pureLeaf)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, fnIndex);
            il.Emit(OpCodes.Call, priv || fn.Locals == 0 ? M_Enter : M_EnterWithLocals);
        }

        // Copy parameters from _globals[OfsParm0..] into private CLR locals.
        if (priv && privLocs is not null && fn.NumParms > 0)
        {
            int dstLocal = 0;
            for (int p = 0, parm = ProgsFile.OfsParm0; p < fn.NumParms && p < ProgsFile.MaxParms && p < fn.ParmSize.Length; p++, parm += 3)
            {
                int sz = fn.ParmSize[p] & 3;
                for (int c = 0; c < sz; c++)
                {
                    if (floatLocal![dstLocal])
                    {
                        il.Emit(OpCodes.Ldloc, locG);
                        il.Emit(OpCodes.Ldc_I4, parm + c);
                        il.Emit(OpCodes.Ldelema, typeof(int));
                        il.Emit(OpCodes.Ldind_R4);
                        il.Emit(OpCodes.Stloc, privLocs[dstLocal]);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldloc, locG);
                        il.Emit(OpCodes.Ldc_I4, parm + c);
                        il.Emit(OpCodes.Ldelem_I4);
                        il.Emit(OpCodes.Stloc, privLocs[dstLocal]);
                    }
                    dstLocal++;
                }
            }
        }

        if (pcs[0] != fn.FirstStatement)
            il.Emit(OpCodes.Br, labels[pcToIdx[fn.FirstStatement]]);

        // Direct load/store helpers (zero method calls for globals and private locals).
        void LoadI(int slot)
        {
            if (priv && slot >= lo && slot < hi)
            {
                int idx = slot - lo;
                il.Emit(OpCodes.Ldloc, privLocs![idx]);
                if (floatLocal![idx]) il.Emit(OpCodes.Call, M_FloatToBits);
                return;
            }
            if (isConstGlobal[slot])
            {
                il.Emit(OpCodes.Ldc_I4, constValues[slot]);
                return;
            }
            il.Emit(OpCodes.Ldloc, locG);
            il.Emit(OpCodes.Ldc_I4, slot);
            il.Emit(OpCodes.Ldelem_I4);
        }

        void LoadF(int slot)
        {
            if (priv && slot >= lo && slot < hi)
            {
                int idx = slot - lo;
                il.Emit(OpCodes.Ldloc, privLocs![idx]);
                if (!floatLocal![idx]) il.Emit(OpCodes.Call, M_IntToFloat);
                return;
            }
            if (isConstGlobal[slot])
            {
                il.Emit(OpCodes.Ldc_R4, BitConverter.Int32BitsToSingle(constValues[slot]));
                return;
            }
            il.Emit(OpCodes.Ldloc, locG);
            il.Emit(OpCodes.Ldc_I4, slot);
            il.Emit(OpCodes.Ldelema, typeof(int));
            il.Emit(OpCodes.Ldind_R4);
        }

        void StoreI(int slot, Action emitValue)
        {
            if (priv && slot >= lo && slot < hi)
            {
                int idx = slot - lo;
                emitValue();
                if (floatLocal![idx]) il.Emit(OpCodes.Call, M_IntToFloat);
                il.Emit(OpCodes.Stloc, privLocs![idx]);
                return;
            }
            il.Emit(OpCodes.Ldloc, locG);
            il.Emit(OpCodes.Ldc_I4, slot);
            emitValue();
            il.Emit(OpCodes.Stelem_I4);
        }

        void StoreF(int slot, Action emitValue)
        {
            if (priv && slot >= lo && slot < hi)
            {
                int idx = slot - lo;
                emitValue();
                if (!floatLocal![idx]) il.Emit(OpCodes.Call, M_FloatToBits);
                il.Emit(OpCodes.Stloc, privLocs![idx]);
                return;
            }
            il.Emit(OpCodes.Ldloc, locG);
            il.Emit(OpCodes.Ldc_I4, slot);
            il.Emit(OpCodes.Ldelema, typeof(int));
            emitValue();
            il.Emit(OpCodes.Stind_R4);
        }

        void EmitIsTrue(int slot)
        {
            if (priv && slot >= lo && slot < hi && floatLocal![slot - lo])
            {
                il.Emit(OpCodes.Ldloc, privLocs![slot - lo]);
                il.Emit(OpCodes.Call, M_FloatToBits);
                il.Emit(OpCodes.Ldc_I4, 0x7FFFFFFF);
                il.Emit(OpCodes.And);
                return;
            }
            LoadI(slot);
            il.Emit(OpCodes.Ldc_I4, 0x7FFFFFFF);
            il.Emit(OpCodes.And);
        }

        void EmitBoolToFloat() => il.Emit(OpCodes.Conv_R4);

        bool IsSingleUsePrivate(int slot) =>
            slot >= lo && slot < hi
            && (priv || (!_usedOutsideOwnLocals[slot] && !_namedGlobal[slot]))
            && readCounts is not null && readCounts[slot - lo] == 1;

        void EmitCheckJump(int fromPc)
        {
            // Inline: int jc = ++vm._jumpCount; if (jc >= RunawayJumpLimit) vm.Runaway(fromPc);
            Label ok = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldfld, F_JumpCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Dup);
            LocalBuilder tmp = GetTmpI0();
            il.Emit(OpCodes.Stloc, tmp);
            il.Emit(OpCodes.Stfld, F_JumpCount);
            il.Emit(OpCodes.Ldloc, tmp);
            il.Emit(OpCodes.Ldc_I4, QcVm.RunawayJumpLimit);
            il.Emit(OpCodes.Blt_S, ok);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, fromPc);
            il.Emit(OpCodes.Call, M_Runaway);
            il.MarkLabel(ok);
        }

        void EmitJumpTarget(int fromPc, int targetPc)
        {
            if (targetPc <= fromPc) EmitCheckJump(fromPc);
            il.Emit(OpCodes.Br, labels[pcToIdx[targetPc]]);
        }

        // Inline fast-path entity index calculation when !recordTouches (compile-time stride or hot-slab shift).
        // Returns which array field (F_HotFields or F_Fields) holds the physical slot.
        FieldInfo EmitEntityCheckAndPhysIndex(int edictSlot, int constField, int pc, LocalBuilder outIdx)
        {
            LocalBuilder ent = GetTmpEnt();
            LoadI(edictSlot);
            il.Emit(OpCodes.Stloc, ent);
            Label ok = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, ent);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, F_MaxEdicts);
            il.Emit(OpCodes.Blt_Un_S, ok);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, ent);
            il.Emit(OpCodes.Ldc_I4, pc);
            il.Emit(OpCodes.Call, M_ThrowBadEdict);
            il.MarkLabel(ok);
            il.Emit(OpCodes.Ldloc, ent);
            if (vm.TryGetHotOffset(constField, out int hotOff))
            {
                il.Emit(OpCodes.Ldc_I4, QcVm.HotShift);
                il.Emit(OpCodes.Shl);
                if (hotOff != 0)
                {
                    il.Emit(OpCodes.Ldc_I4, hotOff);
                    il.Emit(OpCodes.Add);
                }
                il.Emit(OpCodes.Stloc, outIdx);
                return F_HotFields;
            }
            int stride = vm.UseHotSlab ? vm.ColdStride : entityFields;
            int physOff = vm.GetColdOffset(constField);
            il.Emit(OpCodes.Ldc_I4, stride);
            il.Emit(OpCodes.Mul);
            if (physOff != 0)
            {
                il.Emit(OpCodes.Ldc_I4, physOff);
                il.Emit(OpCodes.Add);
            }
            il.Emit(OpCodes.Stloc, outIdx);
            return F_Fields;
        }

        void EmitEntityCheckAndLogicalIndex(int edictSlot, int constField, int pc, LocalBuilder outIdx)
        {
            LocalBuilder ent = GetTmpEnt();
            LoadI(edictSlot);
            il.Emit(OpCodes.Stloc, ent);
            Label ok = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, ent);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, F_MaxEdicts);
            il.Emit(OpCodes.Blt_Un_S, ok);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, ent);
            il.Emit(OpCodes.Ldc_I4, pc);
            il.Emit(OpCodes.Call, M_ThrowBadEdict);
            il.MarkLabel(ok);
            il.Emit(OpCodes.Ldloc, ent);
            il.Emit(OpCodes.Ldc_I4, entityFields);
            il.Emit(OpCodes.Mul);
            if (constField != 0)
            {
                il.Emit(OpCodes.Ldc_I4, constField);
                il.Emit(OpCodes.Add);
            }
            il.Emit(OpCodes.Stloc, outIdx);
        }

        // ---- Statement loop -------------------------------------------------------------------------
        for (int i = 0; i < pcs.Length; i++)
        {
            int pc = pcs[i];
            il.MarkLabel(labels[i]);
            QcStatement st = sts[pc];
            QcOp op = (QcOp)st.Op;

            // ---- Peephole 1: Compare + If / IfNot ---------------------------------------------------
            if (i + 1 < pcs.Length && pcs[i + 1] == pc + 1 && !isTarget[i + 1])
            {
                QcStatement next = sts[pc + 1];
                QcOp nextOp = (QcOp)next.Op;
                if ((nextOp == QcOp.If || nextOp == QcOp.IfNot) && next.A == st.C && IsSingleUsePrivate(st.C))
                {
                    int branchTarget = (pc + 1) + next.B;
                    bool backward = branchTarget <= pc + 1;
                    bool onTrue = nextOp == QcOp.If;
                    OpCode? fusedBranch = null;
                    bool isIntCmp = false;
                    bool isNotZero = false;

                    switch (op)
                    {
                        case QcOp.EqF: fusedBranch = onTrue ? OpCodes.Beq : OpCodes.Bne_Un; break;
                        case QcOp.NeF: fusedBranch = onTrue ? OpCodes.Bne_Un : OpCodes.Beq; break;
                        case QcOp.LtF: fusedBranch = onTrue ? OpCodes.Blt : OpCodes.Bge_Un; break;
                        case QcOp.LeF: fusedBranch = onTrue ? OpCodes.Ble : OpCodes.Bgt_Un; break;
                        case QcOp.GtF: fusedBranch = onTrue ? OpCodes.Bgt : OpCodes.Ble_Un; break;
                        case QcOp.GeF: fusedBranch = onTrue ? OpCodes.Bge : OpCodes.Blt_Un; break;
                        case QcOp.EqE:
                        case QcOp.EqFnc: fusedBranch = onTrue ? OpCodes.Beq : OpCodes.Bne_Un; isIntCmp = true; break;
                        case QcOp.NeE:
                        case QcOp.NeFnc: fusedBranch = onTrue ? OpCodes.Bne_Un : OpCodes.Beq; isIntCmp = true; break;
                        case QcOp.NotF:
                            fusedBranch = onTrue ? OpCodes.Brfalse : OpCodes.Brtrue;
                            isNotZero = true;
                            break;
                        case QcOp.NotEnt:
                        case QcOp.NotFnc:
                            fusedBranch = onTrue ? OpCodes.Brfalse : OpCodes.Brtrue;
                            isIntCmp = true;
                            isNotZero = true;
                            break;
                    }

                    if (fusedBranch is { } brOp)
                    {
                        if (isNotZero)
                        {
                            if (isIntCmp) LoadI(st.A);
                            else EmitIsTrue(st.A);
                        }
                        else if (isIntCmp)
                        {
                            LoadI(st.A);
                            LoadI(st.B);
                        }
                        else
                        {
                            LoadF(st.A);
                            LoadF(st.B);
                        }

                        if (!backward)
                        {
                            il.Emit(brOp, labels[pcToIdx[branchTarget]]);
                        }
                        else
                        {
                            Label skip = il.DefineLabel();
                            Label take = il.DefineLabel();
                            il.Emit(brOp, take);
                            il.Emit(OpCodes.Br_S, skip);
                            il.MarkLabel(take);
                            EmitCheckJump(pc + 1);
                            il.Emit(OpCodes.Br, labels[pcToIdx[branchTarget]]);
                            il.MarkLabel(skip);
                        }
                        i++;
                        EnsureFallthrough(i);
                        continue;
                    }
                }
            }

            // ---- Peephole 2: Address + Storep* with constant field offset ---------------------------
            if (op == QcOp.Address && i + 1 < pcs.Length && pcs[i + 1] == pc + 1 && !isTarget[i + 1]
                && isConstGlobal[st.B])
            {
                int constField = constValues[st.B];
                QcStatement next = sts[pc + 1];
                QcOp nextOp = (QcOp)next.Op;
                bool zeroC = next.C == 0 || (isConstGlobal[next.C] && constValues[next.C] == 0);
                if (zeroC && next.B == st.C && IsSingleUsePrivate(st.C) && next.A != st.C)
                {
                    if (nextOp is QcOp.StorepF or QcOp.StorepEnt or QcOp.StorepFld or QcOp.StorepFnc or QcOp.StorepS
                        && (uint)constField < (uint)entityFields)
                    {
                        int role = refRoles is not null ? refRoles[constField] : 0;
                        if (role == 0 && !recordTouches)
                        {
                            LocalBuilder idx = GetTmpIdx();
                            FieldInfo arrFld = EmitEntityCheckAndPhysIndex(st.A, constField, pc + 1, idx);
                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Ldfld, arrFld);
                            il.Emit(OpCodes.Ldloc, idx);
                            if (nextOp == QcOp.StorepF && priv && next.A >= lo && next.A < hi && floatLocal![next.A - lo])
                            {
                                il.Emit(OpCodes.Ldelema, typeof(int));
                                il.Emit(OpCodes.Ldloc, privLocs![next.A - lo]);
                                il.Emit(OpCodes.Stind_R4);
                            }
                            else
                            {
                                LoadI(next.A);
                                il.Emit(OpCodes.Stelem_I4);
                            }
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldarg_0);
                            LoadI(st.A);
                            il.Emit(OpCodes.Ldc_I4, constField);
                            LoadI(next.A);
                            if (role == 0)
                            {
                                il.Emit(OpCodes.Ldc_I4, pc + 1);
                                il.Emit(OpCodes.Call, M_Store1Plain);
                            }
                            else if (role == 1)
                            {
                                il.Emit(OpCodes.Ldc_I4, pc + 1);
                                il.Emit(OpCodes.Call, M_Store1Watched);
                            }
                            else if (role == 2 && mirrorOf is not null)
                            {
                                il.Emit(OpCodes.Ldc_I4, mirrorOf[constField] - 1);
                                il.Emit(OpCodes.Ldc_I4, pc + 1);
                                il.Emit(OpCodes.Call, M_Store1Mirrored);
                            }
                            else
                            {
                                il.Emit(OpCodes.Ldc_I4, pc + 1);
                                il.Emit(OpCodes.Call, M_Store1Role);
                            }
                        }
                        i++;
                        EnsureFallthrough(i);
                        continue;
                    }
                    if (nextOp == QcOp.StorepV && (uint)constField <= (uint)(entityFields - 3)
                        && vm.IsContiguous3(constField)
                        && (refRoles is null || (refRoles[constField] | refRoles[constField + 1] | refRoles[constField + 2]) == 0))
                    {
                        if (!recordTouches)
                        {
                            LocalBuilder idx = GetTmpIdx();
                            LocalBuilder fArr = GetTmpFields();
                            FieldInfo arrFld = EmitEntityCheckAndPhysIndex(st.A, constField, pc + 1, idx);
                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Ldfld, arrFld);
                            il.Emit(OpCodes.Stloc, fArr);
                            il.Emit(OpCodes.Ldloc, fArr); il.Emit(OpCodes.Ldloc, idx); LoadI(next.A); il.Emit(OpCodes.Stelem_I4);
                            il.Emit(OpCodes.Ldloc, fArr); il.Emit(OpCodes.Ldloc, idx); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); LoadI(next.A + 1); il.Emit(OpCodes.Stelem_I4);
                            il.Emit(OpCodes.Ldloc, fArr); il.Emit(OpCodes.Ldloc, idx); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Add); LoadI(next.A + 2); il.Emit(OpCodes.Stelem_I4);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldarg_0);
                            LoadI(st.A);
                            il.Emit(OpCodes.Ldc_I4, constField);
                            LoadI(next.A);
                            LoadI(next.A + 1);
                            LoadI(next.A + 2);
                            il.Emit(OpCodes.Ldc_I4, pc + 1);
                            il.Emit(OpCodes.Call, M_StoreVPlain);
                        }
                        i++;
                        EnsureFallthrough(i);
                        continue;
                    }
                }
            }

            // ---- Standard statement emission --------------------------------------------------------
            switch (op)
            {
                case QcOp.AddF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Add); }); break;
                case QcOp.SubF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Sub); }); break;
                case QcOp.MulF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Mul); }); break;
                case QcOp.DivF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Div); }); break;

                case QcOp.AddV:
                {
                    LocalBuilder x = GetTmpF0(), y = GetTmpF1(), z = GetTmpF2();
                    LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, x);
                    LoadF(st.A + 1); LoadF(st.B + 1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, y);
                    LoadF(st.A + 2); LoadF(st.B + 2); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, z);
                    StoreF(st.C, () => il.Emit(OpCodes.Ldloc, x));
                    StoreF(st.C + 1, () => il.Emit(OpCodes.Ldloc, y));
                    StoreF(st.C + 2, () => il.Emit(OpCodes.Ldloc, z));
                    break;
                }
                case QcOp.SubV:
                {
                    LocalBuilder x = GetTmpF0(), y = GetTmpF1(), z = GetTmpF2();
                    LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, x);
                    LoadF(st.A + 1); LoadF(st.B + 1); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, y);
                    LoadF(st.A + 2); LoadF(st.B + 2); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, z);
                    StoreF(st.C, () => il.Emit(OpCodes.Ldloc, x));
                    StoreF(st.C + 1, () => il.Emit(OpCodes.Ldloc, y));
                    StoreF(st.C + 2, () => il.Emit(OpCodes.Ldloc, z));
                    break;
                }
                case QcOp.MulV:
                    StoreF(st.C, () =>
                    {
                        LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Mul);
                        LoadF(st.A + 1); LoadF(st.B + 1); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Add);
                        LoadF(st.A + 2); LoadF(st.B + 2); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Add);
                    });
                    break;
                case QcOp.MulFV:
                {
                    LocalBuilder s = GetTmpF3(), x = GetTmpF0(), y = GetTmpF1(), z = GetTmpF2();
                    LoadF(st.A); il.Emit(OpCodes.Stloc, s);
                    il.Emit(OpCodes.Ldloc, s); LoadF(st.B); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, x);
                    il.Emit(OpCodes.Ldloc, s); LoadF(st.B + 1); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, y);
                    il.Emit(OpCodes.Ldloc, s); LoadF(st.B + 2); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, z);
                    StoreF(st.C, () => il.Emit(OpCodes.Ldloc, x));
                    StoreF(st.C + 1, () => il.Emit(OpCodes.Ldloc, y));
                    StoreF(st.C + 2, () => il.Emit(OpCodes.Ldloc, z));
                    break;
                }
                case QcOp.MulVF:
                {
                    LocalBuilder s = GetTmpF3(), x = GetTmpF0(), y = GetTmpF1(), z = GetTmpF2();
                    LoadF(st.B); il.Emit(OpCodes.Stloc, s);
                    il.Emit(OpCodes.Ldloc, s); LoadF(st.A); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, x);
                    il.Emit(OpCodes.Ldloc, s); LoadF(st.A + 1); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, y);
                    il.Emit(OpCodes.Ldloc, s); LoadF(st.A + 2); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, z);
                    StoreF(st.C, () => il.Emit(OpCodes.Ldloc, x));
                    StoreF(st.C + 1, () => il.Emit(OpCodes.Ldloc, y));
                    StoreF(st.C + 2, () => il.Emit(OpCodes.Ldloc, z));
                    break;
                }

                case QcOp.BitAndF:
                    StoreF(st.C, () =>
                    {
                        LoadF(st.A); il.Emit(OpCodes.Call, M_FloatToInt);
                        LoadF(st.B); il.Emit(OpCodes.Call, M_FloatToInt);
                        il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Conv_R4);
                    });
                    break;
                case QcOp.BitOrF:
                    StoreF(st.C, () =>
                    {
                        LoadF(st.A); il.Emit(OpCodes.Call, M_FloatToInt);
                        LoadF(st.B); il.Emit(OpCodes.Call, M_FloatToInt);
                        il.Emit(OpCodes.Or);
                        il.Emit(OpCodes.Conv_R4);
                    });
                    break;

                case QcOp.EqF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); }); break;
                case QcOp.NeF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); }); break;
                case QcOp.LtF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Clt); EmitBoolToFloat(); }); break;
                case QcOp.GtF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Cgt); EmitBoolToFloat(); }); break;
                case QcOp.LeF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); }); break;
                case QcOp.GeF: StoreF(st.C, () => { LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Clt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); }); break;

                case QcOp.AndF:
                    StoreF(st.C, () =>
                    {
                        Label fLbl = il.DefineLabel(), doneLbl = il.DefineLabel();
                        EmitIsTrue(st.A); il.Emit(OpCodes.Brfalse_S, fLbl);
                        EmitIsTrue(st.B); il.Emit(OpCodes.Brfalse_S, fLbl);
                        il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Br_S, doneLbl);
                        il.MarkLabel(fLbl); il.Emit(OpCodes.Ldc_R4, 0f);
                        il.MarkLabel(doneLbl);
                    });
                    break;
                case QcOp.OrF:
                    StoreF(st.C, () =>
                    {
                        Label tLbl = il.DefineLabel(), doneLbl = il.DefineLabel();
                        EmitIsTrue(st.A); il.Emit(OpCodes.Brtrue_S, tLbl);
                        EmitIsTrue(st.B); il.Emit(OpCodes.Brtrue_S, tLbl);
                        il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Br_S, doneLbl);
                        il.MarkLabel(tLbl); il.Emit(OpCodes.Ldc_R4, 1f);
                        il.MarkLabel(doneLbl);
                    });
                    break;

                case QcOp.NotF:
                    StoreF(st.C, () => { EmitIsTrue(st.A); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); });
                    break;
                case QcOp.NotV:
                    StoreF(st.C, () =>
                    {
                        Label fLbl = il.DefineLabel(), doneLbl = il.DefineLabel();
                        LoadF(st.A); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un_S, fLbl);
                        LoadF(st.A + 1); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un_S, fLbl);
                        LoadF(st.A + 2); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un_S, fLbl);
                        il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Br_S, doneLbl);
                        il.MarkLabel(fLbl); il.Emit(OpCodes.Ldc_R4, 0f);
                        il.MarkLabel(doneLbl);
                    });
                    break;
                case QcOp.NotS:
                    StoreF(st.C, () => { il.Emit(OpCodes.Ldarg_0); LoadI(st.A); il.Emit(OpCodes.Call, M_NotS); });
                    break;
                case QcOp.NotFnc:
                case QcOp.NotEnt:
                    StoreF(st.C, () => { LoadI(st.A); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); });
                    break;

                case QcOp.EqV:
                    StoreF(st.C, () =>
                    {
                        Label fLbl = il.DefineLabel(), doneLbl = il.DefineLabel();
                        LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Bne_Un_S, fLbl);
                        LoadF(st.A + 1); LoadF(st.B + 1); il.Emit(OpCodes.Bne_Un_S, fLbl);
                        LoadF(st.A + 2); LoadF(st.B + 2); il.Emit(OpCodes.Bne_Un_S, fLbl);
                        il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Br_S, doneLbl);
                        il.MarkLabel(fLbl); il.Emit(OpCodes.Ldc_R4, 0f);
                        il.MarkLabel(doneLbl);
                    });
                    break;
                case QcOp.NeV:
                    StoreF(st.C, () =>
                    {
                        Label tLbl = il.DefineLabel(), doneLbl = il.DefineLabel();
                        LoadF(st.A); LoadF(st.B); il.Emit(OpCodes.Bne_Un_S, tLbl);
                        LoadF(st.A + 1); LoadF(st.B + 1); il.Emit(OpCodes.Bne_Un_S, tLbl);
                        LoadF(st.A + 2); LoadF(st.B + 2); il.Emit(OpCodes.Bne_Un_S, tLbl);
                        il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Br_S, doneLbl);
                        il.MarkLabel(tLbl); il.Emit(OpCodes.Ldc_R4, 1f);
                        il.MarkLabel(doneLbl);
                    });
                    break;
                case QcOp.EqS: StoreF(st.C, () => { il.Emit(OpCodes.Ldarg_0); LoadI(st.A); LoadI(st.B); il.Emit(OpCodes.Call, M_EqS); }); break;
                case QcOp.NeS: StoreF(st.C, () => { il.Emit(OpCodes.Ldarg_0); LoadI(st.A); LoadI(st.B); il.Emit(OpCodes.Call, M_NeS); }); break;
                case QcOp.EqE:
                case QcOp.EqFnc: StoreF(st.C, () => { LoadI(st.A); LoadI(st.B); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); }); break;
                case QcOp.NeE:
                case QcOp.NeFnc: StoreF(st.C, () => { LoadI(st.A); LoadI(st.B); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); EmitBoolToFloat(); }); break;

                case QcOp.StoreF:
                    if (priv && st.A >= lo && st.A < hi && floatLocal![st.A - lo]
                        && st.B >= lo && st.B < hi && floatLocal[st.B - lo])
                    {
                        il.Emit(OpCodes.Ldloc, privLocs![st.A - lo]);
                        il.Emit(OpCodes.Stloc, privLocs[st.B - lo]);
                    }
                    else
                    {
                        StoreI(st.B, () => LoadI(st.A));
                    }
                    break;
                case QcOp.StoreEnt:
                case QcOp.StoreFld:
                case QcOp.StoreFnc:
                case QcOp.StoreS:
                    StoreI(st.B, () => LoadI(st.A));
                    break;
                case QcOp.StoreV:
                {
                    LocalBuilder x = GetTmpI0(), y = GetTmpI1(), z = GetTmpI2();
                    LoadI(st.A); il.Emit(OpCodes.Stloc, x);
                    LoadI(st.A + 1); il.Emit(OpCodes.Stloc, y);
                    LoadI(st.A + 2); il.Emit(OpCodes.Stloc, z);
                    StoreI(st.B, () => il.Emit(OpCodes.Ldloc, x));
                    StoreI(st.B + 1, () => il.Emit(OpCodes.Ldloc, y));
                    StoreI(st.B + 2, () => il.Emit(OpCodes.Ldloc, z));
                    break;
                }

                case QcOp.StorepF:
                case QcOp.StorepEnt:
                case QcOp.StorepFld:
                case QcOp.StorepFnc:
                case QcOp.StorepS:
                    il.Emit(OpCodes.Ldarg_0);
                    LoadI(st.B);
                    if (st.C != 0) { LoadI(st.C); il.Emit(OpCodes.Add); }
                    LoadI(st.A);
                    il.Emit(OpCodes.Ldc_I4, pc);
                    il.Emit(OpCodes.Call, M_Storep1);
                    break;

                case QcOp.StorepV:
                    il.Emit(OpCodes.Ldarg_0);
                    LoadI(st.B);
                    if (st.C != 0) { LoadI(st.C); il.Emit(OpCodes.Add); }
                    LoadI(st.A);
                    LoadI(st.A + 1);
                    LoadI(st.A + 2);
                    il.Emit(OpCodes.Ldc_I4, pc);
                    il.Emit(OpCodes.Call, M_StorepV);
                    break;

                case QcOp.Address:
                    StoreI(st.C, () =>
                    {
                        if (isConstGlobal[st.B] && (uint)constValues[st.B] < (uint)entityFields)
                        {
                            if (!recordTouches)
                            {
                                LocalBuilder idx = GetTmpIdx();
                                EmitEntityCheckAndLogicalIndex(st.A, constValues[st.B], pc, idx);
                                il.Emit(OpCodes.Ldc_I4, vm.NumGlobals);
                                il.Emit(OpCodes.Ldloc, idx);
                                il.Emit(OpCodes.Add);
                            }
                            else
                            {
                                il.Emit(OpCodes.Ldarg_0);
                                LoadI(st.A);
                                il.Emit(OpCodes.Ldc_I4, constValues[st.B]);
                                il.Emit(OpCodes.Ldc_I4, pc);
                                il.Emit(OpCodes.Call, M_AddressConst);
                            }
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldarg_0);
                            LoadI(st.A);
                            LoadI(st.B);
                            il.Emit(OpCodes.Ldc_I4, pc);
                            il.Emit(OpCodes.Call, M_AddressDyn);
                        }
                    });
                    break;

                case QcOp.LoadF:
                    if (isConstGlobal[st.B] && (uint)constValues[st.B] < (uint)entityFields)
                    {
                        if (!recordTouches)
                        {
                            LocalBuilder idx = GetTmpIdx();
                            FieldInfo arrFld = EmitEntityCheckAndPhysIndex(st.A, constValues[st.B], pc, idx);
                            StoreF(st.C, () =>
                            {
                                il.Emit(OpCodes.Ldarg_0);
                                il.Emit(OpCodes.Ldfld, arrFld);
                                il.Emit(OpCodes.Ldloc, idx);
                                il.Emit(OpCodes.Ldelema, typeof(int));
                                il.Emit(OpCodes.Ldind_R4);
                            });
                        }
                        else
                        {
                            StoreF(st.C, () =>
                            {
                                il.Emit(OpCodes.Ldarg_0);
                                LoadI(st.A);
                                il.Emit(OpCodes.Ldc_I4, constValues[st.B]);
                                il.Emit(OpCodes.Ldc_I4, pc);
                                il.Emit(OpCodes.Call, M_LoadFConst);
                            });
                        }
                    }
                    else
                    {
                        StoreI(st.C, () =>
                        {
                            il.Emit(OpCodes.Ldarg_0);
                            LoadI(st.A);
                            LoadI(st.B);
                            il.Emit(OpCodes.Ldc_I4, pc);
                            il.Emit(OpCodes.Call, M_Load1Dyn);
                        });
                    }
                    break;

                case QcOp.LoadFld:
                case QcOp.LoadEnt:
                case QcOp.LoadFnc:
                case QcOp.LoadS:
                    if (isConstGlobal[st.B] && (uint)constValues[st.B] < (uint)entityFields)
                    {
                        if (!recordTouches)
                        {
                            LocalBuilder idx = GetTmpIdx();
                            FieldInfo arrFld = EmitEntityCheckAndPhysIndex(st.A, constValues[st.B], pc, idx);
                            StoreI(st.C, () =>
                            {
                                il.Emit(OpCodes.Ldarg_0);
                                il.Emit(OpCodes.Ldfld, arrFld);
                                il.Emit(OpCodes.Ldloc, idx);
                                il.Emit(OpCodes.Ldelem_I4);
                            });
                        }
                        else
                        {
                            StoreI(st.C, () =>
                            {
                                il.Emit(OpCodes.Ldarg_0);
                                LoadI(st.A);
                                il.Emit(OpCodes.Ldc_I4, constValues[st.B]);
                                il.Emit(OpCodes.Ldc_I4, pc);
                                il.Emit(OpCodes.Call, M_Load1Const);
                            });
                        }
                    }
                    else
                    {
                        StoreI(st.C, () =>
                        {
                            il.Emit(OpCodes.Ldarg_0);
                            LoadI(st.A);
                            LoadI(st.B);
                            il.Emit(OpCodes.Ldc_I4, pc);
                            il.Emit(OpCodes.Call, M_Load1Dyn);
                        });
                    }
                    break;

                case QcOp.LoadV:
                {
                    if (isConstGlobal[st.B] && (uint)constValues[st.B] <= (uint)(entityFields - 3) && !recordTouches && vm.IsContiguous3(constValues[st.B]))
                    {
                        LocalBuilder idx = GetTmpIdx();
                        LocalBuilder fArr = GetTmpFields();
                        FieldInfo arrFld = EmitEntityCheckAndPhysIndex(st.A, constValues[st.B], pc, idx);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, arrFld);
                        il.Emit(OpCodes.Stloc, fArr);
                        StoreI(st.C, () => { il.Emit(OpCodes.Ldloc, fArr); il.Emit(OpCodes.Ldloc, idx); il.Emit(OpCodes.Ldelem_I4); });
                        StoreI(st.C + 1, () => { il.Emit(OpCodes.Ldloc, fArr); il.Emit(OpCodes.Ldloc, idx); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldelem_I4); });
                        StoreI(st.C + 2, () => { il.Emit(OpCodes.Ldloc, fArr); il.Emit(OpCodes.Ldloc, idx); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ldelem_I4); });
                    }
                    else
                    {
                        LocalBuilder x = GetTmpI0(), y = GetTmpI1(), z = GetTmpI2();
                        il.Emit(OpCodes.Ldarg_0);
                        LoadI(st.A);
                        LoadI(st.B);
                        il.Emit(OpCodes.Ldloca, x);
                        il.Emit(OpCodes.Ldloca, y);
                        il.Emit(OpCodes.Ldloca, z);
                        il.Emit(OpCodes.Ldc_I4, pc);
                        il.Emit(OpCodes.Call, M_LoadVDyn);
                        StoreI(st.C, () => il.Emit(OpCodes.Ldloc, x));
                        StoreI(st.C + 1, () => il.Emit(OpCodes.Ldloc, y));
                        StoreI(st.C + 2, () => il.Emit(OpCodes.Ldloc, z));
                    }
                    break;
                }

                case QcOp.If:
                {
                    int target = pc + st.B;
                    EmitIsTrue(st.A);
                    if (target > pc)
                    {
                        il.Emit(OpCodes.Brtrue, labels[pcToIdx[target]]);
                    }
                    else
                    {
                        Label skip = il.DefineLabel();
                        il.Emit(OpCodes.Brfalse_S, skip);
                        EmitJumpTarget(pc, target);
                        il.MarkLabel(skip);
                    }
                    break;
                }
                case QcOp.IfNot:
                {
                    int target = pc + st.B;
                    EmitIsTrue(st.A);
                    if (target > pc)
                    {
                        il.Emit(OpCodes.Brfalse, labels[pcToIdx[target]]);
                    }
                    else
                    {
                        Label skip = il.DefineLabel();
                        il.Emit(OpCodes.Brtrue_S, skip);
                        EmitJumpTarget(pc, target);
                        il.MarkLabel(skip);
                    }
                    break;
                }
                case QcOp.Goto:
                    EmitJumpTarget(pc, pc + st.A);
                    continue;

                case >= QcOp.Call0 and <= QcOp.Call8:
                {
                    int argCount = st.Op - (int)QcOp.Call0;
                    if (isConstGlobal[st.A])
                    {
                        int targetFn = constValues[st.A];
                        if ((uint)(targetFn - 1) < (uint)(funcs.Length - 1))
                        {
                            QcFunction callee = funcs[targetFn];
                            if (callee.FirstStatement < 0)
                            {
                                QcBuiltin? reg = vm.GetRegisteredBuiltin(-callee.FirstStatement);
                                if (reg is not null && s_mathInlines.TryGetValue(reg.Method, out var inlineInfo)
                                    && inlineInfo.ExpectedArgs == argCount)
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, targetFn);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Call, inlineInfo.Target);
                                }
                                else if (reg is not null && reg.Method == M_CoreMakeVectors && argCount == 1
                                    && _ofsForward >= 0 && _ofsRight >= 0 && _ofsUp >= 0)
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, targetFn);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Ldc_I4, _ofsForward);
                                    il.Emit(OpCodes.Ldc_I4, _ofsRight);
                                    il.Emit(OpCodes.Ldc_I4, _ofsUp);
                                    il.Emit(OpCodes.Call, M_MakeVectors);
                                }
                                else if (reg is not null && reg.Method == M_CoreVecToAngles && (argCount == 1 || argCount == 2))
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, targetFn);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Call, argCount == 1 ? M_VecToAngles1 : M_VecToAngles2);
                                }
                                else if (reg is not null && vm.FastStats is not null
                                    && reg.Method.DeclaringType?.Name == "CsqcBuiltins"
                                    && ((reg.Method.Name == "GetStatF" && argCount == 1)
                                        || (reg.Method.Name == "GetStatI" && argCount is >= 1 and <= 3)))
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, targetFn);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Call, reg.Method.Name == "GetStatF"
                                        ? M_GetStatF
                                        : argCount == 1 ? M_GetStatI1 : argCount == 2 ? M_GetStatI2 : M_GetStatI3);
                                }
                                else if (reg is not null && argCount == 3 && (reg.Method == M_CoreMin || reg.Method == M_CoreMax))
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, targetFn);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Call, reg.Method == M_CoreMin ? M_Min3 : M_Max3);
                                }
                                else if (reg is not null && vm.FastStrings is not null
                                    && ((reg.Method == M_StrSubstring && argCount == 3)
                                        || (reg.Method == M_StrStof && argCount == 1)
                                        || (reg.Method == M_StrBufStrGet && argCount == 2)))
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, targetFn);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Call, reg.Method == M_StrSubstring
                                        ? M_Substring
                                        : reg.Method == M_StrStof ? M_Stof1 : M_BufStrGet);
                                }
                                else
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, targetFn);
                                    il.Emit(OpCodes.Ldc_I4, argCount);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Call, M_CallBuiltin);
                                }
                                break;
                            }
                            if (_dynMethods[targetFn] is { } calleeDm)
                            {
                                _directCalls++;
                                if (!_pureLeaf[targetFn])
                                {
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Ldc_I4, pc);
                                    il.Emit(OpCodes.Stfld, F_CurrentStatement);
                                }
                                il.Emit(OpCodes.Ldarg_0);
                                il.Emit(OpCodes.Call, calleeDm);
                                break;
                            }
                            // Lazy / large / recursive QC callee.
                            _lazyCalls++;
                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Ldc_I4, targetFn);
                            il.Emit(OpCodes.Ldc_I4, argCount);
                            il.Emit(OpCodes.Ldc_I4, pc);
                            il.Emit(OpCodes.Call, M_CallQc);
                            break;
                        }
                    }
                    il.Emit(OpCodes.Ldarg_0);
                    LoadI(st.A);
                    il.Emit(OpCodes.Ldc_I4, argCount);
                    il.Emit(OpCodes.Ldc_I4, pc);
                    il.Emit(OpCodes.Call, M_CallIndirect);
                    break;
                }

                case QcOp.Done:
                case QcOp.Return:
                {
                    LocalBuilder x = GetTmpI0(), y = GetTmpI1(), z = GetTmpI2();
                    LoadI(st.A); il.Emit(OpCodes.Stloc, x);
                    LoadI(st.A + 1); il.Emit(OpCodes.Stloc, y);
                    LoadI(st.A + 2); il.Emit(OpCodes.Stloc, z);
                    il.Emit(OpCodes.Ldloc, locG); il.Emit(OpCodes.Ldc_I4, ProgsFile.OfsReturn); il.Emit(OpCodes.Ldloc, x); il.Emit(OpCodes.Stelem_I4);
                    il.Emit(OpCodes.Ldloc, locG); il.Emit(OpCodes.Ldc_I4, ProgsFile.OfsReturn + 1); il.Emit(OpCodes.Ldloc, y); il.Emit(OpCodes.Stelem_I4);
                    il.Emit(OpCodes.Ldloc, locG); il.Emit(OpCodes.Ldc_I4, ProgsFile.OfsReturn + 2); il.Emit(OpCodes.Ldloc, z); il.Emit(OpCodes.Stelem_I4);
                    if (!pureLeaf)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, priv || fn.Locals == 0 ? M_Leave : M_LeaveWithLocals);
                    }
                    il.Emit(OpCodes.Ret);
                    continue;
                }

                case QcOp.State:
                    il.Emit(OpCodes.Ldarg_0);
                    LoadF(st.A);
                    LoadI(st.B);
                    il.Emit(OpCodes.Ldc_I4, pc);
                    il.Emit(OpCodes.Call, M_State);
                    break;

                default:
                    throw new QcRuntimeException($"{vm.Name}: bad opcode {st.Op}");
            }

            EnsureFallthrough(i);
        }

        void EnsureFallthrough(int idx)
        {
            int nextPc = pcs[idx] + 1;
            if (idx + 1 < pcs.Length && pcs[idx + 1] == nextPc) return;
            if (pcToIdx.TryGetValue(nextPc, out int targetIdx))
                il.Emit(OpCodes.Br, labels[targetIdx]);
        }
    }
}

internal static class QcCompiler
{
    private const int MaxReachableStatements = 16384;

    internal static QcCompiledProgram Prepare(QcVm vm)
    {
        ProgsFile progs = vm.Progs;
        QcStatement[] sts = progs.Statements;
        QcFunction[] funcs = progs.Functions;
        int numGlobals = vm.NumGlobals;
        int entityFields = vm.EntityFields;
        int[] liveGlobals = vm.JitGlobals;

        bool[] writtenByCode = new bool[numGlobals + 4];
        bool[] usedOutsideOwnLocals = new bool[numGlobals + 4];
        bool[] namedGlobal = new bool[numGlobals + 4];
        bool[] constFuncGlobal = new bool[numGlobals + 4];
        bool[] constFieldGlobal = new bool[numGlobals + 4];
        int[] stmtCounts = new int[funcs.Length];

        for (int i = 0; i < Math.Min(ProgsFile.ReservedOfs, numGlobals); i++)
            namedGlobal[i] = true;

        foreach (QcDef def in progs.GlobalDefs)
        {
            if (def.Name.Length == 0 || def.Name == "IMMEDIATE") continue;
            if ((uint)def.Offset >= (uint)numGlobals) continue;
            namedGlobal[def.Offset] = true;
            if (def.Type == QcType.Vector)
            {
                if (def.Offset + 1 < numGlobals) namedGlobal[def.Offset + 1] = true;
                if (def.Offset + 2 < numGlobals) namedGlobal[def.Offset + 2] = true;
            }
            else if (def.Type == QcType.Function)
            {
                int val = liveGlobals[def.Offset];
                if (val > 0 && val < funcs.Length && funcs[val].Name == def.Name)
                    constFuncGlobal[def.Offset] = true;
            }
            else if (def.Type == QcType.Field)
            {
                int val = liveGlobals[def.Offset];
                if ((uint)val < (uint)entityFields && vm.FindField(def.Name) is { } fdef && fdef.Offset == val)
                    constFieldGlobal[def.Offset] = true;
            }
        }

        // 1. Mark all globals written by any statement.
        for (int pc = 0; pc < sts.Length; pc++)
            MarkWrite(sts[pc], writtenByCode);

        // 2. Any slot inside any function's local/parameter window is written by EnterFunction
        //    and must never be treated as a compile-time constant global.
        for (int f = 1; f < funcs.Length; f++)
        {
            QcFunction fn = funcs[f];
            if (fn.FirstStatement <= 0 || fn.Locals <= 0) continue;
            int lo = fn.ParmStart, hi = Math.Min(lo + fn.Locals, numGlobals);
            for (int k = lo; k < hi; k++) writtenByCode[k] = true;
        }

        // 3. Single O(N) BFS across functions to mark outside-local accesses and record statement counts.
        int[] visitedStamp = new int[sts.Length];
        int[] bfsQueue = new int[Math.Min(sts.Length, MaxReachableStatements + 16)];
        int stamp = 0;
        for (int f = 1; f < funcs.Length; f++)
        {
            QcFunction fn = funcs[f];
            if (fn.FirstStatement <= 0) continue;
            stamp++;
            int head = 0, tail = 0;
            visitedStamp[fn.FirstStatement] = stamp;
            bfsQueue[tail++] = fn.FirstStatement;
            bool overflow = false;
            int lo = fn.ParmStart, hi = lo + fn.Locals;
            while (head < tail)
            {
                int pc = bfsQueue[head++];
                QcStatement st = sts[pc];
                MarkOutside(st, lo, hi, usedOutsideOwnLocals);
                switch ((QcOp)st.Op)
                {
                    case QcOp.Done:
                    case QcOp.Return:
                        break;
                    case QcOp.Goto:
                        Enqueue(pc + st.A);
                        break;
                    case QcOp.If:
                    case QcOp.IfNot:
                        Enqueue(pc + st.B);
                        Enqueue(pc + 1);
                        break;
                    default:
                        Enqueue(pc + 1);
                        break;
                }
                if (overflow) break;

                void Enqueue(int target)
                {
                    if ((uint)target >= (uint)sts.Length) { overflow = true; return; }
                    if (visitedStamp[target] == stamp) return;
                    if (tail >= MaxReachableStatements) { overflow = true; return; }
                    visitedStamp[target] = stamp;
                    bfsQueue[tail++] = target;
                }
            }
            if (overflow || tail == 0)
            {
                int end = Math.Min(lo + fn.Locals, numGlobals);
                for (int k = lo; k < end; k++) usedOutsideOwnLocals[k] = true;
            }
            else
            {
                stmtCounts[f] = tail;
            }
        }

        bool[] isConstGlobal = new bool[numGlobals + 4];
        int[] constValues = new int[numGlobals + 4];
        for (int g = ProgsFile.ReservedOfs; g < numGlobals; g++)
        {
            if (writtenByCode[g]) continue;
            if (!namedGlobal[g] || constFuncGlobal[g] || constFieldGlobal[g])
            {
                isConstGlobal[g] = true;
                constValues[g] = liveGlobals[g];
            }
        }

        return new QcCompiledProgram(
            progs, constValues, isConstGlobal, usedOutsideOwnLocals, namedGlobal,
            stmtCounts, entityFields, vm.RecordTouches && !vm.UseHotSlab, vm.RefRoles, vm.MirrorOf);
    }

    // ---- Static analysis helpers -------------------------------------------------------------------

    private static void MarkWrite(in QcStatement st, bool[] written)
    {
        switch ((QcOp)st.Op)
        {
            case QcOp.StoreF:
            case QcOp.StoreEnt:
            case QcOp.StoreFld:
            case QcOp.StoreFnc:
            case QcOp.StoreS:
                written[st.B] = true;
                break;
            case QcOp.StoreV:
                written[st.B] = written[st.B + 1] = written[st.B + 2] = true;
                break;
            case QcOp.AddV:
            case QcOp.SubV:
            case QcOp.MulFV:
            case QcOp.MulVF:
            case QcOp.LoadV:
                written[st.C] = written[st.C + 1] = written[st.C + 2] = true;
                break;
            case QcOp.AddF:
            case QcOp.SubF:
            case QcOp.MulF:
            case QcOp.DivF:
            case QcOp.MulV:
            case QcOp.BitAndF:
            case QcOp.BitOrF:
            case QcOp.GeF:
            case QcOp.LeF:
            case QcOp.GtF:
            case QcOp.LtF:
            case QcOp.AndF:
            case QcOp.OrF:
            case QcOp.NotF:
            case QcOp.NotV:
            case QcOp.NotS:
            case QcOp.NotFnc:
            case QcOp.NotEnt:
            case QcOp.EqF:
            case QcOp.NeF:
            case QcOp.EqV:
            case QcOp.NeV:
            case QcOp.EqS:
            case QcOp.NeS:
            case QcOp.EqE:
            case QcOp.EqFnc:
            case QcOp.NeE:
            case QcOp.NeFnc:
            case QcOp.Address:
            case QcOp.LoadF:
            case QcOp.LoadFld:
            case QcOp.LoadEnt:
            case QcOp.LoadFnc:
            case QcOp.LoadS:
                written[st.C] = true;
                break;
        }
    }

    private static void MarkOutside(in QcStatement st, int lo, int hi, bool[] outside)
    {
        void Check(int s, int n)
        {
            for (int k = 0; k < n; k++)
            {
                int cell = s + k;
                if (cell < lo || cell >= hi) outside[cell] = true;
            }
        }
        switch ((QcOp)st.Op)
        {
            case QcOp.Done:
            case QcOp.Return:
                // When returning a scalar local near the top of [lo..hi), OP_RETURN copies 3 cells
                // unconditionally, so st.A+1/st.A+2 may extend 1-2 slots past hi into the shared
                // local pool. Those trailing padding cells are never a real global escape.
                if (st.A >= lo && st.A < hi)
                    Check(st.A, Math.Min(3, hi - st.A));
                else
                    Check(st.A, 3);
                break;
            case QcOp.Goto:
                break;
            case QcOp.If:
            case QcOp.IfNot:
            case >= QcOp.Call0 and <= QcOp.Call8:
                Check(st.A, 1);
                break;
            case QcOp.State:
                Check(st.A, 1); Check(st.B, 1);
                break;
            case QcOp.AddV:
            case QcOp.SubV:
                Check(st.A, 3); Check(st.B, 3); Check(st.C, 3);
                break;
            case QcOp.MulV:
            case QcOp.EqV:
            case QcOp.NeV:
                Check(st.A, 3); Check(st.B, 3); Check(st.C, 1);
                break;
            case QcOp.MulFV:
                Check(st.A, 1); Check(st.B, 3); Check(st.C, 3);
                break;
            case QcOp.MulVF:
                Check(st.A, 3); Check(st.B, 1); Check(st.C, 3);
                break;
            case QcOp.NotV:
                Check(st.A, 3); Check(st.C, 1);
                break;
            case QcOp.NotF:
            case QcOp.NotS:
            case QcOp.NotEnt:
            case QcOp.NotFnc:
                Check(st.A, 1); Check(st.C, 1);
                break;
            case QcOp.StoreV:
                Check(st.A, 3); Check(st.B, 3);
                break;
            case QcOp.StoreF:
            case QcOp.StoreEnt:
            case QcOp.StoreFld:
            case QcOp.StoreFnc:
            case QcOp.StoreS:
                Check(st.A, 1); Check(st.B, 1);
                break;
            case QcOp.StorepV:
                Check(st.A, 3); Check(st.B, 1); if (st.C != 0) Check(st.C, 1);
                break;
            case QcOp.StorepF:
            case QcOp.StorepEnt:
            case QcOp.StorepFld:
            case QcOp.StorepFnc:
            case QcOp.StorepS:
                Check(st.A, 1); Check(st.B, 1); if (st.C != 0) Check(st.C, 1);
                break;
            case QcOp.LoadV:
                Check(st.A, 1); Check(st.B, 1); Check(st.C, 3);
                break;
            default:
                Check(st.A, 1); Check(st.B, 1); Check(st.C, 1);
                break;
        }
    }

    internal static bool HasUninitLocalRead(QcFunction fn, int[] pcs, QcStatement[] sts)
    {
        int lo = fn.ParmStart, count = fn.Locals, hi = lo + count;
        int parmCells = 0;
        for (int p = 0; p < fn.NumParms && p < ProgsFile.MaxParms && p < fn.ParmSize.Length; p++)
            parmCells += fn.ParmSize[p] & 3;
        if (parmCells >= count) return false;

        int n = pcs.Length;
        Dictionary<int, int> pcToIdx = new(n);
        for (int i = 0; i < n; i++) pcToIdx[pcs[i]] = i;

        ulong[] inLo = new ulong[n], inHi = new ulong[n];
        ulong[] outLo = new ulong[n], outHi = new ulong[n];
        bool[] seen = new bool[n];

        ulong initLo = 0, initHi = 0;
        for (int b = 0; b < parmCells; b++)
        {
            if (b < 64) initLo |= 1UL << b;
            else initHi |= 1UL << (b - 64);
        }

        ulong[] rdLo = new ulong[n], rdHi = new ulong[n];
        ulong[] wrLo = new ulong[n], wrHi = new ulong[n];
        for (int i = 0; i < n; i++)
            ComputeLocalReadWrite(sts[pcs[i]], lo, hi, out rdLo[i], out rdHi[i], out wrLo[i], out wrHi[i]);

        int entryIdx = pcToIdx[fn.FirstStatement];
        inLo[entryIdx] = initLo;
        inHi[entryIdx] = initHi;
        seen[entryIdx] = true;

        bool changed = true;
        int iter = 0;
        while (changed && ++iter < 64)
        {
            changed = false;
            for (int i = 0; i < n; i++)
            {
                if (!seen[i]) continue;
                ulong oLo = inLo[i] | wrLo[i];
                ulong oHi = inHi[i] | wrHi[i];
                outLo[i] = oLo;
                outHi[i] = oHi;
                int pc = pcs[i];
                QcStatement st = sts[pc];
                QcOp op = (QcOp)st.Op;
                if (op == QcOp.Goto) Propagate(pcToIdx[pc + st.A], oLo, oHi);
                else if (op == QcOp.If || op == QcOp.IfNot)
                {
                    Propagate(pcToIdx[pc + st.B], oLo, oHi);
                    Propagate(pcToIdx[pc + 1], oLo, oHi);
                }
                else if (op != QcOp.Done && op != QcOp.Return)
                {
                    Propagate(pcToIdx[pc + 1], oLo, oHi);
                }
            }
        }

        void Propagate(int succ, ulong oLo, ulong oHi)
        {
            if (!seen[succ])
            {
                seen[succ] = true;
                inLo[succ] = oLo;
                inHi[succ] = oHi;
                changed = true;
            }
            else
            {
                ulong nLo = inLo[succ] & oLo;
                ulong nHi = inHi[succ] & oHi;
                if (nLo != inLo[succ] || nHi != inHi[succ])
                {
                    inLo[succ] = nLo;
                    inHi[succ] = nHi;
                    changed = true;
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            if (!seen[i]) continue;
            if (((rdLo[i] & ~inLo[i]) | (rdHi[i] & ~inHi[i])) != 0)
                return true;
        }
        return false;
    }

    private static void ComputeLocalReadWrite(in QcStatement st, int lo, int hi,
        out ulong rLo, out ulong rHi, out ulong wLo, out ulong wHi)
    {
        ulong rl = 0, rh = 0, wl = 0, wh = 0;
        void R(int s, int n)
        {
            for (int k = 0; k < n; k++)
            {
                int idx = s + k - lo;
                if ((uint)idx < (uint)(hi - lo))
                {
                    if (idx < 64) rl |= 1UL << idx; else rh |= 1UL << (idx - 64);
                }
            }
        }
        void W(int s, int n)
        {
            for (int k = 0; k < n; k++)
            {
                int idx = s + k - lo;
                if ((uint)idx < (uint)(hi - lo))
                {
                    if (idx < 64) wl |= 1UL << idx; else wh |= 1UL << (idx - 64);
                }
            }
        }

        switch ((QcOp)st.Op)
        {
            case QcOp.Done:
            case QcOp.Return:
                // Only check st.A itself for uninit local reads if st.A+1/+2 aren't written; wait: if a
                // function returns a scalar local at st.A (not a vector), st.A+1/+2 may be uninitialized
                // locals that aren't part of the return value! Checking st.A for 1 cell avoids false
                // positives on every scalar-returning function, while vector locals have all 3 written.
                R(st.A, 1);
                break;
            case QcOp.Goto: break;
            case QcOp.If:
            case QcOp.IfNot:
            case >= QcOp.Call0 and <= QcOp.Call8: R(st.A, 1); break;
            case QcOp.State: R(st.A, 1); R(st.B, 1); break;
            case QcOp.AddV:
            case QcOp.SubV: R(st.A, 3); R(st.B, 3); W(st.C, 3); break;
            case QcOp.MulV:
            case QcOp.EqV:
            case QcOp.NeV: R(st.A, 3); R(st.B, 3); W(st.C, 1); break;
            case QcOp.MulFV: R(st.A, 1); R(st.B, 3); W(st.C, 3); break;
            case QcOp.MulVF: R(st.A, 3); R(st.B, 1); W(st.C, 3); break;
            case QcOp.NotV: R(st.A, 3); W(st.C, 1); break;
            case QcOp.NotF:
            case QcOp.NotS:
            case QcOp.NotEnt:
            case QcOp.NotFnc: R(st.A, 1); W(st.C, 1); break;
            case QcOp.StoreV: R(st.A, 3); W(st.B, 3); break;
            case QcOp.StoreF:
            case QcOp.StoreEnt:
            case QcOp.StoreFld:
            case QcOp.StoreFnc:
            case QcOp.StoreS: R(st.A, 1); W(st.B, 1); break;
            case QcOp.StorepV: R(st.A, 3); R(st.B, 1); if (st.C != 0) R(st.C, 1); break;
            case QcOp.StorepF:
            case QcOp.StorepEnt:
            case QcOp.StorepFld:
            case QcOp.StorepFnc:
            case QcOp.StorepS: R(st.A, 1); R(st.B, 1); if (st.C != 0) R(st.C, 1); break;
            case QcOp.LoadV: R(st.A, 1); R(st.B, 1); W(st.C, 3); break;
            default: R(st.A, 1); R(st.B, 1); W(st.C, 1); break;
        }
        rLo = rl; rHi = rh; wLo = wl; wHi = wh;
    }

    internal static void ClassifyLocalUses(in QcStatement st, int lo, int hi, bool[] hasFloat, bool[] nonFloat, int[] readCounts)
    {
        void Flt(int s, int n, bool isRead)
        {
            for (int k = 0; k < n; k++)
            {
                int idx = s + k - lo;
                if ((uint)idx < (uint)(hi - lo))
                {
                    hasFloat[idx] = true;
                    if (isRead) readCounts[idx]++;
                }
            }
        }
        void IntUse(int s, int n, bool isRead)
        {
            for (int k = 0; k < n; k++)
            {
                int idx = s + k - lo;
                if ((uint)idx < (uint)(hi - lo))
                {
                    nonFloat[idx] = true;
                    if (isRead) readCounts[idx]++;
                }
            }
        }
        void AnyRead(int s, int n)
        {
            for (int k = 0; k < n; k++)
            {
                int idx = s + k - lo;
                if ((uint)idx < (uint)(hi - lo)) readCounts[idx]++;
            }
        }

        switch ((QcOp)st.Op)
        {
            case QcOp.Done:
            case QcOp.Return: AnyRead(st.A, 3); break;
            case QcOp.Goto: break;
            case QcOp.If:
            case QcOp.IfNot: AnyRead(st.A, 1); break;
            case >= QcOp.Call0 and <= QcOp.Call8: IntUse(st.A, 1, true); break;
            case QcOp.State: Flt(st.A, 1, true); IntUse(st.B, 1, true); break;
            case QcOp.AddF:
            case QcOp.SubF:
            case QcOp.MulF:
            case QcOp.DivF:
            case QcOp.BitAndF:
            case QcOp.BitOrF:
            case QcOp.EqF:
            case QcOp.NeF:
            case QcOp.LtF:
            case QcOp.LeF:
            case QcOp.GtF:
            case QcOp.GeF:
                Flt(st.A, 1, true); Flt(st.B, 1, true); Flt(st.C, 1, false); break;
            case QcOp.AddV:
            case QcOp.SubV:
                Flt(st.A, 3, true); Flt(st.B, 3, true); Flt(st.C, 3, false); break;
            case QcOp.MulV:
            case QcOp.EqV:
            case QcOp.NeV:
                Flt(st.A, 3, true); Flt(st.B, 3, true); Flt(st.C, 1, false); break;
            case QcOp.MulFV:
                Flt(st.A, 1, true); Flt(st.B, 3, true); Flt(st.C, 3, false); break;
            case QcOp.MulVF:
                Flt(st.A, 3, true); Flt(st.B, 1, true); Flt(st.C, 3, false); break;
            case QcOp.AndF:
            case QcOp.OrF:
                AnyRead(st.A, 1); AnyRead(st.B, 1); Flt(st.C, 1, false); break;
            case QcOp.NotF:
                AnyRead(st.A, 1); Flt(st.C, 1, false); break;
            case QcOp.NotV:
                Flt(st.A, 3, true); Flt(st.C, 1, false); break;
            case QcOp.NotS:
            case QcOp.NotEnt:
            case QcOp.NotFnc:
                IntUse(st.A, 1, true); Flt(st.C, 1, false); break;
            case QcOp.EqS:
            case QcOp.NeS:
            case QcOp.EqE:
            case QcOp.NeE:
            case QcOp.EqFnc:
            case QcOp.NeFnc:
                IntUse(st.A, 1, true); IntUse(st.B, 1, true); Flt(st.C, 1, false); break;
            case QcOp.StoreF:
                Flt(st.A, 1, true); Flt(st.B, 1, false); break;
            case QcOp.StoreV:
                AnyRead(st.A, 3); break;
            case QcOp.StoreEnt:
            case QcOp.StoreFld:
            case QcOp.StoreFnc:
            case QcOp.StoreS:
                IntUse(st.A, 1, true); IntUse(st.B, 1, false); break;
            case QcOp.Address:
                IntUse(st.A, 1, true); IntUse(st.B, 1, true); IntUse(st.C, 1, false); break;
            case QcOp.LoadF:
                IntUse(st.A, 1, true); IntUse(st.B, 1, true); Flt(st.C, 1, false); break;
            case QcOp.LoadV:
                IntUse(st.A, 1, true); IntUse(st.B, 1, true); Flt(st.C, 3, false); break;
            case QcOp.LoadEnt:
            case QcOp.LoadFld:
            case QcOp.LoadFnc:
            case QcOp.LoadS:
                IntUse(st.A, 1, true); IntUse(st.B, 1, true); IntUse(st.C, 1, false); break;
            case QcOp.StorepF:
                Flt(st.A, 1, true); IntUse(st.B, 1, true); if (st.C != 0) IntUse(st.C, 1, true); break;
            case QcOp.StorepV:
                AnyRead(st.A, 3); IntUse(st.B, 1, true); if (st.C != 0) IntUse(st.C, 1, true); break;
            case QcOp.StorepEnt:
            case QcOp.StorepFld:
            case QcOp.StorepFnc:
            case QcOp.StorepS:
                IntUse(st.A, 1, true); IntUse(st.B, 1, true); if (st.C != 0) IntUse(st.C, 1, true); break;
        }
    }
}
