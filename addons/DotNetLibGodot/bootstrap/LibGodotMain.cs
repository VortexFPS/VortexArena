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
using System.IO;
using System.Reflection;
#if LIBGODOT_ENABLED && !LIBGODOT_DISABLE_MAIN && GODOT_WEB
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
#endif

namespace LibGodot;

public static partial class Entry
{
	internal static nint GetPluginInitialize()
	{
#if TOOLS
		return nint.Zero;
#else
		return Substitute.Template.GetInitialize();
#endif
	}

	public static GodotInstance? DefaultStart(IEnumerable<string>? extraArgs = null)
	{
		List<string> args = [.. Environment.GetCommandLineArgs()];
		args.Insert(1, "--disable-crash-handler");
		if (extraArgs is not null)
			args.InsertRange(2, extraArgs);
		var instance = Bridge.CreateGodotInstance(args);
		if (instance is null)
			return null;
		instance.SetPluginsInitialize(GetPluginInitialize());
		instance.Start();
		return instance;
	}

	[RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
	public static GodotInstance? EditorStart(string? editorDirPath = null, IEnumerable<string>? extraArgs = null, bool isReloadable = false)
	{
		List<string> args = [.. Environment.GetCommandLineArgs()];
		args.Insert(1, "--disable-crash-handler");
		if (extraArgs is not null)
			args.InsertRange(2, extraArgs);
		var instance = Bridge.CreateGodotInstance(args);
		if (instance is null)
			return null;
		// If no path is provided, search near the assembly.
		editorDirPath ??= Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
		instance.SetPluginsInitialize(Substitute.Editor.GetInitialize(editorDirPath, isReloadable));
		instance.Start();
		return instance;
	}

#if LIBGODOT_ENABLED && !LIBGODOT_DISABLE_MAIN
#if !GODOT_WEB
	static int Main()
	{
		using var instance = DefaultStart();
		if (instance is null)
		{
			Console.Error.WriteLine("Error creating Godot instance");
			return 1;
		}
		while (!instance.Iteration()) { }
		return 0;
	}
#else // GODOT_WEB
	// Load emscriptens functions.
	[LibraryImport("*")]
	private static partial void emscripten_set_main_loop(nint func, int fps, byte simulate_infinite_loop);
	[LibraryImport("*")]
	private static partial void emscripten_cancel_main_loop();
	[LibraryImport("*")]
	private static partial void emscripten_force_exit(int status);

	// Load godot js libraries.
	[LibraryImport("*")]
	private static partial void godot_js_os_finish_async(nint func);

	private static GodotInstance? instance = null;
	private static bool shutdownComplete = false;

	[UnmanagedCallersOnly]
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void ExitCallback()
	{
		if (!shutdownComplete)
			return; // Still waiting.
		instance?.Dispose();
		instance = null;
		emscripten_force_exit(0);
	}

	[UnmanagedCallersOnly]
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void CleanupAfterSync()
	{
		shutdownComplete = true;
	}

	private static unsafe void SetupExit()
	{
		emscripten_cancel_main_loop();
		emscripten_set_main_loop((nint)(delegate* unmanaged<void>)&ExitCallback, -1, 0);
		godot_js_os_finish_async((nint)(delegate* unmanaged<void>)&CleanupAfterSync);
	}

	[UnmanagedCallersOnly]
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void MainLoopCallback()
	{
		if (instance!.Iteration())
			SetupExit();
	}

	[JSExport]
	static unsafe int WebMain(string[] args)
	{
		instance = DefaultStart(args);
		if (instance is null)
		{
			Console.Error.WriteLine("Error creating Godot instance");
			return 1;
		}
		emscripten_set_main_loop((nint)(delegate* unmanaged<void>)&MainLoopCallback, -1, 0);
		if (instance!.Iteration())
		{
			SetupExit();
			return 0;
		}
		return 0;
	}

	static int Main()
	{
		return 0;
	}
#endif // !GODOT_WEB
#endif // LIBGODOT_ENABLED && !LIBGODOT_DISABLE_MAIN
}
#pragma warning restore IDE0130 // Namespace does not match folder structure
#pragma warning restore IDE0240 // Nullable directive is redundant
#pragma warning restore IDE0079 // Remove unnecessary suppression
