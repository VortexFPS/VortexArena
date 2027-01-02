#if TOOLS
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable IDE0130 // Namespace does not match folder structure
using Godot;
using Godot.Collections;
using System.Collections.Generic;

namespace LibGodot;

// Unused, currently in work.

[Tool]
public partial class DotNetWebLibGodotPlatform : EditorExportPlatformExtension
{
	static readonly StringName ThreadSupport = "variant/thread_support";
	static readonly StringName VramCompressionDesktop = "vram_texture_compression/for_desktop";
	static readonly StringName VramCompressionMobile = "vram_texture_compression/for_mobile";

	public override string _GetName() => "DotNetWebLibGodotPlatform";
	public override string _GetOsName() => "WebLibGodot";
	public override Texture2D _GetLogo() => GD.Load<Texture2D>("res://icon_small.svg");
	public override string[] _GetBinaryExtensions(EditorExportPreset preset)
	{
		return ["html"];
	}
	public override string[] _GetPlatformFeatures()
	{
		return ["web", GetOsName().ToLower()];
	}
	public override Array<Dictionary> _GetExportOptions()
	{
		var exportOptionList = new Array<Dictionary>
		{
			new()
			{
				["name"] = ThreadSupport,
				["type"] = (int)Variant.Type.Bool,
				["default_value"] = false,
			},
			new()
			{
				["name"] = VramCompressionDesktop,
				["type"] = (int)Variant.Type.Bool,
				["default_value"] = true,
			},
			new()
			{
				["name"] = VramCompressionMobile,
				["type"] = (int)Variant.Type.Bool,
				["default_value"] = false,
			},
		};
		return exportOptionList;
	}
	public override string[] _GetPresetFeatures(EditorExportPreset preset)
	{
		List<string> features = [];
		if (preset.Get("vram_texture_compression/for_desktop").As<bool>())
			features.AddRange(["s3tc", "bptc"]);
		if (preset.Get("vram_texture_compression/for_mobile").As<bool>())
			features.AddRange(["etc2", "astc"]);
		if (preset.Get(ThreadSupport).As<bool>())
			features.Add("threads");
		else
			features.Add("nothreads");
		features.Add("web_noextensions");
		features.Add("wasm32");
		return [.. features];
	}

	public override bool _HasValidExportConfiguration(EditorExportPreset preset, bool debug)
	{
		return true;
	}
	public override bool _HasValidProjectConfiguration(EditorExportPreset preset) => true;

	// public override bool _GetExportOptionVisibility(EditorExportPreset preset, string option)
	// {
	//     return base._GetExportOptionVisibility(preset, option);
	// }


	public override Error _ExportProject(EditorExportPreset preset, bool debug, string path, DebugFlags flags)
	{
		// string LibGodotPath = "res://addons/DotNetLibGodot";

		string baseDir = path.GetBaseDir();
		string basePath = path.GetBaseName();
		string baseName = path.GetFile().GetBaseName();

		using DirAccess? baseDirAcc = DirAccess.Open(baseDir);
		if (baseDirAcc is null)
		{
			AddMessage(ExportMessageType.Error, "Export", $"Target folder does not exist or is inaccessible: {baseDir}");
			return Error.FileBadPath;
		}
		// ExportPack()
		string packPath = $"{basePath}.pck";
		Dictionary result = SavePack(preset, debug, packPath);
		GD.Print("DotNetLibGodot: After pack");
		return Error.Ok;
	}
}
#pragma warning restore IDE0130 // Namespace does not match folder structure
#pragma warning restore IDE0079 // Remove unnecessary suppression
#endif
