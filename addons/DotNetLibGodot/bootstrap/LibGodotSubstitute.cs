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
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Godot.NativeInterop;
#if GODOT_WEB
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
#endif

namespace LibGodot.Substitute;

public static class Editor
{
    private static string EditorDirPath = "";
    private static bool IsProjectReloadable = false;
    private static unsafe delegate* unmanaged<nint, godot_bool, nint, nint, nint, int, godot_bool> InitializeFromEngine = null;
    private static unsafe delegate* unmanaged<char*, nint, int, nint> LoadToolsAssembly = null;

    // Switch `LoadToolsAssembly` to load from the assembly path.
    [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
    public static unsafe nint GetInitialize(string? editorDirPath, bool isReloadable)
    {
        if (editorDirPath is not null)
        {
            EditorDirPath = editorDirPath;
            IsProjectReloadable = isReloadable;
            InitializeFromEngine = LoadEditorAssembly();
            if (InitializeFromEngine != null)
                return (nint)(delegate* unmanaged<nint, godot_bool, PluginsCallbacks*, nint, nint, int, godot_bool>)&InitializeFromLibGodot;
        }
        // Fallback to the normal editor load. 
        return nint.Zero;
    }

    [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
    private unsafe static delegate* unmanaged<nint, godot_bool, nint, nint, nint, int, godot_bool> LoadEditorAssembly()
    {
        // Doesn't work with NativeAOT, expects `GodotPlugins.dll` to be in the same directory.
        var pluginsPath = Path.Combine([EditorDirPath, "GodotSharp", "Api", "Debug", "GodotPlugins.dll"]);
        if (File.Exists(pluginsPath))
        {
            Assembly editorAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginsPath);
            AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine([EditorDirPath, "GodotSharp", "Api", "Debug", "GodotSharpEditor.dll"]));

            var initializeFromEngine = (delegate* unmanaged<nint, godot_bool, nint, nint, nint, int, godot_bool>)(editorAssembly?
                .GetType("GodotPlugins.Main")?
                .GetMethod("InitializeFromEngine", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?
                .MethodHandle.GetFunctionPointer() ?? nint.Zero);

            if (initializeFromEngine == null)
                Console.WriteLine("DotNetLibGodot: Couldn't find `InitializeFromEngine`.");
            return initializeFromEngine;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PluginsCallbacks
    {
        public unsafe delegate* unmanaged<char*, godot_string*, godot_bool> LoadProjectAssemblyCallback;
        public unsafe delegate* unmanaged<char*, IntPtr, int, IntPtr> LoadToolsAssemblyCallback;
        public unsafe delegate* unmanaged<godot_bool> UnloadProjectPluginCallback;
    }

    [UnmanagedCallersOnly]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe godot_bool InitializeFromLibGodot(nint godotDllHandle, godot_bool editorHint,
        PluginsCallbacks* pluginsCallbacks, nint managedCallbacks,
        nint unmanagedCallbacks, int unmanagedCallbacksSize)
    {
        godot_bool result = InitializeFromEngine(godotDllHandle, editorHint, (nint)pluginsCallbacks, managedCallbacks, unmanagedCallbacks, unmanagedCallbacksSize);
        if (result == godot_bool.True)
        {
            LoadToolsAssembly = pluginsCallbacks->LoadToolsAssemblyCallback;
            pluginsCallbacks->LoadToolsAssemblyCallback = &LoadToolsAssemblyLibGodot;
            if (!IsProjectReloadable)
            {
                pluginsCallbacks->LoadProjectAssemblyCallback = &LoadProjectAssemblyLibGodot;
                pluginsCallbacks->UnloadProjectPluginCallback = &UnloadProjectPluginLibGodot;
            }
        }
        return result;
    }

    [UnmanagedCallersOnly]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe godot_bool LoadProjectAssemblyLibGodot(char* nAssemblyPath, godot_string* outLoadedAssemblyPath)
    {
        try
        {
            string loadedAssemblyPath = Assembly.GetExecutingAssembly().Location;
            *outLoadedAssemblyPath = Marshaling.ConvertStringToNative(loadedAssemblyPath);
            Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(Assembly.GetExecutingAssembly());
            return godot_bool.True;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return godot_bool.False;
        }
    }

    [UnmanagedCallersOnly]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe nint LoadToolsAssemblyLibGodot(char* _, nint unmanagedCallbacks, int unmanagedCallbacksSize)
    {
        var toolsPath = Path.Combine([EditorDirPath, "GodotSharp", "Tools", "GodotTools.dll"]);
        fixed (char* tp = toolsPath)
        {
            return LoadToolsAssembly(tp, unmanagedCallbacks, unmanagedCallbacksSize);
        }
    }

    [UnmanagedCallersOnly]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static godot_bool UnloadProjectPluginLibGodot()
    {
        return godot_bool.True;
    }
}

public static class Template
{
    public static unsafe nint GetInitialize()
    {
        return (nint)(delegate* unmanaged<nint, nint, nint, int, godot_bool>)&InitializeFromLibGodot;
    }

    // Copy of `InitializeFromGameProject` added by `GodotPluginsInitializerGenerator` with some changes. 
    [UnmanagedCallersOnly]
    [MethodImpl(MethodImplOptions.NoInlining)]
    [SuppressMessage("CodeQuality", "IDE0079", Justification = "Some of them only trigger when specific define is used.")]
    [SuppressMessage("CodeQuality", "IDE0051", Justification = "Used when TOOLS is false.")]
    [SuppressMessage("Style", "IDE0380", Justification = "Used when GODOT_WEB is true.")]
    internal static unsafe godot_bool InitializeFromLibGodot(nint godotDllHandle, nint outManagedCallbacks,
        nint unmanagedCallbacks, int unmanagedCallbacksSize)
    {
        try
        {
            DllImportResolver dllImportResolver = new GodotDllImportResolver(godotDllHandle).OnResolveDllImport;
            var coreApiAssembly = typeof(Godot.GodotObject).Assembly;
            NativeLibrary.SetDllImportResolver(coreApiAssembly, dllImportResolver);
            NativeFuncs.Initialize(unmanagedCallbacks, unmanagedCallbacksSize);

            Godot.Bridge.ManagedCallbacks.Create(outManagedCallbacks);
#if GODOT_WEB
            // Replace `GodotTaskScheduler` on web, the normal one is using `BlockingCollection` which is not supported on this platform.
            // Breaks `GodotTools.IdeMessaging`, but it should be only used by third-party IDEs so it shouldn't matter here.
            Godot.Bridge.ManagedCallbacks* managedCallback = (Godot.Bridge.ManagedCallbacks*)outManagedCallbacks;
            GD_OnCoreApiAssemblyLoaded = managedCallback->GD_OnCoreApiAssemblyLoaded;
            managedCallback->GD_OnCoreApiAssemblyLoaded = &OnCoreApiAssemblyLoaded;
            managedCallback->ScriptManagerBridge_FrameCallback = &FrameCallback;
#endif 
            Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(typeof(Template).Assembly);
            return godot_bool.True;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return GodotBoolExtensions.ToGodotBool(false);
        }
    }

    // So much code just to replace `BlockingCollection` from outside without touching Godot's C# assembly.
#if GODOT_WEB
    private static unsafe delegate* unmanaged<godot_bool, void> GD_OnCoreApiAssemblyLoaded = null;
    private static LibGodotTaskScheduler? DefaultLibGodotTaskScheduler = null;

    [UnmanagedCallersOnly]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void OnCoreApiAssemblyLoaded(godot_bool isDebug)
    {
        GD_OnCoreApiAssemblyLoaded(isDebug);
        DefaultLibGodotTaskScheduler = new LibGodotTaskScheduler();
    }

    [UnmanagedCallersOnly]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FrameCallback()
    {
        try
        {
            DefaultLibGodotTaskScheduler!.Activate();
        }
        catch (Exception e)
        {
            ExceptionUtilsAccessor.LogException(null, e);
        }
    }

    private class ExceptionUtilsAccessor
    {
        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "LogException")]
        internal extern static void LogException([UnsafeAccessorType("Godot.NativeInterop.ExceptionUtils, GodotSharp")] object? instance, Exception e);
    }

    // The rest of the file uses different license.
    /**************************************************************************/
    /*  GodotSynchronizationContext.cs, GodotTaskScheduler.cs                 */
    /**************************************************************************/
    /*                         This file is part of:                          */
    /*                             GODOT ENGINE                               */
    /*                        https://godotengine.org                         */
    /**************************************************************************/
    /* Copyright (c) 2014-present Godot Engine contributors (see AUTHORS.md). */
    /* Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.                  */
    /*                                                                        */
    /* Permission is hereby granted, free of charge, to any person obtaining  */
    /* a copy of this software and associated documentation files (the        */
    /* "Software"), to deal in the Software without restriction, including    */
    /* without limitation the rights to use, copy, modify, merge, publish,    */
    /* distribute, sublicense, and/or sell copies of the Software, and to     */
    /* permit persons to whom the Software is furnished to do so, subject to  */
    /* the following conditions:                                              */
    /*                                                                        */
    /* The above copyright notice and this permission notice shall be         */
    /* included in all copies or substantial portions of the Software.        */
    /*                                                                        */
    /* THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,        */
    /* EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF     */
    /* MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. */
    /* IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY   */
    /* CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,   */
    /* TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE      */
    /* SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.                 */
    /**************************************************************************/
    private sealed class LibGodotSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Send(SendOrPostCallback d, object? state)
        {
            // Shortcut if we're already on this context
            // Also necessary to avoid a deadlock, since Send is blocking
            if (Current == this)
            {
                d(state);
                return;
            }

            var source = new TaskCompletionSource();

            _queue.Enqueue((st =>
            {
                try
                {
                    d(st);
                }
                finally
                {
                    source.SetResult();
                }
            }, state));

            source.Task.Wait();
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            _queue.Enqueue((d, state));
        }

        /// <summary>
        /// Calls the Key method on each workItem object in the _queue to activate their callbacks.
        /// </summary>
        public void ExecutePendingContinuations()
        {
            while (_queue.TryDequeue(out var workItem))
            {
                workItem.Callback(workItem.State);
            }
        }
    }

