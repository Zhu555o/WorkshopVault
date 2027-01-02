using WorkshopVault.Mobile.Core.ViewModels;

namespace WorkshopVault.Mobile.Pages;

public partial class CollectionPage : ContentPage
{
    private readonly MobileMainViewModel _viewModel;

    public CollectionPage(MobileMainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    private async void OnInspectItemClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: MobileCollectionItemRow row }
            && _viewModel.InspectCollectionItemCommand.CanExecute(row))
        {
            _viewModel.InspectCollectionItemCommand.Execute(row);
            await Shell.Current.GoToAsync("//history");
        }
    }
}
