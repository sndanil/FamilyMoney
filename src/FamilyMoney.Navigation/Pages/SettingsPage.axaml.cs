using Avalonia.Controls;
using Avalonia.Interactivity;
using FamilyMoney.Configuration;
using FamilyMoney.ViewModels;

namespace FamilyMoney.Navigation.Pages;

public partial class SettingsPage : ContentPage
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    private void OnDepositDaysDecrease(object? sender, RoutedEventArgs e)
    {
        ChangeDepositDays(-1);
    }

    private void OnDepositDaysIncrease(object? sender, RoutedEventArgs e)
    {
        ChangeDepositDays(1);
    }

    private async void OnOpenReleaseClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel
            || string.IsNullOrWhiteSpace(viewModel.Settings.Update.ReleaseUrl)
            || TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            return;
        }

        await topLevel.Launcher.LaunchUriAsync(new Uri(viewModel.Settings.Update.ReleaseUrl));
    }

    private void ChangeDepositDays(int delta)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var days = (int)Math.Round(viewModel.Settings.DepositWarningDays, MidpointRounding.AwayFromZero) + delta;
        viewModel.Settings.DepositWarningDays = Math.Clamp(days, 0, RootConfiguration.MaxDepositWarningDays);
    }
}
