using Avalonia.Controls;
using Avalonia.Interactivity;
using FamilyMoney.ViewModels.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace FamilyMoney.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private async void OnOpenReleaseClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel settings
            || string.IsNullOrWhiteSpace(settings.Update.ReleaseUrl)
            || TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        await topLevel.Launcher.LaunchUriAsync(new Uri(settings.Update.ReleaseUrl));
    }

    private async void OnPeerSyncClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel)
        {
            return;
        }

        var host = AppInit.GlobalHost?.Services.GetService<PeerHostViewModel>();
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (host == null || owner == null)
        {
            return;
        }

        var window = new PeerSyncWindow { DataContext = host };
        await window.ShowDialog(owner);
    }
}