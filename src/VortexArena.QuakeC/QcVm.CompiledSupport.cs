// Runtime helpers invoked by IL emitted by QcCompiler. Kept in a dedicated partial file so the
// compiler's dynamic assembly can reach VM arrays and fast-path operations with full RyuJIT inlining
// and zero reflection overhead at runtime.
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VortexArena.QuakeC;

public sealed partial class QcVm
{
    private QcCompiledProgram? _compiled;
    private ProgramCache? _programCache;
    private bool[] _stackPushedLocals = new bool[MaxStackDepth];

    /// <summary>When true (default, unless <c>VORTEX_QC_INTERP=1</c> or <c>QC_OPSTATS</c>), the VM
    /// compiles the loaded program to CLR IL on first execution for direct native-speed calls.</summary>
    public bool EnableCompiler { get; set; } = DefaultCompilerEnabled;

    /// <summary>Keep using already-compiled functions but interpret cold paths during short offscreen draws.</summary>
    public bool DeferCompilation { get; set; }

    private static readonly bool DefaultCompilerEnabled =
        !string.Equals(Environment.GetEnvironmentVariable("VORTEX_QC_INTERP"), "1", StringComparison.Ordinal);

    /// <summary>
    /// For sequential reloads (a demo seek): retain one validated program and its native code, never
    /// the VM or its host. Not thread-safe. As with a direct load, treat the program tables as read-only.
    /// </summary>
    public sealed class ProgramCache
    {
        private byte[]? _source;
        private ProgsFile? _program;
        internal QcCompiledProgram? Compiled;

        public QcVm CreateVm(ReadOnlySpan<byte> data, string name, int edictLimit)
        {
            // A server-supplied size and CRC are not an identity. Compare all bytes, even when the
            // caller reused its download buffer, and validate every different program before use.
            if (_program is null || !data.SequenceEqual(_source))
            {
                _program = ProgsFile.Load(data);
                _source = data.ToArray();
                Compiled = null;
            }
            return new QcVm(_program, name) { EdictLimit = edictLimit, _programCache = this };
        }
    }

    internal int BuiltinSlots => _builtins.Length;

    private void InvalidateCompiled() => _compiled = null;

    private QcCompiledProgram? EnsureCompiled()
    {
#if QC_OPSTATS
        return null;
#else
        if (!EnableCompiler) return null;
        if (_compiled is not null) return _compiled;
        _compiled = QcCompiler.Prepare(this);
        if (_programCache is { } cache)
        {
            _compiled.ReuseCode(this, cache.Compiled);
            cache.Compiled = _compiled;
        }
        return _compiled;
#endif
    }

    // ---- IL-facing runtime surface (inlined by RyuJIT) ---------------------------------------------

