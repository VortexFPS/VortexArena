#if TOOLS
#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable IDE0130 // Namespace does not match folder structure

using Godot;
using Godot.Collections;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LibGodot;

[Tool]
public partial class DotNetLibGodotExport : EditorExportPlugin
{
    static readonly StringName ThreadSupport = "variant/thread_support";
    static readonly StringName GDExtensionSupport = "variant/extensions_support";

    static readonly StringName ExportLibGodotName = "dotnet_libgodot/export_libgodot";
    static readonly StringName IncludeDebugSymbolsName = "dotnet_libgodot/include_debug_symbols";
    static readonly StringName LibGodotLibraryType = "dotnet_libgodot/libgodot_library_type";

    private readonly List<string> tempFolders = [];

    public override string _GetName() => "DotNetLibGodotExport";
    public override string[] _GetExportFeatures(EditorExportPlatform platform, bool debug)
    {
        return ["dotnet", "dotnet_libgodot"];
    }
    public override bool _SupportsPlatform(EditorExportPlatform platform)
    {
        return true;
    }

    public override Array<Dictionary> _GetExportOptions(EditorExportPlatform platform)
    {
        var exportOptionList = new Array<Dictionary>
        {
            new()
            {
                ["option"] = new Dictionary()
                {
                    ["name"] = ExportLibGodotName,
                    ["type"] = (int)Variant.Type.Bool,
                },
                ["default_value"] = false,
                ["update_visibility"] = true,
            },
            new()
            {
                ["option"] = new Dictionary()
                {
                    ["name"] = IncludeDebugSymbolsName,
                    ["type"] = (int)Variant.Type.Int,
                    ["hint"] = (int)PropertyHint.Enum,
                    ["hint_string"] = "Auto:0,Yes:1,No:2",
                },
                ["default_value"] = 0,
            },
            new()
            {
                ["option"] = new Dictionary()
                {
                    ["name"] = LibGodotLibraryType,
                    ["type"] = (int)Variant.Type.Int,
                    ["hint"] = (int)PropertyHint.Enum,
                    ["hint_string"] = "Static:0,Shared:1",
                },
                ["default_value"] = 1,
            },
        };
        return exportOptionList;
    }

    public override string _GetExportOptionWarning(EditorExportPlatform platform, string option)
    {
        StringBuilder sb = new();
        if (option == ExportLibGodotName && GetOption(ExportLibGodotName).As<bool>() && !platform.GetOsName().Equals(OSUtils.Names.WebLibGodot, StringComparison.OrdinalIgnoreCase))
            sb.AppendLine("DotNetLibGodot will overwrite used custom template.");

        if (option == GDExtensionSupport && GetOption(GDExtensionSupport).As<bool>() && GetOption(ExportLibGodotName).As<bool>() && platform.GetOsName().Equals(OSUtils.Names.Web, StringComparison.OrdinalIgnoreCase))
            sb.AppendLine("DotNetLibGodot doesn't support GDExtensions on Web.");

        return sb.ToString();
    }

    public override Dictionary _GetExportOptionsOverrides(EditorExportPlatform platform)
    {
        var exportOptionOverrides = new Dictionary();
        if (platform.GetOsName().Equals(OSUtils.Names.WebLibGodot, StringComparison.OrdinalIgnoreCase))
        {
            exportOptionOverrides[ExportLibGodotName] = true;
            exportOptionOverrides[LibGodotLibraryType] = 0;
        }

        if (platform.GetOsName().Equals(OSUtils.Names.Web, StringComparison.OrdinalIgnoreCase))
        {
            exportOptionOverrides[LibGodotLibraryType] = 0;
        }
        return exportOptionOverrides;
    }

    public override bool _GetExportOptionVisibility(EditorExportPlatform platform, string option)
    {
        if (new string[] { IncludeDebugSymbolsName, LibGodotLibraryType }.Contains(option))
            return GetOption(ExportLibGodotName).As<bool>();
        return true;
    }

    public override void _ExportBegin(string[] features, bool isDebug, string path, uint flags)
    {
        try
        {
            ExportBeginImpl(features, isDebug, path, flags);
        }
        catch (Exception e)
        {
            AddExceptionMessage(GetExportPlatform(), e);
        }
    }

