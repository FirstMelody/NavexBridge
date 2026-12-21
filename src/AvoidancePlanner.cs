using System.Numerics;

namespace NavexBridge;

internal readonly record struct AvoidZone(Vector3 Center, float Radius)
{
    public IEnumerable<Vector3> Detours(Vector3 from, Vector3 to, bool flight)
    {
        var line = to - from;
        var side = new Vector3(-line.Z, 0, line.X);
        side = side.LengthSquared() > 1e-6f ? Vector3.Normalize(side) : Vector3.UnitX;
        var center = Center;
        if (!flight)
        {
            line.Y = 0;
            float t = Math.Clamp(Vector3.Dot(center - from, line) / Math.Max(line.LengthSquared(), 1e-6f), 0, 1);
            center.Y = from.Y + (to.Y - from.Y) * t;
        }
        foreach (var scale in new[] { 1.5f, 2.5f })
        {
            var offset = side * (Radius * scale + 0.25f);
            yield return center + offset;
            yield return center - offset;
        }
    }

    public bool Clear(Vector3 from, Vector3[] ends, bool flight)
    {
        // A caller inside the zone may exit it, but never move deeper inside.
        var center = Center;
        Vector3 Offset(Vector3 point)
        {
            var d = point - center;
            if (!flight) d.Y = 0;
            return d;
        }

        var a = Offset(from);
        foreach (var end in ends)
        {
            var b = Offset(end);
            var ab = b - a;
            var length = ab.LengthSquared();
            float t = length > 0 ? Math.Clamp(-Vector3.Dot(a, ab) / length, 0, 1) : 0;
            if ((a + t * ab).LengthSquared() + 1e-4f < Math.Min(Radius * Radius, a.LengthSquared()))
                return false;
            a = b;
        }
        return true;
    }
}
