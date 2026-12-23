using Godot;
using System;
using System.Collections.Generic;
using VortexArena.Decor;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    private ImageTexture3D? _contactLight;
    private Vector3 _contactScale, _contactOffset;

    private static ImageTexture3D? UploadContact(DecorContactVolume volume, byte[] data)
    {
        var slices = new Godot.Collections.Array<Image>();
        int bytes = volume.Width * volume.Height * 4;
        for (int z = 0; z < volume.Depth; z++)
        {
            var slice = new byte[bytes];
            Buffer.BlockCopy(data, bytes * z, slice, 0, bytes);
            slices.Add(Image.CreateFromData(volume.Width, volume.Height, false, Image.Format.Rgba8, slice));
        }
        var tex = new ImageTexture3D();
        var result = tex.CreateKept(Image.Format.Rgba8, volume.Width, volume.Height, volume.Depth, false, slices);
        foreach (var image in slices) image.Dispose();
        if (result == Error.Ok) return tex;
        GD.PushWarning($"Decoration volume upload failed ({result}). Local face masks remain active.");
        tex.Dispose();
        return null;
    }

    private void PrepareContact(IReadOnlyList<DecorSkinBatch> batches)
    {
        if (DecorContactVolume.Build(batches) is not { } volume) return;
        var size = new Vector3(volume.Width, volume.Height, volume.Depth);
        var p = volume.Origin;
        _contactScale = Vector3.One / size / volume.Spacing;
        _contactOffset = Vector3.One * .5f / size - new Vector3(p.X,p.Y,p.Z) * _contactScale;
        _contactLight = UploadContact(volume, volume.Lighting);
    }
}
