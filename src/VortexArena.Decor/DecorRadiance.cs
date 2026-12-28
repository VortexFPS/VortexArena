using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using VortexArena.Formats;
using VortexArena.Formats.Vmap;
using VortexArena.Formats.Lighting;

namespace VortexArena.Decor;

/// <summary>Low frequency, linear HDR surroundings. One latitude strip per site.
/// The diffuse bake is already visibility-tested. Sample that on the ray hit and
/// add the much brighter finite emitters so reflections survive rough filtering.</summary>
public sealed record DecorRadiance(IReadOnlyList<DecorRoomLight.Capture> Sites, int Width, float[] Rgba)
{
    private readonly record struct Face(int Batch, int First);
    private readonly record struct Lamp(Vector3 Direction, float Threshold, Vector3 Flux);

    // An optional bake of just the HDR texels. Derive sites and dimensions from the
    // loaded floor mesh, so even a malformed blob cannot choose sizes or probe positions.
    public const string Blob = "decor.radiance";
    private const int Version = 2;
    private const int DigestBytes = 32;
    private static int WidthFor(int quality) => quality > 1 ? 128 : 96;

    private static byte[] Digest(VmapBakedCache cache, DecorSolution solution, int quality, ReadOnlySpan<byte> data)
    {
        using var hash = new BufferedHash();
        hash.AppendData(Encoding.UTF8.GetBytes($"{cache.DocumentHash}/{solution.SolutionFingerprint}/{quality}"));
        hash.AppendData(data);
        return hash.GetHashAndReset();
    }

    public static void Bake(VmapBakedCache cache, IReadOnlyList<DecorSkinBatch> skins, DecorSolution solution, int quality)
    {
        cache.Blobs.Remove(Blob);
        cache.BlobVersions.Remove(Blob);
        if (Build(skins, solution, quality) is { } capture)
            Write(cache, capture, solution, quality);
    }

    public static void Write(VmapBakedCache cache, DecorRadiance capture, DecorSolution solution, int quality)
    {
        cache.Blobs.Remove(Blob);
        cache.BlobVersions.Remove(Blob);
        if (quality <= 0 || capture.Rgba.Length == 0 || capture.Width != WidthFor(quality)) return;
        byte[] bytes = new byte[DigestBytes + capture.Rgba.Length * sizeof(float)];
        for (int i = 0; i < capture.Rgba.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(DigestBytes + i * sizeof(float)), capture.Rgba[i]);
        Digest(cache, solution, quality, bytes.AsSpan(DigestBytes)).CopyTo(bytes, 0);
        cache.SetBlob(Blob, bytes, Version);
    }

