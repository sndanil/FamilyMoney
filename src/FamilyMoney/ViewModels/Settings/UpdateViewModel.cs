using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FamilyMoney.Updates;

namespace FamilyMoney.ViewModels.Settings;

/// <summary>
/// Состояние проверки обновлений. Проверка и показ ссылки работают на всех
/// платформах; скачивание и установка — только там, где есть установщик.
/// </summary>
public partial class UpdateViewModel : ObservableObject
{
    private const int MaxReleaseNotesLength = 4000;

    private readonly IUpdateService _updateService;
    private readonly IUpdatePreferences _preferences;
    private readonly IAppLifecycle? _lifecycle;
    private UpdateInfo? _currentUpdate;
    private bool _startupResultShown;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    public partial bool IsChecking { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    public partial bool IsInstalling { get; set; }

    [ObservableProperty]
    public partial double ProgressValue { get; set; }

    [ObservableProperty]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsUpdateAvailable { get; set; }

    [ObservableProperty]
    public partial bool IsSkipped { get; set; }

    [ObservableProperty]
    public partial bool IsBannerVisible { get; set; }

    [ObservableProperty]
    public partial bool CheckOnStartup { get; set; }

    [ObservableProperty]
    public partial string Status { get; set; } = "Проверка ещё не выполнялась.";

    [ObservableProperty]
    public partial string LatestVersionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReleaseNotes { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReleaseUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReleaseSizeText { get; set; } = string.Empty;

    public string CurrentVersionText
    {
        get
        {
            var current = _updateService.CurrentVersion;
            return current.IsDevelopment
                ? $"{current.Version} (локальная сборка)"
                : current.Version;
        }
    }

    public bool HasReleaseNotes => !string.IsNullOrWhiteSpace(ReleaseNotes);

    public bool CanSkip => IsUpdateAvailable && !IsSkipped && !IsInstalling;

    public bool CanInstall => IsUpdateAvailable
        && !IsSkipped
        && !IsInstalling
        && _updateService.CanSelfUpdate
        && _currentUpdate is { HasManifest: true }
        && !string.IsNullOrWhiteSpace(_currentUpdate.Asset.Sha256);

    public string BannerText => IsUpdateAvailable
        ? $"Доступна версия {LatestVersionText}"
        : string.Empty;

    public UpdateViewModel(
        IUpdateService updateService,
        IUpdatePreferences preferences,
        IAppLifecycle? lifecycle = null)
    {
        _updateService = updateService;
        _preferences = preferences;
        _lifecycle = lifecycle;
        CheckOnStartup = preferences.Get().CheckOnStartup;
        ApplyStartupResult(UpdateResultStore.ReadAndDelete());
    }

    public void ApplyStartupResult(UpdateResult? result)
    {
        if (result == null)
        {
            return;
        }

        Status = result.Status switch
        {
            UpdateResultStatus.Success => string.IsNullOrWhiteSpace(result.Message)
                ? "Обновление установлено."
                : result.Message,
            UpdateResultStatus.RolledBack => string.IsNullOrWhiteSpace(result.Message)
                ? "Не удалось запустить новую версию, восстановлена предыдущая."
                : result.Message,
            _ => string.IsNullOrWhiteSpace(result.Message)
                ? "Обновление не установлено."
                : result.Message,
        };
        _startupResultShown = true;
    }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        await CheckInternalAsync(userInitiated: true);
    }

    public async Task CheckOnStartupAsync()
    {
        if (_startupResultShown || !CheckOnStartup)
        {
            return;
        }

        // Не тормозим запуск и не показываем окно поверх ещё не готового UI.
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (_startupResultShown || !CheckOnStartup)
        {
            return;
        }

        await CheckInternalAsync(userInitiated: false);
    }

    /// <summary>
    /// Продолжает фоновую загрузку (Android DownloadManager) после перезапуска
    /// приложения или возврата из фона.
    /// </summary>
    public async Task ResumePendingDownloadAsync()
    {
        if (IsInstalling)
        {
            return;
        }

        try
        {
            var pending = await _updateService.GetPendingUpdateAsync();
            if (pending == null || IsInstalling)
            {
                return;
            }

            ShowUpdate(pending, $"Продолжение загрузки версии {pending.Version}...");
            await InstallAsync();
        }
        catch (Exception)
        {
            Status = "Не удалось продолжить загрузку обновления.";
        }
    }

    private bool CanCheck() => !IsChecking && !IsInstalling;

    private async Task CheckInternalAsync(bool userInitiated)
    {
        if (IsChecking || IsInstalling)
        {
            return;
        }

        IsChecking = true;
        Status = "Проверка обновлений...";
        try
        {
            var result = await _updateService.CheckAsync(userInitiated);
            Apply(result);
        }
        catch (OperationCanceledException)
        {
            Status = "Проверка отменена.";
        }
        catch (Exception)
        {
            Status = "Не удалось проверить обновления.";
        }
        finally
        {
            IsChecking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstallVersion))]
    private async Task InstallAsync()
    {
        if (_currentUpdate is not { } update)
        {
            return;
        }

        IsInstalling = true;
        ProgressValue = 0;
        ProgressText = "Скачивание...";
        Status = $"Скачивание версии {update.Version}...";
        try
        {
            var progress = new Progress<UpdateProgress>(value =>
            {
                if (value.Fraction is { } fraction)
                {
                    ProgressValue = fraction * 100;
                }

                ProgressText = value.TotalBytes is > 0
                    ? $"{FormatSize(value.BytesReceived)} из {FormatSize(value.TotalBytes.Value)}"
                    : FormatSize(value.BytesReceived);
            });

            var download = await _updateService.DownloadAsync(update, progress);
            if (download.Status != DownloadStatus.Success
                || string.IsNullOrWhiteSpace(download.Path))
            {
                Status = download.Message;
                return;
            }

            ProgressValue = 100;
            ProgressText = "Установка...";
            Status = "Установка обновления...";
            var result = await _updateService.InstallAsync(update, download.Path);
            Status = result.Message;
            if (result.Status == InstallStatus.RestartPending)
            {
                ProgressText = "Перезапуск...";
                _lifecycle?.RequestExitForRestart();
            }
        }
        catch (OperationCanceledException)
        {
            Status = "Установка отменена.";
        }
        catch (Exception)
        {
            Status = "Не удалось установить обновление.";
        }
        finally
        {
            IsInstalling = false;
        }
    }

