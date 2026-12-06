using System.Windows;
using System.Windows.Controls;
using SeaShelf.App.Pages;

namespace SeaShelf.App.Tests;

public sealed class PageVisualSmokeTests
{
    [Fact]
    public async Task AllPagesCanCreateAndArrangeTheirWpfControlsOnAnStaThread()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                UserControl[] pages = [new HomeView(), new VideoView(), new VideoDetailsView(), new PendingRecognitionView(),
                    new MusicView(), new AlbumDetailsView(), new GameView(), new GameDetailsView(), new SearchView(),
                    new SettingsView(), new OnboardingView()];
                foreach (var page in pages)
                {
                    page.Measure(new Size(1000, 650));
                    page.Arrange(new Rect(0, 0, 1000, 650));
                    page.UpdateLayout();
                    Assert.IsType<Border>(page.Content);
                    Assert.Equal(1000, page.ActualWidth);
                }
                finished.SetResult();
            }
            catch (Exception failure)
            {
                finished.SetException(failure);
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
