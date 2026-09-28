using OpenCvSharp;
using OpenIMG.Core.Models;

namespace OpenIMG.Infrastructure.Analysis;

public static class Phase4BOverlayGenerator
{
    public static void GenerateOverlays(
        string sourceImagePath,
        LocalFurnitureContract localContract,
        FurnitureAnalysis geminiAnalysis,
        string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);

        using var src = Cv2.ImRead(sourceImagePath, ImreadModes.Color);
        if (src.Empty()) return;

        // Resize to normalized working dimension (max 1280) for overlay consistency
        Mat working;
        var maxDim = Math.Max(src.Width, src.Height);
        if (maxDim > 1280)
        {
            var scale = 1280.0 / maxDim;
            var w = (int)Math.Round(src.Width * scale);
            var h = (int)Math.Round(src.Height * scale);
            working = new Mat();
            Cv2.Resize(src, working, new Size(w, h), 0, 0, InterpolationFlags.Area);
        }
        else
        {
            working = src.Clone();
        }

        using (working)
        {
            var w = working.Width;
            var h = working.Height;

            // 1. Local Furniture Region Overlay
            using (var localMat = working.Clone())
            {
                // Draw structural regions in yellow
                foreach (var s in localContract.StructuralRegions)
                {
                    var rect = ToPixelRect(s.Region, w, h);
                    Cv2.Rectangle(localMat, rect, new Scalar(0, 215, 255), thickness: 1, LineTypes.AntiAlias);
                }

                // Draw hardware candidates in cyan
                foreach (var hw in localContract.HardwareCandidates)
                {
                    var rect = ToPixelRect(hw.Region, w, h);
                    Cv2.Rectangle(localMat, rect, new Scalar(255, 200, 0), thickness: 1, LineTypes.AntiAlias);
                }

                // Draw dominant local furniture bounds in thick lime green
                if (localContract.FurnitureBounds != null)
                {
                    var rect = ToPixelRect(localContract.FurnitureBounds, w, h);
                    Cv2.Rectangle(localMat, rect, new Scalar(50, 220, 50), thickness: 3, LineTypes.AntiAlias);
                    DrawHeaderBadge(localMat, $"LOCAL BOUNDS (Conf: {localContract.FurnitureConfidence:F2})", rect.X, Math.Max(20, rect.Y - 8), new Scalar(50, 220, 50));
                }

                DrawLegend(localMat, "OpenIMG Local Analysis Overlay", new[]
                {
                    ("Green: Local Furniture Envelope", new Scalar(50, 220, 50)),
                    ("Yellow: Structural Region Hypotheses", new Scalar(0, 215, 255)),
                    ("Cyan: Hardware Candidates", new Scalar(255, 200, 0))
                });

                var localPath = Path.Combine(outputDirectory, "local_furniture_region_overlay.png");
                Cv2.ImWrite(localPath, localMat);
            }

            // 2. Gemini Furniture Region Overlay
            using (var geminiMat = working.Clone())
            {
                var geminiComponents = geminiAnalysis.Components.Where(c => c.Region != null).ToList();

                // Draw Gemini individual components in orange
                foreach (var comp in geminiComponents)
                {
                    var rect = ToPixelRect(comp.Region!.X, comp.Region.Y, comp.Region.Width, comp.Region.Height, w, h);
                    Cv2.Rectangle(geminiMat, rect, new Scalar(0, 140, 255), thickness: 1, LineTypes.AntiAlias);
                }

                // Draw Gemini overall bounding envelope in magenta
                if (geminiComponents.Count > 0)
                {
                    var minX = geminiComponents.Min(c => c.Region!.X);
                    var minY = geminiComponents.Min(c => c.Region!.Y);
                    var maxX = geminiComponents.Max(c => c.Region!.X + c.Region.Width);
                    var maxY = geminiComponents.Max(c => c.Region!.Y + c.Region.Height);

                    var rect = ToPixelRect(minX, minY, maxX - minX, maxY - minY, w, h);
                    Cv2.Rectangle(geminiMat, rect, new Scalar(220, 50, 220), thickness: 3, LineTypes.AntiAlias);
                    DrawHeaderBadge(geminiMat, $"GEMINI ENVELOPE ({geminiAnalysis.FurnitureType})", rect.X, Math.Max(20, rect.Y - 8), new Scalar(220, 50, 220));
                }
                else
                {
                    DrawHeaderBadge(geminiMat, "GEMINI ANALYSIS: NO COMPONENTS IDENTIFIED", 20, 50, new Scalar(0, 0, 255));
                }

                DrawLegend(geminiMat, "Gemini Analysis Baseline Overlay", new[]
                {
                    ("Magenta: Gemini Overall Envelope", new Scalar(220, 50, 220)),
                    ("Orange: Gemini Components", new Scalar(0, 140, 255))
                });

                var geminiPath = Path.Combine(outputDirectory, "gemini_furniture_region_overlay.png");
                Cv2.ImWrite(geminiPath, geminiMat);
            }

            // 3. Combined Region Overlay (Direct Comparison)
            using (var combinedMat = working.Clone())
            {
                // Local Bounds in Green
                if (localContract.FurnitureBounds != null)
                {
                    var rect = ToPixelRect(localContract.FurnitureBounds, w, h);
                    Cv2.Rectangle(combinedMat, rect, new Scalar(50, 220, 50), thickness: 3, LineTypes.AntiAlias);
                }

                // Gemini Envelope in Magenta
                var geminiComponents = geminiAnalysis.Components.Where(c => c.Region != null).ToList();
                if (geminiComponents.Count > 0)
                {
                    var minX = geminiComponents.Min(c => c.Region!.X);
                    var minY = geminiComponents.Min(c => c.Region!.Y);
                    var maxX = geminiComponents.Max(c => c.Region!.X + c.Region.Width);
                    var maxY = geminiComponents.Max(c => c.Region!.Y + c.Region.Height);

                    var rect = ToPixelRect(minX, minY, maxX - minX, maxY - minY, w, h);
                    Cv2.Rectangle(combinedMat, rect, new Scalar(220, 50, 220), thickness: 3, LineTypes.AntiAlias);
                }

                DrawLegend(combinedMat, "Local vs Gemini Region Comparison", new[]
                {
                    ("Green (Thick): Local Furniture Envelope", new Scalar(50, 220, 50)),
                    ("Magenta (Thick): Gemini Baseline Envelope", new Scalar(220, 50, 220))
                });

                var combinedPath = Path.Combine(outputDirectory, "combined_region_overlay.png");
                Cv2.ImWrite(combinedPath, combinedMat);
            }
        }
    }

    private static Rect ToPixelRect(NormalizedRectangle norm, int imgW, int imgH) =>
        ToPixelRect(norm.X, norm.Y, norm.Width, norm.Height, imgW, imgH);

    private static Rect ToPixelRect(double nx, double ny, double nw, double nh, int imgW, int imgH)
    {
        var x = Math.Clamp((int)Math.Round(nx * imgW), 0, imgW - 1);
        var y = Math.Clamp((int)Math.Round(ny * imgH), 0, imgH - 1);
        var w = Math.Clamp((int)Math.Round(nw * imgW), 1, imgW - x);
        var h = Math.Clamp((int)Math.Round(nh * imgH), 1, imgH - y);
        return new Rect(x, y, w, h);
    }

    private static void DrawHeaderBadge(Mat img, string text, int x, int y, Scalar color)
    {
        var pos = new Point(Math.Max(10, x), Math.Max(22, y));
        Cv2.PutText(img, text, new Point(pos.X + 1, pos.Y + 1), HersheyFonts.HersheySimplex, 0.55, new Scalar(0, 0, 0), thickness: 2, LineTypes.AntiAlias);
        Cv2.PutText(img, text, pos, HersheyFonts.HersheySimplex, 0.55, color, thickness: 2, LineTypes.AntiAlias);
    }

    private static void DrawLegend(Mat img, string title, (string Label, Scalar Color)[] items)
    {
        // Dark background plate for readability
        var plateHeight = 28 + (items.Length * 22);
        Cv2.Rectangle(img, new Rect(10, 10, 380, plateHeight), new Scalar(20, 20, 20), -1);
        Cv2.Rectangle(img, new Rect(10, 10, 380, plateHeight), new Scalar(100, 100, 100), 1);

        Cv2.PutText(img, title, new Point(18, 30), HersheyFonts.HersheySimplex, 0.55, new Scalar(255, 255, 255), 1, LineTypes.AntiAlias);

        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var y = 52 + (i * 22);
            Cv2.Circle(img, new Point(24, y - 4), 5, item.Color, -1);
            Cv2.PutText(img, item.Label, new Point(36, y), HersheyFonts.HersheySimplex, 0.45, new Scalar(230, 230, 230), 1, LineTypes.AntiAlias);
        }
    }
}