    [EditorBrowsable(EditorBrowsableState.Never)]
    public int[] JitGlobals
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _globals;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public int[] JitFields
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _fields;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public int JitMaxEdicts
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _maxEdicts;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public int JitEntityFields
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _entityFields;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float JitGetGlobalF(int[] globals, int offset) =>
        Unsafe.As<int, float>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(globals), offset));

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void JitSetGlobalF(int[] globals, int offset, float value) =>
        Unsafe.As<int, float>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(globals), offset)) = value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int JitGetGlobalI(int[] globals, int offset) =>
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(globals), offset);

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void JitSetGlobalI(int[] globals, int offset, int value) =>
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(globals), offset) = value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitSetStatement(int pc) => _currentStatement = pc;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitEnter(int function)
    {
        int d = _depth;
        if (d >= MaxStackDepth - 1) ThrowStackOverflow();
        _stackStatement[d] = _currentStatement;
        _stackFunction[d] = _currentFunction;
        _stackPushedLocals[d] = false;
        _depth = d + 1;
        _currentFunction = function;
        if (!_useHotSlab && _functionsEntered is { } entered) entered[function >> 6] |= 1UL << function;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitLeave()
    {
        int d = _depth - 1;
        _depth = d;
        _currentFunction = _stackFunction[d];
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitEnterWithLocals(int function)
    {
        EnterFunction(function);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitLeaveWithLocals()
    {
        LeaveFunction();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowStackOverflow() => throw new QcRuntimeException($"{Name}: stack overflow");

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitCheckJump(int pc)
    {
        if (++_jumpCount >= RunawayJumpLimit) Runaway(pc);
    }

    // ---- field access ------------------------------------------------------------------------------

    internal bool UseHotSlab => _useHotSlab;
    internal int ColdStride => _coldStride;

    internal bool TryGetHotOffset(int logicalField, out int hotOffset)
    {
        if (_useHotSlab && (uint)logicalField < (uint)_fieldPhys.Length)
        {
            int p = _fieldPhys[logicalField];
            if (p >= 0) { hotOffset = p; return true; }
        }
        hotOffset = 0;
        return false;
    }

    internal int GetColdOffset(int logicalField) =>
        _useHotSlab ? ~_fieldPhys[logicalField] : logicalField;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int JitLoad1Const(int edict, int fieldOffset, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        if (!_useHotSlab && _fieldLines is { } lines)
        {
            int raw = edict * _entityFields + fieldOffset;
            lines[raw >> 10] |= 1UL << (raw >> 4);
        }
        return FieldCellRefUnchecked(edict, fieldOffset);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float JitLoadFConst(int edict, int fieldOffset, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        if (!_useHotSlab && _fieldLines is { } lines)
        {
            int raw = edict * _entityFields + fieldOffset;
            lines[raw >> 10] |= 1UL << (raw >> 4);
        }
        return Unsafe.As<int, float>(ref FieldCellRefUnchecked(edict, fieldOffset));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int JitFieldIndexConst(int edict, int fieldOffset, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        int idx = edict * _entityFields + fieldOffset;
        if (!_useHotSlab && _fieldLines is { } lines) lines[idx >> 10] |= 1UL << (idx >> 4);
        return idx;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int JitFieldIndexDyn(int edict, int fieldOffset, int cells, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        if ((uint)fieldOffset > (uint)(_entityFields - cells)) ThrowBadField(fieldOffset, pc);
        int idx = edict * _entityFields + fieldOffset;
        if (!_useHotSlab && _fieldLines is { } lines) lines[idx >> 10] |= 1UL << (idx >> 4);
        return idx;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int JitLoad1Dyn(int edict, int fieldOffset, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        if ((uint)fieldOffset >= (uint)_entityFields) ThrowBadField(fieldOffset, pc);
        return FieldCellRefUnchecked(edict, fieldOffset);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitLoadVDyn(int edict, int fieldOffset, out int x, out int y, out int z, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        if ((uint)fieldOffset > (uint)(_entityFields - 3)) ThrowBadField(fieldOffset, pc);
        if (IsContiguous3(fieldOffset))
        {
            ref int src = ref FieldCellRefUnchecked(edict, fieldOffset);
            x = src;
            y = Unsafe.Add(ref src, 1);
            z = Unsafe.Add(ref src, 2);
            return;
        }
        x = FieldCellRefUnchecked(edict, fieldOffset);
        y = FieldCellRefUnchecked(edict, fieldOffset + 1);
        z = FieldCellRefUnchecked(edict, fieldOffset + 2);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int JitAddressConst(int edict, int fieldOffset, int pc)
    {
        return _numGlobals + JitFieldIndexConst(edict, fieldOffset, pc);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int JitAddressDyn(int edict, int fieldOffset, int pc)
    {
        return _numGlobals + JitFieldIndexDyn(edict, fieldOffset, 1, pc);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStore1ConstPlain(int edict, int fieldOffset, int value, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        if (!_useHotSlab && _fieldLines is { } lines)
        {
            int raw = edict * _entityFields + fieldOffset;
            lines[raw >> 10] |= 1UL << (raw >> 4);
        }
        FieldCellRefUnchecked(edict, fieldOffset) = value;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStore1ConstWatched(int edict, int fieldOffset, int value, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        FieldCellRefUnchecked(edict, fieldOffset) = value;
        if (value != 0) _watchedEdicts[edict >> 6] |= 1UL << edict;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStore1ConstMirrored(int edict, int fieldOffset, int value, int mirrorIdx, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        FieldCellRefUnchecked(edict, fieldOffset) = value;
        _mirrors[mirrorIdx][edict] = value;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStore1ConstRole(int edict, int fieldOffset, int value, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        FieldCellRefUnchecked(edict, fieldOffset) = value;
        if (_refRoles is { } roles)
        {
            int role = roles[fieldOffset];
            if (role != 0) ApplyRole(edict, fieldOffset, role, value);
        }
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStoreVConstPlain(int edict, int fieldOffset, int x, int y, int z, int pc)
    {
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        ref int f = ref FieldCellRefUnchecked(edict, fieldOffset);
        f = x;
        Unsafe.Add(ref f, 1) = y;
        Unsafe.Add(ref f, 2) = z;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStorep1(int address, int value, int pc)
    {
        _currentStatement = pc;
        Pointer(address, 1) = value;
        if (_refRoles is { } roles) NotePointerRoleWrite(roles, address - _numGlobals, value);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStorepV(int address, int x, int y, int z, int pc)
    {
        _currentStatement = pc;
        WritePointerVector(address, x, y, z);
        if (_refRoles is { } roles) NotePointerRoleWriteVector(roles, address - _numGlobals, x, y, z);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowBadEdict(int edict, int pc)
    {
        _currentStatement = pc;
        throw new QcRuntimeException($"entity {edict} is out of range");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowBadField(int fieldOffset, int pc)
    {
        _currentStatement = pc;
        throw new QcRuntimeException($"field offset {fieldOffset} is out of range");
    }

    // ---- calls, strings, state ---------------------------------------------------------------------

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitCallBuiltin(int functionIndex, int argCount, int pc)
    {
        _currentStatement = pc;
        ArgCount = argCount;
        CallBuiltin(functionIndex);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitCallQc(int function, int argCount, int pc)
    {
        _currentStatement = pc;
        ArgCount = argCount;
        if (_compiled is { } compiled && compiled.TryGetOrCompile(this, function, out Action<QcVm>? entry))
        {
            entry(this);
            return;
        }
        int savedDepth = _depth;
        Run(EnterFunction(function), savedDepth);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitCallIndirect(int function, int argCount, int pc)
    {
        _currentStatement = pc;
        FunctionInfo[] functions = _functionInfo;
        if ((uint)(function - 1) >= (uint)(functions.Length - 1))
            ThrowBadCall(function);
        ArgCount = argCount;
        if (functions[function].FirstStatement < 0)
        {
            CallBuiltin(function);
            return;
        }
        if (_compiled is { } compiled && compiled.TryGetOrCompile(this, function, out Action<QcVm>? entry))
        {
            entry(this);
            return;
        }
        int savedDepth = _depth;
        Run(EnterFunction(function), savedDepth);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void JitCallInterpreted(int function, int argCount, int pc)
    {
        _currentStatement = pc;
        ArgCount = argCount;
        int savedDepth = _depth;
        Run(EnterFunction(function), savedDepth);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowBadCall(int function) =>
        throw new QcRuntimeException(function == 0 ? $"{Name}: NULL function" : $"{Name}: attempted CALL outside the program");

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float JitEqS(int a, int b) => StringsEqual(a, b) ? 1f : 0f;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float JitNeS(int a, int b) => StringsEqual(a, b) ? 0f : 1f;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float JitNotS(int a) => a == 0 || GetString(a).Length == 0 ? 1f : 0f;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitState(float frame, int think, int pc)
    {
        _currentStatement = pc;
        State(frame, think);
    }

    // ---- fast inline math builtins (invoked only when matched by registered delegate MethodInfo) ----

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathBound(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 3, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float min = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float num = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3));
        float max = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 6));
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = num >= min ? (num < max ? num : max) : min;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathFloor(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            (float)Math.Floor(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathCeil(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            (float)Math.Ceiling(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathRint(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float f = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            f > 0 ? (float)Math.Floor(f + 0.5) : (float)Math.Ceiling(f - 0.5);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathFAbs(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            Math.Abs(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathSin(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            (float)Math.Sin(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathCos(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            (float)Math.Cos(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathSqrt(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            (float)Math.Sqrt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathPow(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) =
            (float)Math.Pow(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)),
                            Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathMin2(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float a = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float b = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3));
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = a < b ? a : b;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathMax2(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float a = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float b = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3));
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = a > b ? a : b;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathVLen(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float x = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float y = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 1));
        float z = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 2));
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = (float)Math.Sqrt((double)(x * x + y * y + z * z));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathNormalize(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float x = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float y = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 1));
        float z = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 2));
        double f = x * x + y * y + z * z;
        if (f != 0)
        {
            f = 1.0 / Math.Sqrt(f);
            Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = (float)(x * f);
            Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn + 1)) = (float)(y * f);
            Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn + 2)) = (float)(z * f);
        }
        else
        {
            Unsafe.Add(ref g, ProgsFile.OfsReturn) = 0;
            Unsafe.Add(ref g, ProgsFile.OfsReturn + 1) = 0;
            Unsafe.Add(ref g, ProgsFile.OfsReturn + 2) = 0;
        }
    }

    public int[]? FastStats { get; set; }
    internal QcStringBuiltins? FastStrings { get; set; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitFToE(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int edict = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
        Unsafe.Add(ref g, ProgsFile.OfsReturn) = (uint)edict < (uint)_maxEdicts && !IsFree(edict) ? edict : 0;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitEToF(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int edict = Unsafe.Add(ref g, ProgsFile.OfsParm0);
        if ((uint)edict >= (uint)_maxEdicts) ThrowBadEdict(edict, pc);
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = edict;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathMakeVectors(int functionIndex, int pc, int ofsForward, int ofsRight, int ofsUp)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float ax = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float ay = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 1));
        float az = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 2));
        QcCoreBuiltins.AngleVectors(new QcVector(ax, ay, az), out QcVector fwd, out QcVector right, out QcVector up);
        Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ofsForward)) = fwd;
        Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ofsRight)) = right;
        Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ofsUp)) = up;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathVecToAngles1(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        QcVector fwd = Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = QcCoreBuiltins.AnglesFromVectors(fwd, null);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathVecToAngles2(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        QcVector fwd = Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        QcVector up = Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3));
        Unsafe.As<int, QcVector>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = QcCoreBuiltins.AnglesFromVectors(fwd, up);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitGetStatF(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int[]? stats = FastStats;
        if (stats is null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int idx = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
        if ((uint)idx >= (uint)stats.Length) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        Unsafe.Add(ref g, ProgsFile.OfsReturn) = stats[idx];
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitGetStatI1(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int[]? stats = FastStats;
        if (stats is null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int idx = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
        if ((uint)idx >= (uint)stats.Length) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = stats[idx];
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitGetStatI2(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        int[]? stats = FastStats;
        if (stats is null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int idx = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
        if ((uint)idx >= (uint)stats.Length) { JitCallBuiltin(functionIndex, 2, pc); return; }
        int firstBit = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3)));
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = (stats[idx] >> firstBit) & 1;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitGetStatI3(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 3, pc); return; }
        int[]? stats = FastStats;
        if (stats is null) { JitCallBuiltin(functionIndex, 3, pc); return; }
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int idx = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
        if ((uint)idx >= (uint)stats.Length) { JitCallBuiltin(functionIndex, 3, pc); return; }
        int firstBit = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3)));
        int bitCount = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 6)));
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        int stat = stats[idx];
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = bitCount < 32 ? (stat >> firstBit) & ((1 << bitCount) - 1) : stat;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathVecToYaw(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 1, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float vx = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float vy = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 1));
        float yaw;
        if (vy == 0f && vx == 0f) yaw = 0f;
        else
        {
            yaw = (int)(Math.Atan2(vy, vx) * 180.0 / Math.PI);
            if (yaw < 0f) yaw += 360f;
        }
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = yaw;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathMin3(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 3, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float f = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float b = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3));
        float c = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 6));
        if (f > b) f = b;
        if (f > c) f = c;
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = f;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitMathMax3(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 3, pc); return; }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        float f = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0));
        float b = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3));
        float c = Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 6));
        if (f < b) f = b;
        if (f < c) f = c;
        Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsReturn)) = f;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitSubstring(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 3, pc); return; }
        QcStringBuiltins? str = FastStrings;
        if (str is null) { JitCallBuiltin(functionIndex, 3, pc); return; }
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int handle = Unsafe.Add(ref g, ProgsFile.OfsParm0);
        int start = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3)));
        int length = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 6)));
        if (!str.TryFastSubstring(handle, start, length, out string res))
        {
            JitCallBuiltin(functionIndex, 3, pc);
            return;
        }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ReturnString(res);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitStof1(int functionIndex, int pc)
    {
        if (Profile is not null || FastStrings is not { } str || !str.TryFastStof(ArgString(0), out float value))
        {
            JitCallBuiltin(functionIndex, 1, pc);
            return;
        }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        ReturnFloat(value);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void JitBufStrGet(int functionIndex, int pc)
    {
        if (Profile is not null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        QcStringBuiltins? str = FastStrings;
        if (str is null) { JitCallBuiltin(functionIndex, 2, pc); return; }
        ref int g = ref MemoryMarshal.GetArrayDataReference(_globals);
        int bufHandle = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0)));
        int index = FloatToInt(Unsafe.As<int, float>(ref Unsafe.Add(ref g, ProgsFile.OfsParm0 + 3)));
        if (!str.TryFastBufStrGet(bufHandle, index, out string? res))
        {
            JitCallBuiltin(functionIndex, 2, pc);
            return;
        }
        int number = -_functionInfo[functionIndex].FirstStatement;
        if (_builtinCallCounts is { } counts && (uint)number < (uint)counts.Length) counts[number]++;
        if (res is not null) ReturnString(res);
        else Unsafe.Add(ref g, ProgsFile.OfsReturn) = 0;
    }

    internal QcBuiltin? GetRegisteredBuiltin(int number) =>
        (uint)number < (uint)_builtins.Length ? _builtins[number] : null;

    internal byte[]? RefRoles => _refRoles;
    internal byte[]? MirrorOf => _mirrorOf;
    internal int[] InitialGlobals => Progs.Globals;
}