    private void Apply(UpdateCheckResult result)
    {
        switch (result.Status)
        {
            case UpdateCheckStatus.UpdateAvailable when result.Update is { } update:
                ShowUpdate(update, result.Message);
                break;

            case UpdateCheckStatus.UpToDate:
                ClearUpdate();
                Status = result.Message;
                break;

            case UpdateCheckStatus.Skipped:
                IsUpdateAvailable = false;
                _currentUpdate = null;
                IsSkipped = true;
                IsBannerVisible = false;
                LatestVersionText = string.Empty;
                ReleaseNotes = string.Empty;
                ReleaseUrl = string.Empty;
                ReleaseSizeText = string.Empty;
                ProgressValue = 0;
                ProgressText = string.Empty;
                Status = result.Message;
                break;

            case UpdateCheckStatus.Throttled:
                Status = result.Message;
                break;

            case UpdateCheckStatus.Disabled:
                ClearUpdate();
                Status = result.Message;
                break;

            case UpdateCheckStatus.DevelopmentBuild:
                ClearUpdate();
                Status = result.Message;
                break;

            case UpdateCheckStatus.NoReleases:
                ClearUpdate();
                Status = result.Message;
                break;

            case UpdateCheckStatus.NetworkError:
                Status = result.Message;
                break;

            case UpdateCheckStatus.RateLimited:
                Status = result.Message;
                break;

            case UpdateCheckStatus.InvalidData:
                ClearUpdate();
                Status = result.Message;
                break;

            case UpdateCheckStatus.Unsupported:
                ClearUpdate();
                Status = result.Message;
                break;

            default:
                Status = result.Message;
                break;
        }
    }

