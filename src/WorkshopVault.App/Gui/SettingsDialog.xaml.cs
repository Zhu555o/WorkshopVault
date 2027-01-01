using System.Windows;
using System.Windows.Navigation;
using WorkshopVault.App.ViewModels;

namespace WorkshopVault.App.Gui;

public partial class SettingsDialog : Window
{
    private readonly SettingsViewModel _vm;
    private readonly IUiServices _ui;

    public SettingsDialog(SettingsViewModel vm, IUiServices ui)
    {
        _vm = vm;
        _ui = ui;
        InitializeComponent();
        DataContext = vm;
        Loaded += (_, _) => WindowChromeHelper.ApplyDarkTitleBar(this);
    }

    private void Section_Changed(object sender, RoutedEventArgs e)
    {
        if (SettingsTabs == null) return;
        if (TabNetworkRadio?.IsChecked == true) SettingsTabs.SelectedIndex = 1;
        else if (TabLicenseRadio?.IsChecked == true) SettingsTabs.SelectedIndex = 2;
        else if (TabAboutRadio?.IsChecked == true) SettingsTabs.SelectedIndex = 3;
        else SettingsTabs.SelectedIndex = 0;
    }

    private void BrowseOut_Click(object sender, RoutedEventArgs e)
    {
        var picked = _ui.PickFolder("选择默认输出目录", _vm.OutputDirectory);
        if (!string.IsNullOrWhiteSpace(picked)) _vm.OutputDirectory = picked;
    }

    private void BrowseBasis_Click(object sender, RoutedEventArgs e)
    {
        var picked = _ui.PickFolder("选择增量复用基准目录", _vm.BasisDirectory);
        if (!string.IsNullOrWhiteSpace(picked)) _vm.BasisDirectory = picked;
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e) => _vm.ClearHistoryCache();

    private void OpenRepository_Click(object sender, RoutedEventArgs e) => OpenExternalHttpsLink(_vm.RepositoryLink);

    private void RepositoryLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        OpenExternalHttpsLink(e.Uri?.AbsoluteUri ?? _vm.RepositoryLink);
    }

    private void CopyRepository_Click(object sender, RoutedEventArgs e)
    {
        var copied = _vm.TryCopyRepositoryLink(_ui, out var message);
        AboutStatusText.Foreground = (System.Windows.Media.Brush)FindResource(copied ? "M3SuccessBrush" : "M3ErrorBrush");
        AboutStatusText.Text = message;
        AboutStatusText.Visibility = Visibility.Visible;
    }

    private void ViewLicenses_Click(object sender, RoutedEventArgs e)
    {
        if (TabLicenseRadio != null) TabLicenseRadio.IsChecked = true;
    }

    private void OpenExternalHttpsLink(string? url)
    {
        if (SettingsViewModel.TryOpenExternalHttpsUrl(url, out var error))
        {
            AboutStatusText.Visibility = Visibility.Collapsed;
            AboutStatusText.Text = "";
            return;
        }

        var message = error ?? "无法打开外部链接。";
        AboutStatusText.Foreground = (System.Windows.Media.Brush)FindResource("M3ErrorBrush");
        AboutStatusText.Text = "打开链接失败：" + message;
        AboutStatusText.Visibility = Visibility.Visible;
        _ui.ShowMessage("打开链接失败", message, isError: true);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.TrySave())
            DialogResult = true;
    }
}
