using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Vx;

/// <summary>
/// The bootstraps run this in a short-lived process so Windows releases vx.dll before a rebuild.
/// Track the SDK-style projects used by vx, including analyzer references. Comparing only vx.dll's
/// timestamp misses library-only edits even after rebuilding, since the runner may not be recompiled.
/// </summary>
internal static class RunnerInputs
{
    internal static int Check(string project, bool record)
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, "..", ".."));
        string output = AppContext.BaseDirectory;
        string stamp = Path.Combine(output, "vx.inputs.sha256");
        if (!record && !File.Exists(stamp)) return 1;

        var inputs = new SortedSet<string>(StringComparer.Ordinal);
        void Visit(string path)
        {
            path = Path.GetFullPath(path);
            if (!inputs.Add(path)) return;
            string directory = Path.GetDirectoryName(path)!;
            AddSources(directory);
            foreach (var item in XDocument.Load(path).Descendants("ProjectReference"))
            {
                string? include = (string?)item.Attribute("Include");
                if (include != null)
                    Visit(Path.Combine(directory, include.Replace('\\', '/')));
            }
        }
        void AddSources(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs")) inputs.Add(file);
            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                if (Path.GetFileName(sub) is "obj" or "bin" || File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                AddSources(sub);
            }
        }

        Visit(project);
        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config" })
            if (File.Exists(Path.Combine(root, name))) inputs.Add(Path.Combine(root, name));

        // Also notice a missing copied dependency, or an intervening manual build in this output directory.
        foreach (var file in Directory.EnumerateFiles(output, "*.dll")) inputs.Add(file);
        var signature = new StringBuilder();
        foreach (string file in inputs)
        {
            var info = new FileInfo(file);
            signature.Append(Path.GetRelativePath(root, file)).Append('\t').Append(info.Length)
                .Append('\t').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature.ToString())));
        if (!record) return File.ReadAllText(stamp) == digest ? 0 : 1;
        File.WriteAllText(stamp, digest);
        return 0;
    }
}
