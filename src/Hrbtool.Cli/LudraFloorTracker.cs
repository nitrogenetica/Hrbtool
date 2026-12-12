using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Hrbtool.Core.Radar;

namespace Hrbtool.Cli;

/// <summary>Registers the flat arena floor against static landmarks measured in a Ludra replay.</summary>
internal sealed class LudraFloorTracker : IDisposable
{
    internal const int ImageWidth = 960;
    internal const int ImageHeight = 540;
    private const int DescriptorSize = 32;
    private readonly ORB _features = ORB.Create(1800, fastThreshold: 12);
    private readonly BFMatcher _matcher = new(NormTypes.Hamming);
    private readonly Reference[] _references;

    private sealed record Reference(Point2f[] Points, Mat Descriptors, Mat WorldToImage) : IDisposable
    {
        public void Dispose()
        {
            Descriptors.Dispose();
            WorldToImage.Dispose();
        }
    }

    public LudraFloorTracker()
    {
        using var stream = typeof(LudraFloorTracker).Assembly.GetManifestResourceStream("ludra-floor-reference")
            ?? throw new InvalidOperationException("The Ludra floor reference is missing.");
        using var reader = new BinaryReader(stream);
        _references = new Reference[reader.ReadInt32()];
        for (var index = 0; index < _references.Length; index++)
        {
            var anchors = new (Point2f World, Point2f Image)[4];
            for (var i = 0; i < anchors.Length; i++)
                anchors[i] = (new(reader.ReadSingle(), reader.ReadSingle()), new(reader.ReadSingle(), reader.ReadSingle()));
            var points = new Point2f[reader.ReadInt32()];
            for (var i = 0; i < points.Length; i++) points[i] = new(reader.ReadSingle(), reader.ReadSingle());
            var descriptors = new Mat(points.Length, DescriptorSize, MatType.CV_8UC1);
            Marshal.Copy(reader.ReadBytes(points.Length * DescriptorSize), 0, descriptors.Data, points.Length * DescriptorSize);
            var mapping = Cv2.GetPerspectiveTransform(anchors.Select(a => a.World), anchors.Select(a => a.Image));
            _references[index] = new(points, descriptors, mapping);
        }
    }

    public PointF[]? Locate(Bitmap capture, SpawnGridView grid)
    {
        var (column, row) = grid.WorldCell();
        if (column is < 0 or >= 6 || row is < 0 or >= 6) return null;
        using var frame = new Bitmap(ImageWidth, ImageHeight, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(frame))
            graphics.DrawImage(capture, new Rectangle(0, 0, ImageWidth, ImageHeight));

        using var gray = new Mat();
        using var colors = new Mat();
        var data = frame.LockBits(new Rectangle(0, 0, ImageWidth, ImageHeight), ImageLockMode.ReadOnly, frame.PixelFormat);
        try
        {
            using var pixels = Mat.FromPixelData(ImageHeight, ImageWidth, MatType.CV_8UC4, data.Scan0, data.Stride);
            Cv2.CvtColor(pixels, gray, ColorConversionCodes.BGRA2GRAY);
            Cv2.CvtColor(pixels, colors, ColorConversionCodes.BGRA2BGR);
        }
        finally { frame.UnlockBits(data); }

        using var descriptors = new Mat();
        _features.DetectAndCompute(gray, null, out var keypoints, descriptors);
        if (descriptors.Rows < 20) return null;

        const float inset = 0.045f;
        Point2f[] tile =
        [
            new(column + inset, row + inset), new(column + 1 - inset, row + inset),
            new(column + 1 - inset, row + 1 - inset), new(column + inset, row + 1 - inset)
        ];
        Point2f[] arena = [new(0, 0), new(6, 0), new(6, 6), new(0, 6)];
        var bestCount = 0;
        Point2f[]? best = null;
        foreach (var reference in _references)
        {
            var matches = _matcher.KnnMatch(reference.Descriptors, descriptors, 2)
                .Where(pair => pair.Length == 2 && pair[0].Distance < 0.76 * pair[1].Distance && pair[0].Distance < 62)
                .Select(pair => pair[0]).GroupBy(match => match.TrainIdx)
                .Select(group => group.MinBy(match => match.Distance)).ToArray();
            if (matches.Length < 18) continue;
            var source = matches.Select(m => reference.Points[m.QueryIdx]).Select(p => new Point2d(p.X, p.Y)).ToArray();
            var target = matches.Select(m => keypoints[m.TrainIdx].Pt).Select(p => new Point2d(p.X, p.Y)).ToArray();
            using var inliers = new Mat();
            using var transform = Cv2.FindHomography(source, target, HomographyMethods.Ransac, 2.8, inliers);
            if (transform.Empty()) continue;
            var count = Cv2.CountNonZero(inliers);
            if (count < 16 || count < matches.Length * 0.55 || count <= bestCount) continue;
            var supported = target.Where((_, i) => inliers.At<byte>(i, 0) != 0).ToArray();
            if (supported.Max(p => p.X) - supported.Min(p => p.X) < 120 ||
                supported.Max(p => p.Y) - supported.Min(p => p.Y) < 85) continue;

            var polygon = Cv2.PerspectiveTransform(Cv2.PerspectiveTransform(tile, reference.WorldToImage), transform);
            if (!UsablePolygon(polygon)) continue;
            var perimeter = Cv2.PerspectiveTransform(Cv2.PerspectiveTransform(arena, reference.WorldToImage), transform);
            if (!HasBingoBoundary(colors, perimeter)) continue;
            bestCount = count;
            best = polygon;
        }
        return best?.Select(p => new PointF(p.X * capture.Width / ImageWidth, p.Y * capture.Height / ImageHeight)).ToArray();
    }

    private static bool HasBingoBoundary(Mat colors, Point2f[] perimeter)
    {
        for (var edge = 0; edge < perimeter.Length; edge++)
        {
            var a = perimeter[edge];
            var b = perimeter[(edge + 1) % perimeter.Length];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var length = MathF.Sqrt(dx * dx + dy * dy);
            if (!float.IsFinite(length) || length < 100 || length > ImageWidth * 3) continue;
            var visible = 0;
            var purple = 0;
            for (float distance = 10; distance < length - 10; distance += 5)
            {
                var x = (int)MathF.Round(a.X + dx * distance / length);
                var y = (int)MathF.Round(a.Y + dy * distance / length);
                if (x < 5 || y < 5 || x >= ImageWidth - 5 || y >= ImageHeight - 5) continue;
                visible++;
                for (var offset = -5; offset <= 5; offset++)
                {
                    if (Math.Abs(offset) < 1) continue;
                    var c = colors.At<Vec3b>(y + (int)MathF.Round(dx * offset / length),
                        x - (int)MathF.Round(dy * offset / length));
                    if (c.Item0 < 145 || c.Item0 - c.Item1 < 24 || c.Item2 - c.Item1 < 8) continue;
                    purple++;
                    break;
                }
            }
            if (visible >= 20 && purple >= visible * .4) return true;
        }
        return false;
    }

    private static bool UsablePolygon(Point2f[] polygon)
    {
        if (polygon.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y) ||
            p.X < 0 || p.Y < 0 || p.X >= ImageWidth || p.Y >= ImageHeight)) return false;
        if (!Cv2.IsContourConvex(polygon)) return false;
        var area = Cv2.ContourArea(polygon, oriented: true);
        return area is > 180 and < 30_000;
    }

    public void Dispose()
    {
        foreach (var reference in _references) reference.Dispose();
        _matcher.Dispose();
        _features.Dispose();
    }
}
