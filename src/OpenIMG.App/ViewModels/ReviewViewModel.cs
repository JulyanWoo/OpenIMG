using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenIMG.App.Helpers;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Abstractions.Storage;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Entities;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.App.ViewModels;

public partial class ReviewViewModel : ObservableObject
{
    private readonly IImageAssetRepository _assetRepository;
    private readonly IFileSystemService _fileService;
    private string? _groundTruthPath;

    [ObservableProperty]
    private ImageAsset _asset;

    [ObservableProperty]
    private RestorationAttempt? _latestAttempt;

    [ObservableProperty]
    private FurnitureAnalysis? _analysis;

    [ObservableProperty]
    private LocalValidationReport? _localReport;

    [ObservableProperty]
    private GeminiValidationReport? _geminiReport;

    [ObservableProperty]
    private BitmapSource? _originalBitmap;

    [ObservableProperty]
    private BitmapSource? _restoredBitmap;

    [ObservableProperty]
    private string _decisionTitle = "Review Decision";

    // --- Phase 4D Barrier 3 & Barrier 4 Routing Diagnostics ---
    [ObservableProperty]
    private string _barrier3Decision = "Unknown";

    [ObservableProperty]
    private string _barrier4Routing = "Not Evaluated";

    [ObservableProperty]
    private string _barrier4RoutingExplanation = string.Empty;

    // --- Phase 3 Blind Review & Ground Truth Properties ---
    [ObservableProperty]
    private string _calibrationId = string.Empty;

    [ObservableProperty]
    private bool _isCalibrationItem;

    [ObservableProperty]
    private HumanGroundTruthJudgment _humanJudgment = HumanGroundTruthJudgment.Pending;

    [ObservableProperty]
    private bool _isBadColor;

    [ObservableProperty]
    private bool _isBadGeometry;

    [ObservableProperty]
    private bool _isBadComponent;

    [ObservableProperty]
    private bool _isBadMaterial;

    [ObservableProperty]
    private bool _isBadAddedDetail;

    [ObservableProperty]
    private bool _isBadRemovedDetail;

    [ObservableProperty]
    private bool _isBadComposition;

    [ObservableProperty]
    private string _humanNotes = string.Empty;

    [ObservableProperty]
    private AnalysisGroundTruthQuality _analysisQuality = AnalysisGroundTruthQuality.Uncertain;

    [ObservableProperty]
    private ProtectedRegionQuality _regionQuality = ProtectedRegionQuality.Approximate;

    [ObservableProperty]
    private string _groundTruthSaveStatus = string.Empty;

    public event Action? RequestClose;

    public ReviewViewModel(
        ImageAsset asset,
        IImageAssetRepository assetRepository,
        IFileSystemService fileService)
    {
        _asset = asset;
        _assetRepository = assetRepository;
        _fileService = fileService;

        LoadAttemptDetails();
        LoadCalibrationContext();
    }

