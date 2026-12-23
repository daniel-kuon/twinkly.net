using System.Numerics;

namespace LightShow.Scanning.Simulation;

/// <summary>
/// Ideal pinhole camera (no distortion, square pixels).
/// <para>
/// <b>Camera frame</b> (right-handed): +X image right, +Y image DOWN, +Z forward (viewing direction).
/// <see cref="Rotation"/> is world-from-camera: <c>Vector3.Transform(cameraAxis, Rotation)</c> gives that
/// camera axis in world coordinates. <see cref="Position"/> is the camera center in world coordinates.
/// So <c>pCam = Transform(pWorld - Position, Conjugate(Rotation))</c>.
/// </para>
/// <para>
/// <b>Pixels</b>: <c>u = cx + Focal·X/Z</c>, <c>v = cy + Focal·Y/Z</c> with the principal point at
/// <c>(cx, cy) = (Width/2, Height/2)</c> and <see cref="Focal"/> in pixels. Integer pixel coordinates are
/// pixel centers, i.e. <c>GrayImage[x, y]</c> samples the image at (u, v) = (x, y).
/// </para>
/// <para>
/// <b>Handedness</b>: the world is right-handed with +Y up, so an upright camera's right axis is
/// <c>cross(forward, worldUp)</c>. A camera at (0,1,-3) looking along world +Z has image-right = world −X:
/// the point (0.5,1,0) projects LEFT of the image center. No mirroring anywhere.
/// </para>
/// </summary>
public sealed record SimCamera(Quaternion Rotation, Vector3 Position, double Focal, int Width, int Height)
{
    /// <summary>Pixel of a world point, or null if it is not in front of the camera. Not clipped to the image.</summary>
    public Vector2? Project(Vector3 world)
    {
        var p = Vector3.Transform(world - Position, Quaternion.Conjugate(Rotation));
        if (p.Z <= 1e-6f) return null;
        return new Vector2((float)(Width / 2.0 + Focal * p.X / p.Z), (float)(Height / 2.0 + Focal * p.Y / p.Z));
    }

    /// <summary>Upright camera (no roll, image-right horizontal) at <paramref name="position"/> with <paramref name="target"/> on the optical axis.</summary>
    public static SimCamera LookAt(Vector3 position, Vector3 target, double focal, int width, int height)
    {
        var forward = Vector3.Normalize(target - position);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var down = Vector3.Cross(forward, right);
        // System.Numerics uses row vectors: the rows are the world images of the camera X, Y, Z axes.
        var rotation = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            right.X, right.Y, right.Z, 0,
            down.X, down.Y, down.Z, 0,
            forward.X, forward.Y, forward.Z, 0,
            0, 0, 0, 1));
        return new SimCamera(Quaternion.Normalize(rotation), position, focal, width, height);
    }

    /// <summary>
    /// <paramref name="count"/> upright stops walked once around the tree at horizontal distance
    /// <paramref name="radius"/> from the trunk: roughly even angular steps (jittered by ±20 % of a step),
    /// random height in [heightMin, heightMax], each aimed exactly at the tree center (0, 1, 0).
    /// </summary>
    public static IReadOnlyList<SimCamera> Ring(int count, float radius = 2.5f, float heightMin = 0.9f, float heightMax = 1.5f,
        double focal = 1000, int w = 1280, int h = 720, int seed = 1)
    {
        var rng = new Random(seed);
        var cams = new SimCamera[count];
        for (var i = 0; i < count; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * (i + rng.NextDouble() * 0.4 - 0.2) / count);
            var y = heightMin + (heightMax - heightMin) * rng.NextSingle();
            cams[i] = LookAt(new Vector3((float)(radius * cos), y, (float)(radius * sin)), new Vector3(0, 1, 0), focal, w, h);
        }
        return cams;
    }
}

