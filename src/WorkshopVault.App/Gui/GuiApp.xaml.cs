using System.Windows;
using System.Windows.Threading;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.App.ViewModels;

namespace WorkshopVault.App.Gui;

public partial class GuiApp : Application
{
    private IWorkshopBackend? _backend;
    private bool _shuttingDown;
    private int _showingError;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        var store = new SettingsStore();
        var settings = store.Load();
        _backend = new WorkshopClientBackend(settings.ToWorkshopOptions());

        var window = new MainWindow();
        var ui = new WpfUiServices(window, _backend, store, settings);
        var vm = new MainViewModel(_backend, store, settings, ui, new WpfDispatcher(Dispatcher));
        window.DataContext = vm;
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (_shuttingDown || Interlocked.CompareExchange(ref _showingError, 1, 0) != 0)
            return;
        try
        {
            var message = "发生了未处理的错误，应用已尝试继续运行：\n\n" + e.Exception.Message;
            if (MainWindow is { IsVisible: true } win)
                MessageBox.Show(win, message, "WorkshopVault 错误", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show(message, "WorkshopVault 错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _showingError, 0);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) =>
        e.SetObserved();

    protected override void OnExit(ExitEventArgs e)
    {
        _shuttingDown = true;
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        var backend = Interlocked.Exchange(ref _backend, null);
        if (backend != null)
        {
            try { Task.Run(() => backend.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5)); }
            catch { }
        }
        base.OnExit(e);
    }
}
