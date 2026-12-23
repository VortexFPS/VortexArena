using System.Text.Json;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace FacadeLab;

// Cameras come from the checked survey. Fit a standing marker to a real floor
// once, before any treatment is drawn, then dolly and strafe past it.
static class Motion
{
    static readonly string[] Styles = ["tide","basalt","porcelain"];
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    static float[] V(Vector3 p) => [p.X,p.Y,p.Z];

    readonly record struct Frame(Vector3 Eye, Vector3 Target)
    {
        public Review View() => new(new DecorReviewView("survey","motion",Eye,Target));
    }

    sealed record Track(string Id, string Title, Vector3 Foot, Vector3 Side, Frame[] Frames);

    static Track Plan(string id, string title, Frame seed, TraceService traces)
    {
        var z = Vector3.UnitZ;
        var dir = Vector3.Normalize((seed.Target-seed.Eye) with { Z = 0 });
        var side = Vector3.Cross(dir,z);
        var box = new Entity { DpHitContentsMask = SuperContents.Solid | SuperContents.PlayerClip | SuperContents.Sky };
        bool Clear(Vector3 a, Vector3 b, float radius)
        {
            var r = Vector3.One * radius;
            var hit = traces.Trace(a,-r,r,b,MoveFilter.WorldOnly,box);
            return !hit.StartSolid && !hit.AllSolid && hit.Fraction >= .9999f;
        }
        // Prefer a level position ahead of the stair centre. Only the static
        // source world participates in selecting the position and camera path.
        foreach (float retreat in new[] { 0f, 48, 96, 144 })
        foreach (float along in new[] { 48f, 16, 80, 0, 112, -32, -64, 144, -104, -156, -228, -312, -384 })
        foreach (float offset in new[] { 0f, 28,-28,56,-56,88,-88 })
        foreach (float lift in new[] { 56f, 96, 16, 144 })
        {
            var a = seed.Target + along*dir + offset*side + lift*z;
            var b = a - z*192;
            var ground = traces.Trace(a,SpawnSystem.PlayerMins,SpawnSystem.PlayerMaxs,b,MoveFilter.WorldOnly,box);
            if (ground.StartSolid || ground.Fraction >= 1 || ground.PlaneNormal.Z < .70f) continue;
            var foot = ground.EndPos + z*(SpawnSystem.PlayerMins.Z+.25f);
            var centre = foot + z*36;
            var origin = seed.Eye - retreat*dir;
            if (Vector3.Dot(centre-origin,dir) < 96 || Vector3.Distance(origin,centre) < 118 ||
                Math.Abs(centre.Z-origin.Z) > 145 || !Clear(origin,centre,0)) continue;
            foreach (float width in new[] { 44f,-44,28,-28,14,-14 })
            {
                var start = origin - side * (width*.36f);
                var end = origin + side * width + dir*48;
                if (!Clear(start,end,3) || !Clear(start,centre,0) || !Clear(end,centre,0)) continue;
                var frames = new Frame[13];
                for (int i = 0; i < frames.Length; i++)
                {
                    float t = (float)i/(frames.Length-1);
                    var eye = Vector3.Lerp(start,end,t);
                    var aim = centre + side * ((t-.5f)*width*.68f);
                    frames[i] = new(eye,aim);
                }
                Console.WriteLine($"{id} foot {foot} eye {start} to {end}");
                return new(id,title,foot,side,frames);
            }
        }
        throw new InvalidDataException($"no clear camera path for {id}");
    }

    public static void Run(BspData bsp, string name, string dir)
    {
        var doc = BspToVmap.Import(bsp,name);
        var traces = new TraceService(VmapCollisionBuilder.BuildStaticWorld(doc));
        using var data = JsonDocument.Parse(File.ReadAllBytes("tools/FacadeLab/evidence/joins.json"));
        var views = data.RootElement.GetProperty(name).GetProperty("cameras").EnumerateObject()
            .ToDictionary(p => p.Name,p => new Frame(new(p.Value[0].Deserialize<float[]>()!),
                new(p.Value[1].Deserialize<float[]>()!)));
        List<Track> tracks = [Plan("stairs","Stair approach",views["stairs"],traces)];
        if (name == "runningman") tracks.Add(Plan("soffit","Low ceiling",views["soffit"],traces));
        if (name is "solarium" or "catharsis") tracks.Add(Plan("corner","Corner approach",views["corner"],traces));
        if (name == "atelier") tracks.Add(Plan("room","Sunlit deck",views["room"],traces));
        if (name == "fuse") tracks.Add(Plan("door","Door return",views["door"],traces));

        string dense = Path.Combine(dir,"reference");
        SightTest.Run(bsp,DecorMapInventory.Read(bsp),name,dir,Styles);
        var surveys = new List<object>();
        var arms = tracks.ToDictionary(t => t.Id,t => t.Frames.Select(_ => new Dictionary<string,object>()).ToArray());
        foreach (string style in Styles)
        {
            var raw = File.ReadAllBytes(Path.Combine(dense,style+".bin"));
            var compact = File.ReadAllBytes(Path.Combine(dir,style+".bin"));
            (Review Before, Review After) Draw(Frame f)
            {
                var before = f.View();
                var after = f.View();
                before.Draw(raw);
                after.Draw(compact);
                return (before,after);
            }
            foreach (var (id,f) in views)
            {
                var (before,after) = Draw(f);
                surveys.Add(new { id, style, delta = after.Difference(before) });
            }
            foreach (var t in tracks)
            for (int i = 0; i < t.Frames.Length; i++)
            {
                var f = t.Frames[i];
                var (before,after) = Draw(f);
                var figure = f.View();
                figure.Figure(t.Foot,t.Side);
                arms[t.Id][i].Add(style,after.Score(figure,before,dir,$"{t.Id}-{style}-{i:D2}.ppm"));
            }
        }
        var paths = tracks.Select(t => new { id=t.Id, title=t.Title, foot=V(t.Foot), side=V(t.Side),
            frames=t.Frames.Select((f,i) => new { eye=V(f.Eye),target=V(f.Target),arms=arms[t.Id][i] }) });
        File.WriteAllText(Path.Combine(dir,"motion.json"),JsonSerializer.Serialize(new { name,paths,surveys },Options));
    }
}
