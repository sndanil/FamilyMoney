using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FamilyMoney.Updates;

namespace FamilyMoney.ViewModels.Settings;

/// <summary>
/// Состояние проверки обновлений. На этапе 1 умеет только проверять и
/// показывать ссылку на GitHub; скачивание и установка появятся позже.
/// </summary>
public partial class UpdateViewModel : ObservableObject
{
    private const int MaxReleaseNotesLength = 4000;

    private readonly IUpdateService _updateService;
    private readonly IUpdatePreferences _preferences;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    public partial bool IsChecking { get; set; }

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

    public bool CanSkip => IsUpdateAvailable && !IsSkipped;

    public string BannerText => IsUpdateAvailable
        ? $"Доступна версия {LatestVersionText}"
        : string.Empty;

    public UpdateViewModel(
        IUpdateService updateService,
        IUpdatePreferences preferences)
    {
        _updateService = updateService;
        _preferences = preferences;
        CheckOnStartup = preferences.Get().CheckOnStartup;
    }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        await CheckInternalAsync(userInitiated: true);
    }

    public async Task CheckOnStartupAsync()
    {
        if (!CheckOnStartup)
        {
            return;
        }

        // Не тормозим запуск и не показываем окно поверх ещё не готового UI.
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (!CheckOnStartup)
        {
            return;
        }

        await CheckInternalAsync(userInitiated: false);
    }

    private bool CanCheck() => !IsChecking;

    private async Task CheckInternalAsync(bool userInitiated)
    {
        if (IsChecking)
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
                IsSkipped = true;
                IsBannerVisible = false;
                LatestVersionText = string.Empty;
                ReleaseNotes = string.Empty;
                ReleaseUrl = string.Empty;
                ReleaseSizeText = string.Empty;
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

        IsUpdateAvailable = true;
        LatestVersionText = update.Version;
        ReleaseUrl = update.ReleaseUrl;
        ReleaseSizeText = FormatSize(update.Size);
        ReleaseNotes = Truncate(update.Notes);
        IsBannerVisible = !IsSkipped;
        Status = message;
    }

    private void ClearUpdate()
    {
        IsUpdateAvailable = false;
        IsSkipped = false;
        IsBannerVisible = false;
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

    private bool CanClearSkipped() => IsSkipped;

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
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(BannerText));
    }

    partial void OnIsSkippedChanged(bool value)
    {
        SkipVersionCommand.NotifyCanExecuteChanged();
        ClearSkippedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSkip));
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
