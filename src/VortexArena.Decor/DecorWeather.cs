namespace VortexArena.Decor;

/// <summary>One linear, repeating RGBA field shared by every theme. The four masks
/// describe fracture depth, flaking, gravity streaks and pore height. Placement,
/// scale, material response and wetting are evaluated in the receiving shader.</summary>
public static class DecorWeather
{
    public const int Size = 512;

    public static byte[] Generate()
    {
        var data = new byte[4 * Size * Size];
        for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x)
        {
            int i = (y * Size + x) * 4;
            float u = (float)x / Size, v = (float)y / Size;
            float crust = Noise(u, v, 19, 21);
            float sand = Noise(u, v, 73, 89);
            float grit = Noise(u, v, 219, 227);
            float aggregate = crust * .46f + sand * .31f + grit * .23f;
            float chip = Ease(.52f, .75f, aggregate * .61f + Noise(u, v, 49, 51) * .39f);
            // Distort both the main fault and the smaller branches with the same
            // displacement. Break the network before it reads as cobblestones.
            float a = u + .031f * crust + .008f * sand + .003f * grit;
            float b = v + .026f * Noise(v,u,17,23) + .008f * Noise(v,u,83,79) + .002f * grit;
            float gap = Gap(a, b, 5);
            float fault = 1 - Ease(.004f, .035f + .032f * chip, gap);
            float twig = (1 - Ease(.003f,.038f,Gap(a,b,12))) * (1 - Ease(.05f,.33f,gap));
            float intact = Ease(.34f,.64f, Noise(u, v, 7, 8) + .29f * (aggregate - .5f));
            // A narrow drip has a source, a downward tail and short satellite runs.
            float drift = u + .004f * Noise(u,v,16,9) + .0018f * sand;
            float stream = Noise(drift,v,96,5) * .69f + Noise(drift,v,197,9) * .31f;
            float phase = v * 4 + Noise(u,0,12,1);
            float tail = 1 - (phase - MathF.Floor(phase));
            data[i] = Byte(Math.Max(fault, .68f * twig) * intact);
            data[i+1] = Byte(chip);
            data[i+2] = Byte(Ease(.56f,.86f,stream) * tail * (.61f + .39f * sand));
            data[i+3] = Byte(aggregate);
        }
        return data;
    }

    private static float Ease(float a, float b, float value)
    {
        float t = Math.Clamp((value-a)/(b-a), 0, 1);
        return t*t*(3-2*t);
    }

    private static byte Byte(float v) => (byte)(255 * Math.Clamp(v,0,1) + .5f);
    private static float Noise(float u,float v,int nx,int ny) => DecorMaterials.Noise(u,v,nx,ny);

    // Both sites are considered across tile boundaries. Subtract the two nearest
    // distances so the zero set follows the cell boundaries without cell IDs.
    private static float Gap(float u, float v, int count)
    {
        float x = u * count, y = v * count;
        int ix = (int)x, iy = (int)y;
        float first = 9, second = 9;
        for (int j = iy-1; j <= iy+1; ++j)
        for (int i = ix-1; i <= ix+1; ++i)
        {
            int a = (i + count) % count, b = (j + count) % count;
            float dx = x - i - .18f - .64f * DecorMaterials.Hash(a,b);
            float dy = y - j - .18f - .64f * DecorMaterials.Hash(b+43,a+21);
            float d = dx*dx + dy*dy;
            if (d < first) { second = first; first = d; }
            else second = Math.Min(second,d);
        }
        return MathF.Sqrt(second) - MathF.Sqrt(first);
    }
}
