using Avalonia.Threading;
using FamilyMoney.Utils;
using System.Threading;

namespace FamilyMoney.Navigation;

/// <summary>
/// Общая для всех настольных/мобильных входов настройка обработки исключений UI-потока.
/// </summary>
public static class AppDiagnostics
{
    private static int _attached;

    /// <summary>
    /// Исключение в UI-потоке по умолчанию завершает приложение. Для личных финансов
    /// лучше остаться в рабочем состоянии: ошибка уходит в журнал, окно продолжает
    /// реагировать, а не превращается в «зависший» экран без объяснений.
    /// </summary>
    public static void AttachUiThreadExceptionHandler()
    {
        if (Interlocked.Exchange(ref _attached, 1) == 1)
        {
            return;
        }

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            CrashReporter.Report("Dispatcher", e.Exception);
            e.Handled = true;
        };
    }
}