    private void LoadAttemptDetails()
    {
        var job = Asset.ProcessingJobs.OrderByDescending(j => j.CreatedAt).FirstOrDefault();
        if (job != null)
        {
            if (!string.IsNullOrEmpty(job.FurnitureAnalysisJson))
            {
                try
                {
                    Analysis = JsonSerializer.Deserialize<FurnitureAnalysis>(job.FurnitureAnalysisJson);
                }
                catch { }
            }

            LatestAttempt = job.Attempts.OrderByDescending(a => a.AttemptNumber).FirstOrDefault();
            if (LatestAttempt != null)
            {
                if (!string.IsNullOrEmpty(LatestAttempt.LocalValidationReportJson))
                {
                    try
                    {
                        LocalReport = JsonSerializer.Deserialize<LocalValidationReport>(LatestAttempt.LocalValidationReportJson);
                    }
                    catch { }
                }

                if (!string.IsNullOrEmpty(LatestAttempt.GeminiValidationReportJson))
                {
                    try
                    {
                        GeminiReport = JsonSerializer.Deserialize<GeminiValidationReport>(LatestAttempt.GeminiValidationReportJson);
                    }
                    catch { }
                }
                else if (!string.IsNullOrEmpty(LatestAttempt.CalibrationRemoteValidationJson))
                {
                    try
                    {
                        GeminiReport = JsonSerializer.Deserialize<GeminiValidationReport>(LatestAttempt.CalibrationRemoteValidationJson);
                    }
                    catch { }
                }

                if (!string.IsNullOrEmpty(LatestAttempt.GeneratedImagePath) && File.Exists(LatestAttempt.GeneratedImagePath))
                {
                    try
                    {
                        RestoredBitmap = BitmapHelper.LoadBitmapWithExifOrientation(LatestAttempt.GeneratedImagePath);
                    }
                    catch { }
                }

                if (LocalReport != null)
                {
                    var decisionEngine = new ValidationDecisionEngine(new OpenImgOptions());
                    var dec = decisionEngine.EvaluateLocalReport(LocalReport, out _);
                    Barrier3Decision = dec.ToString();
                }

                if (!string.IsNullOrEmpty(LatestAttempt.RemoteValidationRequirement))
                {
                    Barrier4Routing = LatestAttempt.RemoteValidationRequirement;
                    if (LatestAttempt.RemoteValidationSkipped)
                    {
                        Barrier4RoutingExplanation = "Skipped because local validation produced a low-risk acceptance.";
                    }
                    else if (LatestAttempt.RemoteValidationRequirement == "BlockedByLocalRejection")
                    {
                        Barrier4RoutingExplanation = "Blocked because local deterministic evidence found a blocking physical violation (Barrier 3 Rejected).";
                    }
                    else if (!string.IsNullOrEmpty(LatestAttempt.RemoteValidationReasonsJson))
                    {
                        try
                        {
                            var reasons = JsonSerializer.Deserialize<List<string>>(LatestAttempt.RemoteValidationReasonsJson);
                            if (reasons != null && reasons.Count > 0)
                            {
                                Barrier4RoutingExplanation = $"Required because {string.Join(", ", reasons)}.";
                            }
                        }
                        catch { }
                    }
                }
                else if (LocalReport != null)
                {
                    var policy = new RemoteValidationPolicy(new OpenImgOptions());
                    var dec = Enum.TryParse<ValidationDecision>(Barrier3Decision, out var d) ? d : (LocalReport.Passed ? ValidationDecision.Accepted : ValidationDecision.Rejected);
                    var eval = policy.Evaluate(LocalReport, dec);
                    Barrier4Routing = eval.Requirement.ToString();
                    Barrier4RoutingExplanation = eval.Explanation;
                }
            }
        }

        if (File.Exists(Asset.OriginalFilePath))
        {
            try
            {
                OriginalBitmap = BitmapHelper.LoadBitmapWithExifOrientation(Asset.OriginalFilePath);
            }
            catch { }
        }

        DecisionTitle = $"Review: {Asset.OriginalFileName} (Status: {Asset.Status})";
    }