    private void ExportBeginImpl(string[] features, bool isDebug, string path, uint flags)
    {
        if (!GetOption(ExportLibGodotName).As<bool>())
            return;

        string osName = GetExportPlatform().GetOsName();

        if (!OSUtils.TryDeterminePlatformFromOSName(osName, out string? platform))
            throw new NotSupportedException($"Target platform \"{osName}\" is not supported.");

        string templatePath = ProjectSettings.GlobalizePath(isDebug ? GetOption("custom_template/debug").As<string>() : GetOption("custom_template/release").As<string>());
        if (string.IsNullOrWhiteSpace(templatePath) && platform != OSUtils.Platforms.WebLibGodot)
            return;

        string ridOS = OSUtils.DetermineRuntimeIdentifierOS(platform);
        string arch = "";
        if (features.Contains("x86_64"))
            arch = "x86_64";
        if (features.Contains("x86_32"))
            arch = "x86_32";
        if (features.Contains("arm64"))
            arch = "arm64";
        if (features.Contains("arm32"))
            arch = "arm32";
        if (features.Contains("wasm32"))
            arch = "wasm32";
        if (features.Contains("universal"))
            throw new NotSupportedException("Currently universal arch is not supported.");
        string ridArch = OSUtils.DetermineRuntimeIdentifierArch(arch);
        string rid = $"{ridOS}-{ridArch}";

        string buildConfig = isDebug ? "ExportDebug" : "ExportRelease";
        string publishOutputDir = Path.Join(Path.GetTempPath(), "godot-publish-dotnet", $"{System.Environment.ProcessId}-{buildConfig}-{rid}");
        tempFolders.Add(publishOutputDir);

        if (!Directory.Exists(publishOutputDir))
            Directory.CreateDirectory(publishOutputDir);

        string libGodotLibraryType = GetOption(LibGodotLibraryType).As<int>() == 0 ? "static" : "shared";
        PublishProjectBlocking();

        if (GetExportPlatform().GetOsName().Equals(OSUtils.Names.WebLibGodot, StringComparison.OrdinalIgnoreCase))
        {
            // TODO? Does nothing atm.
        }
        else if (GetExportPlatform().GetOsName().Equals(OSUtils.Names.Web, StringComparison.OrdinalIgnoreCase))
            PackageWebTemplate();
        else
            CopyNormalBuild();

        return;

        void PublishProjectBlocking()
        {
            var dotnetPath = Path.Join(OS.GetEnvironment("DOTNET_ROOT"), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            var startInfo = new ProcessStartInfo(dotnetPath)
            {
                UseShellExecute = false
            };

            startInfo.ArgumentList.Add("publish");
            startInfo.ArgumentList.Add(OSUtils.GetProjectPath(GetExportPreset().GetProjectSetting("dotnet/project/assembly_name").As<string>()));
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(buildConfig);
            startInfo.ArgumentList.Add("-r");
            startInfo.ArgumentList.Add(rid);
            startInfo.ArgumentList.Add($"-p:PublishDir={publishOutputDir}");
            startInfo.ArgumentList.Add($"-p:LibGodotSetPublishDir=false");
            startInfo.ArgumentList.Add($"-p:LibGodotLibraryType={libGodotLibraryType}");

            if (ridOS == OSUtils.DotNetOS.Browser)
            {
                bool threadsEnabled = GetOption(ThreadSupport).As<bool>();
                startInfo.ArgumentList.Add("-p:GodotSdkImportsMicrosoftNetSdk=false");
                startInfo.ArgumentList.Add($"-p:WasmEnableThreads={(threadsEnabled ? "true" : "false")}");

                // Switching threads support breaks incrementalism https://github.com/dotnet/runtime/issues/98502.
                // Use separate outputs to deal with it. 
                string projectDir = ProjectSettings.GlobalizePath("res://");

                string baseOutputPath = Path.Join(projectDir, ".godot", "mono", "temp", "bin", threadsEnabled ? $"threads" : $"nothreads", new string(Path.DirectorySeparatorChar, 1));
                string outputPath = Path.Join(baseOutputPath, buildConfig, new string(Path.DirectorySeparatorChar, 1));
                string baseIntermediateOutputPath = Path.Join(projectDir, ".godot", "mono", "temp", "obj", threadsEnabled ? $"threads" : $"nothreads", new string(Path.DirectorySeparatorChar, 1));
                string intermediateOutputPath = Path.Join(baseIntermediateOutputPath, buildConfig, new string(Path.DirectorySeparatorChar, 1));

                startInfo.ArgumentList.Add($"-p:BaseOutputPath={baseOutputPath}");
                startInfo.ArgumentList.Add($"-p:OutputPath={outputPath}");
                startInfo.ArgumentList.Add($"-p:BaseIntermediateOutputPath={baseIntermediateOutputPath}");
                startInfo.ArgumentList.Add($"-p:IntermediateOutputPath={intermediateOutputPath}");
            }

            bool includeDebugSymbols = GetOption(IncludeDebugSymbolsName).As<int>() == 0 ? isDebug : GetOption(IncludeDebugSymbolsName).As<int>() == 1;
            startInfo.ArgumentList.Add($"-p:DebugType={(includeDebugSymbols ? "Full" : "None")}");
            startInfo.ArgumentList.Add($"-p:DebugSymbols={(includeDebugSymbols ? "true" : "false")}");

            if (ridOS == OSUtils.DotNetOS.Browser)
            {
                startInfo.ArgumentList.Add($"-p:WasmNativeDebugSymbols={(includeDebugSymbols ? "true" : "false")}");
                startInfo.ArgumentList.Add($"-p:WasmNativeStrip={(includeDebugSymbols ? "false" : "true")}");
            }

            startInfo.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = EditorInterface.Singleton.GetEditorLanguage().Replace('_', '-');
            if (OperatingSystem.IsWindows())
            {
                startInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
                startInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;
            }
            RemovePlatformVariable(startInfo.EnvironmentVariables);

            var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) => StdOutputReceived(e.Data);
            process.ErrorDataReceived += (_, e) => StdErrorReceived(e.Data);
            process.Start();
            process.WaitForExit();

            return;

            static void RemovePlatformVariable(System.Collections.Specialized.StringDictionary environmentVariables)
            {
                // EnvironmentVariables is case sensitive? Seriously?
                var platformEnvironmentVariables = new List<string>();

                foreach (string env in environmentVariables.Keys)
                {
                    if (env.Equals("PLATFORM", StringComparison.InvariantCultureIgnoreCase))
                        platformEnvironmentVariables.Add(env);
                }

                foreach (string env in platformEnvironmentVariables)
                    environmentVariables.Remove(env);
            }

            void StdOutputReceived(string? text)
            {
            }

            void StdErrorReceived(string? text)
            {
            }
        }

        void CopyNormalBuild()
        {
            string projectAssemblyName = GetExportPreset().GetProjectSetting("dotnet/project/assembly_name").As<string>();
            string appName = platform == OSUtils.Platforms.Windows ? $"{projectAssemblyName}.exe" : projectAssemblyName;

            {
                using Godot.FileAccess templateFile = Godot.FileAccess.Open(templatePath, Godot.FileAccess.ModeFlags.Write);
                templateFile.StoreBuffer(Godot.FileAccess.GetFileAsBytes(Path.Join(publishOutputDir, appName)));
                templateFile.Close();
            }

            string targetPath = path.GetBaseDir();
            using DirAccess? source = DirAccess.Open(publishOutputDir);
            using DirAccess? target = DirAccess.Open(targetPath);
            if (source is not null && target is not null)
            {
                foreach (string file in source.GetFiles())
                {
                    if (file == appName)
                        continue;

                    using Godot.FileAccess tfa = Godot.FileAccess.Open($"{targetPath}/{file}", Godot.FileAccess.ModeFlags.Write);
                    tfa.StoreBuffer(Godot.FileAccess.GetFileAsBytes($"{publishOutputDir}/{file}"));
                    tfa.Close();
                }
            }
        }

        void PackageWebTemplate()
        {
            string projectAssemblyName = GetExportPreset().GetProjectSetting("dotnet/project/assembly_name").As<string>();
            FileStream openStream = File.OpenRead(Path.Join(publishOutputDir, $"{projectAssemblyName}.staticwebassets.endpoints.json"));
            JsonNode endpoints = JsonSerializer.Deserialize<JsonNode>(openStream)
                ?? throw new SerializationException("DotNetLibGodot: Can't deserialize endpoints.");
            openStream.Dispose();

            string wasmAssetFile = "";
            foreach (var endpoint in endpoints["Endpoints"]?.AsArray() ?? [])
            {
                if (endpoint?["Route"]?.GetValue<string>() == "_framework/dotnet.native.wasm")
                {
                    wasmAssetFile = endpoint["AssetFile"]!.GetValue<string>();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(wasmAssetFile))
                throw new FileNotFoundException("DotNetLibGodot: Wasm asset file not found.");

            string destZip = Path.Join(publishOutputDir, "godot.web");
            ZipFile.ExtractToDirectory(Path.Join(publishOutputDir, "godot.web.zip"), destZip);

            CopyDirectory(Path.Join(publishOutputDir, "wwwroot", "_framework"), Path.Join(destZip, "_framework"), true);

            File.Move(Path.Join(destZip, wasmAssetFile), Path.Join(destZip, "godot.wasm"));

            File.Move(Path.Join(destZip, "godot.js"), Path.Join(publishOutputDir, "godot.temp.js"));
            File.Move(Path.Join(publishOutputDir, "GodotBrigde.js"), Path.Join(destZip, "godot.js"));

            using (var source = new StreamReader(Path.Join(publishOutputDir, "godot.temp.js")))
            using (var destination = File.AppendText(Path.Join(destZip, "godot.js")))
            {
                string? line = null;
                do
                {
                    line = source.ReadLine();
                    destination.WriteLine(line);
                } while (line is not null);
            }

            if (File.Exists(templatePath))
                File.Delete(templatePath);
            ZipFile.CreateFromDirectory(destZip, templatePath);
        }
    }

    public override void _ExportEnd()
    {
        foreach (var folder in tempFolders)
        {
            Directory.Delete(folder, recursive: true);
        }
        tempFolders.Clear();
    }

    private static void AddExceptionMessage(EditorExportPlatform platform, Exception exception)
    {
        string? exceptionMessage = exception.Message;
        if (string.IsNullOrEmpty(exceptionMessage))
        {
            exceptionMessage = $"Exception thrown: {exception.GetType().Name}";
        }

        platform.AddMessage(EditorExportPlatform.ExportMessageType.Error, "Export .NET Project", exceptionMessage);

        // We also print exceptions as we receive them to stderr.
        Console.Error.WriteLine(exception);
    }

    private static void CopyDirectory(string sourceDir, string destinationDir, bool recursive)
    {
        DirectoryInfo dir = new(sourceDir);

        if (!dir.Exists)
            throw new DirectoryNotFoundException($"Source directory not found: {dir.FullName}");

        DirectoryInfo[] dirs = dir.GetDirectories();
        Directory.CreateDirectory(destinationDir);

        foreach (FileInfo file in dir.GetFiles())
        {
            file.CopyTo(Path.Join(destinationDir, file.Name));
        }

        if (recursive)
        {
            foreach (DirectoryInfo subDir in dirs)
            {
                CopyDirectory(subDir.FullName, Path.Join(destinationDir, subDir.Name), true);
            }
        }
    }

    static string PathAddBackslash(string path)
    {
        path = path.TrimEnd();

        if (PathEndsWithDirectorySeparator())
            return path;

        return path + GetDirectorySeparatorUsedInPath();

        bool PathEndsWithDirectorySeparator()
        {
            if (path.Length == 0)
                return false;

            char lastChar = path[path.Length - 1];
            return lastChar == Path.DirectorySeparatorChar
                || lastChar == Path.AltDirectorySeparatorChar;
        }

        char GetDirectorySeparatorUsedInPath()
        {
            if (path.Contains(Path.AltDirectorySeparatorChar))
                return Path.AltDirectorySeparatorChar;

            return Path.DirectorySeparatorChar;
        }
    }
}
#pragma warning restore IDE0130 // Namespace does not match folder structure
#pragma warning restore IDE0079 // Remove unnecessary suppression
#endif