/// <summary>Perfect-decoder stand-in: what a stop would observe, straight from the geometry.</summary>
public static class SyntheticObservations
{
    /// <summary>
    /// Projects every visible LED. <c>ById</c> is keyed by LED index, Quality is 1, DriftPixels is 0.
    /// Each pixel gets independent Gaussian noise of standard deviation <paramref name="noisePx"/> per axis;
    /// LEDs whose (noisy) pixel falls outside [0, Width-1] × [0, Height-1] are dropped.
    /// </summary>
    public static StopObservations Observe(SyntheticTree tree, SimCamera cam, double noisePx, int seed)
    {
        var rng = new Random(seed);
        var byId = new Dictionary<int, Observation>();
        for (var id = 0; id < tree.Positions.Length; id++)
        {
            if (VisiblePixel(tree, cam, id) is not { } px) continue;
            if (noisePx > 0)
            {
                // Box–Muller, both outputs.
                var r = noisePx * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble()));
                var (sin, cos) = Math.SinCos(2 * Math.PI * rng.NextDouble());
                px += new Vector2((float)(r * cos), (float)(r * sin));
            }
            if (px.X < 0 || px.Y < 0 || px.X > cam.Width - 1 || px.Y > cam.Height - 1) continue;
            byId[id] = new Observation(px, 1f);
        }
        return new StopObservations(cam.Width, cam.Height, byId, 0f);
    }

    /// <summary>
    /// Projection of LED <paramref name="id"/>, or null if it is behind the camera or occluded. Occlusion
    /// rule: hidden when <c>dot(outwardNormal, unit direction LED→camera) &lt; -0.2</c> (facing away, with a
    /// little see-through margin). Not clipped to the image.
    /// </summary>
    internal static Vector2? VisiblePixel(SyntheticTree tree, SimCamera cam, int id)
    {
        var toCam = Vector3.Normalize(cam.Position - tree.Positions[id]);
        return Vector3.Dot(tree.OutwardNormals[id], toCam) < -0.2f ? null : cam.Project(tree.Positions[id]);
    }
}

/// <summary>Renders the gray frames a phone would capture at one stop, for decoder tests and demo mode.</summary>
public static class SyntheticFrames
{
    private const double Background = 10, BackgroundNoise = 3, Peak = 220, Sigma = 1.2;
    private const int BlobRadius = 5; // > 4 sigma: the cut-off tail is below one gray level

    /// <summary>
    /// AllOnStart / AllOnEnd show every visible LED, AllOff none, PatternFrames[i] the LEDs lit in
    /// <c>codes.PatternFrame(i)</c>. A lit LED is an additive Gaussian blob (sigma 1.2 px, peak ≈ 220,
    /// saturating at 255) on a background of 10 ± 3 gray levels. Visibility follows
    /// <see cref="SyntheticObservations"/>' occlusion rule.
    /// <para>
    /// Hand shake: every frame (AllOnEnd included) gets its own rigid 2D motion applied to the projected
    /// pixels — rotation uniform in ±<paramref name="shakeDeg"/> about the image center (Width/2, Height/2),
    /// then translation uniform in ±<paramref name="shakePx"/> per axis.
    /// </para>
    /// </summary>
    /// <summary>One frame with a blob (as in <see cref="Render(SyntheticTree, SimCamera, CodeBook, double, double, int)"/>)
    /// at each of these pixels, on a flat background without noise.</summary>
    public static GrayImage Lit(int width, int height, IEnumerable<Vector2> pixels)
    {
        var img = new byte[width * height];
        Array.Fill(img, (byte)Background);
        foreach (var p in pixels)
        {
            int x0 = (int)Math.Round(p.X), y0 = (int)Math.Round(p.Y);
            for (var y = Math.Max(0, y0 - BlobRadius); y <= Math.Min(height - 1, y0 + BlobRadius); y++)
                for (var x = Math.Max(0, x0 - BlobRadius); x <= Math.Min(width - 1, x0 + BlobRadius); x++)
                {
                    var d2 = (x - p.X) * (x - p.X) + (y - p.Y) * (y - p.Y);
                    img[y * width + x] = (byte)Math.Min(255, img[y * width + x] + (Peak - Background) * Math.Exp(-d2 / (2 * Sigma * Sigma)) + 0.5);
                }
        }
        return new GrayImage(width, height, img);
    }

