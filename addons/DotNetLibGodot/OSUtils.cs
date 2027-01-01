#if TOOLS
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable IDE0130 // Namespace does not match folder structure
using Godot;
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace LibGodot;

public static class OSUtils
{
	/// <summary>
	/// Display names for the OS platforms.
	/// </summary>
	public static class Names
	{
		public const string Windows = "Windows";
		public const string MacOS = "macOS";
		public const string Linux = "Linux";
		public const string FreeBSD = "FreeBSD";
		public const string NetBSD = "NetBSD";
		public const string BSD = "BSD";
		public const string Android = "Android";
		public const string iOS = "iOS";
		public const string Web = "Web";
		public const string WebLibGodot = "WebLibGodot";
	}

	/// <summary>
	/// Godot platform identifiers.
	/// </summary>
	public static class Platforms
	{
		public const string Windows = "windows";
		public const string MacOS = "macos";
		public const string LinuxBSD = "linuxbsd";
		public const string Android = "android";
		public const string iOS = "ios";
		public const string Web = "web";
		public const string WebLibGodot = "weblibgodot";
	}

	/// <summary>
	/// OS name part of the .NET runtime identifier (RID).
	/// See https://docs.microsoft.com/en-us/dotnet/core/rid-catalog.
	/// </summary>
	public static class DotNetOS
	{
		public const string Win = "win";
		public const string OSX = "osx";
		public const string Linux = "linux";
		public const string Win10 = "win10";
		public const string Android = "android";
		public const string LinuxBionic = "linux-bionic";
		public const string iOS = "ios";
		public const string iOSSimulator = "iossimulator";
		public const string Browser = "browser";
	}

	public static readonly System.Collections.Generic.Dictionary<string, string> PlatformFeatureMap = new(
		// Export `features` may be in lower case
		StringComparer.InvariantCultureIgnoreCase
	)
	{
		["Windows"] = Platforms.Windows,
		["macOS"] = Platforms.MacOS,
		["Linux"] = Platforms.LinuxBSD,
		["Android"] = Platforms.Android,
		["iOS"] = Platforms.iOS,
		["Web"] = Platforms.Web,
		["WebLibGodot"] = Platforms.WebLibGodot,
	};

	public static readonly System.Collections.Generic.Dictionary<string, string> PlatformNameMap = new()
	{
		[Names.Windows] = Platforms.Windows,
		[Names.MacOS] = Platforms.MacOS,
		[Names.Linux] = Platforms.LinuxBSD,
		[Names.FreeBSD] = Platforms.LinuxBSD,
		[Names.NetBSD] = Platforms.LinuxBSD,
		[Names.BSD] = Platforms.LinuxBSD,
		[Names.Android] = Platforms.Android,
		[Names.iOS] = Platforms.iOS,
		[Names.Web] = Platforms.Web,
		[Names.WebLibGodot] = Platforms.WebLibGodot,
	};

	public static readonly System.Collections.Generic.Dictionary<string, string> DotNetOSPlatformMap = new()
	{
		[Platforms.Windows] = DotNetOS.Win,
		[Platforms.MacOS] = DotNetOS.OSX,
		[Platforms.LinuxBSD] = DotNetOS.Linux,
		[Platforms.Android] = DotNetOS.Android,
		[Platforms.iOS] = DotNetOS.iOS,
		[Platforms.Web] = DotNetOS.Browser,
		[Platforms.WebLibGodot] = DotNetOS.Browser,
	};

	public static bool TryDeterminePlatformFromOSName(string osName, [NotNullWhen(true)] out string? platform)
	{
		if (PlatformFeatureMap.TryGetValue(osName, out platform))
		{
			return true;
		}

		platform = null;
		return false;
	}

	public static string DetermineRuntimeIdentifierOS(string platform, bool useAndroidLinuxBionic = false)
	{
		if (platform == Platforms.Android && useAndroidLinuxBionic)
		{
			return DotNetOS.LinuxBionic;
		}
		return DotNetOSPlatformMap[platform];
	}

	public static string DetermineRuntimeIdentifierArch(string arch)
	{
		return arch switch
		{
			"x86" => "x86",
			"x86_32" => "x86",
			"x64" => "x64",
			"x86_64" => "x64",
			"armeabi-v7a" => "arm",
			"arm64-v8a" => "arm64",
			"arm32" => "arm",
			"arm64" => "arm64",
			"wasm32" => "wasm",
			_ => throw new ArgumentOutOfRangeException(nameof(arch), arch, "Unexpected architecture")
		};
	}

	public static string GetProjectPath(string? projectAssemblyName = null)
	{
		projectAssemblyName ??= ProjectSettings.GetSetting("dotnet/project/assembly_name").As<string>();
		// C# Project. It should be in the same folder as project.godot.
		string projectPath = Path.Combine(ProjectSettings.GlobalizePath("res://"), string.Concat(projectAssemblyName, ".csproj"));
		if (OperatingSystem.IsWindows())
		{
			// On Windows, when using a network share path, the path may start with "//"
			// which MSBuild will treat like a switch. Convert to "\\" to make it an absolute path.
			if (projectPath.StartsWith("//"))
				projectPath = string.Concat("\\\\", projectPath.AsSpan(2));
		}
		return projectPath;
	}
}
#pragma warning restore IDE0130 // Namespace does not match folder structure
#pragma warning restore IDE0079 // Remove unnecessary suppression
#endif
