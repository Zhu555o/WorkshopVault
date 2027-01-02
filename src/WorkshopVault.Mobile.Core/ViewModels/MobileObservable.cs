using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace WorkshopVault.Mobile.Core.ViewModels;

public abstract class MobileObservable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class MobileRelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    private readonly Action<object?> _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    private readonly Func<object?, bool>? _canExecute = canExecute;

    public MobileRelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(
            _ => (execute ?? throw new ArgumentNullException(nameof(execute)))(),
            canExecute == null ? null : _ => canExecute())
    {
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            _execute(parameter);
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// Async <see cref="ICommand"/> that prevents re-entrant execution and always routes
/// unhandled exceptions to <c>onError</c> so an <c>async void</c> invocation never crashes the UI thread.
/// </summary>
public sealed class MobileAsyncCommand(
    Func<object?, Task> execute,
    Func<object?, bool>? canExecute = null,
    Action<Exception>? onError = null) : ICommand
{
    private readonly Func<object?, Task> _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    private readonly Func<object?, bool>? _canExecute = canExecute;
    private readonly Action<Exception>? _onError = onError;
    private bool _running;

    public MobileAsyncCommand(
        Func<Task> execute,
        Func<bool>? canExecute = null,
        Action<Exception>? onError = null)
        : this(
            _ => (execute ?? throw new ArgumentNullException(nameof(execute)))(),
            canExecute == null ? null : _ => canExecute(),
            onError)
    {
    }

    public event EventHandler? CanExecuteChanged;

    public bool IsRunning => _running;

    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        await ExecuteInternalAsync(parameter, swallowWhenNoHandler: true);
    }

    public Task ExecuteAsync(object? parameter = null) =>
        ExecuteInternalAsync(parameter, swallowWhenNoHandler: false);

    private async Task ExecuteInternalAsync(object? parameter, bool swallowWhenNoHandler)
    {
        if (!CanExecute(parameter))
            return;

        _running = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute(parameter);
        }
        catch (Exception ex)
        {
            if (_onError != null)
            {
                _onError(ex);
            }
            else if (!swallowWhenNoHandler)
            {
                throw;
            }
        }
        finally
        {
            _running = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
