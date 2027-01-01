using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.App.ViewModels;

namespace WorkshopVault.App.Gui;

public sealed class WpfDispatcher(Dispatcher dispatcher) : IUiDispatcher
{
    public void Post(Action action)
    {
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}

public sealed class WpfUiServices(
    Window owner,
    IWorkshopBackend backend,
    SettingsStore settingsStore,
    AppSettings settings) : IUiServices
{
    public string? PickFolder(string title, string? initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            InitialDirectory = !string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)
                ? initialDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    public string? PickSaveJsonFile(string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出 JSON",
            FileName = defaultFileName,
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = ".json"
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path))
                Directory.CreateDirectory(path);
            using var _ = Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowMessage("打开文件夹失败", ex.Message, isError: true);
        }
    }

    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowMessage("打开链接失败", ex.Message, isError: true);
        }
    }

    public bool CopyText(string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x800401D0) && attempt < 2)
            {
                Thread.Sleep(15); // CLIPBRD_E_CANT_OPEN while another application owns the clipboard.
            }
            catch (Exception ex) when (ex is ExternalException or ThreadStateException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    public void ShowMessage(string title, string message, bool isError = false) =>
        MessageBox.Show(owner, message, title, MessageBoxButton.OK, isError ? MessageBoxImage.Warning : MessageBoxImage.Information);

    public bool Confirm(string title, string message) =>
        MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    public Task<bool> ShowLoginDialogAsync()
    {
        var vm = new LoginViewModel(backend, new WpfDispatcher(owner.Dispatcher));
        var dlg = new LoginDialog(vm) { Owner = owner };
        var ok = dlg.ShowDialog() == true || vm.LoginSucceeded;
        return Task.FromResult(ok);
    }

    public Task<bool> ShowSettingsDialogAsync()
    {
        var latest = settingsStore.Load();
        var vm = new SettingsViewModel(settingsStore, backend, latest);
        var dlg = new SettingsDialog(vm, this) { Owner = owner };
        var ok = dlg.ShowDialog() == true;
        if (ok) _ = settings;
        return Task.FromResult(ok);
    }
}

public sealed class InvertBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true || value is byte[] { Length: > 0 } ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class NonEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class EmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PositiveCountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int n && n > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ZeroCountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int n && n > 0 ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IntEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int i && int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var target))
            return i == target;
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is true && int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var target))
            return target;
        return Binding.DoNothing;
    }
}

public sealed class TabShowsHeroConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int i && i is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class NonNullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value != null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ByteArrayToImageConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not byte[] bytes || bytes.Length == 0) return null;
        var image = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class DiffKindToBrushConverter : IValueConverter
{
    private static readonly Brush Added = Freeze(Color.FromRgb(0xC6, 0xF6, 0xD5));
    private static readonly Brush Removed = Freeze(Color.FromRgb(0xF9, 0xDE, 0xDC));
    private static readonly Brush Modified = Freeze(Color.FromRgb(0xFD, 0xE8, 0xB0));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        (value as string) switch
        {
            "added" => Added,
            "removed" => Removed,
            _ => Modified
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class DiffKindToContainerBrushConverter : IValueConverter
{
    private static readonly Brush Added = Freeze(Color.FromRgb(0x19, 0x38, 0x26));
    private static readonly Brush Removed = Freeze(Color.FromRgb(0x52, 0x1A, 0x18));
    private static readonly Brush Modified = Freeze(Color.FromRgb(0x3E, 0x30, 0x10));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        (value as string) switch
        {
            "added" => Added,
            "removed" => Removed,
            _ => Modified
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class TaskStateToBrushConverter : IValueConverter
{
    private static readonly Brush Done = Freeze(Color.FromRgb(0xC6, 0xF6, 0xD5));
    private static readonly Brush Failed = Freeze(Color.FromRgb(0xF9, 0xDE, 0xDC));
    private static readonly Brush Running = Freeze(Color.FromRgb(0xD3, 0xE3, 0xFD));
    private static readonly Brush Muted = Freeze(Color.FromRgb(0xC4, 0xC6, 0xD0));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DownloadTaskState s
            ? s switch
            {
                DownloadTaskState.Completed => Done,
                DownloadTaskState.Failed => Failed,
                DownloadTaskState.Running => Running,
                _ => Muted
            }
            : Muted;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class TaskStateToContainerBrushConverter : IValueConverter
{
    private static readonly Brush Done = Freeze(Color.FromRgb(0x19, 0x38, 0x26));
    private static readonly Brush Failed = Freeze(Color.FromRgb(0x52, 0x1A, 0x18));
    private static readonly Brush Running = Freeze(Color.FromRgb(0x0B, 0x43, 0x92));
    private static readonly Brush Muted = Freeze(Color.FromRgb(0x33, 0x37, 0x42));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DownloadTaskState s
            ? s switch
            {
                DownloadTaskState.Completed => Done,
                DownloadTaskState.Failed => Failed,
                DownloadTaskState.Running => Running,
                _ => Muted
            }
            : Muted;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
