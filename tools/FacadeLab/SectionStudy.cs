using System.Diagnostics;
using System.Text.Json;

namespace FacadeLab;

static class SectionStudy
{
    const string Lab = "tools/FacadeLab";
    record Camera(string Kind, Vector3 Eye, Vector3 Target);
    static readonly JsonSerializerOptions Options = new() { IncludeFields = true, WriteIndented = true };

    public static void Inspect(BspData bsp, string name, string dir)
    {
        var inventory = DecorMapInventory.Read(bsp);
        SightTest.Run(bsp, inventory, name, dir);
        var shots = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "study.json"))).RootElement.GetProperty("shots");
        var log = new List<object>();
        foreach (var shot in shots.EnumerateArray().Where(s => s.GetProperty("mesh").GetString() == "stone.bin"))
        {
            Vector3 Read(string field) => new(shot.GetProperty(field).Deserialize<float[]>()!);
            string path = Path.GetFileNameWithoutExtension(shot.GetProperty("path").GetString()!);
            var view = new DecorReviewView("survey", path, Read("eye"), Read("target"));
            var original = new Review(view);
            original.ShellGeometry(bsp, inventory);
            var review = new Review(view);
            var depth = review.CompareSection(Path.Combine(dir, "stone"), original);
            review.Preview(Path.Combine(dir, path));
            Console.WriteLine($"{path} {depth}");
            log.Add(new { path, depth });
        }
        File.WriteAllText(Path.Combine(dir,"depth.json"), JsonSerializer.Serialize(log, Options));
    }

    public static void Run(BspData bsp, string name, string dir, bool compare)
    {
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.GetFiles(Path.Combine(Lab, "Capture")))
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), true);
        var doc = BspToVmap.Import(bsp, name);
        var world = VmapCollisionBuilder.BuildStaticWorld(doc);
        var hash = Checks.CollisionHash(world);
        var inventory = DecorMapInventory.Read(bsp);
        var previous = JsonDocument.Parse(File.ReadAllText($"{Lab}/evidence/{name}.json")).RootElement;
        Checks.Require(hash == previous.GetProperty("collisionHash").GetString(), "control collision hash");
        var views = previous.GetProperty("cameras").Deserialize<Camera[]>(Options)!
            .Where(v => v.Kind is "stairs" or "room" or "door" or "corner").ToList();
        if (name == "finalrage")
        {
            views.Add(new("descent", new(896, 161, 174), new(943, 423, 93)));
            views.Add(new("landing", new(855, 433, 113), new(1014, 314, 133)));
        }
        var shots = new List<object>();
        var log = new List<object>();
        var watch = Stopwatch.StartNew();
        var replaced = new HashSet<int>();
        var risers = new HashSet<int>();
        var flights = FlightFit.Read(inventory, risers);
        var elevations = Contours.Read(bsp, inventory, replaced, risers);
        Checks.Require(!replaced.Overlaps(risers), "tall stair fronts claimed by wall treatment");
        if (name == "fuse") Checks.Require(risers.Contains(2719), "unreserved Fuse top riser");
        var extractionMs = watch.Elapsed.TotalMilliseconds;
        var traces = new TraceService(world);
        var map = MapInterpreter.Interpret(doc);
        var probes = new Probes(map, traces);
        var limited = new HashSet<int>();
        if (compare)
        {
            var theme = DecorThemeCatalog.LoadFromDirectories(["data/decor/themes"]).Packs.Single(t => t.Id == "tideglass");
            DecorReviewSettings.Configure(doc, theme);
            var baseline = DecorSolver.Solve(doc, map, theme);
            Checks.Require(baseline.SolutionFingerprint == previous.GetProperty("baseline").GetProperty("SolutionFingerprint").GetString(), "control mismatch");
            using var original = Open("baseline");
            using var plaques = Open("previous");
            foreach (var p in baseline.Pieces)
            {
                original.Piece(p);
                if (!Shell.Replace(p)) plaques.Piece(p);
            }
            var lines = File.ReadLines($"{Lab}/evidence/{name}.tsv").Skip(1).Select(line => line.Split('\t')).ToList();
            SpanSite Parse(string[] line)
            {
                int[] a = line[0].Split('/').Skip(1).Select(int.Parse).ToArray();
                return new(new(a[0],a[1],a[2]),a[3],a[4],a[5],a[6],int.Parse(line[1]),line[2].Split(','));
            }
            var sites = lines.Select(Parse).ToList();
            for (int i = 0; i < sites.Count; i++)
            {
                var s = sites[i];
                bool accent = !sites.Any(t => Vector3.DistanceSquared(t.Center, s.Center) < 320 * 320 &&
                    (t.Width * t.Height > s.Width * s.Height ||
                     t.Width * t.Height == s.Width * s.Height && string.CompareOrdinal(t.Key, s.Key) < 0));
                plaques.Piece(new Observatory(s, accent).Build(lines[i][3]));
            }
        }

        foreach (string arm in name == "finalrage" ? new[] { "hand", "stone", "metal" } : new[] { "stone", "metal" })
        {
            watch.Restart();
            var reveals = new Reveals(traces, arm == "hand");
            reveals.Build(elevations, flights, name == "finalrage");
            double wallMs = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var paving = Paving.Build(bsp, inventory, arm != "metal", probes, limited);
            double pavingMs = watch.Elapsed.TotalMilliseconds;
            Checks.Require(paving.ValidateGeometry(out var reason), "paving " + reason);
            using var scene = Open(arm, replaced);
            scene.Add(reveals.Mesh, true);
            scene.Add(paving, false);
            Console.WriteLine($"{name} {arm} {reveals.Runs} elevations, {reveals.Slopes} sloping, {reveals.Thin} thin, walls {reveals.Mesh.TriangleCount}, paving {paving.TriangleCount}, total {scene.Count}");
            log.Add(new { arm, reveals.Runs, reveals.Slopes, reveals.Flat, reveals.Thin, reveals.StairSides, reveals.Fitted,
                wallMs, pavingMs, walls = reveals.Mesh.TriangleCount, floors = paving.TriangleCount, scene.Count,
                wallHash = reveals.Mesh.ComputeGeometryHash(), floorHash = paving.ComputeGeometryHash(), reveals.Paths });
        }
        Checks.Require(hash == Checks.CollisionHash(VmapCollisionBuilder.BuildStaticWorld(doc)), "modified collision");
        File.WriteAllText(Path.Combine(dir, "study.json"), JsonSerializer.Serialize(new { shots }, Options));
        File.WriteAllText(Path.Combine(dir, "stats.json"), JsonSerializer.Serialize(new
            { name, hash, replaced = replaced.Count, risers = risers.Order(), limited = limited.Order(), extractionMs, log }, Options));

        SceneFile Open(string arm, HashSet<int>? skip = null)
        {
            float[] XYZ(Vector3 v) => [v.X,v.Y,v.Z];
            string mesh = arm + ".bin";
            foreach (var v in views)
            {
                shots.Add(new { mesh, path = $"{name}-{v.Kind}-{arm}.png", eye = XYZ(v.Eye), target = XYZ(v.Target), fov = 76 });
            }
            var file = new SceneFile(Path.Combine(dir, mesh));
            file.Static(bsp, inventory, skip, skip == null ? null : risers);
            return file;
        }
    }
}

