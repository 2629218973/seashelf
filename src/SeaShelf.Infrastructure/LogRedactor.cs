using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using SeaShelf.Domain;

namespace SeaShelf.Infrastructure;

public sealed partial class LogRedactor
{
    internal const string Redacted = "[已隐藏]";
    private readonly ConcurrentDictionary<string, byte> secrets = new(StringComparer.Ordinal);

    public void RegisterSecret(string secret)
    {
        if (secret.Length > 0)
        {
            secrets.TryAdd(secret, 0);
            secrets.TryAdd(Uri.EscapeDataString(secret), 0);
            secrets.TryAdd(JsonEncodedText.Encode(secret).ToString(), 0);
        }
    }

    internal string? Clean(string? value)
    {
        if (value is null)
        {
            return null;
        }

        value = HeaderCredential().Replace(value, match => match.Groups[1].Value + Redacted);
        value = UriUserInfo().Replace(value, match => match.Groups[1].Value + Redacted + "@");
        value = NamedCredential().Replace(value, match => match.Groups[1].Value + Redacted);

        // Match longer secrets first so a shorter value cannot expose a suffix of a longer value.
        foreach (var secret in secrets.Keys.OrderByDescending(secret => secret.Length))
        {
            value = value.Replace(secret, Redacted, StringComparison.Ordinal);
        }

        return value;
    }

    internal object? CleanArgument(string name, object? value) => IsCredentialName(name) ? Redacted : value switch
    {
        null => null,
        string text => Clean(text),
        Uri uri => Clean(uri.OriginalString),
        Exception exception => Clean(exception.ToString()),
        AppSettings or MetadataSettings or GameSettings or ProxySettings => Redacted,
        bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or
            DateTime or DateTimeOffset or TimeSpan or Guid or Enum => value,
        _ => value.GetType().Name
    };

    internal static bool IsCredentialName(string name) => CredentialName().IsMatch(name);

    [GeneratedRegex("(?i)(?:api[-_. ]?key|steamgrid(?:db)?[-_. ]?key|authorization|password|secret|token|credential)")]
    private static partial Regex CredentialName();

    [GeneratedRegex("""(?i)((?:authorization|proxy-authorization)["']?\s*[:=]\s*["']?(?:bearer|basic)\s+)[^\s,;&"']+""")]
    private static partial Regex HeaderCredential();

    [GeneratedRegex("""(?i)((?:api[-_. ]?key(?:enc)?|steamgrid(?:db)?[-_. ]?key(?:enc)?|authorization|password|secret|(?:access[-_. ]?)?token)["']?\s*[:=]\s*)(?:"[^"]*"|'[^']*'|[^\s,;&]+)""")]
    private static partial Regex NamedCredential();

    [GeneratedRegex("""(?i)(https?://)[^/@\s]+@""")]
    private static partial Regex UriUserInfo();
}
