using System.Runtime.InteropServices;
using Vortex.Modding;

// [T75] A camera mod: orbits the player the camera follows, and in a demo you watch on your own, plays the
// moment you marked in slow motion. Needs the "camera" and "replay_control" capabilities (a mod you load
// yourself with mod_load has both). See ../../ABI.md, "Camera and replay control".
public static unsafe class OrbitCam
{
    private const int SlowMoTag = 1;
    private static double s_angle;
    private static bool s_armed;

    [UnmanagedCallersOnly(EntryPoint = "mod_init")]
    public static void Init() => Mod.Log("orbit-cam loaded");

    [UnmanagedCallersOnly(EntryPoint = "mod_alloc")]
    public static int Alloc(int size) => Mod.Alloc(size);

    [UnmanagedCallersOnly(EntryPoint = "mod_event")]
    public static void Event(int id, int pointer, int length)
    {
        if (Replay.TryReadTrigger(id, (byte*)pointer, length, out ReplayTriggerEvent trigger) && trigger.Tag == SlowMoTag)
            Replay.SetSpeed(0.25f);
        if (pointer != 0) Mod.Free(pointer);
    }

    [UnmanagedCallersOnly(EntryPoint = "mod_frame")]
    public static void Frame(float dt)
    {
        // In a demo played alone: ten seconds from where it was when the mod started, drop to quarter speed.
        if (!s_armed && Replay.TryGet(out ReplayState replay) && replay.Controllable)
            s_armed = Replay.At(replay.Time + 10, SlowMoTag);

        // Not allowed right now (the player is playing): leave the camera alone. The client gives the view
        // back by itself when the moment passes, so there is nothing to undo here.
        if (!Camera.TryGet(out CameraState camera) || !camera.Controllable || camera.FollowedId == 0)
        {
            if (camera.Mine) Camera.Release();
            return;
        }

        for (int i = 0; i < Mod.EntityCount; i++)
        {
            if (!Mod.TryGetEntity(i, out EntityState e) || e.EntityIndex != camera.FollowedId) continue;
            s_angle += dt * 0.5;
            const float Radius = 220f, Height = 80f;
            float x = e.OriginX + Radius * (float)Math.Cos(s_angle);
            float y = e.OriginY + Radius * (float)Math.Sin(s_angle);
            float z = e.OriginZ + Height;
            float yaw = (float)(Math.Atan2(e.OriginY - y, e.OriginX - x) * 180 / Math.PI);
            float pitch = (float)(Math.Atan2(Height - 20, Radius) * 180 / Math.PI); // look slightly down
            Camera.SetPose(new CameraPose { OriginX = x, OriginY = y, OriginZ = z, Pitch = pitch, Yaw = yaw }, blendMs: 0);
            return;
        }
    }
}
