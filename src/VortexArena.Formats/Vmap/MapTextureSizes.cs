using VortexArena.Formats.Images;
using VortexArena.Formats.Materials;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Vmap;

/// <summary>Resolve classic texel offsets against the mounted shader images. The
/// cache belongs to one import so changing mounts never leaves stale dimensions.</summary>
public sealed class MapTextureSizes
{
    private readonly VirtualFileSystem _files;
    private readonly IList<string>? _warnings;
    private byte[]? _buffer;
    private readonly Func<string, ShaderDef?> _shader;
    private readonly Dictionary<string, (int, int)> _sizes = new(StringComparer.OrdinalIgnoreCase);

    public MapTextureSizes(VirtualFileSystem files, Func<string, ShaderDef?>? shader = null, IList<string>? warnings = null)
    {
        _files = files;
        _warnings = warnings;
        if (shader != null) _shader = shader;
        else
        {
            // Same script precedence as AssetSystem, including the first definition winning.
            var scripts = files.Find("scripts/", "shader").OrderBy(files.IsModPackFile).ThenBy(p => p, StringComparer.Ordinal).Select(files.ReadText);
            var definitions = Q3ShaderParser.ParseFiles(scripts);
            _shader = name => definitions.GetValueOrDefault(name);
        }
    }

    public (int Width, int Height) Resolve(string material)
    {
        string name = AssetPaths.StripImageExtension(material);
        if (!name.StartsWith("textures/", StringComparison.OrdinalIgnoreCase)) name = "textures/" + name;
        if (_sizes.TryGetValue(name, out var size)) return size;
        var def = _shader(name);
        // A missing qer_editorimage must not hide the actual diffuse stage.
        foreach (var candidate in new[] { ShaderPreview.ImageName(name, def), ShaderPreview.DiffuseName(name, def), name })
        {
            try
            {
                if (candidate == null || _files.ResolveImage(candidate) is not { } path) continue;
                int length = _files.ReadBytesInto(path, ref _buffer);
                if (ImageHeader.TryReadImageSize(_buffer.AsSpan(0, length), out int width, out int height))
                    return _sizes[name] = (width, height);
            }
            catch (AssetParseException ex)
            {
                _warnings?.Add($"Image dimensions unavailable for {candidate}. {ex.Message}");
            }
        }
        return _sizes[name] = (MapSourceReader.DefaultTextureSize, MapSourceReader.DefaultTextureSize);
    }
}
