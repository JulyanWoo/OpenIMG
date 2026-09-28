using System;
using OpenCvSharp;

var origPath = @"E:\IMAGENES TEST\20170710_154821.jpg";
var restPath = @"D:\IdeaProjects\PERSONAL\OpenIMG\calibration\phase4f2-general-authority-pilot\CAL06\generated_candidate.png";

using var origMatRaw = Cv2.ImRead(origPath);
using var restMatRaw = Cv2.ImRead(restPath);

Console.WriteLine($"Orig size: {origMatRaw.Width}x{origMatRaw.Height}");
Console.WriteLine($"Rest size: {restMatRaw.Width}x{restMatRaw.Height}");

// Resize to 1024
using var orig = new Mat();
using var rest = new Mat();
Cv2.Resize(origMatRaw, orig, new Size(1024, 768));
Cv2.Resize(restMatRaw, rest, new Size(1024, 768));

using var orb = ORB.Create(2000);
using var kptsOrig = new Mat();
using var kptsRest = new Mat();
using var descOrig = new Mat();
using var descRest = new Mat();

orb.DetectAndCompute(orig, null, out var keypointsOrig, descOrig);
orb.DetectAndCompute(rest, null, out var keypointsRest, descRest);

Console.WriteLine($"kptsOrig: {keypointsOrig.Length}, kptsRest: {keypointsRest.Length}");

using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: true);
var matches = matcher.Match(descOrig, descRest);
Console.WriteLine($"Matches: {matches.Length}");

var goodMatches = matches.OrderBy(m => m.Distance).Take(Math.Min(200, matches.Length)).ToArray();
var ptsOrig = goodMatches.Select(m => keypointsOrig[m.QueryIdx].Pt).ToArray();
var ptsRest = goodMatches.Select(m => keypointsRest[m.TrainIdx].Pt).ToArray();

using var inliers = new Mat();
using var simMat = Cv2.EstimateAffinePartial2D(InputArray.Create(ptsRest), InputArray.Create(ptsOrig), inliers, RobustEstimationAlgorithms.RANSAC, 4.0);
var inlierCount = Cv2.CountNonZero(inliers);
Console.WriteLine($"Similarity inliers: {inlierCount}/{goodMatches.Length} ({((double)inlierCount/goodMatches.Length):P1})");

using var inliersAff = new Mat();
using var affMat = Cv2.EstimateAffine2D(InputArray.Create(ptsRest), InputArray.Create(ptsOrig), inliersAff, RobustEstimationAlgorithms.RANSAC, 5.0);
var affInlierCount = Cv2.CountNonZero(inliersAff);
Console.WriteLine($"Affine inliers: {affInlierCount}/{goodMatches.Length} ({((double)affInlierCount/goodMatches.Length):P1})");

using var inliersH = new Mat();
using var hMat = Cv2.FindHomography(InputArray.Create(ptsRest), InputArray.Create(ptsOrig), HomographyMethods.Ransac, 5.0, inliersH);
var hInlierCount = Cv2.CountNonZero(inliersH);
Console.WriteLine($"Homography inliers: {hInlierCount}/{goodMatches.Length} ({((double)hInlierCount/goodMatches.Length):P1})");
