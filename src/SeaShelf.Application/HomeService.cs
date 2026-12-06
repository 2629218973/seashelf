using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Application;

public sealed record PlaybackProgressSavedMessage(long ItemId);

public sealed class HomeService : IHomeService
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private readonly IHomeQueries queries;
    private readonly IItemReader items;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim queryGate = new(1, 1);
    private readonly object cacheGate = new();
    private HomeDashboard? cache;
    private long cachedAt;
    private long generation;

    public HomeService(IHomeQueries queries, IItemReader items, IAppMessenger messenger, TimeProvider clock)
    {
        this.queries = queries;
        this.items = items;
        this.clock = clock;
        messenger.Subscribe<HomeService, LibraryChangedMessage>(this, static (self, _) => self.Invalidate());
        messenger.Subscribe<HomeService, GameSessionEndedMessage>(this, static (self, _) => self.Invalidate());
        messenger.Subscribe<HomeService, PlaybackProgressSavedMessage>(this, static (self, _) => self.Invalidate());
    }

    public async Task<HomeDashboard> GetDashboardAsync(CancellationToken ct = default)
    {
        await queryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long observedGeneration;
            lock (cacheGate)
            {
                if (cache is not null && clock.GetElapsedTime(cachedAt) < CacheLifetime)
                    return cache;

                observedGeneration = generation;
            }

            var video = queries.GetContinueWatchingAsync(12, ct);
            var music = queries.GetRecentMusicAsync(8, ct);
            var games = queries.GetRecentGamesAsync(8, ct);
            var counts = queries.GetCountsAsync(ct);
            var recent = items.GetRecentlyAddedAsync(12, ct);
            await Task.WhenAll(video, music, games, counts, recent).ConfigureAwait(false);

            var dashboard = new HomeDashboard(await video.ConfigureAwait(false), await music.ConfigureAwait(false),
                await games.ConfigureAwait(false), await counts.ConfigureAwait(false), await recent.ConfigureAwait(false));
            lock (cacheGate)
            {
                if (generation == observedGeneration)
                {
                    cache = dashboard;
                    cachedAt = clock.GetTimestamp();
                }
            }

            return dashboard;
        }
        finally
        {
            queryGate.Release();
        }
    }

    private void Invalidate()
    {
        lock (cacheGate)
        {
            generation++;
            cache = null;
        }
    }
}
