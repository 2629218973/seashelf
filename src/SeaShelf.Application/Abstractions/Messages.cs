using SeaShelf.Domain;

namespace SeaShelf.Application.Abstractions;

public enum LibraryChangeKind
{
    Added,
    Removed,
    Updated,
    ScanCompleted,
    RecognitionChanged,
    MetadataChanged,
    GameChanged
}

public sealed record LibraryChangedMessage(LibraryChangeKind Kind, long? ItemId, long? LibraryId = null);

public sealed record ScanProgressMessage(ScanProgress Progress);

public sealed record ScanCompletedMessage(ScanSummary Summary);

public sealed record ScrapeProgressMessage(ScrapeQueueStatus Status);

public sealed record PlaybackStateChangedMessage(PlaybackChannel Channel, PlaybackSnapshot Snapshot);

public sealed record PlaybackProgressMessage(
    PlaybackChannel Channel, PlaybackSnapshot Snapshot, int? CurrentLyricsLine = null);

public sealed record GameSessionEndedMessage(long ItemId, TimeSpan Duration, string? Error = null);

public sealed record SettingsChangedMessage(AppSettings Settings);

public sealed class LibraryChangedEventArgs(LibraryChangedMessage message) : EventArgs
{
    public LibraryChangedMessage Message { get; } = message;
}

public sealed class ScanCompletedEventArgs(ScanCompletedMessage message) : EventArgs
{
    public ScanCompletedMessage Message { get; } = message;
}

public sealed class ScrapeProgressEventArgs(ScrapeProgressMessage message) : EventArgs
{
    public ScrapeProgressMessage Message { get; } = message;
}

public sealed class PlaybackStateChangedEventArgs(PlaybackStateChangedMessage message) : EventArgs
{
    public PlaybackStateChangedMessage Message { get; } = message;
}

public sealed class PlaybackProgressEventArgs(PlaybackProgressMessage message) : EventArgs
{
    public PlaybackProgressMessage Message { get; } = message;
}

public sealed class GameSessionEndedEventArgs(GameSessionEndedMessage message) : EventArgs
{
    public GameSessionEndedMessage Message { get; } = message;
}

public sealed class SettingsChangedEventArgs(SettingsChangedMessage message) : EventArgs
{
    public SettingsChangedMessage Message { get; } = message;
}

public interface IAppMessenger
{
    void Publish<TMessage>(TMessage message) where TMessage : class;

    void Subscribe<TRecipient, TMessage>(
        TRecipient recipient, Action<TRecipient, TMessage> handler)
        where TRecipient : class
        where TMessage : class;

    void Unsubscribe<TMessage>(object recipient) where TMessage : class;
}