    private void LoadCalibrationContext()
    {
        try
        {
            var manifestPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "calibration", "phase3", "calibration_manifest.json");
            if (!File.Exists(manifestPath))
            {
                // Try workspace root fallback
                manifestPath = Path.Combine(Directory.GetCurrentDirectory(), "calibration", "phase3", "calibration_manifest.json");
            }

            if (File.Exists(manifestPath))
            {
                var manifestText = File.ReadAllText(manifestPath);
                var items = JsonSerializer.Deserialize<List<CalibrationManifestItem>>(manifestText);
                var matched = items?.FirstOrDefault(i =>
                    (!string.IsNullOrEmpty(Asset.Sha256Hash) && string.Equals(i.SourceSha256, Asset.Sha256Hash, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(i.SourceFileName, Asset.OriginalFileName, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    CalibrationId = matched.CalibrationId;
                    IsCalibrationItem = true;
                    DecisionTitle = $"Phase 3 Calibration [{CalibrationId}] ({matched.Category}): {Asset.OriginalFileName}";

                    // Try loading existing ground truth
                    _groundTruthPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, "phase3_ground_truth.json");
                    if (File.Exists(_groundTruthPath))
                    {
                        var gtText = File.ReadAllText(_groundTruthPath);
                        var gts = JsonSerializer.Deserialize<List<HumanGroundTruth>>(gtText);
                        var existing = gts?.FirstOrDefault(g => g.CalibrationId == CalibrationId || string.Equals(g.SourceFileName, Asset.OriginalFileName, StringComparison.OrdinalIgnoreCase));
                        if (existing != null)
                        {
                            HumanJudgment = existing.OverallJudgment;
                            HumanNotes = existing.HumanNotes ?? string.Empty;
                            AnalysisQuality = existing.AnalysisQuality;
                            RegionQuality = existing.RegionQuality;

                            IsBadColor = existing.DefectTags.Contains(DefectTag.BadColor);
                            IsBadGeometry = existing.DefectTags.Contains(DefectTag.BadGeometry);
                            IsBadComponent = existing.DefectTags.Contains(DefectTag.BadComponent);
                            IsBadMaterial = existing.DefectTags.Contains(DefectTag.BadMaterial);
                            IsBadAddedDetail = existing.DefectTags.Contains(DefectTag.BadAddedDetail);
                            IsBadRemovedDetail = existing.DefectTags.Contains(DefectTag.BadRemovedDetail);
                            IsBadComposition = existing.DefectTags.Contains(DefectTag.BadComposition);
                            GroundTruthSaveStatus = $"Loaded human ground truth recorded at {existing.ReviewedAt:g}";
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore calibration context load errors gracefully
        }
    }

    [RelayCommand]
    public async Task SetJudgmentGoodAsync()
    {
        HumanJudgment = HumanGroundTruthJudgment.Good;
        // Uncheck defect tags when marking good
        IsBadColor = false;
        IsBadGeometry = false;
        IsBadComponent = false;
        IsBadMaterial = false;
        IsBadAddedDetail = false;
        IsBadRemovedDetail = false;
        IsBadComposition = false;
        await SaveGroundTruthAsync();
    }

    [RelayCommand]
    public async Task SetJudgmentUncertainAsync()
    {
        HumanJudgment = HumanGroundTruthJudgment.Uncertain;
        await SaveGroundTruthAsync();
    }

    [RelayCommand]
    public async Task SetJudgmentBadAsync()
    {
        HumanJudgment = HumanGroundTruthJudgment.Bad;
        await SaveGroundTruthAsync();
    }

    [RelayCommand]
    public async Task SaveGroundTruthAsync()
    {
        if (!IsCalibrationItem || string.IsNullOrEmpty(_groundTruthPath))
        {
            GroundTruthSaveStatus = "This item is not part of the Phase 3 calibration manifest.";
            return;
        }

        var defectTags = new List<DefectTag>();
        if (IsBadColor) defectTags.Add(DefectTag.BadColor);
        if (IsBadGeometry) defectTags.Add(DefectTag.BadGeometry);
        if (IsBadComponent) defectTags.Add(DefectTag.BadComponent);
        if (IsBadMaterial) defectTags.Add(DefectTag.BadMaterial);
        if (IsBadAddedDetail) defectTags.Add(DefectTag.BadAddedDetail);
        if (IsBadRemovedDetail) defectTags.Add(DefectTag.BadRemovedDetail);
        if (IsBadComposition) defectTags.Add(DefectTag.BadComposition);

        if (defectTags.Count > 0 && HumanJudgment == HumanGroundTruthJudgment.Pending)
        {
            HumanJudgment = HumanGroundTruthJudgment.Bad;
        }

        var entry = new HumanGroundTruth
        {
            CalibrationId = !string.IsNullOrEmpty(CalibrationId) ? CalibrationId : Asset.OriginalFileName,
            SourceFileName = Asset.OriginalFileName,
            OverallJudgment = HumanJudgment,
            DefectTags = defectTags,
            HumanNotes = HumanNotes,
            AnalysisQuality = AnalysisQuality,
            RegionQuality = RegionQuality,
            ReviewedAt = DateTimeOffset.UtcNow
        };

        try
        {
            var existingList = await Phase3CalibrationService.LoadGroundTruthAsync(_groundTruthPath);
            existingList.RemoveAll(x => x.CalibrationId == entry.CalibrationId || string.Equals(x.SourceFileName, entry.SourceFileName, StringComparison.OrdinalIgnoreCase));
            existingList.Add(entry);
            existingList = existingList.OrderBy(x => x.CalibrationId).ToList();

            await Phase3CalibrationService.SaveGroundTruthAsync(_groundTruthPath, existingList);
            GroundTruthSaveStatus = $"Ground truth saved ({entry.OverallJudgment}) at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            GroundTruthSaveStatus = $"Error saving ground truth: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task AcceptManuallyAsync()
    {
        if (LatestAttempt != null)
        {
            LatestAttempt.ManualApproval = true;
            LatestAttempt.FinalDecision = ValidationDecision.Accepted;
            await _assetRepository.UpdateAttemptAsync(LatestAttempt);
        }

        Asset.Status = ImageProcessingStatus.Accepted;
        await _assetRepository.UpdateAsync(Asset);

        // Move generated image to Accepted/ folder if it exists
        if (LatestAttempt?.GeneratedImagePath != null && File.Exists(LatestAttempt.GeneratedImagePath))
        {
            var projectDir = Path.GetDirectoryName(Path.GetDirectoryName(LatestAttempt.GeneratedImagePath));
            if (projectDir != null)
            {
                var acceptedDir = Path.Combine(projectDir, "Accepted");
                Directory.CreateDirectory(acceptedDir);
                var dest = Path.Combine(acceptedDir, Path.GetFileName(LatestAttempt.GeneratedImagePath));
                File.Copy(LatestAttempt.GeneratedImagePath, dest, overwrite: true);
            }
        }

        RequestClose?.Invoke();
    }

    [RelayCommand]
    public async Task RejectAsync()
    {
        if (LatestAttempt != null)
        {
            LatestAttempt.FinalDecision = ValidationDecision.Rejected;
            await _assetRepository.UpdateAttemptAsync(LatestAttempt);
        }

        Asset.Status = ImageProcessingStatus.Failed;
        await _assetRepository.UpdateAsync(Asset);
        RequestClose?.Invoke();
    }

    [RelayCommand]
    public async Task RetryAsync()
    {
        Asset.Status = ImageProcessingStatus.Pending;
        await _assetRepository.UpdateAsync(Asset);
        RequestClose?.Invoke();
    }

    [RelayCommand]
    public void Close()
    {
        RequestClose?.Invoke();
    }
}
