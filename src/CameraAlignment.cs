using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace NavexBridge;

internal static class CameraAlignment
{
    // vnavmesh uses 360 degrees per second and a default vertical angle of -15 degrees.
    internal static (float H, float V) Step(Vector3 direction, float yaw, float pitch, float seconds)
    {
        float limit = Math.Clamp(seconds, 0, 0.1f) * MathF.Tau;
        float turn = MathF.IEEERemainder(MathF.Atan2(-direction.X, -direction.Z) - yaw, MathF.Tau);
        return (yaw + Math.Clamp(turn, -limit, limit),
                pitch + Math.Clamp(-MathF.PI / 12 - pitch, -limit, limit));
    }

    public static unsafe void Update(Vector3 direction, float seconds)
    {
        if (direction.X * direction.X + direction.Z * direction.Z < 0.0001f) return;
        var manager = CameraManager.Instance();
        if (manager == null || manager->ActiveCameraIndex != 0) return;
        var camera = manager->Camera;
        if (camera == null || camera->IsEventCameraAutoControl ||
            camera->InputDeltaH != 0 || camera->InputDeltaV != 0) return;
        var (h, v) = Step(direction, camera->DirH, camera->DirV, seconds);
        camera->DirH = MathF.IEEERemainder(h, MathF.Tau);
        if (camera->DirVMin <= camera->DirVMax)
            camera->DirV = Math.Clamp(v, camera->DirVMin, camera->DirVMax);
    }
}
