using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenIMG.App.Helpers;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Orchestration;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Abstractions.Storage;
using OpenIMG.Application.Configuration;
using OpenIMG.Core.Entities;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly IProjectRepository _projectRepository;
    private readonly IImageAssetRepository _assetRepository;
    private readonly IFileSystemService _fileService;
    private readonly IProcessingQueue _queue;
    private readonly IGeminiWebClient _webClient;
    private readonly OpenImgOptions _options;
    private readonly ILogger<MainViewModel> _logger;

    [ObservableProperty]
    private Project? _currentProject;

    [ObservableProperty]
    private string _selectedFilter = "All";

    [ObservableProperty]
    private AssetItemViewModel? _selectedAsset;

    [ObservableProperty]
    private BitmapSource? _selectedOriginalBitmap;

    [ObservableProperty]
    private BitmapSource? _selectedRestoredBitmap;

    [ObservableProperty]
    private bool _isBrowserVisible = true;

    [ObservableProperty]
    private string _geminiStatusText = "Connecting...";

    [ObservableProperty]
    private bool _isGeminiReady;

    [ObservableProperty]
    private bool _isQueueRunning;

    [ObservableProperty]
    private bool _isQueuePaused;

    [ObservableProperty]
    private string _queueStatusText = "Ready";

    [ObservableProperty]
    private double _queueProgress;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _pendingCount;

    [ObservableProperty]
    private int _processingCount;

    [ObservableProperty]
    private int _acceptedCount;

    [ObservableProperty]
    private int _reviewCount;

    [ObservableProperty]
    private int _failedCount;

    public ObservableCollection<AssetItemViewModel> AllAssets { get; } = new();
    public ObservableCollection<AssetItemViewModel> FilteredAssets { get; } = new();
    public ObservableCollection<ValidationEvidence> CurrentEvidences { get; } = new();

    public MainViewModel(
        IProjectRepository projectRepository,
        IImageAssetRepository assetRepository,
        IFileSystemService fileService,
        IProcessingQueue queue,
        IGeminiWebClient webClient,
        OpenImgOptions options,
        ILogger<MainViewModel> logger)
    {
        _projectRepository = projectRepository;
        _assetRepository = assetRepository;
        _fileService = fileService;
        _queue = queue;
        _webClient = webClient;
        _options = options;
        _logger = logger;

        _queue.StateChanged += OnQueueStateChanged;
        _queue.AssetProgress += OnAssetProgress;
    }

    public async Task InitializeAsync()
    {
        // Load default or last project
        var projects = await _projectRepository.GetAllAsync();
        if (projects.Count > 0)
        {
            CurrentProject = projects[0];
            await LoadAssetsForProjectAsync(CurrentProject.Id);
        }
        else
        {
            // Create default project
            var defaultProj = new Project
            {
                Name = "Default Furniture Archive",
                SourceDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "FurnitureArchive"),
                OutputDirectory = _options.DefaultOutputDirectory
            };
            CurrentProject = await _projectRepository.CreateAsync(defaultProj);
            _fileService.EnsureProjectOutputDirectories(CurrentProject.OutputDirectory);
        }

        _ = MonitorGeminiStatusAsync();
    }

    private async Task MonitorGeminiStatusAsync()
    {
        while (true)
        {
            try
            {
                var report = await _webClient.CheckCompatibilityAsync();
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (!report.PageLoaded)
                    {
                        GeminiStatusText = "Gemini Loading...";
                        IsGeminiReady = false;
                    }
                    else if (!report.Authenticated)
                    {
                        GeminiStatusText = "Sign-in Required in Browser";
                        IsGeminiReady = false;
                    }
                    else if (report.IsFullyCompatible)
                    {
                        GeminiStatusText = "Gemini Connected & Ready";
                        IsGeminiReady = true;
                    }
                    else
                    {
                        GeminiStatusText = "Gemini UI Compatible";
                        IsGeminiReady = true;
                    }
                });
            }
            catch
            {
                // Browser might still be initializing
            }

            await Task.Delay(5000);
        }
    }

    public async Task LoadAssetsForProjectAsync(Guid projectId)
    {
        var assets = await _assetRepository.GetByProjectIdAsync(projectId);
        AllAssets.Clear();

        var thumbDir = Path.Combine(_options.DefaultOutputDirectory, "Temp", "Thumbnails");

        foreach (var a in assets)
        {
            var vm = new AssetItemViewModel(a);
            AllAssets.Add(vm);

            // Lazy thumbnail generation if missing
            if (string.IsNullOrEmpty(vm.ThumbnailPath) && File.Exists(a.OriginalFilePath))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var thumb = await _fileService.GenerateThumbnailAsync(a.OriginalFilePath, thumbDir);
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            a.ThumbnailPath = thumb;
                            vm.ThumbnailPath = thumb;
                        });
                        await _assetRepository.UpdateAsync(a);
                    }
                    catch
                    {
                        // Ignore thumbnail generation errors
                    }
                });
            }
        }

        UpdateCounts();
        ApplyFilter(SelectedFilter);
    }

    [RelayCommand]
    public async Task ImportFolderAsync(string? folderPath = null)
    {
        if (CurrentProject == null) return;

        var targetFolder = folderPath;
        if (string.IsNullOrEmpty(targetFolder))
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Folder Containing Furniture Photographs"
            };
            if (dialog.ShowDialog() == true)
            {
                targetFolder = dialog.FolderName;
            }
        }

        if (string.IsNullOrEmpty(targetFolder) || !Directory.Exists(targetFolder))
            return;

        CurrentProject.SourceDirectory = targetFolder;
        await _projectRepository.UpdateAsync(CurrentProject);

        var files = _fileService.GetSupportedImageFiles(targetFolder);
        var thumbDir = Path.Combine(CurrentProject.OutputDirectory, "Temp", "Thumbnails");

        int imported = 0;
        int duplicates = 0;

        foreach (var file in files)
        {
            var hash = await _fileService.ComputeSha256Async(file);
            var existing = await _assetRepository.GetByHashAsync(CurrentProject.Id, hash);
            if (existing != null)
            {
                duplicates++;
                continue;
            }

            var dims = _fileService.GetImageDimensions(file);
            var fi = new FileInfo(file);

            var asset = new ImageAsset
            {
                ProjectId = CurrentProject.Id,
                OriginalFileName = Path.GetFileName(file),
                OriginalFilePath = file,
                Sha256Hash = hash,
                FileSizeBytes = fi.Length,
                Width = dims?.Width,
                Height = dims?.Height,
                Status = ImageProcessingStatus.Pending
            };

            var thumb = await _fileService.GenerateThumbnailAsync(file, thumbDir);
            asset.ThumbnailPath = thumb;

            await _assetRepository.AddAsync(asset);
            var vm = new AssetItemViewModel(asset);
            AllAssets.Add(vm);
            imported++;
        }

        UpdateCounts();
        ApplyFilter(SelectedFilter);
        _logger.LogInformation("Import complete: {Imported} new assets added, {Duplicates} duplicates skipped.", imported, duplicates);
    }

    [RelayCommand]
    public void SetFilter(string filter)
    {
        SelectedFilter = filter;
        ApplyFilter(filter);
    }

    private void ApplyFilter(string filter)
    {
        FilteredAssets.Clear();

        IEnumerable<AssetItemViewModel> query = filter switch
        {
            "Pending" => AllAssets.Where(a => a.Status == ImageProcessingStatus.Pending),
            "Processing" => AllAssets.Where(a => a.Status == ImageProcessingStatus.Analyzing ||
                                                a.Status == ImageProcessingStatus.Restoring ||
                                                a.Status == ImageProcessingStatus.LocalValidation ||
                                                a.Status == ImageProcessingStatus.RemoteValidation),
            "Accepted" => AllAssets.Where(a => a.Status == ImageProcessingStatus.Accepted),
            "Review" => AllAssets.Where(a => a.Status == ImageProcessingStatus.NeedsReview),
            "Failed" => AllAssets.Where(a => a.Status == ImageProcessingStatus.Failed),
            _ => AllAssets
        };

        foreach (var item in query)
        {
            FilteredAssets.Add(item);
        }

        if (SelectedAsset == null && FilteredAssets.Count > 0)
        {
            SelectedAsset = FilteredAssets[0];
        }
    }

    partial void OnSelectedAssetChanged(AssetItemViewModel? value)
    {
        LoadSelectedAssetImages(value);
    }

    private void LoadSelectedAssetImages(AssetItemViewModel? vm)
    {
        CurrentEvidences.Clear();
        SelectedOriginalBitmap = null;
        SelectedRestoredBitmap = null;

        if (vm == null) return;

        try
        {
            if (File.Exists(vm.OriginalFilePath))
            {
                SelectedOriginalBitmap = BitmapHelper.LoadBitmapWithExifOrientation(vm.OriginalFilePath, 1280);
            }

            if (!string.IsNullOrEmpty(vm.RestoredImagePath) && File.Exists(vm.RestoredImagePath))
            {
                SelectedRestoredBitmap = BitmapHelper.LoadBitmapWithExifOrientation(vm.RestoredImagePath, 1280);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading bitmaps for preview");
        }
    }

    private void UpdateCounts()
    {
        TotalCount = AllAssets.Count;
        PendingCount = AllAssets.Count(a => a.Status == ImageProcessingStatus.Pending);
        ProcessingCount = AllAssets.Count(a => a.Status == ImageProcessingStatus.Analyzing ||
                                               a.Status == ImageProcessingStatus.Restoring ||
                                               a.Status == ImageProcessingStatus.LocalValidation ||
                                               a.Status == ImageProcessingStatus.RemoteValidation);
        AcceptedCount = AllAssets.Count(a => a.Status == ImageProcessingStatus.Accepted);
        ReviewCount = AllAssets.Count(a => a.Status == ImageProcessingStatus.NeedsReview);
        FailedCount = AllAssets.Count(a => a.Status == ImageProcessingStatus.Failed);
    }

    [RelayCommand]
    public async Task StartQueueAsync()
    {
        if (CurrentProject == null) return;
        IsQueueRunning = true;
        IsQueuePaused = false;
        await _queue.StartAsync(CurrentProject.Id);
    }

    [RelayCommand]
    public async Task StopQueueAsync()
    {
        await _queue.StopAsync();
        IsQueueRunning = false;
    }

    [RelayCommand]
    public async Task PauseQueueAsync()
    {
        await _queue.PauseAsync();
    }

    [RelayCommand]
    public async Task ResumeQueueAsync()
    {
        await _queue.ResumeAsync();
    }

    [RelayCommand]
    public async Task CancelCurrentAsync()
    {
        await _queue.CancelCurrentAsync();
    }

    [RelayCommand]
    public async Task RetrySelectedAsync()
    {
        if (SelectedAsset == null) return;
        await _queue.RetryAssetAsync(SelectedAsset.Id);
        SelectedAsset.Status = ImageProcessingStatus.Pending;
        SelectedAsset.RefreshState();
        UpdateCounts();
    }

    [RelayCommand]
    public void ToggleBrowser()
    {
        IsBrowserVisible = !IsBrowserVisible;
    }

    private void OnQueueStateChanged(object? sender, QueueStateChangedEventArgs e)
    {
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            IsQueueRunning = e.IsRunning;
            IsQueuePaused = e.IsPaused;
            QueueStatusText = e.Message;
            UpdateCounts();
        });
    }

    private void OnAssetProgress(object? sender, AssetProgressEventArgs e)
    {
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            QueueStatusText = $"{e.FileName}: {e.Step}";
            var vm = AllAssets.FirstOrDefault(a => a.Id == e.AssetId);
            if (vm != null)
            {
                vm.RefreshState();
                if (SelectedAsset?.Id == e.AssetId)
                {
                    LoadSelectedAssetImages(vm);
                }
            }
            UpdateCounts();
        });
    }
}
