using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FamilyMoney.Android.Services;
using FamilyMoney.Configuration;
using FamilyMoney.Navigation;
using FamilyMoney.Services;
using FamilyMoney.Updates;
using FamilyMoney.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Application = Avalonia.Application;

namespace FamilyMoney.Android;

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
        DatabasePathAdoption.Apply(host.Services.GetRequiredService<IGlobalConfiguration>());

        var mainViewModel = host.Services.GetRequiredService<MainViewModel>();
        var mainView = new MainView { DataContext = mainViewModel };
        host.Services.GetRequiredService<MainViewHolder>().View = mainView;

        if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
        {
            activityLifetime.MainViewFactory = () => mainView;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewLifetime)
        {
            singleViewLifetime.MainView = mainView;
        }

        host.RunAsync();
        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<MainViewHolder>();
        services.AddSingleton<AndroidUpdateDownloader>();
        services.AddSingleton<IUpdateDownloader>(sp =>
            sp.GetRequiredService<AndroidUpdateDownloader>());
        services.AddSingleton<AndroidUpdateInstaller>();
        services.AddSingleton<IUpdateInstaller>(sp =>
            sp.GetRequiredService<AndroidUpdateInstaller>());
        services.AddSingleton<IQrScannerService, AndroidQrScannerService>();
        services.AddSingleton<ILocalNetworkPermissionService, AndroidLocalNetworkPermissionService>();
        services.AddSingleton<ISpeechToTextService, AndroidSpeechToTextService>();
        services.AddSingleton<IFilePickerService>(sp =>
        {
            var mainView = sp.GetRequiredService<MainViewHolder>().View;
            return new AndroidFilePickerService(() => TopLevel.GetTopLevel(mainView));
        });
    }
}
