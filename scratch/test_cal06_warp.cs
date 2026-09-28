using System;
using System.IO;
using OpenCvSharp;

var cal06Source = @"E:\IMAGENES TEST\20170710_154821.jpg";
var cal06Candidate = @"D:\IdeaProjects\PERSONAL\OpenIMG\calibration\phase4f2-general-authority-pilot\CAL06\generated_candidate.png";

using var c6OrigRaw = Cv2.ImRead(cal06Source);
using var c6RestRaw = Cv2.ImRead(cal06Candidate);
using var c6Orig = new Mat();
using var c6Rest = new Mat();
Cv2.Resize(c6OrigRaw, c6Orig, new Size(1024, 768));
Cv2.Resize(c6RestRaw, c6Rest, new Size(1024, 768));

using var orb = ORB.Create(2000);
using var kptsOrig = new Mat();
using var kptsRest = new Mat();
using var descOrig = new Mat();
using var descRest = new Mat();
orb.DetectAndCompute(c6Orig, null, out var keypointsOrig, descOrig);
orb.DetectAndCompute(c6Rest, null, out var keypointsRest, descRest);

using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: true);
var matches = matcher.Match(descOrig, descRest);
var goodMatches = matches.OrderBy(m => m.Distance).Take(Math.Min(200, matches.Length)).ToArray();
var ptsOrig = goodMatches.Select(m => keypointsOrig[m.QueryIdx].Pt).ToArray();
var ptsRest = goodMatches.Select(m => keypointsRest[m.TrainIdx].Pt).ToArray();

using var inliersH = new Mat();
using var hMatrix = Cv2.FindHomography(InputArray.Create(ptsRest), InputArray.Create(ptsOrig), HomographyMethods.Ransac, 5.0, inliersH);
var hInliers = Cv2.CountNonZero(inliersH);
var hRatio = (double)hInliers / goodMatches.Length;

Console.WriteLine($"hInliers: {hInliers}, hRatio: {hRatio:P1}");
if (hMatrix != null && !hMatrix.Empty())
{
    using var aligned = new Mat();
    Cv2.WarpPerspective(c6Rest, aligned, hMatrix, c6Orig.Size());
    var outPath = @"D:\IdeaProjects\PERSONAL\OpenIMG\scratch\cal06_aligned_h.png";
    aligned.SaveImage(outPath);
    Console.WriteLine($"Saved aligned image to {outPath}");

    // Check SSIM between c6Orig and aligned
    using var grayO = new Mat();
    using var grayA = new Mat();
    Cv2.CvtColor(c6Orig, grayO, ColorConversionCodes.BGR2GRAY);
    Cv2.CvtColor(aligned, grayA, ColorConversionCodes.BGR2GRAY);

    // Check edges in lower negative space (y > 450)
    var lowerRect = new Rect(50, 450, 900, 280);
    using var roiA = new Mat(grayA, lowerRect);
    using var edgesA = new Mat();
    Cv2.Canny(roiA, edgesA, 70, 160);
    var edgesInLower = Cv2.CountNonZero(edgesA);
    Console.WriteLine($"Edges in lower space of candidate: {edgesInLower}");

    using var roiO = new Mat(grayO, lowerRect);
    using var edgesO = new Mat();
    Cv2.Canny(roiO, edgesO, 70, 160);
    var edgesInLowerOrig = Cv2.CountNonZero(edgesO);
    Console.WriteLine($"Edges in lower space of orig: {edgesInLowerOrig}");
}
