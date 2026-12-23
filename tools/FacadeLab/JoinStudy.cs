using VortexArena.Common.Framework;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace FacadeLab;

static class JoinStudy
{
    static readonly string[] Arms = ["previous","tide","basalt","porcelain"];
    static readonly JsonSerializerOptions Options = new() { IncludeFields = true, WriteIndented = true };

    public static void Run(BspData bsp, string name, string dir, string? bspHash = null)
    {
        bool tour = bspHash != null;
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.GetFiles("tools/FacadeLab/Capture"))
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), true);
        var doc = BspToVmap.Import(bsp,name);
        var world = VmapCollisionBuilder.BuildStaticWorld(doc);
        string hash = Checks.CollisionHash(world);
        var traces = new TraceService(world);
        var map = MapInterpreter.Interpret(doc);
        var probes = new Probes(map,traces);
        var inventory = DecorMapInventory.Read(bsp);
        var theme = DecorThemeCatalog.LoadFromDirectories(["data/decor/themes"]).Packs.Single(t => t.Id == "tideglass");
        DecorReviewSettings.Configure(doc,theme);
        var views = DecorReviewViews.Select(new DecorFieldSampler(doc,map)).ToList();
        if (name == "finalrage")
        {
            views.Add(new("landing","stair",new(855,433,113),new(1014,314,133)));
            views.Add(new("descent","stair",new(896,161,174),new(943,423,93)));
        }
        if (name == "runningman")
            views.Add(new("soffit","head change",new(28,-374,-316),new(-62,-535,-258)));
        var oldSkip = new HashSet<int>();
        var risers = new HashSet<int>();
        var oldFlights = FlightFit.Read(inventory,risers);
        var old = tour ? [] : Contours.Read(bsp,inventory,oldSkip,risers);
        var sw = Stopwatch.StartNew();
        var skip = new HashSet<int>();
        var flights = StairGuide.Read(bsp,inventory);
        var anchors = new Dictionary<(Wall,float),Vector3>();
        var runs = Contours.Read(bsp,inventory,skip,risers,anchors);
        var plan = new JoinPlan(runs,flights,anchors,traces);
        var planMs = sw.Elapsed.TotalMilliseconds;
        Checks.Require(!skip.Overlaps(risers), "claimed risers");
        if (name == "fuse") Checks.Require(risers.Contains(2719), "unreserved Fuse top riser");
        if (name == "finalrage")
        {
            // Both walls must contain the original incline and both landing
            // levels, even if a newly detected flight changes the subdivision.
            foreach (int x in new[] { 832, 1024 })
            {
                var side = plan.Spans.Single(s => Math.Abs(s.Run.Wall.X) == 65536 &&
                    s.Run.Wall.D == (x == 832 ? x : -x) * 16 &&
                    s.Run.Nodes.Any(p => Math.Abs(p.X) == 384 && p.Foot == 64) &&
                    s.Run.Nodes.Any(p => Math.Abs(p.X) == 256 && p.Foot == 128));
                Checks.Require(side.Depth >= 4 && side.Run.Nodes.Where(p => Math.Abs(p.X) is >= 256 and <= 384)
                    .All(p => p.Head == 256 && p.Foot == 256-Math.Abs(p.X)/2), "Final Rage stair profile");
            }
        }
        AddCorners(plan,views,traces);
        var shots = new List<object>();
        var log = new List<object>();
        var styles = new List<object>();
        var limited = new HashSet<int>();
        foreach (string arm in Arms.Skip(tour ? 1 : 0))
        {
            sw.Restart();
            DecorMeshData mesh;
            int checks = 0, caps = 0;
            bool control = arm == "previous";
            if (control)
            {
                var previous = new Reveals(traces,false);
                previous.Build(old,oldFlights,name == "finalrage");
                mesh = previous.Mesh;
            }
            else
            {
                var casing = new Casing(plan,arm,simplify: tour);
                casing.Build();
                checks = casing.Checked;
                caps = casing.Caps;
                mesh = casing.Mesh;
            }
            var wallMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var paving = Paving.Build(bsp,inventory,arm != "porcelain",probes,limited,finish: control ? "tide" : arm);
            var floorMs = sw.Elapsed.TotalMilliseconds;
            Checks.Require(paving.ValidateGeometry(out var error), "invalid floor " + error);
            string file = Path.Combine(dir, arm+".bin");
            using (var scene = new SceneFile(file))
            {
                scene.Static(bsp,inventory,control ? oldSkip : skip,risers);
                scene.Add(mesh,true);
                scene.Add(paving,false);
            }
            using var src = File.OpenRead(file);
            string digest = Convert.ToHexString(SHA256.HashData(src)).ToLowerInvariant();
            styles.Add(new { name = arm, digest, vertices = mesh.VertexCount, walls = mesh.TriangleCount,
                floors = paving.TriangleCount, checks, caps, wallMs, floorMs });
            log.Add(new { arm, digest, walls = mesh.TriangleCount, floors = paving.TriangleCount,
                checks, caps, wallMs, floorMs });
            foreach (var view in views)
            {
                float[] V(Vector3 p) => [p.X,p.Y,p.Z];
                shots.Add(new { mesh = arm+".bin", path = $"{name}-{view.Kind}-{arm}.png",
                    eye = V(view.Eye), target = V(view.Target), fov = 76 });
            }
            Console.WriteLine($"{name} {arm} {mesh.TriangleCount} walls {paving.TriangleCount} floor {checks} connected strips");
        }
        Checks.Require(hash == Checks.CollisionHash(VmapCollisionBuilder.BuildStaticWorld(doc)), "changed collision");
        File.WriteAllText(Path.Combine(dir,"study.json"),JsonSerializer.Serialize(new { shots },Options));
        if (tour)
        {
            File.WriteAllText(Path.Combine(dir,"tour.json"),JsonSerializer.Serialize(new { name, bspHash, styles },Options));
        }
        int partial = plan.Joints.Count(j => j.Top ? j.From.At.Foot != j.To.At.Foot : j.From.At.Head != j.To.At.Head);
        var fitted = plan.Spans.Where(p => p.Fitted).Select(p => new { p.Run.Wall, p.Run.Nodes });
        File.WriteAllText(Path.Combine(dir,"joins.json"),JsonSerializer.Serialize(new { name, seed = 47, hash,
            planMs, spans = runs.Count, risers = risers.Count, limited = limited.Order(), fitted,
            joints = plan.Joints.Count, lower = plan.Joints.Count(j => !j.Top), partial,
            turns = plan.Joints.Count(j => j.Dot < .9999f), flat = plan.Joints.Count(j => j.Limit == 0),
            plan.Ambiguous, plan.Unsupported, log },Options));
    }

    static void AddCorners(JoinPlan plan, List<DecorReviewView> views, TraceService traces)
    {
        // Inspect a real shared vertical edge near a player-sized clear zone.
        var candidates = plan.Joints.Where(j => !j.Top && j.Dot < .99f && j.Limit > 0 &&
                Math.Min(j.From.At.Height,j.To.At.Height) > 84)
            .OrderByDescending(j => Math.Min(j.From.Run.Length,j.To.Run.Length));
        foreach (var j in candidates)
        {
            var target = j.From.XY + Vector3.UnitZ * (j.From.At.Foot + 36);
            var dir = Vector3.Normalize(j.Bisector);
            foreach (float dist in new[] { 112, 80, 62 })
            {
                var eye = target + dist*dir + Vector3.UnitZ*14;
                bool Clear(Vector3 end)
                {
                    var ray = traces.Trace(eye,default,default,end,MoveFilter.WorldOnly,null);
                    return !ray.StartSolid && ray.Fraction >= .999f;
                }
                if (!Clear(target+dir*2) || !Clear(eye-Vector3.UnitZ*40) ||
                    !Clear(eye+Vector3.UnitZ*16)) continue;
                views.Add(new("mitre","joined edge",eye,target));
                return;
            }
        }
    }

    // Solve on a fresh import so geometry and cameras in the lab cannot affect
    // the reference. Only the original four maps have archived stream hashes.
    static void Baseline(BspData bsp, DecorMapInventory inventory, string name, string dir)
    {
        var doc = BspToVmap.Import(bsp,name);
        var map = MapInterpreter.Interpret(doc);
        var theme = DecorThemeCatalog.LoadFromDirectories(["data/decor/themes"]).Packs.Single(t => t.Id == "tideglass");
        DecorReviewSettings.Configure(doc,theme);
        var watch = Stopwatch.StartNew();
        var solution = DecorSolver.Solve(doc,map,theme);
        double solveMs = watch.Elapsed.TotalMilliseconds;
        Checks.Require(solution.Seed == 47, "reference seed");
        string file = Path.Combine(dir,"baseline.bin");
        using (var scene = new SceneFile(file))
        {
            scene.Static(bsp,inventory,null,null);
            foreach (var piece in solution.Pieces) scene.Piece(piece);
        }
        using var src = File.OpenRead(file);
        var digest = Convert.ToHexString(SHA256.HashData(src)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(dir,"baseline.json"),JsonSerializer.Serialize(new {
            solution.Seed, solution.SolutionFingerprint, solution.Fairness.Passed, digest, solveMs
        },Options));
    }

    public static void Audit(BspData bsp,string name,string dir,bool preview)
    {
        var inventory = DecorMapInventory.Read(bsp);
        string[] treatments = preview ? ["tide"] : ["baseline", ..Arms];
        if (!preview)
        {
            Baseline(bsp,inventory,name,dir);
            SightTest.Run(bsp,inventory,name,dir,treatments);
        }
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"study.json")));
        var log = new List<object>();
        foreach (var shot in manifest.RootElement.GetProperty("shots").EnumerateArray()
            .Where(s => s.GetProperty("mesh").GetString() == "tide.bin"))
        {
            Vector3 Read(string key) => new(shot.GetProperty(key).Deserialize<float[]>()!);
            var id = shot.GetProperty("path").GetString()!.Split('-')[1];
            var camera = new DecorReviewView("survey",id,Read("eye"),Read("target"));
            var reference = new Review(camera);
            reference.ShellGeometry(bsp,inventory);
            foreach (string arm in treatments)
            {
                var review = new Review(camera);
                var depth = review.CompareSection(Path.Combine(dir,arm),reference,true);
                if (arm is "baseline" or "tide" || id is "mitre" or "stairs")
                    review.Preview(Path.Combine(dir,$"{name}-{id}-{arm}"));
                log.Add(new { id,arm,depth });
            }
        }
        File.WriteAllText(Path.Combine(dir,preview ? "preview.json" : "depth.json"),JsonSerializer.Serialize(log,Options));
    }
}
