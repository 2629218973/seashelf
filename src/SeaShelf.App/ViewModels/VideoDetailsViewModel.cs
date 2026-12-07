using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed class VideoDetailsViewModel : PageViewModel
{
    private readonly ILibraryService library;
    private readonly IRecognitionService recognition;
    private readonly IPlaybackService playback;
    private readonly IScrapeService scrape;
    private readonly IDialogService dialogs;
    private long itemId;
    private MediaItemDetail? detail;
    private SeasonInfo? selectedSeason;
    private EpisodeInfo? selectedEpisode;
    private IReadOnlyList<EpisodeInfo> episodes = [];
    private IReadOnlyList<MediaFileInfo> files = [];
    private MediaFileInfo? selectedFile;
    private string? recognitionNotice;
    private string? seasonNotice;
    private string seasonNumber = "";
    private bool isRechecking;
    private bool isSavingSeason;

    public VideoDetailsViewModel(ILibraryService library, IRecognitionService recognition, IPlaybackService playback,
        IScrapeService scrape, IDialogService dialogs, INavigationService navigation)
    {
        this.library = library;
        this.recognition = recognition;
        this.playback = playback;
        this.scrape = scrape;
        this.dialogs = dialogs;
        Back = Command(navigation.GoBack);
        Play = Command(PlayAsync);
        Recheck = Command(RecheckAsync);
        SaveSeason = Command(SaveSeasonAsync);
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

    public MediaItemDetail? Detail
    {
        get => detail;
        private set
        {
            if (Set(ref detail, value))
            {
                Changed(nameof(CanRecheck));
                UpdateSeasonEditor();
            }
        }
    }
    public IReadOnlyList<EpisodeInfo> Episodes { get => episodes; private set => Set(ref episodes, value); }
    public IReadOnlyList<MediaFileInfo> Files { get => files; private set => Set(ref files, value); }

    public SeasonInfo? SelectedSeason
    {
        get => selectedSeason;
        set
        {
            if (value != null && Set(ref selectedSeason, value))
            {
                SeasonNotice = null;
                UpdateSeasonEditor();
                _ = LoadAsync(ct => LoadSeasonAsync(value, ct));
            }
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
    public string? RecognitionNotice { get => recognitionNotice; private set => Set(ref recognitionNotice, value); }
    public string? SeasonNotice { get => seasonNotice; private set => Set(ref seasonNotice, value); }
    public string SeasonNumber { get => seasonNumber; set => Set(ref seasonNumber, value); }
    public bool CanRecheck => Detail != null && !isRechecking && !isSavingSeason;
    public bool ShowSeasonEditor => SeasonTargetId.HasValue;
    public bool CanSaveSeason => ShowSeasonEditor && !isSavingSeason && !isRechecking;
    public ICommand Back { get; }
    public ICommand Play { get; }
    public ICommand Recheck { get; }
    public ICommand SaveSeason { get; }
    public ICommand ChooseCover { get; }
    public ICommand RestoreCover { get; }

    protected override Task OnActivateAsync(object? parameter)
    {
        itemId = parameter is long id ? id : 0;
        RecognitionNotice = null;
        SeasonNotice = null;
        return ReloadAsync();
    }

    public Task PlayAsync() => CanPlay ? RunAsync(() => playback.PlayVideoAsync(
        SelectedEpisode?.Id ?? itemId, SelectedFile?.Id)) : Task.CompletedTask;

    public Task RecheckAsync() => RunAsync(async () =>
    {
        if (!CanRecheck || Detail is not { } before)
            return;

        var id = itemId;
        Set(ref isRechecking, true, nameof(CanRecheck));
        Changed(nameof(CanSaveSeason));
        RecognitionNotice = "正在重新识别…";
        try
        {
            await recognition.RecheckAsync(id);
            if (id != itemId || !IsActive)
                return;

            await ReloadAsync(SelectedSeason?.Number, SelectedEpisode?.Id);
            if (id != itemId || !IsActive)
                return;

            var changed = Detail is { } after && (before.MatchState != after.MatchState || before.Title != after.Title ||
                before.Year != after.Year || before.RecognitionDismissed != after.RecognitionDismissed);
            RecognitionNotice = Detail switch
            {
                null => "重新识别已完成。请返回影视库查看条目。",
                { MatchState: MatchState.Failed } => "重新识别完成，在线匹配失败。可在待识别中手工搜索或填写。",
                { MatchState: MatchState.Suggested } => "重新识别完成，已有候选待确认。请前往待识别查看。",
                { MatchState: MatchState.Unmatched } => "重新识别完成，仍待识别。可在待识别中手工处理。",
                _ when changed => "重新识别完成，已更新条目信息。",
                _ => "重新识别完成，条目信息没有变化。"
            };
            if (Detail != null && (!changed || Detail.MatchState == MatchState.Unmatched))
            {
                var queue = await scrape.GetStatusAsync();
                if (id == itemId && IsActive && !queue.IsOnline)
                    RecognitionNotice += " 当前无法连接 TMDB，可在待识别中手工处理。";
            }
        }
        catch
        {
            if (id == itemId && IsActive)
                RecognitionNotice = "重新识别遇到错误。";
            throw;
        }
        finally
        {
            Set(ref isRechecking, false, nameof(CanRecheck));
            Changed(nameof(CanSaveSeason));
        }
    });

    public Task SaveSeasonAsync() => RunAsync(async () =>
    {
        if (!CanSaveSeason || SeasonTargetId is not { } target)
            return;

        SeasonNotice = null;
        var number = ParseSeasonNumber(SeasonNumber);
        var viewedId = itemId;
        var episodeId = SelectedEpisode?.Id;
        Set(ref isSavingSeason, true, nameof(CanSaveSeason));
        Changed(nameof(CanRecheck));
        SeasonNotice = "正在保存季号…";
        try
        {
            await recognition.SetSeasonNumberAsync(target, number);
            if (viewedId != itemId || !IsActive)
                return;
            await ReloadAsync(number, episodeId);
            if (viewedId == itemId && IsActive)
                SeasonNotice = number == 0 ? "已保存季号 0（特别篇）。" : $"已保存为第 {number} 季。";
        }
        catch
        {
            if (viewedId == itemId && IsActive)
                SeasonNotice = "季号保存失败。";
            throw;
        }
        finally
        {
            Set(ref isSavingSeason, false, nameof(CanSaveSeason));
            Changed(nameof(CanRecheck));
        }
    });

    private long? SeasonTargetId => Detail?.Type switch
    {
        ItemType.Episode or ItemType.Season => Detail.Id,
        ItemType.Series => SelectedSeason?.Id,
        _ => null
    };

    private void UpdateSeasonEditor()
    {
        var number = Detail?.Type == ItemType.Series ? SelectedSeason?.Number : Detail?.SeasonNumber;
        SeasonNumber = number?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        Changed(nameof(ShowSeasonEditor));
        Changed(nameof(CanSaveSeason));
    }

    private Task ReloadAsync(int? preferredSeason = null, long? preferredEpisode = null) => LoadAsync(async ct =>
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
        var season = data.Seasons.FirstOrDefault(season => season.Number == preferredSeason) ?? data.Seasons.FirstOrDefault();
        if (season == null)
            SetFiles(data.Files);
        else
        {
            Set(ref selectedSeason, season, nameof(SelectedSeason));
            UpdateSeasonEditor();
            await LoadSeasonAsync(season, ct, preferredEpisode);
        }
    });

    private async Task LoadSeasonAsync(SeasonInfo season, CancellationToken ct, long? preferredEpisode = null)
    {
        Episodes = [];
        Set(ref selectedEpisode, null, nameof(SelectedEpisode));
        SetFiles([]);
        var result = await library.GetEpisodesAsync(season.Id, ct);
        ct.ThrowIfCancellationRequested();
        Episodes = result;
        var selected = result.FirstOrDefault(episode => episode.Id == preferredEpisode) ?? result.FirstOrDefault(episode => !episode.IsMissing);
        if (selected is { } first)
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
