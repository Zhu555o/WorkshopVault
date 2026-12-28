using System.Windows;
using System.Windows.Input;
using WorkshopVault.App.ViewModels;

namespace WorkshopVault.App.Gui;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => WindowChromeHelper.ApplyDarkTitleBar(this);
    }

    private void QueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm && vm.QueryCommand.CanExecute(null))
        {
            vm.QueryCommand.Execute(null);
            e.Handled = true;
        }
    }
}