// Standalone capture format. RGB is sRGB pigment. Fourth channel is emission.
sealed class SceneFile : IDisposable
{
    readonly BinaryWriter writer;
    public int Count { get; private set; }
    public SceneFile(string path) : this(File.Create(path)) { }

    public SceneFile(Stream stream)
    {
        writer = new BinaryWriter(stream);
        writer.Write(0);
    }

    public void Dispose()
    {
        writer.Seek(0, SeekOrigin.Begin);
        writer.Write(Count);
        writer.Dispose();
    }

    void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector4 tint)
    {
        void Put(Vector3 v)
        {
            writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z);
            writer.Write(tint.X); writer.Write(tint.Y); writer.Write(tint.Z); writer.Write(tint.W);
        }
        Put(a); Put(b); Put(c);
        Count++;
    }

    public void Static(BspData bsp, DecorMapInventory inventory, HashSet<int>? skip, HashSet<int>? risers)
    {
        foreach (var face in inventory.Faces)
        {
            if (face.Model != 0 || face.Role is "NoDraw" or "Clip" or "Trigger" or "Sky" or "Glass"
                || skip?.Contains(face.Index) == true) continue;
            var f = bsp.Faces[face.Index];
            Vector4 col = face.Role switch
            {
                "Floor" => new(.48f,.54f,.54f,0),
                "Ceiling" => new(.32f,.37f,.42f,0),
                "Curve" or "Mesh" => new(.40f,.47f,.50f,0),
                "Slope" => new(.28f,.36f,.39f,0),
                "Wall" when face.Max.Z - face.Min.Z < 24 || risers?.Contains(face.Index) == true => new(.30f,.36f,.38f,0),
                _ => new(.68f,.65f,.58f,0)
            };
            if (f.Type == BspFaceType.Patch)
            {
                var patch = BezierPatch.Tessellate(f, bsp.Vertices, 4);
                if (patch == null) continue;
                Vector3 P(int i) => patch.Vertices[patch.Indices[i]].Position;
                for (int j = 0; j + 2 < patch.Indices.Count; j += 3) Triangle(P(j),P(j+1),P(j+2),col);
            }
            else
            {
                Vector3 P(int i) => bsp.Vertices[f.FirstVertex + bsp.Triangles[f.FirstIndex + i]].Position;
                for (int j = 0; j + 2 < f.IndexCount; j += 3) Triangle(P(j),P(j+1),P(j+2),col);
            }
        }
    }

    public void Piece(DecorSolvedPiece p) => Add(p.Mesh, false, p);

    public void Add(DecorMeshData m, bool emission, DecorSolvedPiece? p = null)
    {
        Vector3 V(int i) => m.Vertices[m.Indices[i]];
        for (int i = 0; i < m.Indices.Count; i += 3)
        {
            var color = m.Colors[m.Indices[i]];
            if (p != null && p.ProfileOrModuleId != "observatory")
            {
                if (p.IsSoft) color = new(.25f,.46f,.32f,0);
                else if (color.W == 0) color = new(.40f,.88f,.82f,.6f);
                else color *= p.TargetClass == DecorTargetClass.Panel ?
                    new Vector4(.9f,.75f,.55f,0) : new Vector4(.67f,.47f,.31f,0);
            }
            else if (!emission) color.W = 0;
            Triangle(V(i),V(i+1),V(i+2),color);
        }
    }
}