    public static StopCapture Render(SyntheticTree tree, SimCamera cam, CodeBook codes, double shakePx, double shakeDeg, int seed) =>
        Render(tree, cam, codes, shakePx, shakeDeg, seed, out _);

    /// <summary>
    /// As the other overload (same frames for the same seed), plus the ground truth a decoder is measured
    /// against: <paramref name="referencePixels"/>[id] is where LED id was drawn in the (itself shaken)
    /// AllOnStart frame, or null if occluded / behind the camera. Not clipped to the image.
    /// </summary>
    public static StopCapture Render(SyntheticTree tree, SimCamera cam, CodeBook codes, double shakePx, double shakeDeg, int seed,
        out Vector2?[] referencePixels)
    {
        var rng = new Random(seed);
        var pixels = new Vector2?[tree.Positions.Length];
        for (var id = 0; id < pixels.Length; id++) pixels[id] = SyntheticObservations.VisiblePixel(tree, cam, id);
        var noiseBytes = new byte[4 * cam.Width * cam.Height];

        GrayImage Frame(Func<int, bool> isOn, Vector2?[]? drawnAt = null)
        {
            var (sin, cos) = Math.SinCos((rng.NextDouble() * 2 - 1) * shakeDeg * Math.PI / 180);
            double tx = (rng.NextDouble() * 2 - 1) * shakePx, ty = (rng.NextDouble() * 2 - 1) * shakePx;
            double cx = cam.Width / 2.0, cy = cam.Height / 2.0;

            // Sum of 4 uniform bytes (mean 510, sigma 147.8) is close enough to Gaussian and much cheaper.
            rng.NextBytes(noiseBytes);
            var img = new byte[cam.Width * cam.Height];
            for (var i = 0; i < img.Length; i++)
            {
                var sum = noiseBytes[4 * i] + noiseBytes[4 * i + 1] + noiseBytes[4 * i + 2] + noiseBytes[4 * i + 3];
                img[i] = (byte)Math.Max(0, Background + (sum - 510) * (BackgroundNoise / 147.8) + 0.5);
            }

            for (var id = 0; id < pixels.Length; id++)
            {
                if (pixels[id] is not { } p) continue;
                double dx = p.X - cx, dy = p.Y - cy;
                double u = cx + cos * dx - sin * dy + tx, v = cy + sin * dx + cos * dy + ty;
                if (drawnAt is not null) drawnAt[id] = new Vector2((float)u, (float)v);
                if (!isOn(id)) continue;
                int x0 = (int)Math.Round(u), y0 = (int)Math.Round(v);
                for (var y = Math.Max(0, y0 - BlobRadius); y <= Math.Min(cam.Height - 1, y0 + BlobRadius); y++)
                    for (var x = Math.Max(0, x0 - BlobRadius); x <= Math.Min(cam.Width - 1, x0 + BlobRadius); x++)
                    {
                        var d2 = (x - u) * (x - u) + (y - v) * (y - v);
                        var value = img[y * cam.Width + x] + (Peak - Background) * Math.Exp(-d2 / (2 * Sigma * Sigma));
                        img[y * cam.Width + x] = (byte)Math.Min(255, value + 0.5);
                    }
            }
            return new GrayImage(cam.Width, cam.Height, img);
        }

        referencePixels = new Vector2?[pixels.Length];
        var allOnStart = Frame(_ => true, referencePixels);
        var allOff = Frame(_ => false);
        var patterns = new GrayImage[codes.Bits];
        for (var bit = 0; bit < patterns.Length; bit++)
        {
            var lit = codes.PatternFrame(bit);
            patterns[bit] = Frame(id => lit[id]);
        }
        return new StopCapture(allOnStart, allOff, patterns, Frame(_ => true));
    }
}
