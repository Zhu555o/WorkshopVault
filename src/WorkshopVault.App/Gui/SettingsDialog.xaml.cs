using System.Windows;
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

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.TrySave())
            DialogResult = true;
    }
}
