using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed class VideoDetailsViewModel : PageViewModel
{
    private readonly ILibraryService library;
    private readonly IRecognitionService recognition;
    private readonly IPlaybackService playback;
    private readonly IDialogService dialogs;
    private long itemId;
    private MediaItemDetail? detail;
    private SeasonInfo? selectedSeason;
    private EpisodeInfo? selectedEpisode;
    private IReadOnlyList<EpisodeInfo> episodes = [];
    private IReadOnlyList<MediaFileInfo> files = [];
    private MediaFileInfo? selectedFile;

    public VideoDetailsViewModel(ILibraryService library, IRecognitionService recognition, IPlaybackService playback,
        IScrapeService scrape, IDialogService dialogs, INavigationService navigation)
    {
        this.library = library;
        this.recognition = recognition;
        this.playback = playback;
        this.dialogs = dialogs;
        Back = Command(navigation.GoBack);
        Play = Command(PlayAsync);
        Recheck = Command(() => RunAsync(async () =>
        {
            await recognition.RecheckAsync(itemId);
            await ReloadAsync();
        }));
        ChooseCover = Command(() => RunAsync(async () =>
        {
            if (await dialogs.PickFileAsync("图片|*.jpg;*.jpeg;*.png;*.webp;*.bmp") is { } path)
            {
                await scrape.SetManualCoverAsync(itemId, path);
                await ReloadAsync();
            }
        }));
        RestoreCover = Command(() => RunAsync(async () =>
        {
            await scrape.RestoreAutomaticCoverAsync(itemId);
            await ReloadAsync();
        }));
    }

    public MediaItemDetail? Detail { get => detail; private set => Set(ref detail, value); }
    public IReadOnlyList<EpisodeInfo> Episodes { get => episodes; private set => Set(ref episodes, value); }
    public IReadOnlyList<MediaFileInfo> Files { get => files; private set => Set(ref files, value); }

    public SeasonInfo? SelectedSeason
    {
        get => selectedSeason;
        set
        {
            if (value != null && Set(ref selectedSeason, value))
                _ = LoadAsync(ct => LoadSeasonAsync(value, ct));
        }
    }

    public EpisodeInfo? SelectedEpisode
    {
        get => selectedEpisode;
        set
        {
            if (value != null && Set(ref selectedEpisode, value))
                _ = LoadAsync(ct => LoadEpisodeAsync(value, ct));
        }
    }

    public MediaFileInfo? SelectedFile
    {
        get => selectedFile;
        set
        {
            if (Set(ref selectedFile, value))
                Changed(nameof(CanPlay));
        }
    }

    public bool CanPlay => SelectedFile is not { Missing: true } && Files.Any(file => !file.Missing);
    public bool IsSeries => Detail?.Type == ItemType.Series;
    public bool HasVersions => Files.Count > 1;
    public string PlayLabel => SelectedEpisode is { PositionMs: > 0, Watched: false } episode
        ? $"继续观看 · {TimeSpan.FromMilliseconds(episode.PositionMs):hh\\:mm\\:ss}" : "播放 / 继续观看";
    public string? Duration => Files.FirstOrDefault(file => !file.Missing)?.DurationMs is long milliseconds
        ? $"{TimeSpan.FromMilliseconds(milliseconds):hh\\:mm\\:ss}" : null;
    public string? FileNotice => Files.Count > 0 && Files.All(file => file.Missing) ? "文件已缺失" : null;
    public ICommand Back { get; }
    public ICommand Play { get; }
    public ICommand Recheck { get; }
    public ICommand ChooseCover { get; }
    public ICommand RestoreCover { get; }

    protected override Task OnActivateAsync(object? parameter)
    {
        itemId = parameter is long id ? id : 0;
        return ReloadAsync();
    }

    public Task PlayAsync() => CanPlay ? RunAsync(() => playback.PlayVideoAsync(
        SelectedEpisode?.Id ?? itemId, SelectedFile?.Id)) : Task.CompletedTask;

    private Task ReloadAsync() => LoadAsync(async ct =>
    {
        Detail = null;
        Episodes = [];
        Set(ref selectedSeason, null, nameof(SelectedSeason));
        Set(ref selectedEpisode, null, nameof(SelectedEpisode));
        SetFiles([]);
        var data = await library.GetItemAsync(itemId, ct);
        ct.ThrowIfCancellationRequested();
        if (data == null)
        {
            Error = "找不到此影视条目。";
            return;
        }

        Detail = data;
        Changed(nameof(IsSeries));
        var season = data.Seasons.FirstOrDefault();
        if (season == null)
            SetFiles(data.Files);
        else
        {
            Set(ref selectedSeason, season, nameof(SelectedSeason));
            await LoadSeasonAsync(season, ct);
        }
    });

    private async Task LoadSeasonAsync(SeasonInfo season, CancellationToken ct)
    {
        Episodes = [];
        Set(ref selectedEpisode, null, nameof(SelectedEpisode));
        SetFiles([]);
        var result = await library.GetEpisodesAsync(season.Id, ct);
        ct.ThrowIfCancellationRequested();
        Episodes = result;
        if (result.FirstOrDefault(episode => !episode.IsMissing) is { } first)
        {
            Set(ref selectedEpisode, first, nameof(SelectedEpisode));
            await LoadEpisodeAsync(first, ct);
        }
    }

    private async Task LoadEpisodeAsync(EpisodeInfo episode, CancellationToken ct)
    {
        SetFiles([]);
        var result = await library.GetFilesAsync(episode.Id, ct);
        ct.ThrowIfCancellationRequested();
        SetFiles(result);
    }

    private void SetFiles(IReadOnlyList<MediaFileInfo> result)
    {
        SelectedFile = null;
        Files = result;
        Changed(nameof(CanPlay));
        Changed(nameof(HasVersions));
        Changed(nameof(PlayLabel));
        Changed(nameof(Duration));
        Changed(nameof(FileNotice));
    }
}
