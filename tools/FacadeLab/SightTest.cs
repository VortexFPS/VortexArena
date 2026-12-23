namespace FacadeLab;

// Compare rendered first hits along the same collision-clear segments used
// for the layout study. A ray may already meet a non-solid source triangle.
static class SightTest
{
    static float[] FirstHits(Probes probes, byte[] raw)
    {
        var rays = probes.Rays.ToArray();
        var result = rays.Select(r => r.Delta.Length()).ToArray();
        var data = System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(raw.AsSpan(4));
        Checks.Require(BitConverter.ToInt32(raw) * 21 == data.Length, "incomplete triangle stream");
        for (int i = 0; i < data.Length; i += 21)
        {
            Vector3 a = new(data[i..]), b = new(data[(i+7)..]), c = new(data[(i+14)..]);
            float low = Math.Min(a.Z, Math.Min(b.Z, c.Z));
            float high = Math.Max(a.Z, Math.Max(b.Z, c.Z));
            if (low == high) continue;
            var ab = b - a;
            var ac = c - a;
            for (int j = 0; j < rays.Length; j++)
            {
                var (p,delta) = rays[j];
                if (p.Z < low || p.Z > high) continue;
                var cross = Vector3.Cross(delta, ac);
                float det = Vector3.Dot(ab, cross);
                if (Math.Abs(det) < .00001f) continue;
                float u = Vector3.Dot(p - a, cross) / det;
                if (u is < 0 or > 1) continue;
                var q = Vector3.Cross(p - a, ab);
                float v = Vector3.Dot(delta, q) / det;
                if (v < 0 || u + v > 1) continue;
                float t = Vector3.Dot(ac, q) / det;
                if (t is > 0 and <= 1) result[j] = Math.Min(result[j], t * delta.Length());
            }
        }
        return result;
    }

    public static void Run(BspData bsp, DecorMapInventory inventory, string name, string dir, string[]? arms = null)
    {
        var doc = BspToVmap.Import(bsp, name);
        var probes = new Probes(MapInterpreter.Interpret(doc),
            new TraceService(VmapCollisionBuilder.BuildStaticWorld(doc)));
        using var memory = new MemoryStream();
        using (var original = new SceneFile(memory))
            original.Static(bsp, inventory, null, null);
        var control = FirstHits(probes, memory.ToArray());
        var changes = new List<object>();
        foreach (var arm in arms ?? new[] { "baseline", "previous", "hand", "stone", "metal" })
        {
            string path = Path.Combine(dir, arm + ".bin");
            if (!File.Exists(path)) continue;
            var hits = FirstHits(probes, File.ReadAllBytes(path));
            var deltas = control.Zip(hits, (before, after) => before - after).ToArray();
            int shortened = deltas.Count(d => d > .1f);
            int lengthened = deltas.Count(d => d < -.1f);
            var worst = Math.Max(0, deltas.DefaultIfEmpty().Max());
            var segments = new List<object>();
            for (int j = 0; j < deltas.Length; j++)
            {
                if (deltas[j] <= .1f) continue;
                var (eye, delta) = probes.Rays[j];
                var end = eye + Vector3.Normalize(delta) * hits[j];
                segments.Add(new { start = eye.ToString(), hit = end.ToString(), distance = deltas[j] });
                if (arm is "stone" or "metal") Console.WriteLine($"  {eye} to {end} {deltas[j]} closer");
            }
            changes.Add(new { arm, shortened, lengthened, worst, segments });
            Console.WriteLine($"{name} {arm} {shortened} / {control.Length} rays shortened, max {worst:F2} units");
        }
        File.WriteAllText(Path.Combine(dir, "sight.json"), System.Text.Json.JsonSerializer.Serialize(
            new { routes = probes.Routes.Count, rays = control.Length, changes }));
    }
}
