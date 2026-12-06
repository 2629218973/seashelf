using CommunityToolkit.Mvvm.ComponentModel;

namespace SeaShelf.App.Navigation;

public sealed partial class SearchInputState : ObservableObject
{
    [ObservableProperty]
    private string text = "";
}
