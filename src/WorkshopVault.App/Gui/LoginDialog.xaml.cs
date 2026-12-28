using System.ComponentModel;
using System.Windows;
using WorkshopVault.App.ViewModels;

namespace WorkshopVault.App.Gui;

public partial class LoginDialog : Window
{
    private readonly LoginViewModel _vm;

    public LoginDialog(LoginViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.LoginSucceeded) && _vm.LoginSucceeded)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible) DialogResult = true;
            });
        }
    }

    private void StartQr_Click(object sender, RoutedEventArgs e) => _ = _vm.StartQrLoginAsync();

    private void StartCredentials_Click(object sender, RoutedEventArgs e)
    {
        var password = PasswordInput.Password;
        PasswordInput.Clear();
        _ = _vm.StartCredentialLoginAsync(password);
    }

    private void SubmitGuard_Click(object sender, RoutedEventArgs e) => _vm.SubmitGuardCode();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closed(object? sender, EventArgs e)
    {
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.CancelActive();
    }
}
