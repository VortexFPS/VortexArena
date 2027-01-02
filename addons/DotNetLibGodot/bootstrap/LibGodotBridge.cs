/*
MIT No Attribution

Copyright (c) 2026 NoctemCat

Permission is hereby granted, free of charge, to any person obtaining a copy of this
software and associated documentation files (the "Software"), to deal in the Software
without restriction, including without limitation the rights to use, copy, modify,
merge, publish, distribute, sublicense, and/or sell copies of the Software, and to
permit persons to whom the Software is furnished to do so.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT
HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE
SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
*/
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable IDE0240 // Nullable directive is redundant
#pragma warning disable IDE0130 // Namespace does not match folder structure
#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LibGodot.NativeInterop;
#if LIBGODOT_ENABLED
using System.Linq;
#endif

namespace LibGodot.NativeInterop
{
    // Wrapper for Marshal.StringToHGlobalAnsi/Marshal.FreeHGlobal.
    internal sealed class AnsiString(string value) : IDisposable
    {
        public nint Ptr { get; private set; } = Marshal.StringToHGlobalAnsi(value);

        ~AnsiString()
        {
            Dispose(false);
        }
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        void Dispose(bool _)
        {
            if (Ptr != nint.Zero)
            {
                Marshal.FreeHGlobal(Ptr);
                Ptr = nint.Zero;
            }
        }

        public override string ToString()
        {
            return Marshal.PtrToStringAnsi(Ptr) ?? "Error";
        }

        public static implicit operator nint(AnsiString ansiString) => ansiString.Ptr;
    }

    internal unsafe class GodotLibrary(nint getProcAddress, nint token)
    {
        public nint GetProcAddress { get; } = getProcAddress;
        public nint Token { get; } = token;
        private delegate* unmanaged<nint, nint> GetProcAddressDelegate { get; } = (delegate* unmanaged<nint, nint>)getProcAddress;

        public nint LoadFunction(string name)
        {
            using AnsiString ansiName = new(name);
            nint fnPtr = GetProcAddressDelegate(ansiName);
            return fnPtr;
        }
    }

    public enum GDExtensionInitializationLevel
    {
        Core,
        Servers,
        Scene,
        Editor,
        Max,
    }

    public enum GDExtensionVariantType
    {
        Nil = 0,
        Bool = 1,
        Int = 2,
        Float = 3,
        String = 4,
        Vector2 = 5,
        Vector2I = 6,
        Rect2 = 7,
        Rect2I = 8,
        Vector3 = 9,
        Vector3I = 10,
        Transform2D = 11,
        Vector4 = 12,
        Vector4I = 13,
        Plane = 14,
        Quaternion = 15,
        Aabb = 16,
        Basis = 17,
        Transform3D = 18,
        Projection = 19,
        Color = 20,
        StringName = 21,
        NodePath = 22,
        Rid = 23,
        Object = 24,
        Callable = 25,
        Signal = 26,
        Dictionary = 27,
        Array = 28,
        PackedByteArray = 29,
        PackedInt32Array = 30,
        PackedInt64Array = 31,
        PackedFloat32Array = 32,
        PackedFloat64Array = 33,
        PackedStringArray = 34,
        PackedVector2Array = 35,
        PackedVector3Array = 36,
        PackedColorArray = 37,
        PackedVector4Array = 38,
        VariantMax = 39,
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct GDExtensionInitialization
    {
        public GDExtensionInitializationLevel MinimumInitializationLevel;
        public nint Userdata;
        public delegate* unmanaged<nint, GDExtensionInitializationLevel, void> Initialize;
        public delegate* unmanaged<nint, GDExtensionInitializationLevel, void> Deinitialize;
    }

    internal class StringName : IDisposable
    {
        private unsafe static class Bindings
        {
            public static delegate* unmanaged<nint, nint, byte, void> string_name_new_with_latin1_chars;
            public static delegate* unmanaged<nint, void> destructor;

            public static void Initialize()
            {
                string_name_new_with_latin1_chars = (delegate* unmanaged<nint, nint, byte, void>)SimpleInterface.Library.LoadFunction("string_name_new_with_latin1_chars");
                destructor = SimpleInterface.variant_get_ptr_destructor(GDExtensionVariantType.StringName);
            }
        }
        public nint Ptr { get; private set; }

