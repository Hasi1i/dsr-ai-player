namespace DsrAi.Core;

public readonly record struct Vec3(float X, float Y, float Z)
{
    public static readonly Vec3 Zero = new(0f, 0f, 0f);

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, float s) => new(a.X * s, a.Y * s, a.Z * s);

    public float LengthSq => X * X + Y * Y + Z * Z;
    public float Length => MathF.Sqrt(LengthSq);
    public float PlanarLengthSq => X * X + Z * Z;
    public float PlanarLength => MathF.Sqrt(PlanarLengthSq);

    public float DistanceTo(Vec3 other) => (this - other).Length;
    public float PlanarDistanceTo(Vec3 other) => (this - other).PlanarLength;

    public Vec3 PlanarNormalized()
    {
        var len = PlanarLength;
        return len > 1e-5f ? new Vec3(X / len, 0f, Z / len) : Zero;
    }

    public override string ToString() => $"({X:F2}, {Y:F2}, {Z:F2})";
}

/// <summary>
/// Coordinate basis verified directly against Undead Asylum (m18_01_00_00.msb):
///   - Y is up.
///   - Left-handed XZ plane: facing +Z has Right = +X; facing -Z has Left = +X (Asylum Demon left iron gate at X=+15.37).
///   - Yaw theta = Atan2(dx, dz):
///       Forward(theta) = (+Sin(theta), 0, +Cos(theta))
///       Right(theta)   = (+Cos(theta), 0, -Sin(theta))
///   - Increasing theta rotates clockwise from above (turning right).
/// </summary>
public static class Math3D
{
    public const float Pi = MathF.PI;
    public const float TwoPi = MathF.PI * 2f;

    public static float YawFromDirection(float dx, float dz) => MathF.Atan2(dx, dz);

    public static float YawBetween(Vec3 from, Vec3 to) => MathF.Atan2(to.X - from.X, to.Z - from.Z);

    public static Vec3 ForwardFromYaw(float yaw) => new(MathF.Sin(yaw), 0f, MathF.Cos(yaw));

    public static Vec3 RightFromYaw(float yaw) => new(MathF.Cos(yaw), 0f, -MathF.Sin(yaw));

    /// <summary>Wraps angle into [-pi, pi].</summary>
    public static float WrapAngle(float radians)
    {
        var r = (radians + Pi) % TwoPi;
        if (r < 0f) r += TwoPi;
        return r - Pi;
    }

    /// <summary>Signed shortest angular difference from <paramref name="from"/> to <paramref name="to"/> in [-pi, pi]. Positive = turn right.</summary>
    public static float AngleDelta(float from, float to) => WrapAngle(to - from);

    public static float Clamp(float value, float min, float max) => Math.Clamp(value, min, max);

    /// <summary>
    /// Decomposes a desired world planar unit direction into local (forward, right) components
    /// relative to the current camera yaw.
    /// </summary>
    public static (float Forward, float Right) WorldDirToCameraLocal(float desiredYaw, float cameraYaw)
    {
        var delta = AngleDelta(cameraYaw, desiredYaw);
        return (MathF.Cos(delta), MathF.Sin(delta));
    }

    /// <summary>Checks whether point p lies inside an axis-aligned box centered at center with (width, height, depth).</summary>
    public static bool InsideBox(Vec3 p, Vec3 center, float width, float height, float depth)
    {
        return MathF.Abs(p.X - center.X) <= width * 0.5f
            && p.Y >= center.Y - 0.5f && p.Y <= center.Y + height + 0.5f
            && MathF.Abs(p.Z - center.Z) <= depth * 0.5f;
    }
}
