using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FamilyMoney.DataAccess;
using FamilyMoney.Navigation;
using FamilyMoney.Navigation.Services;
using FamilyMoney.Services;
using FamilyMoney.ViewModels;
using FamilyMoney.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FamilyMoney;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppInit.InitHost(ConfigureServices, Design.IsDesignMode);

        var host = AppInit.GlobalHost ?? throw new InvalidOperationException("Host initialization failed.");

        AppDiagnostics.AttachUiThreadExceptionHandler();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = host.Services.GetRequiredService<MainViewModel>(),
            };
            desktop.Exit += (_, _) =>
            {
                AppInit.BackupDatabases();
                host.Dispose();
            };

            host.RunAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        if (!Design.IsDesignMode)
        {
            services.AddSingleton<IDatabaseBackup, RepositoryDatabaseBackup>();
        }

        services.AddSingleton<IFilePickerService>(sp =>
            new AvaloniaFilePickerService(
                () =>
                {
                    if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    {
                        return TopLevel.GetTopLevel(desktop.MainWindow);
                    }

                    return null;
                },
                sp.GetService<ILogger<AvaloniaFilePickerService>>()));
    }
}