        public unsafe StringName(string content)
        {
            using AnsiString ansiString = new(content);
            Ptr = Marshal.AllocHGlobal(Unsafe.SizeOf<nint>());
            Bindings.string_name_new_with_latin1_chars(Ptr, ansiString.Ptr, 0);
        }

        ~StringName()
        {
            Dispose(false);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private unsafe void Dispose(bool _)
        {
            if (Ptr != nint.Zero)
            {
                Bindings.destructor(Ptr);
                Marshal.FreeHGlobal(Ptr);
                Ptr = nint.Zero;
            }
        }

        public static void InitializeBindings()
        {
            Bindings.Initialize();
        }
    }

    // Simple GDExtension interface. Loads only what is needed for GodotInstance
    internal unsafe static partial class SimpleInterface
    {
        private static GodotLibrary? library = null;
        public static GodotLibrary Library => library ?? throw new NullReferenceException(nameof(library));

        public static delegate* unmanaged<GDExtensionVariantType, delegate* unmanaged<nint, void>> variant_get_ptr_destructor;
        public static delegate* unmanaged<nint, nint, long, nint> classdb_get_method_bind;
        public static delegate* unmanaged<nint, nint, nint*, nint, void> object_method_bind_ptrcall;

        public static void Initialize(nint getProcAddress, nint token)
        {
            library = new(getProcAddress, token);
            variant_get_ptr_destructor = (delegate* unmanaged<GDExtensionVariantType, delegate* unmanaged<nint, void>>)library.LoadFunction("variant_get_ptr_destructor");
            classdb_get_method_bind = (delegate* unmanaged<nint, nint, long, nint>)library.LoadFunction("classdb_get_method_bind");
            object_method_bind_ptrcall = (delegate* unmanaged<nint, nint, nint*, nint, void>)library.LoadFunction("object_method_bind_ptrcall");

            StringName.InitializeBindings();
            GodotInstance.InitializeBindings();
        }
    }
}

namespace LibGodot
{
    // GodotInstance implementation.
    public unsafe partial class GodotInstance : IDisposable
    {
        // Conditionally import LibGodot functions.
#if LIBGODOT_ENABLED 
        [LibraryImport("libgodot")]
        private static partial nint libgodot_create_godot_instance(int argc, nint* argv, nint initFunc);
        [LibraryImport("libgodot")]
        private static partial void libgodot_destroy_godot_instance(nint godotInstance);
        [LibraryImport("libgodot")]
        private static partial void libgodot_mono_set_plugins_initialize(nint pluginsInitialize);
#else
#pragma warning disable IDE1006 // Naming Styles
        private static nint libgodot_create_godot_instance(int _0, nint* _1, nint _2) => nint.Zero;
        private static void libgodot_destroy_godot_instance(nint _) { }
        private static void libgodot_mono_set_plugins_initialize(nint _) { }
#pragma warning restore IDE1006 // Naming Styles
#endif

        private static class Bindings
        {
            public static nint mbStart;
            public static nint mbIsStarted;
            public static nint mbIteration;
            public static nint mbFocusIn;
            public static nint mbFocusOut;
            public static nint mbPause;
            public static nint mbResume;

            public static void Initialize()
            {
                using StringName nativeName = new("GodotInstance");

                using StringName startName = new("start");
                mbStart = SimpleInterface.classdb_get_method_bind(nativeName.Ptr, startName.Ptr, 2240911060L);

                using StringName isStartedName = new("is_started");
                mbIsStarted = SimpleInterface.classdb_get_method_bind(nativeName.Ptr, isStartedName.Ptr, 2240911060L);

                using StringName iteratiomName = new("iteration");
                mbIteration = SimpleInterface.classdb_get_method_bind(nativeName.Ptr, iteratiomName.Ptr, 2240911060L);

                using StringName focusInName = new("focus_in");
                mbFocusIn = SimpleInterface.classdb_get_method_bind(nativeName.Ptr, focusInName.Ptr, 3218959716L);

                using StringName focusOutName = new("focus_out");
                mbFocusOut = SimpleInterface.classdb_get_method_bind(nativeName.Ptr, focusOutName.Ptr, 3218959716L);

                using StringName pauseName = new("pause");
                mbPause = SimpleInterface.classdb_get_method_bind(nativeName.Ptr, pauseName.Ptr, 3218959716L);

                using StringName resumeName = new("resume");
                mbResume = SimpleInterface.classdb_get_method_bind(nativeName.Ptr, resumeName.Ptr, 3218959716L);
            }
        }

        private nint owner;

