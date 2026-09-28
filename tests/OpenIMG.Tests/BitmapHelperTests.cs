using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using OpenIMG.App.Helpers;
using Xunit;

namespace OpenIMG.Tests;

public class BitmapHelperTests
{
    [Fact]
    public void LoadBitmapWithExifOrientation_FileNotFound_ThrowsFileNotFoundException()
    {
        Assert.Throws<FileNotFoundException>(() =>
            BitmapHelper.LoadBitmapWithExifOrientation("C:\\non_existent_file_path_12345.jpg"));
    }

    [Fact]
    public void LoadBitmapWithExifOrientation_EmptyPath_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            BitmapHelper.LoadBitmapWithExifOrientation(""));
    }

    [Fact]
    public void LoadBitmapWithExifOrientation_RealArchivePhotoWithOrientation6_RotatesUpright()
    {
        // Use an existing test photograph from the archive if available
        string archivePath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        if (!File.Exists(archivePath))
        {
            // Skip test if external drive not present in build environment
            return;
        }

        // Run on STA thread as required by WPF Dispatcher/Media if needed
        BitmapSource? result = null;
        var thread = new Thread(() =>
        {
            result = BitmapHelper.LoadBitmapWithExifOrientation(archivePath);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.NotNull(result);
        // The raw camera frame is 3264x2448 with Orientation = 6 (Rotate 90 CW)
        // Upright rotated dimensions must have height > width (portrait)
        Assert.True(result.PixelHeight > result.PixelWidth,
            $"Expected portrait upright orientation (Height > Width), but got {result.PixelWidth}x{result.PixelHeight}");
        Assert.Equal(2448, result.PixelWidth);
        Assert.Equal(3264, result.PixelHeight);
    }

    [Fact]
    public void LoadBitmapWithExifOrientation_RealArchivePhoto_MatchesOpenCvAutoOrientation()
    {
        string archivePath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        if (!File.Exists(archivePath))
            return;

        BitmapSource? wpfBitmap = null;
        var thread = new Thread(() =>
        {
            wpfBitmap = BitmapHelper.LoadBitmapWithExifOrientation(archivePath);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.NotNull(wpfBitmap);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(wpfBitmap));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);

        using var wpfDecoded = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
        using var openCvDecoded = Cv2.ImRead(archivePath, ImreadModes.Color);
        Assert.False(wpfDecoded.Empty());
        Assert.False(openCvDecoded.Empty());
        Assert.Equal(openCvDecoded.Width, wpfDecoded.Width);
        Assert.Equal(openCvDecoded.Height, wpfDecoded.Height);

        using var wpfSmall = new Mat();
        using var openCvSmall = new Mat();
        Cv2.Resize(wpfDecoded, wpfSmall, new Size(192, 256), interpolation: InterpolationFlags.Area);
        Cv2.Resize(openCvDecoded, openCvSmall, new Size(192, 256), interpolation: InterpolationFlags.Area);
        using var difference = new Mat();
        Cv2.Absdiff(wpfSmall, openCvSmall, difference);
        var meanDifference = Cv2.Mean(difference);
        var averageChannelDifference = (meanDifference.Val0 + meanDifference.Val1 + meanDifference.Val2) / 3.0;

        Assert.True(
            averageChannelDifference < 3.0,
            $"WPF viewer orientation does not match OpenCV auto-orientation. Mean channel difference: {averageChannelDifference:F3}");
    }

    [Fact]
    public void LoadBitmapWithExifOrientation_WithDecodePixelWidth_ScalesProportionally()
    {
        string archivePath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        if (!File.Exists(archivePath))
        {
            return;
        }

        BitmapSource? result = null;
        var thread = new Thread(() =>
        {
            result = BitmapHelper.LoadBitmapWithExifOrientation(archivePath, decodePixelWidth: 1280);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.NotNull(result);
        Assert.Equal(1280, result.PixelWidth);
        Assert.True(result.PixelHeight > 1280);
    }
}
