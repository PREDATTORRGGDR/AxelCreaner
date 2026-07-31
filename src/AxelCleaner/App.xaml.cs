using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using AxelCleaner.Core.Tuning;

namespace AxelCleaner;

public partial class App : Application
{
    public static bool IsElevated { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("Необработанная ошибка: " + (args.ExceptionObject as Exception)?.Message);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Warn("Фоновая задача завершилась с ошибкой: " + args.Exception.GetBaseException().Message);
            args.SetObserved();
        };

        using (var identity = WindowsIdentity.GetCurrent())
            IsElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);

        Log.Info("Axel Cleaner запущен.");
        Log.Info(SystemProbe.OsName + " · " + SystemProbe.CpuName);
        Log.Info(IsElevated
            ? "Права администратора получены — доступны все модули."
            : "Запуск без прав администратора: очистка системных папок и настройка служб будут недоступны.");

        // Housekeeping that must not block the first frame.
        _ = Task.Run(async () =>
        {
            BackupManager.PurgeQuarantine(keepDays: 14);
            await SystemProbe.DetectSsdAsync().ConfigureAwait(false);
        });
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Ошибка интерфейса: " + e.Exception.Message);
        MessageBox.Show(
            e.Exception.Message + Environment.NewLine + Environment.NewLine +
            "Подробности записаны в журнал: " + Log.CurrentFile,
            "Axel Cleaner", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Info("Axel Cleaner завершён.");
        base.OnExit(e);
    }
}
