using System.Windows.Controls;

namespace SeaShelf.App.Player;

public partial class AudioPlayerView : UserControl
{
    public AudioPlayerView() => InitializeComponent();

    private async void PositionCommitted(object? sender, double value)
    {
        if (DataContext is AudioPlayerViewModel model)
            await model.SeekAsync(value);
    }

    private async void VolumeCommitted(object? sender, double value)
    {
        if (DataContext is AudioPlayerViewModel model)
            await model.ChangeVolumeAsync(value);
    }
}