    private void ShowUpdate(UpdateInfo update, string message)
    {
        var preferences = _preferences.Get();
        IsSkipped = ReleaseVersion.TryParse(preferences.SkippedVersion, out var skipped)
            && ReleaseVersion.TryParse(update.Version, out var available)
            && skipped.CompareTo(available) == 0;

        _currentUpdate = update;
        IsUpdateAvailable = true;
        LatestVersionText = update.Version;
        ProgressValue = 0;
        ProgressText = string.Empty;
        ReleaseUrl = update.ReleaseUrl;
        ReleaseSizeText = FormatSize(update.Size);
        ReleaseNotes = Truncate(update.Notes);
        IsBannerVisible = !IsSkipped;
        Status = message;
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanSkip));
        InstallCommand.NotifyCanExecuteChanged();
        SkipVersionCommand.NotifyCanExecuteChanged();
    }

    private void ClearUpdate()
    {
        IsUpdateAvailable = false;
        _currentUpdate = null;
        IsSkipped = false;
        IsBannerVisible = false;
        ProgressValue = 0;
        ProgressText = string.Empty;
        LatestVersionText = string.Empty;
        ReleaseNotes = string.Empty;
        ReleaseUrl = string.Empty;
        ReleaseSizeText = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanSkipVersion))]
    private void SkipVersion()
    {
        if (!IsUpdateAvailable || string.IsNullOrWhiteSpace(LatestVersionText))
        {
            return;
        }

        var preferences = _preferences.Get();
        preferences.SkippedVersion = LatestVersionText;
        preferences.LastPromptedVersion = LatestVersionText;
        preferences.LastPromptedAt = DateTimeOffset.UtcNow;
        _preferences.Save(preferences);

        IsSkipped = true;
        IsBannerVisible = false;
        Status = $"Версия {LatestVersionText} пропущена.";
        SkipVersionCommand.NotifyCanExecuteChanged();
        ClearSkippedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanClearSkipped))]
    private void ClearSkipped()
    {
        var preferences = _preferences.Get();
        preferences.SkippedVersion = null;
        _preferences.Save(preferences);

        IsSkipped = false;
        IsBannerVisible = IsUpdateAvailable;
        Status = IsUpdateAvailable
            ? $"Доступна версия {LatestVersionText}."
            : "Пропуск версии снят.";
        SkipVersionCommand.NotifyCanExecuteChanged();
        ClearSkippedCommand.NotifyCanExecuteChanged();
    }

    private bool CanClearSkipped() => IsSkipped && !IsInstalling;

    private bool CanInstallVersion() => CanInstall;

    private bool CanSkipVersion() => CanSkip;

    [RelayCommand]
    private void DismissBanner()
    {
        IsBannerVisible = false;
    }

    partial void OnCheckOnStartupChanged(bool value)
    {
        var preferences = _preferences.Get();
        if (preferences.CheckOnStartup == value)
        {
            return;
        }

        preferences.CheckOnStartup = value;
        _preferences.Save(preferences);
    }

    partial void OnIsUpdateAvailableChanged(bool value)
    {
        SkipVersionCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(BannerText));
    }

    partial void OnIsSkippedChanged(bool value)
    {
        SkipVersionCommand.NotifyCanExecuteChanged();
        ClearSkippedCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(CanInstall));
    }

    partial void OnIsInstallingChanged(bool value)
    {
        SkipVersionCommand.NotifyCanExecuteChanged();
        ClearSkippedCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(CanInstall));
    }

    partial void OnLatestVersionTextChanged(string value)
    {
        OnPropertyChanged(nameof(BannerText));
    }

    partial void OnReleaseNotesChanged(string value)
    {
        OnPropertyChanged(nameof(HasReleaseNotes));
    }

    private static string Truncate(string? notes)
    {
        var text = (notes ?? string.Empty).Trim();
        return text.Length <= MaxReleaseNotesLength
            ? text
            : text[..MaxReleaseNotesLength] + "…";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return string.Empty;
        }

        var megabytes = bytes / (1024d * 1024d);
        return megabytes >= 1
            ? $"{megabytes:0.#} МБ"
            : $"{bytes / 1024d:0.#} КБ";
    }
}
