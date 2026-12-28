// Puts the six sides of a sky on the graphics card, one after the other.
using System;
using System.Threading;
using Godot;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Atmosphere;

/// <summary>A cube of pictures on the graphics card. Dispose it once nothing shows it any more.</summary>
internal sealed class SkyCube : IDisposable
{
    private readonly TextureCubemapRD? _shared;
    private Rid _raw;

    private SkyCube(Cubemap whole) => Texture = whole;

    private SkyCube(TextureCubemapRD shared, Rid raw)
    {
        Texture = _shared = shared;
        _raw = raw;
    }

    /// <summary>For a <c>samplerCube</c> parameter.</summary>
    public Texture Texture { get; }

    public void Dispose()
    {
        if (_raw.IsValid)
        {
            Rid raw = _raw;
            _raw = default;
            if (_shared is not null && GodotObject.IsInstanceValid(_shared))
            {
                _shared.TextureRdRid = default;   // the engine's view of the picture goes first
                _shared.Dispose();
            }
            Free(raw);
            return;
        }
        if (GodotObject.IsInstanceValid(Texture))
            Texture.Dispose();
    }

    private static void Free(Rid raw)
        => RenderingServer.CallOnRenderThread(Callable.From(() => RenderingServer.GetRenderingDevice()?.FreeRid(raw)));

    /// <summary>
    /// One cube on its way to the graphics card. The background thread sends the sides, with a pause between large
    /// ones, because the frame that follows a transfer waits for it. <see cref="Step"/> then puts the sides together,
    /// one per frame, which is a quick copy within the card.
    /// </summary>
    internal sealed class Load
    {
        private const int PauseMs = 12;

        private readonly Rid[] _sides = new Rid[6];
        private readonly uint _size;
        private int _next;
        private volatile int _arrived;
        private volatile bool _dropped, _refused;
        private readonly Image[] _faces;
        private Rid _raw;
        private SkyCube? _whole;

        /// <summary>Call on the background thread.</summary>
        public Load(Image[] faces, CancellationToken cancel)
        {
            _faces = faces;
            _size = (uint)faces[0].GetWidth();
            RenderingDevice? device = RenderingServer.GetRenderingDevice();
            for (int i = 0; device is not null && i < 6; i++)
            {
                if (cancel.IsCancellationRequested)
                {
                    Drop();
                    cancel.ThrowIfCancellationRequested();
                }
                _sides[i] = Send(device, faces[i]);
                if (!_sides[i].IsValid)
                {
                    Drop();
                    device = null;
                }
                else if (_size > 1024)
                    cancel.WaitHandle.WaitOne(PauseMs);
            }
            if (device is not null)
                return;
            _whole = Whole();
        }

        /// <summary>Call once per frame. Returns the cube once it is complete.</summary>
        public SkyCube? Step()
        {
            if (_whole is not null)
                return _whole;
            if (_refused)
            {
                Drop();
                return _whole = Whole();
            }
            if (_next < 6)
            {
                int side = _next++;
                RenderingServer.CallOnRenderThread(Callable.From(() => Place(side)));
            }
            if (_arrived < 6)
                return null;
            return _whole = new SkyCube(new TextureCubemapRD { TextureRdRid = _raw }, _raw);
        }

        /// <summary>The sky is no longer wanted.</summary>
        public void Drop()
        {
            if (_whole is not null)
            {
                _whole.Dispose();
                _whole = null;
                return;
            }
            if (_dropped)
                return;
            _dropped = true;
            RenderingServer.CallOnRenderThread(Callable.From(() =>
            {
                RenderingDevice? device = RenderingServer.GetRenderingDevice();
                for (int i = 0; i < _sides.Length; i++)
                {
                    if (_sides[i].IsValid)
                    {
                        device?.FreeRid(_sides[i]);
                        _sides[i] = default;
                    }
                }
                if (_raw.IsValid)
                {
                    device?.FreeRid(_raw);
                    _raw = default;
                }
            }));
        }

        // For another kind of renderer, or a card that refuses: the engine's own way, all at once.
        private SkyCube Whole()
        {
            var cube = new Cubemap();
            Error error = cube.CreateFromImagesKept(new Godot.Collections.Array<Image>(_faces));
            return error == Error.Ok ? new SkyCube(cube) : throw new InvalidOperationException($"cube map: {error}");
        }

        private static Rid Send(RenderingDevice device, Image face)
        {
            Image image = face;
            if (image.GetFormat() != Image.Format.Rgba8)
            {
                image = (Image)face.Duplicate();   // the finished sky is also written to the disk
                image.Convert(Image.Format.Rgba8);
            }
            using RDTextureFormat format = Format((uint)image.GetWidth(), RenderingDevice.TextureType.Type2D, 1,
                RenderingDevice.TextureUsageBits.CanCopyFromBit | RenderingDevice.TextureUsageBits.SamplingBit);
            using var view = new RDTextureView();
            return device.TextureCreateKept(format, view, image.GetData());
        }

        // On the thread that draws.
        private void Place(int side)
        {
            if (_dropped)
                return;
            RenderingDevice device = RenderingServer.GetRenderingDevice();
            if (side == 0)
            {
                using RDTextureFormat format = Format(_size, RenderingDevice.TextureType.Cube, 6,
                    RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanCopyToBit);
                using var view = new RDTextureView();
                _raw = device.TextureCreateKept(format, view);
                if (_dropped)
                {
                    if (_raw.IsValid)
                    {
                        device.FreeRid(_raw);
                        _raw = default;
                    }
                    return;
                }
            }
            if (!_raw.IsValid)
            {
                _refused = true;
                return;
            }
            if (!_sides[side].IsValid)
                return;
            device.TextureCopy(_sides[side], _raw, Vector3.Zero, Vector3.Zero, new Vector3(_size, _size, 1f), 0, 0, 0, (uint)side);
            device.FreeRid(_sides[side]);
            _sides[side] = default;
            _arrived = side + 1;
        }

        private static RDTextureFormat Format(uint size, RenderingDevice.TextureType type, uint layers, RenderingDevice.TextureUsageBits usage)
        {
            var format = new RDTextureFormat
            {
                Format = RenderingDevice.DataFormat.R8G8B8A8Srgb,   // with the plain format a sky comes out too pale
                TextureType = type,
                Width = size,
                Height = size,
                ArrayLayers = layers,
                UsageBits = usage,
            };
            if (layers == 6)
            {
                // The engine makes its own view of a texture that is not its own, and may ask for either.
                format.AddShareableFormat(RenderingDevice.DataFormat.R8G8B8A8Unorm);
                format.AddShareableFormat(RenderingDevice.DataFormat.R8G8B8A8Srgb);
            }
            return format;
        }
    }
}
