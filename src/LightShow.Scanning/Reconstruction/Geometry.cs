using System.Numerics;
using MathNet.Numerics.LinearAlgebra;

namespace LightShow.Scanning.Reconstruction;

/// <summary>Double-precision 3-vector; all reconstruction math runs in doubles.</summary>
internal readonly record struct V3(double X, double Y, double Z)
{
    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);
    public static V3 operator *(V3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Dot(V3 b) => X * b.X + Y * b.Y + Z * b.Z;
    public V3 Cross(V3 b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(Dot(this));
    public V3 Normalized => this * (1 / Length);
    public bool IsFinite => double.IsFinite(X + Y + Z);
    public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);

    /// <summary>Angle between two directions in degrees.</summary>
    public static double AngleDeg(V3 a, V3 b) =>
        Math.Atan2(a.Cross(b).Length, a.Dot(b)) * 180 / Math.PI;
}

/// <summary>3×3 matrices as row-major double[9].</summary>
internal static class M3
{
    public static double[] Identity => [1, 0, 0, 0, 1, 0, 0, 0, 1];

    public static double[] Mul(double[] a, double[] b)
    {
        var r = new double[9];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
                r[3 * i + j] = a[3 * i] * b[j] + a[3 * i + 1] * b[3 + j] + a[3 * i + 2] * b[6 + j];
        return r;
    }

    public static double[] Transpose(double[] a) => [a[0], a[3], a[6], a[1], a[4], a[7], a[2], a[5], a[8]];

    public static V3 Apply(double[] a, V3 v) =>
        new(a[0] * v.X + a[1] * v.Y + a[2] * v.Z, a[3] * v.X + a[4] * v.Y + a[5] * v.Z, a[6] * v.X + a[7] * v.Y + a[8] * v.Z);

    /// <summary>aᵀ·v.</summary>
    public static V3 ApplyT(double[] a, V3 v) =>
        new(a[0] * v.X + a[3] * v.Y + a[6] * v.Z, a[1] * v.X + a[4] * v.Y + a[7] * v.Z, a[2] * v.X + a[5] * v.Y + a[8] * v.Z);

    public static double Det(double[] a) =>
        a[0] * (a[4] * a[8] - a[5] * a[7]) - a[1] * (a[3] * a[8] - a[5] * a[6]) + a[2] * (a[3] * a[7] - a[4] * a[6]);

    /// <summary>Inverse, or null when the matrix is singular relative to its size.</summary>
    public static double[]? Inverse(double[] a)
    {
        var det = Det(a);
        double scale = 0;
        foreach (var v in a) scale = Math.Max(scale, Math.Abs(v));
        if (!(Math.Abs(det) > 1e-12 * scale * scale * scale)) return null;
        var d = 1 / det;
        return
        [
            (a[4] * a[8] - a[5] * a[7]) * d, (a[2] * a[7] - a[1] * a[8]) * d, (a[1] * a[5] - a[2] * a[4]) * d,
            (a[5] * a[6] - a[3] * a[8]) * d, (a[0] * a[8] - a[2] * a[6]) * d, (a[2] * a[3] - a[0] * a[5]) * d,
            (a[3] * a[7] - a[4] * a[6]) * d, (a[1] * a[6] - a[0] * a[7]) * d, (a[0] * a[4] - a[1] * a[3]) * d,
        ];
    }

    /// <summary>Rodrigues: rotation by |w| radians about w.</summary>
    public static double[] Exp(V3 w)
    {
        var theta = w.Length;
        double a = theta < 1e-9 ? 1 : Math.Sin(theta) / theta;
        double b = theta < 1e-9 ? 0.5 : (1 - Math.Cos(theta)) / (theta * theta);
        double x = w.X, y = w.Y, z = w.Z;
        return
        [
            1 - b * (y * y + z * z), -a * z + b * x * y, a * y + b * x * z,
            a * z + b * x * y, 1 - b * (x * x + z * z), -a * x + b * y * z,
            -a * y + b * x * z, a * x + b * y * z, 1 - b * (x * x + y * y),
        ];
    }

    public static Matrix<double> ToMathNet(double[] a) => Matrix<double>.Build.Dense(3, 3, (i, j) => a[3 * i + j]);

