namespace VortexArena.Decor;

/// <summary>
/// Convert flat, evenly lit material samples to linear gradient XY, local value and cavity.
/// The same feature drives diffuse, reflected light and wear. Source borders never meet
/// because the shader samples within the support of each lattice vertex.
/// </summary>
public static class DecorRelief
{
    public static byte[] Generate(ReadOnlySpan<byte> luma, int width, int height)
    {
        if (width <= 0 || height <= 0 || checked(width * height) != luma.Length)
            throw new ArgumentException("Expected one sample per source pixel.", nameof(luma));
        var pixels = new byte[checked(luma.Length * 4)];
        long sum = 0, sum2 = 0;
        foreach (int v in luma) { sum += v; sum2 += v*v; }
        double mean = (double)sum/luma.Length;
        // Normalise exposure without amplifying quantisation in nearly uniform areas.
        float gain = 1f / MathF.Sqrt((float)Math.Max(64, (double)sum2/luma.Length - mean*mean));
        static byte Pack(float f) => (byte)Math.Clamp((int)(128f + 36f*f), 0, 255);
        for (int y = 0; y < height; y++)
        {
            int row = y*width, top = Math.Max(y-1,0)*width, bottom = Math.Min(y+1,height-1)*width;
            int upper = Math.Max(y-5,0)*width, lower = Math.Min(y+5,height-1)*width;
            for (int x = 0; x < width; x++)
            {
                int l = Math.Max(x-1,0), r = Math.Min(x+1,width-1), p = row+x;
                int a = row + Math.Max(x-5,0), b = row + Math.Min(x+5,width-1);
                float dx = (luma[top+l]-luma[top+r] + 2*(luma[row+l]-luma[row+r]) +
                    luma[bottom+l]-luma[bottom+r]) * .25f;
                float dy = (luma[top+l]-luma[bottom+l] + 2*(luma[top+x]-luma[bottom+x]) +
                    luma[top+r]-luma[bottom+r]) * .25f;
                float sx = luma[a]-luma[b], sy = luma[upper+x]-luma[lower+x];
                float value = (luma[p] - (float)mean)*gain;
                float hollow = ((luma[a]+luma[b]+luma[upper+x]+luma[lower+x])*.25f-luma[p])*gain;
                pixels[4*p]   = Pack((dx+.22f*sx)*gain);
                pixels[4*p+1] = Pack((dy+.22f*sy)*gain);
                pixels[4*p+2] = Pack(value);
                pixels[4*p+3] = Pack(hollow-.42f*value);
            }
        }
        return pixels;
    }
}
