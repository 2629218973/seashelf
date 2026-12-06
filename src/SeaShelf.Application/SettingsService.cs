using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Application;

public sealed class SettingsService : ISettingsService
{
    private readonly IConfigStore store;
    private readonly IAppMessenger messenger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private ConfigLoadDetails current = new(new AppSettings(), []);

    public SettingsService(IConfigStore store, IAppMessenger messenger)
    {
        this.store = store;
        this.messenger = messenger;
        messenger.Subscribe<SettingsService, SettingsChangedMessage>(this,
            static (self, message) => self.Changed?.Invoke(self, new SettingsChangedEventArgs(message)));
    }

    public AppSettings Current => Volatile.Read(ref current).Settings;
    public IReadOnlyList<ConfigLoadWarning> Warnings => Volatile.Read(ref current).Warnings;

    public event EventHandler<SettingsChangedEventArgs>? Changed;

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        Validate(settings);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            store.Save(settings);
            Apply(new ConfigLoadDetails(settings, []));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var details = store is IConfigRecovery recovery ? recovery.LoadWithDetails() : new(store.Load(), []);
            Validate(details.Settings);
            Apply(details);
        }
        finally
        {
            gate.Release();
        }
    }

    private void Apply(ConfigLoadDetails details)
    {
        Volatile.Write(ref current, details);
        messenger.Publish(new SettingsChangedMessage(details.Settings));
    }

    internal static void Validate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Version != 1 || settings.Playback?.Subtitle is null || settings.Metadata?.Proxy is null
            || settings.Scan is null || settings.Games is null || settings.Ui is null || settings.Logging is null)
            throw new ArgumentException("配置版本或结构无效。", nameof(settings));
        if (settings.Metadata.Concurrency <= 0 || settings.Scan.ProbeConcurrency <= 0
            || settings.Games.PollIntervalSeconds <= 0 || settings.Logging.RetainDays <= 0)
            throw new ArgumentException("并发数、轮询间隔和日志保留天数必须为正数。", nameof(settings));
        if (settings.Playback.DefaultVolume is < 0 or > 100)
            throw new ArgumentException("默认音量必须在 0～100 之间。", nameof(settings));
        if (settings.Metadata.Proxy.Enabled &&
            (!Uri.TryCreate(settings.Metadata.Proxy.Url, UriKind.Absolute, out var proxy)
                || proxy.Scheme is not ("http" or "https") || string.IsNullOrEmpty(proxy.Host)))
            throw new ArgumentException("请输入有效的 HTTP 或 HTTPS 代理地址。", nameof(settings));
    }
}
