using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed class PendingRecognitionViewModel : PageViewModel
{
    private readonly ILibraryService library;
    private readonly IRecognitionService recognition;
    private readonly IRecognitionCandidateSearch candidateSearch;
    private IReadOnlyList<MediaItemSummary> items = [];
    private IReadOnlyList<RecognitionCandidate> candidates = [];
    private IReadOnlyList<SeasonInfo> seriesSeasons = [];
    private MediaItemSummary? selectedItem;
    private SeasonInfo? selectedLocalSeason;
    private string title = "";
    private string originalTitle = "";
    private string year = "";
    private string seasonNumber = "";
    private int? originalSeasonNumber;
    private string? notice;

    public PendingRecognitionViewModel(ILibraryService library, IRecognitionService recognition,
        IRecognitionCandidateSearch candidateSearch, INavigationService navigation)
    {
        this.library = library;
        this.recognition = recognition;
        this.candidateSearch = candidateSearch;
        Back = Command(navigation.GoBack);
        Refresh = Command(RefreshAsync);
        SearchCandidates = Command(SearchCandidatesAsync);
        AcceptCandidate = Command<RecognitionCandidate>(AcceptCandidateAsync);
        Ignore = Command(() => ChangeItemAsync(id => recognition.DismissPendingAsync(id)));
        Recheck = Command(() => ChangeItemAsync(id => recognition.RecheckAsync(id)));
        SaveManual = Command(SaveManualAsync);
        OpenDetails = Command(() =>
        {
            if (SelectedItem is { } item)
                navigation.NavigateTo(PageKey.VideoDetails, item.Id);
        });
    }

    public IReadOnlyList<MediaItemSummary> Items { get => items; private set => Set(ref items, value); }
    public IReadOnlyList<RecognitionCandidate> Candidates { get => candidates; private set => Set(ref candidates, value); }

    public MediaItemSummary? SelectedItem
    {
        get => selectedItem;
        set
        {
            if (!Set(ref selectedItem, value))
                return;
            Title = value?.Title ?? "";
            OriginalTitle = value?.OriginalTitle ?? "";
            Year = value?.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            SeasonNumber = "";
            originalSeasonNumber = null;
            SeriesSeasons = [];
            SelectedLocalSeason = null;
            Candidates = [];
            Notice = null;
            Changed(nameof(HasSelection));
            Changed(nameof(IsSeriesCandidate));
            Changed(nameof(CanChooseSeason));
        }
    }

    public string Title { get => title; set => Set(ref title, value); }
    public string OriginalTitle { get => originalTitle; set => Set(ref originalTitle, value); }
    public string Year { get => year; set => Set(ref year, value); }
    public string SeasonNumber { get => seasonNumber; set => Set(ref seasonNumber, value); }
    public IReadOnlyList<SeasonInfo> SeriesSeasons
    {
        get => seriesSeasons;
        private set
        {
            if (Set(ref seriesSeasons, value))
                Changed(nameof(ShowSeriesSeasonChoice));
        }
    }
    public SeasonInfo? SelectedLocalSeason
    {
        get => selectedLocalSeason;
        set
        {
            if (Set(ref selectedLocalSeason, value))
            {
                LoadSeasonNumber(value?.Number);
                Changed(nameof(CanChooseSeason));
            }
        }
    }
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public bool HasSelection => SelectedItem != null;
    public bool IsSeriesCandidate => SelectedItem?.Type is ItemType.Series or ItemType.Season or ItemType.Episode;
    public bool ShowSeriesSeasonChoice => SeriesSeasons.Count > 1;
    public bool CanChooseSeason => SeasonTargetId.HasValue;
    public bool IsEmpty => Items.Count == 0;
    public ICommand Back { get; }
    public ICommand Refresh { get; }
    public ICommand SearchCandidates { get; }
    public ICommand AcceptCandidate { get; }
    public ICommand Ignore { get; }
    public ICommand Recheck { get; }
    public ICommand SaveManual { get; }
    public ICommand OpenDetails { get; }

    protected override Task OnActivateAsync(object? parameter) => RefreshAsync();

    public Task RefreshAsync() => LoadAsync(async ct =>
    {
        var result = await library.GetPendingItemsAsync(ct);
        ct.ThrowIfCancellationRequested();
        var currentId = SelectedItem?.Id;
        Items = result;
        SelectedItem = result.FirstOrDefault(item => item.Id == currentId) ?? result.FirstOrDefault();
        Changed(nameof(IsEmpty));
    });

    public Task SearchCandidatesAsync() => LoadAsync(async ct =>
    {
        var item = SelectedItem;
        Candidates = [];
        Notice = null;
        if (item == null)
            return;
        var candidateTask = candidateSearch.SearchWithStatusAsync(item.Type, Title, ParseYear(), ct);
        var itemTask = IsSeriesCandidate ? library.GetItemAsync(item.Id, ct) : Task.FromResult<MediaItemDetail?>(null);
        await Task.WhenAll(candidateTask, itemTask);
        var result = await candidateTask;
        ct.ThrowIfCancellationRequested();
        if (SelectedItem?.Id != item.Id)
            return;
        var details = await itemTask;
        if (item.Type == ItemType.Series && details != null)
        {
            var previous = SelectedLocalSeason?.Id;
            SeriesSeasons = details.Seasons;
            SelectedLocalSeason = SeriesSeasons.Count == 1 ? SeriesSeasons[0] : SeriesSeasons.FirstOrDefault(season => season.Id == previous);
        }
        else
        {
            originalSeasonNumber = details?.SeasonNumber;
            if (string.IsNullOrWhiteSpace(SeasonNumber))
                LoadSeasonNumber(originalSeasonNumber);
        }
        Candidates = result.Value ?? [];
        Notice = result.Status switch
        {
            OperationStatus.Offline => "当前离线，可以手工填写条目信息。",
            OperationStatus.NotConfigured => "请在设置中填写 TMDB API 密钥，或手工填写条目信息。",
            OperationStatus.NotFound => "未找到候选条目。",
            OperationStatus.Failed => result.Error ?? "候选搜索失败。",
            _ => null
        };
    });

    public Task AcceptCandidateAsync(RecognitionCandidate candidate) => RunAsync(async () =>
    {
        if (SelectedItem is not { } item || !Candidates.Contains(candidate))
            return;

        Notice = null;
        int? savedSeason = null;
        try
        {
            if (SeasonTargetId is { } target && (originalSeasonNumber.HasValue || !string.IsNullOrWhiteSpace(SeasonNumber)))
            {
                var season = ParseSeasonNumber(SeasonNumber);
                if (season != originalSeasonNumber)
                {
                    await recognition.SetSeasonNumberAsync(target, season);
                    savedSeason = season;
                    if (SelectedItem?.Id == item.Id)
                        originalSeasonNumber = season;
                }
            }

            await recognition.AcceptCandidateAsync(item.Id, candidate);
        }
        catch
        {
            if (savedSeason is { } season)
                Notice = $"已保存季号 {season}。确认系列候选失败，请重试。";
            throw;
        }

        await RefreshAsync();
        Notice = savedSeason is { } number ? $"已确认候选并保存季号 {number}。" : "已确认候选。";
    });

    private long? SeasonTargetId => SelectedItem?.Type switch
    {
        ItemType.Season or ItemType.Episode => SelectedItem.Id,
        ItemType.Series => SelectedLocalSeason?.Id,
        _ => null
    };

    private void LoadSeasonNumber(int? number)
    {
        originalSeasonNumber = number;
        SeasonNumber = number?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private Task SaveManualAsync() => ChangeItemAsync(id => recognition.UpdateManualItemAsync(id,
        new ManualItemInput(0, SelectedItem!.Type, Title, ParseYear(), OriginalTitle, null)));

    private Task ChangeItemAsync(Func<long, Task> change) => RunAsync(async () =>
    {
        if (SelectedItem is not { } item)
            return;
        await change(item.Id);
        await RefreshAsync();
    });

    private int? ParseYear()
    {
        if (string.IsNullOrWhiteSpace(Year))
            return null;
        if (int.TryParse(Year, out var value) && value is >= 1900 and <= 2100)
            return value;
        throw new ArgumentException("年份必须在 1900 至 2100 之间。");
    }
}
