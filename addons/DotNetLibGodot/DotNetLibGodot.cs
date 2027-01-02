#if TOOLS
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable IDE0130 // Namespace does not match folder structure
using Godot;
using Godot.NativeInterop;
using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace LibGodot;

[Tool]
public partial class DotNetLibGodot : EditorPlugin
{
	public static DotNetLibGodot Instance { get; private set; } = null!;
	private DotNetWebLibGodotPlatform? platform = null;
	private DotNetLibGodotExport? exportPlugin = null;
	private EditorExportPlugin? sharpExportPlugin = null;
	private EditorExportPlugin? SharpExportPlugin => sharpExportPlugin ??= GetNativeExportPlugin();
	private PopupMenu? pluginToolMenu;

	public DotNetLibGodot()
	{
		Instance = this;
	}

	public override void _EnterTree()
	{
		// platform = new();
		// AddExportPlatform(platform);
		exportPlugin = new();
		AddExportPlugin(exportPlugin);

		pluginToolMenu = new();
		pluginToolMenu.AddCheckItem("Disable native C# export plugin");
		pluginToolMenu.Connect(PopupMenu.SignalName.IndexPressed, new Callable(this, MethodName.OnPopupMenuIndexPressed));
		AddToolSubmenuItem("DotNetLibGodot", pluginToolMenu);

		// OnPopupMenuIndexPressed(0);
	}

	public override void _ExitTree()
	{
		if (pluginToolMenu!.IsItemChecked(0) && SharpExportPlugin is not null)
			AddExportPlugin(SharpExportPlugin);
		sharpExportPlugin = null;
		RemoveToolMenuItem("DotNetLibGodot");
		RemoveExportPlugin(exportPlugin);
		exportPlugin = null;
		// RemoveExportPlatform(platform);
		// platform = null;
	}

	private static EditorExportPlugin? GetNativeExportPlugin()
	{
		var editorAssembly = AppDomain.CurrentDomain
					.GetAssemblies()
					.First(x => x.GetName().Name == "GodotTools");
		var sharpEditor = editorAssembly.GetType("GodotTools.GodotSharpEditor");

		PropertyInfo? miInstance = (PropertyInfo?)sharpEditor?.GetMember("Instance", BindingFlags.Static | BindingFlags.Public).FirstOrDefault();
		FieldInfo? miExportPlugin = (FieldInfo?)sharpEditor?.GetMember("_exportPluginWeak", BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault();
		var gseInstance = miInstance?.GetValue(null);
		var sharpExportPluginRef = (WeakRef?)miExportPlugin?.GetValue(gseInstance);
		return sharpExportPluginRef?.GetRef().As<EditorExportPlugin>();
	}

	protected override void Dispose(bool disposing)
	{
		sharpExportPlugin = null;
		var updateHandlerType = typeof(JsonSerializerOptions).Assembly.GetType("System.Text.Json.JsonSerializerOptionsUpdateHandler");
		var clearCacheMethod = updateHandlerType?.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public);
		clearCacheMethod?.Invoke(null, [null]);
		base.Dispose(disposing);
	}

	private void OnPopupMenuIndexPressed(long indexLong)
	{
		int index = (int)indexLong;
		if (index == 0)
		{
			if (pluginToolMenu!.IsItemChecked(index))
			{
				if (SharpExportPlugin is not null)
					AddExportPlugin(SharpExportPlugin);
				pluginToolMenu.SetItemChecked(index, false);
			}
			else
			{
				if (SharpExportPlugin is not null)
					RemoveExportPlugin(SharpExportPlugin);
				pluginToolMenu.SetItemChecked(index, true);
			}
		}
	}
}
#pragma warning restore IDE0130 // Namespace does not match folder structure
#pragma warning restore IDE0079 // Remove unnecessary suppression
#endif
