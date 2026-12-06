using System.Globalization;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed class TrackController(IVlcTrackAdapter adapter)
{
    private readonly string scope = Guid.NewGuid().ToString("N");

    public IReadOnlyList<TrackOption> GetSubtitles() => List(adapter.GetSubtitles(), "s");
    public IReadOnlyList<TrackOption> GetAudioTracks() => List(adapter.GetAudioTracks(), "a");

    public OperationResult<bool> SelectSubtitle(string? id) => id is null
        ? FromSelection(adapter.SelectSubtitle(null))
        : Select(id, "s", adapter.GetSubtitles(), track => adapter.SelectSubtitle(track));

    public OperationResult<bool> SelectAudio(string id) =>
        Select(id, "a", adapter.GetAudioTracks(), adapter.SelectAudio);

    public OperationResult<bool> AttachSubtitle(string path) => FromSelection(adapter.AttachSubtitle(path));

    private IReadOnlyList<TrackOption> List(IReadOnlyList<VlcTrack> tracks, string kind) => Array.AsReadOnly(
        tracks.Where(track => track.Id >= 0).Select(track => new TrackOption(Id(kind, track.Id), track.Name, track.Language))
            .ToArray());

    private OperationResult<bool> Select(string id, string kind, IReadOnlyList<VlcTrack> tracks, Func<int, bool> select)
    {
        foreach (var track in tracks)
        {
            if (track.Id >= 0 && string.Equals(Id(kind, track.Id), id, StringComparison.Ordinal))
                return FromSelection(select(track.Id));
        }

        return new(OperationStatus.NotFound, false, "当前媒体已无此轨道。");
    }

    private string Id(string kind, int id) => scope + "/" + kind + "/" + id.ToString(CultureInfo.InvariantCulture);

    private static OperationResult<bool> FromSelection(bool selected) => selected
        ? new(OperationStatus.Success, true)
        : new(OperationStatus.Failed, false, "无法设置所选轨道。");
}