        // Must be initialized by `InitializeInstance`, before calling any native methods.
        private GodotInstance(nint owner)
        {
            this.owner = owner;
        }

        internal static GodotInstance? Create(IEnumerable<string> args, delegate* unmanaged<nint, nint, GDExtensionInitialization*, byte> gdExtensionInit)
        {
#if LIBGODOT_ENABLED 
            AnsiString[] argsAnsi = [.. args.Select(arg => new AnsiString(arg))];
            nint[] argsPtrs = [.. argsAnsi.Select(arg => arg.Ptr)];
            try
            {
                fixed (nint* argsBegin = argsPtrs)
                {
                    nint instance = libgodot_create_godot_instance(argsPtrs.Length, argsBegin, (nint)gdExtensionInit);
                    if (instance == nint.Zero) return null;
                    return new GodotInstance(instance);
                }
            }
            finally
            {
                foreach (var arg in argsAnsi)
                {
                    arg.Dispose();
                }
            }
#else
            throw new NotSupportedException("DotNetLibGodot: LibGodot.GodotInstance can only be used with LibGodot imports.");
#endif
        }

        ~GodotInstance()
        {
            Dispose(false);
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Dispose(true);
        }

        private void Dispose(bool _)
        {
            if (owner != nint.Zero)
            {
                libgodot_destroy_godot_instance(owner);
                owner = nint.Zero;
            }
        }

        public static void InitializeBindings()
        {
            Bindings.Initialize();
        }

        public bool Start()
        {
            nint* args = stackalloc nint[0];
            byte ret = 0;
            SimpleInterface.object_method_bind_ptrcall(Bindings.mbStart, owner, args, (nint)(void*)&ret);
            return ret != 0;
        }
        public bool IsStarted()
        {
            nint* args = stackalloc nint[0];
            byte ret = 0;
            SimpleInterface.object_method_bind_ptrcall(Bindings.mbIsStarted, owner, args, (nint)(void*)&ret);
            return ret != 0;
        }
        public bool Iteration()
        {
            nint* args = stackalloc nint[0];
            byte ret = 0;
            SimpleInterface.object_method_bind_ptrcall(Bindings.mbIteration, owner, args, (nint)(void*)&ret);
            return ret != 0;
        }
        public void FocusIn()
        {
            nint* args = stackalloc nint[0];
            SimpleInterface.object_method_bind_ptrcall(Bindings.mbFocusIn, owner, args, nint.Zero);
        }
        public void FocusOut()
        {
            nint* args = stackalloc nint[0];
            SimpleInterface.object_method_bind_ptrcall(Bindings.mbFocusOut, owner, args, nint.Zero);
        }
        public void Pause()
        {
            nint* args = stackalloc nint[0];
            SimpleInterface.object_method_bind_ptrcall(Bindings.mbPause, owner, args, nint.Zero);
        }
        public void Resume()
        {
            nint* args = stackalloc nint[0];
            SimpleInterface.object_method_bind_ptrcall(Bindings.mbResume, owner, args, nint.Zero);
        }

        [SuppressMessage("Performance", "CA1822", Justification = "Logically belongs to the GodotInstance.")]
        public void SetPluginsInitialize(nint pluginsInitialize)
        {
            libgodot_mono_set_plugins_initialize(pluginsInitialize);
        }
    }

    // GDExtensions related init
    public static partial class Bridge
    {
        [UnmanagedCallersOnly]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Initialize(nint userdata, GDExtensionInitializationLevel level) { }

        [UnmanagedCallersOnly]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Deinitialize(nint userdata, GDExtensionInitializationLevel level) { }

        [UnmanagedCallersOnly]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe byte GDExtensionInit(nint getProcAddress, nint token, GDExtensionInitialization* initialization)
        {
            initialization->MinimumInitializationLevel = GDExtensionInitializationLevel.Scene;
            initialization->Initialize = &Initialize;
            initialization->Deinitialize = &Deinitialize;
            initialization->Userdata = nint.Zero;

            SimpleInterface.Initialize(getProcAddress, token);
            return 1;
        }

        public static unsafe GodotInstance? CreateGodotInstance(IEnumerable<string> args)
        {
            return GodotInstance.Create(args, &GDExtensionInit);
        }
    }
}

#pragma warning restore IDE0130 // Namespace does not match folder structure
#pragma warning restore IDE0240 // Nullable directive is redundant
#pragma warning restore IDE0079 // Remove unnecessary suppression