    public static DecorRadiance? Read(VmapBakedCache? cache, IReadOnlyList<DecorSkinBatch> skins,
        DecorSolution solution, int quality)
    {
        if (quality <= 0 || cache == null || cache.GetBlobVersion(Blob) != Version ||
            !cache.TryGetBlob(Blob, out byte[]? bytes)) return null;
        var sites = DecorRoomLight.Reflections(skins, quality);
        int width = WidthFor(quality);
        int count = width * (width / 2) * sites.Count * 4;
        if (count == 0 || bytes.Length != DigestBytes + count * sizeof(float)) return null;
        var data = bytes.AsSpan(DigestBytes);
        if (!bytes.AsSpan(0, DigestBytes).SequenceEqual(Digest(cache, solution, quality, data))) return null;
        var values = new float[count];
        for (int i = 0; i < count; i++)
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(i * sizeof(float)));
            if (!float.IsFinite(value) || value < 0 || value > 65504) return null;
            values[i] = value;
        }
        return new(sites, width, values);
    }

    public static DecorRadiance? Build(IReadOnlyList<DecorSkinBatch> skins, DecorSolution solution, int quality)
    {
        var sites = DecorRoomLight.Reflections(skins,quality);
        if (sites.Count == 0) return null;
        var faces = new List<Face>();
        IEnumerable<LightTrace.Triangle> Surfaces()
        {
            for (int b=0; b<skins.Count; b++)
            {
                var m = skins[b].Skin;
                var v = m.VerticesQuake;
                var idx = m.Indices;
                for (int j=0; j+2<idx.Count; j+=3)
                {
                    faces.Add(new(b,j));
                    yield return new(v[idx[j]],v[idx[j+1]],v[idx[j+2]],faces.Count-1);
                }
            }
            // Only the luminous insert itself, never its compound bounding box.
            foreach (var piece in solution.Pieces)
            {
                if (piece.TargetClass is not (DecorTargetClass.Panel or DecorTargetClass.WallField)) continue;
                var m = piece.Mesh;
                var idx = m.Indices;
                if (m.Colors.Count != m.Vertices.Count) continue;
                for (int j=0; j+2<idx.Count; j+=3)
                {
                    float tag = m.Colors[idx[j]].W;
                    int pane = Math.Abs(tag-.4375f)<.001f ? -1 : Math.Abs(tag-.5625f)<.001f ? -2 :
                        Math.Abs(tag-.625f)<.001f ? -3 : Math.Abs(tag-.5625f)<.04f ? -4 : 0;
                    if (pane<0)
                        yield return new(m.Vertices[idx[j]],m.Vertices[idx[j+1]],m.Vertices[idx[j+2]],pane);
                }
            }
        }
        var trace = new LightTrace(Surfaces());
        int width = WidthFor(quality);
        int height = width/2;
        var texels = new float[width*height*sites.Count*4];
        var sky = solution.EffectiveVariant.AmbientColor;
        sky = Vector3.Lerp(new(.64f,.78f,1), sky, .26f)*1.85f;

        var tones = skins.Select(Tone).ToArray();

        Vector3 Lookup(LightTrace.Hit hit)
        {
            if (hit.Payload is -2 or -4 && solution.Joinery is "stone_keep" or "infernal" or "elder_runic")
                return new(1.35f,.31f,.074f);
            if (hit.Payload==-1) return new(.24f,.93f,.46f);
            if (hit.Payload==-2) return new(1.34f,.51f,1.94f);
            if (hit.Payload==-3) return new(1.14f,.52f,.19f);
            if (hit.Payload==-4) return new(.54f,.26f,.92f);
            var (b,j) = faces[hit.Payload];
            var page = skins[b];
            if (page.LightingRgba is not { } tex || page.Size==0) return new(.055f);
            var m = page.Skin;
            var uv = m.Uv2[m.Indices[j]]*(1-hit.U-hit.V)+m.Uv2[m.Indices[j+1]]*hit.U+m.Uv2[m.Indices[j+2]]*hit.V;
            int x = Math.Clamp((int)(uv.X*page.Size),0,page.Size-1);
            int y = Math.Clamp((int)(uv.Y*page.Size),0,page.Size-1);
            int k = 4*(x+page.Size*y);
            // Light picks up the paint it bounces off. A cream wall and an oxblood one fill a room differently.
            return (new Vector3(tex[k],tex[k+1],tex[k+2])+new Vector3(tex[k+3]*.2f))/255*tones[b];
        }
        var emitters = solution.Lights.Concat(DecorRoomLight.Spill(solution.Pieces)).ToArray();
        Parallel.For(0, sites.Count,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
            index =>
        {
            var c = sites[index].Position;
            var lamps = new List<Lamp>();
            foreach (var source in emitters.OrderBy(l=>Vector3.DistanceSquared(c,l.Position)))
            {
                if (source.SourceKind==DecorLightSourceKind.FairnessFill || source.Intensity<=0) continue;
                Vector3 delta = source.Position-c;
                float distance = delta.Length();
                if (distance < 4 || distance>1340 || trace.Blocked(c,delta/distance,distance-3)) continue;
                float angular = Math.Clamp(22/distance,.046f,.16f);
                var flux = source.Color * (14*Math.Min(1.6f,source.Intensity)*Math.Clamp(490/distance,.12f,1));
                lamps.Add(new(delta/distance,1-angular*angular*.5f,flux));
                if (lamps.Count>=24) break;
            }
            for (int y=0; y<height; y++)
            {
                float lat = MathF.PI*((y+.5f)/height-.5f);
                for (int x=0; x<width; x++)
                {
                    float lon = MathF.Tau*((x+.5f)/width-.5f);
                    var d = new Vector3(MathF.Cos(lon)*MathF.Cos(lat),MathF.Sin(lon)*MathF.Cos(lat),MathF.Sin(lat));
                    var energy = trace.Trace(c,d,2400,out var hit) ? Lookup(hit) : sky*Math.Clamp(d.Z+.14f,0,1);
                    foreach (var lamp in lamps)
                    {
                        float w = Vector3.Dot(d,lamp.Direction)-lamp.Threshold;
                        if (w>0) energy += lamp.Flux*(w/(1-lamp.Threshold));
                    }
                    int k = ((index*height+y)*width+x)*4;
                    texels[k] = energy.X;
                    texels[k+1] = energy.Y;
                    texels[k+2] = energy.Z;
                    texels[k+3] = hit.Distance>0 ? Math.Clamp(hit.Distance,60,1024) : 1024;
                }
            }
        });
        return new(sites,width,texels);
    }

    /// <summary>Diffuse reflectance of a painted surface, linear.</summary>
    private static Vector3 Tone(DecorSkinBatch page)
    {
        var finish = page.Runs.Length > 0 ? page.Runs[0].Finish : default;
        var role = page.Runs.Length > 0 ? page.Runs[0].SurfaceRole : SurfaceRole.WallMain;
        var paint = role is SurfaceRole.Floor or SurfaceRole.Ceiling or SurfaceRole.Ramp or SurfaceRole.StairTread
            ? finish.Floor*.7f+finish.Tile*.3f : finish.Wall;
        if (paint == Vector3.Zero) return new(.51f);
        return Vector3.Min(new Vector3(.12f)+.95f*paint, new(.8f));
    }
}