    public static double[] FromMathNet(Matrix<double> m)
    {
        var r = new double[9];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
                r[3 * i + j] = m[i, j];
        return r;
    }

    /// <summary>Same convention as <c>SimCamera.Rotation</c>: world-from-camera.</summary>
    public static Quaternion ToQuaternion(double[] r) => Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
        (float)r[0], (float)r[3], (float)r[6], 0,
        (float)r[1], (float)r[4], (float)r[7], 0,
        (float)r[2], (float)r[5], (float)r[8], 0,
        0, 0, 0, 1)));
}

/// <summary>Posed camera: <see cref="R"/> is world-from-camera (columns = camera axes in world), <see cref="C"/> the center.</summary>
internal sealed record Cam(double[] R, V3 C)
{
    public V3 ToCamera(V3 world) => M3.ApplyT(R, world - C);
}

/// <summary>
/// Mutable reconstruction state. Pixels are stored relative to the principal point (image center).
/// Model: <c>(u, v) = F · (1 + K1·r²) · (X/Z, Y/Z)</c> with r² = (X/Z)² + (Y/Z)², one F and K1 for all stops.
/// </summary>
internal sealed class Scene(Dictionary<int, (double U, double V)>[] obs, double f)
{
    public Dictionary<int, (double U, double V)>[] Obs { get; } = obs;
    public Cam?[] Cams { get; } = new Cam?[obs.Length];
    public Dictionary<int, V3> Points { get; } = [];
    public double F { get; set; } = f;
    public double K1 { get; set; }

    /// <summary>Plausible range of the focal length: 0.3× to 3× the initial guess.</summary>
    public double FMin { get; } = 0.3 * f;
    public double FMax { get; } = 3 * f;
    public const double K1Limit = 0.5;

    /// <summary>True when the focal length or k1 ran into its bound, i.e. the intrinsics did not converge to anything plausible.</summary>
    public bool IntrinsicsAtBound => !(F > FMin * 1.0001 && F < FMax * 0.9999 && Math.Abs(K1) < K1Limit * 0.9999);

    /// <summary>Predicted centered pixel; false when the point is not in front of the camera.</summary>
    public bool Project(Cam cam, V3 world, out double u, out double v)
    {
        var p = cam.ToCamera(world);
        u = v = 0;
        if (!(p.Z > 1e-9)) return false;
        double x = p.X / p.Z, y = p.Y / p.Z, g = F * (1 + K1 * (x * x + y * y));
        u = g * x;
        v = g * y;
        return true;
    }

    /// <summary>Unit viewing ray in world coordinates through a centered pixel (distortion removed).</summary>
    public V3 Ray(Cam cam, double u, double v)
    {
        double xd = u / F, yd = v / F, x = xd, y = yd;
        for (var i = 0; i < 5 && K1 != 0; i++) // fixed-point undistortion
        {
            var g = 1 + K1 * (x * x + y * y);
            x = xd / g;
            y = yd / g;
        }
        return M3.Apply(cam.R, new V3(x, y, 1).Normalized);
    }

    /// <summary>Reprojection error in pixels, or +∞ when the point is behind the camera.</summary>
    public double Residual(int stop, int id) =>
        Project(Cams[stop]!, Points[id], out var u, out var v)
            ? Math.Sqrt((u - Obs[stop][id].U) * (u - Obs[stop][id].U) + (v - Obs[stop][id].V) * (v - Obs[stop][id].V))
            : double.PositiveInfinity;
}

internal static class Linear
{
    /// <summary>
    /// Unit vector minimizing |A·x| for the rows of A (homogeneous least squares), via the smallest
    /// eigenvector of AᵀA. Fine for the well-conditioned (pre-normalized) systems used here.
    /// </summary>
    public static double[] NullVector(IEnumerable<double[]> rows, int n)
    {
        var ata = Matrix<double>.Build.Dense(n, n);
        foreach (var row in rows)
            for (var i = 0; i < n; i++)
            {
                if (row[i] == 0) continue;
                for (var j = 0; j < n; j++) ata[i, j] += row[i] * row[j];
            }
        return ata.Evd(Symmetricity.Symmetric).EigenVectors.Column(0).ToArray(); // eigenvalues ascending
    }
}