    private sealed class LibGodotTaskScheduler : TaskScheduler
    {
        /// <summary>
        /// The current synchronization context.
        /// </summary>
        internal LibGodotSynchronizationContext Context { get; }

        /// <summary>
        /// The queue of tasks for the task scheduler.
        /// </summary>
        private readonly LinkedList<Task> tasks = new();

        /// <summary>
        /// Constructs a new GodotTaskScheduler instance.
        /// </summary>
        public LibGodotTaskScheduler()
        {
            Context = new LibGodotSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(Context);
        }

        protected sealed override void QueueTask(Task task)
        {
            lock (tasks)
            {
                tasks.AddLast(task);
            }
        }

        protected sealed override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        {
            if (SynchronizationContext.Current != Context)
                return false;

            if (taskWasPreviouslyQueued)
                TryDequeue(task);

            return TryExecuteTask(task);
        }

        protected sealed override bool TryDequeue(Task task)
        {
            lock (tasks)
            {
                return tasks.Remove(task);
            }
        }

        protected sealed override IEnumerable<Task> GetScheduledTasks()
        {
            lock (tasks)
            {
                foreach (Task task in tasks)
                    yield return task;
            }
        }

        /// <summary>
        /// Executes all queued tasks and pending tasks from the current context.
        /// </summary>
        public void Activate()
        {
            ExecuteQueuedTasks();
            Context.ExecutePendingContinuations();
        }

        /// <summary>
        /// Loops through and attempts to execute each task in _tasks.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        private void ExecuteQueuedTasks()
        {
            while (true)
            {
                Task task;

                lock (tasks)
                {
                    if (tasks.Count > 0)
                    {
                        task = tasks.First!.Value;
                        tasks.RemoveFirst();
                    }
                    else
                    {
                        break;
                    }
                }

                if (task != null)
                {
                    if (!TryExecuteTask(task))
                    {
                        throw new InvalidOperationException();
                    }
                }
            }
        }
    }
#endif // GODOT_WEB
}
#pragma warning restore IDE0130 // Namespace does not match folder structure
#pragma warning restore IDE0240 // Nullable directive is redundant
#pragma warning restore IDE0079 // Remove unnecessary suppression