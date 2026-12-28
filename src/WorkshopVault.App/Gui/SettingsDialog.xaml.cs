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
