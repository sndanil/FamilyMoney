using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FamilyMoney.Utils;

/// <summary>
/// Последний рубеж для необработанных исключений.
/// </summary>
/// <remarks>
/// Часть ошибок раньше исчезала бесследно: исключение из async-команды глотала
/// обёртка RelayCommand, и пользователь видел «нажал — ничего не произошло».
/// Теперь такие исключения попадают в журнал приложения, поэтому по логу можно
/// понять, почему окно перестало реагировать.
/// </remarks>
public static class CrashReporter
{
    private static ILogger? _logger;
    private static int _attached;

    public static void Attach(ILoggerFactory? loggerFactory)
    {
        _logger = loggerFactory?.CreateLogger("FamilyMoney.Unhandled");

        if (Interlocked.Exchange(ref _attached, 1) == 1)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Report("AppDomain", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Report("UnobservedTask", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Пишет исключение в журнал. Никогда не бросает сам.</summary>
    public static void Report(string source, Exception? exception, string? context = null)
    {
        try
        {
            var logger = _logger;
            if (logger != null)
            {
                logger.LogError(exception, "Unhandled exception ({Source}) {Context}", source, context ?? string.Empty);
                return;
            }

            System.Diagnostics.Debug.WriteLine($"Unhandled exception ({source}) {context}: {exception}");
            Console.Error.WriteLine($"Unhandled exception ({source}) {context}: {exception}");
        }
        catch (Exception)
        {
            // Журналирование не должно мешать обработке уже случившейся ошибки.
        }
    }
}
