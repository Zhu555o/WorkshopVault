using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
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
        Loaded += (_, _) => WindowChromeHelper.ApplyDarkTitleBar(this);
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

    private void LoginMode_Changed(object sender, RoutedEventArgs e)
    {
        if (LoginTabs == null) return;
        var nextIndex = CredTabRadio?.IsChecked == true ? 1 : 0;
        if (LoginTabs.SelectedIndex == nextIndex) return;
        _vm.CancelActive();
        LoginTabs.SelectedIndex = nextIndex;
    }

    private void StartQr_Click(object sender, RoutedEventArgs e) => _ = _vm.StartQrLoginAsync();

    private void StartCredentials_Click(object sender, RoutedEventArgs e) => SubmitCredentials();

    private void SubmitCredentials()
    {
        if (_vm.IsBusy && string.IsNullOrEmpty(PasswordInput.Password)) return;
        var password = PasswordInput.Password;
        PasswordInput.Clear();
        _ = _vm.StartCredentialLoginAsync(password);
    }

    private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SubmitCredentials();
            e.Handled = true;
        }
    }

    private void GuardCodeInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm.SubmitGuardCode();
            e.Handled = true;
        }
    }

    private void SubmitGuard_Click(object sender, RoutedEventArgs e) => _vm.SubmitGuardCode();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closed(object? sender, EventArgs e)
    {
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.CancelActive();
    }
}
