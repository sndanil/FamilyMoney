using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using FamilyMoney.Updates;

namespace FamilyMoney.Services;

public sealed class DesktopAppLifecycle : IAppLifecycle
{
    public void RequestExitForRestart()
    {
        if (Application.Current?.ApplicationLifetime
            is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Dispatcher.UIThread.Post(() => desktop.Shutdown());
        }
    }
}
