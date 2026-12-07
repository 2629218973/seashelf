using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SeaShelf.App.Pages;
using SeaShelf.App.ViewModels;
using SeaShelf.Domain;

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

    [Fact]
    public async Task SettingsSecretBoxesWriteIntoTheCurrentDraft()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var draft = new SettingsDraft(new AppSettings());
                var page = new SettingsView { DataContext = new { Draft = draft } };
                page.Measure(new Size(1000, 900));
                page.Arrange(new Rect(0, 0, 1000, 900));
                page.UpdateLayout();
                var secret = Descendants<PasswordBox>(page).Single(box =>
                    (string)box.GetValue(AutomationProperties.NameProperty) == "SteamGridDB 密钥");

                secret.Password = "saved-steam-grid-key";

                Assert.Equal("saved-steam-grid-key", draft.SteamGridDbKey);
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

    [Fact]
    public async Task PendingSeasonDropdownWritesTheSpecialSeasonNumber()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var input = new SeasonInput();
                var page = new PendingRecognitionView { DataContext = input };
                page.Measure(new Size(1000, 900));
                page.Arrange(new Rect(0, 0, 1000, 900));
                page.UpdateLayout();
                var combo = Descendants<ComboBox>(page).Single(box => box.IsEditable);

                combo.SetCurrentValue(Selector.SelectedIndexProperty, 0);

                Assert.Equal("0", input.SeasonNumber);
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

    private sealed class SeasonInput
    {
        public bool HasSelection => true;
        public bool CanChooseSeason => true;
        public string SeasonNumber { get; set; } = "3";
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }
}
