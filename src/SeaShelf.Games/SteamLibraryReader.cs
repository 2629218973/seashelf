using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Games;

public sealed class SteamLibraryReader(ISteamInstallLocator locator, IFileSystem fileSystem) : ISteamLibraryReader
{
    public Task<string?> DetectSteamRootAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var candidate in locator.GetInstallPaths())
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            try
            {
                var root = Path.GetFullPath(candidate);
                if (fileSystem.DirectoryExists(Path.Combine(root, "steamapps")))
                    return Task.FromResult<string?>(root);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }

        return Task.FromResult<string?>(null);
    }

    public async Task<IReadOnlyList<SteamApp>> ReadInstalledAppsAsync(string steamRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(steamRoot))
            return [];

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(steamRoot));
        var libraryPaths = new List<string> { root };
        var libraries = await ReadKeyValuesAsync(Path.Combine(root, "steamapps", "libraryfolders.vdf"), ct)
            .ConfigureAwait(false);
        foreach (var folder in Find(libraries, "libraryfolders")?.Children ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (!IsAppId(folder.Key) && folder.Key != "0")
                continue;

            var path = folder.Value ?? Find(folder.Children, "path")?.Value;
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                    libraryPaths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            }
            catch (ArgumentException) { }
            catch (IOException) { }
        }

        var apps = new Dictionary<string, SteamApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraryPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var steamApps = Path.Combine(library, "steamapps");
            try
            {
                foreach (var entry in fileSystem.EnumerateEntries(steamApps))
                {
                    ct.ThrowIfCancellationRequested();
                    var fileName = Path.GetFileName(entry.Path);
                    if (entry.IsDirectory || !fileName.StartsWith("appmanifest_", StringComparison.OrdinalIgnoreCase)
                        || !fileName.EndsWith(".acf", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var manifest = await ReadKeyValuesAsync(entry.Path, ct).ConfigureAwait(false);
                    var state = Find(manifest, "AppState")?.Children ?? [];
                    var appId = Find(state, "appid")?.Value;
                    var name = Find(state, "name")?.Value;
                    var installDir = Find(state, "installdir")?.Value;
                    if (!IsAppId(appId) || !string.Equals(appId, fileName[12..^4], StringComparison.Ordinal)
                        || string.IsNullOrWhiteSpace(name) || !IsDirectoryName(installDir))
                        continue;

                    var installed = Path.Combine(steamApps, "common", installDir!);
                    apps.TryAdd(appId!, new SteamApp(appId!, name, installed));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return apps.Values.OrderBy(app => uint.Parse(app.AppId, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
    }

    private async Task<IReadOnlyList<SteamKeyValue>> ReadKeyValuesAsync(string path, CancellationToken ct)
    {
        try
        {
            if (!fileSystem.FileExists(path) || fileSystem.GetFileStamp(path).SizeBytes > 8 * 1024 * 1024)
                return [];

            using var stream = fileSystem.OpenRead(path);
            using var reader = new StreamReader(stream);
            var input = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            return new SteamKeyValues(input).Read();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (FormatException) { return []; }
    }

    private static SteamKeyValue? Find(IEnumerable<SteamKeyValue> entries, string key) =>
        entries.FirstOrDefault(entry => entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    internal static bool IsAppId(string? value) => value is { Length: > 0 }
        && value.All(char.IsAsciiDigit) && uint.TryParse(value, out var appId) && appId != 0;

    private static bool IsDirectoryName(string? name) => !string.IsNullOrWhiteSpace(name)
        && name.Trim() is not ("." or "..") && !name.EndsWith('.') && !name.EndsWith(' ')
        && name.IndexOfAny(['/', '\\', ':']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
