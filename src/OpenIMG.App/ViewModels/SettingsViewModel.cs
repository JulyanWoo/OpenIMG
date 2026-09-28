using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenIMG.Application.Configuration;
using OpenIMG.Infrastructure.Configuration;

namespace OpenIMG.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly OpenImgOptions _options;

    [ObservableProperty]
    private string _databasePath;

    [ObservableProperty]
    private string _webView2ProfilePath;

    [ObservableProperty]
    private string _defaultOutputDirectory;

    [ObservableProperty]
    private int _maxAutomaticAttempts;

    [ObservableProperty]
    private double _minStructuralSimilarity;

    [ObservableProperty]
    private double _minEdgeSimilarity;

    [ObservableProperty]
    private double _minSilhouetteSimilarity;

    [ObservableProperty]
    private double _maxAllowedGlobalColorDifference;

    [ObservableProperty]
    private double _maxAllowedNormalizedColorDistributionDifference;

    [ObservableProperty]
    private double _maxAllowedChangedAreaPercentage;

    [ObservableProperty]
    private double _maxAllowedLargestChangedRegionPercentage;

    [ObservableProperty]
    private double _maxAllowedProtectedAreaChangedPercentage;

    [ObservableProperty]
    private double _minImageRegistrationConfidence;

    [ObservableProperty]
    private int _pageLoadTimeoutSeconds;

    [ObservableProperty]
    private int _responseTimeoutSeconds;

    public event Action? RequestClose;

    public SettingsViewModel(OpenImgOptions options)
    {
        _options = options;

        _databasePath = options.DatabasePath;
        _webView2ProfilePath = options.WebView2ProfilePath;
        _defaultOutputDirectory = options.DefaultOutputDirectory;
        _maxAutomaticAttempts = options.MaxAutomaticAttempts;

        _minStructuralSimilarity = options.MinStructuralSimilarity;
        _minEdgeSimilarity = options.MinEdgeSimilarity;
        _minSilhouetteSimilarity = options.MinSilhouetteSimilarity;
        _maxAllowedGlobalColorDifference = options.MaxAllowedGlobalColorDifference;
        _maxAllowedNormalizedColorDistributionDifference = options.MaxAllowedNormalizedColorDistributionDifference;
        _maxAllowedChangedAreaPercentage = options.MaxAllowedChangedAreaPercentage;
        _maxAllowedLargestChangedRegionPercentage = options.MaxAllowedLargestChangedRegionPercentage;
        _maxAllowedProtectedAreaChangedPercentage = options.MaxAllowedProtectedAreaChangedPercentage;
        _minImageRegistrationConfidence = options.MinImageRegistrationConfidence;

        _pageLoadTimeoutSeconds = options.PageLoadTimeoutSeconds;
        _responseTimeoutSeconds = options.ResponseTimeoutSeconds;
    }

    [RelayCommand]
    public void Save()
    {
        _options.DatabasePath = DatabasePath;
        _options.WebView2ProfilePath = WebView2ProfilePath;
        _options.DefaultOutputDirectory = DefaultOutputDirectory;
        _options.MaxAutomaticAttempts = MaxAutomaticAttempts;

        _options.MinStructuralSimilarity = MinStructuralSimilarity;
        _options.MinEdgeSimilarity = MinEdgeSimilarity;
        _options.MinSilhouetteSimilarity = MinSilhouetteSimilarity;
        _options.MaxAllowedGlobalColorDifference = MaxAllowedGlobalColorDifference;
        _options.MaxAllowedNormalizedColorDistributionDifference = MaxAllowedNormalizedColorDistributionDifference;
        _options.MaxAllowedChangedAreaPercentage = MaxAllowedChangedAreaPercentage;
        _options.MaxAllowedLargestChangedRegionPercentage = MaxAllowedLargestChangedRegionPercentage;
        _options.MaxAllowedProtectedAreaChangedPercentage = MaxAllowedProtectedAreaChangedPercentage;
        _options.MinImageRegistrationConfidence = MinImageRegistrationConfidence;

        _options.PageLoadTimeoutSeconds = PageLoadTimeoutSeconds;
        _options.ResponseTimeoutSeconds = ResponseTimeoutSeconds;

        SettingsService.SaveSettings(_options);
        RequestClose?.Invoke();
    }

    [RelayCommand]
    public void Cancel()
    {
        RequestClose?.Invoke();
    }
}
