using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FamilyMoney.DataAccess;
using FamilyMoney.Navigation;
using FamilyMoney.Navigation.Services;
using FamilyMoney.Services;
using FamilyMoney.Updates;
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
            desktop.MainWindow.Opened += async (_, _) =>
            {
                // Новый процесс после обновления подтверждает, что окно открылось.
                // Updater ждёт этот файл и при отсутствии откатывается.
                await Task.Delay(TimeSpan.FromSeconds(2));
                UpdateAckStore.Write(BuildInfo.Current.Version);

                if (desktop.MainWindow.DataContext is not MainViewModel viewModel)
                {
                    return;
                }

                // Результат пишется updater-ом уже после ack; подхватываем его
                // с небольшой задержкой, чтобы показать статус в этой сессии.
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500));
                    var result = UpdateResultStore.ReadAndDelete();
                    if (result != null)
                    {
                        viewModel.Settings.Update.ApplyStartupResult(result);
                        break;
                    }
                }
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

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IUpdateInstaller, WindowsUpdateInstaller>();
        }

        services.AddSingleton<IAppLifecycle, DesktopAppLifecycle>();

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
