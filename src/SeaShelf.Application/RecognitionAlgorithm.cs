using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SeaShelf.Domain;

namespace SeaShelf.Application;

public sealed record NameEvidence(string RawTitle, string Title, int? Year, int? Season, int? Episode,
    bool AmbiguousEpisode = false);

public partial class RecognitionAlgorithm
{
    public const double AutomaticThreshold = 0.85;
    public const double SuggestedThreshold = 0.60;

    public virtual NameEvidence Analyze(string name, bool inSeasonDirectory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var text = name.Normalize(NormalizationForm.FormKC).Trim();
        int? season = null;
        int? episode = null;
        var ambiguousEpisode = EpisodeRange().IsMatch(text);
        if (!ambiguousEpisode && SeasonEpisode().Match(text) is { Success: true } combined)
        {
            season = Number(combined.Groups["season"].Value);
            episode = Number(combined.Groups["episode"].Value);
            text = Remove(text, combined);
        }
        else if (!ambiguousEpisode)
        {
            if (SeasonMarker().Match(text) is { Success: true } seasonMarker)
            {
                season = Number(seasonMarker.Groups["number"].Value);
                text = Remove(text, seasonMarker);
            }

            var episodeMarker = EpisodeMarker().Match(text);
            if (!episodeMarker.Success && (inSeasonDirectory || text.StartsWith('[') || season != null))
                episodeMarker = AnimeEpisode().Match(text);
            if (!episodeMarker.Success && inSeasonDirectory)
                episodeMarker = NumericEpisode().Match(text);
            if (episodeMarker.Success)
            {
                episode = Number(episodeMarker.Groups["number"].Value);
                text = Remove(text, episodeMarker);
            }
        }

        var yearCandidate = YearMarker().Matches(text).LastOrDefault(match =>
            StripReleaseTags(text[(match.Index + match.Length)..]).Length == 0);
        int? year = null;
        if (yearCandidate != null && CleanTitle(text[..yearCandidate.Index]).Length > 0)
        {
            year = Number(yearCandidate.Groups["number"].Value);
            text = Remove(text, yearCandidate);
        }

        var title = CleanTitle(text);
        return new NameEvidence(name, title, year, season, episode, ambiguousEpisode);
    }

    public virtual int? DirectorySeason(string name)
    {
        var normalized = name.Normalize(NormalizationForm.FormKC).Trim();
        if (string.Equals(normalized, "Specials", StringComparison.OrdinalIgnoreCase) || normalized is "特别篇" or "特別篇")
            return 0;
        var match = SeasonMarker().Match(normalized);
        return match.Success && match.Length == normalized.Length ? Number(match.Groups["number"].Value) : null;
    }

    public virtual int? BareEpisodeNumber(string name)
    {
        var text = name.Normalize(NormalizationForm.FormKC).Trim();
        if (YearMarker().IsMatch(text) || EpisodeRange().IsMatch(text) ||
            SeasonMarker().IsMatch(text) || EpisodeMarker().IsMatch(text))
            return null;

        text = BracketedNumber().Replace(text, " ${number} ");
        var cleaned = StripReleaseTags(text);
        return BareNumber().IsMatch(cleaned) && Number(cleaned) is > 0 and var number ? number : null;
    }

    public virtual double Score(string title, int? year, string candidateTitle, string? originalTitle,
        int? candidateYear, bool completeSeriesDirectory, bool localArtwork)
    {
        var titleKey = NormalizeTitle(title);
        var otherKey = NormalizeTitle(candidateTitle);
        var originalKey = NormalizeTitle(originalTitle ?? string.Empty);
        if (titleKey.Length == 0)
            return 0;

        var exact = titleKey == otherKey || titleKey == originalKey;
        var difference = year.HasValue && candidateYear.HasValue ? Math.Abs((long)year.Value - candidateYear.Value) : -1;
        var similarity = exact ? 1 : Math.Max(Similarity(titleKey, otherKey), Similarity(titleKey, originalKey));
        var score = (exact, difference) switch
        {
            (true, 0) => 0.95,
            (true, 1) => AutomaticThreshold,
            _ when similarity >= 0.90 => 0.75,
            _ => 0
        };

        if (completeSeriesDirectory && exact)
            score += 0.05;
        if (localArtwork)
            score += 0.02;
        return Math.Min(score, 1);
    }

    public static MatchState Classify(double confidence) => confidence switch
    {
        >= AutomaticThreshold => MatchState.AutoMatched,
        >= SuggestedThreshold => MatchState.Suggested,
        _ => MatchState.Unmatched
    };

    public static string NormalizeTitle(string title)
    {
        var builder = new StringBuilder(title.Length);
        foreach (var rune in title.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
                builder.Append(Rune.ToUpperInvariant(rune));
        }

        return builder.ToString();
    }

    private static double Similarity(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
            return 0;
        if (left == right)
            return 1;

        var radius = Math.Max(0, Math.Max(left.Length, right.Length) / 2 - 1);
        var leftMatches = new bool[left.Length];
        var rightMatches = new bool[right.Length];
        var matches = 0;
        for (var index = 0; index < left.Length; index++)
        {
            for (var other = Math.Max(0, index - radius); other < Math.Min(right.Length, index + radius + 1); other++)
            {
                if (rightMatches[other] || left[index] != right[other])
                    continue;
                leftMatches[index] = rightMatches[other] = true;
                matches++;
                break;
            }
        }

        if (matches == 0)
            return 0;

        var mismatches = 0;
        var matchedRight = 0;
        for (var index = 0; index < left.Length; index++)
        {
            if (!leftMatches[index])
                continue;
            while (!rightMatches[matchedRight])
                matchedRight++;
            if (left[index] != right[matchedRight++])
                mismatches++;
        }

        var jaro = ((double)matches / left.Length + (double)matches / right.Length
            + (matches - mismatches / 2.0) / matches) / 3;
        var prefix = 0;
        while (prefix < Math.Min(4, Math.Min(left.Length, right.Length)) && left[prefix] == right[prefix])
            prefix++;
        return jaro > 0.7 ? jaro + prefix * 0.1 * (1 - jaro) : jaro;
    }

    private static string Remove(string text, Match match) => text.Remove(match.Index, match.Length).Insert(match.Index, " ");

    private static string StripReleaseTags(string text)
    {
        text = BracketTags().Replace(text, " ");
        if (ReleaseSuffix().Match(text) is { Success: true } suffix)
            text = text[..suffix.Index];
        text = ReleaseTags().Replace(text, " ");
        return Separators().Replace(text, " ").Trim(' ', '[', ']', '(', ')', '{', '}');
    }

    private static string CleanTitle(string text)
    {
        var main = StripReleaseTags(text);
        if (main.Length > 0)
            return main;

        return BracketTags().Matches(text).Select(match => StripReleaseTags(match.Value[1..^1]))
            .LastOrDefault(title => title.Any(char.IsLetter)) ?? string.Empty;
    }

    private static int? Number(string text)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var digit))
            return digit;
        const string chinese = "零一二三四五六七八九";
        if (text.Length == 1 && chinese.IndexOf(text[0]) is >= 0 and var single)
            return single;
        var tens = text.IndexOf('十');
        if (tens is 0 or 1 && text.Length <= tens + 2)
        {
            var first = tens == 0 ? 1 : chinese.IndexOf(text[0]);
            var last = text.Length == tens + 1 ? 0 : chinese.IndexOf(text[^1]);
            return first > 0 && last >= 0 ? first * 10 + last : null;
        }

        return null;
    }

    [GeneratedRegex(@"(?i)(?<![a-z0-9])s(?<season>\d{1,3})[ ._-]*e(?<episode>\d{1,4})(?![a-z0-9])")]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"(?i)(?:\bs\d{1,3}[ ._-]*e\d{1,4}(?:e\d|[-~]\s*e?\d)|第\s*\d+[-~]\d+\s*[集话話])")]
    private static partial Regex EpisodeRange();

    [GeneratedRegex(@"(?i)(?:(?<![a-z0-9])(?:season[ ._-]*|s)(?<number>\d{1,3})(?![a-z0-9])|第\s*(?<number>[零一二三四五六七八九十\d]{1,3})\s*季)")]
    private static partial Regex SeasonMarker();

    [GeneratedRegex(@"(?i)(?:(?<![a-z0-9])ep?[ ._-]*(?<number>\d{1,4})(?![a-z0-9])|第\s*(?<number>[零一二三四五六七八九十\d]{1,4})\s*[集话話])")]
    private static partial Regex EpisodeMarker();

    [GeneratedRegex(@"(?i)(?:\[(?<number>\d{1,3})(?:v\d+)?\]|\s-\s(?<number>\d{1,3})(?:v\d+)?(?=$|[ ._\[(]))")]
    private static partial Regex AnimeEpisode();

    [GeneratedRegex(@"^(?<number>\d{1,3})(?=$|[ ._\-\[(])")]
    private static partial Regex NumericEpisode();

    [GeneratedRegex(@"\[(?<number>[0-9]{2,3})\]")]
    private static partial Regex BracketedNumber();

    [GeneratedRegex(@"^[0-9]{2,3}$")]
    private static partial Regex BareNumber();

    [GeneratedRegex(@"(?:\((?<number>19\d\d|20\d\d|2100)\)|\[(?<number>19\d\d|20\d\d|2100)\]|【(?<number>19\d\d|20\d\d|2100)】|(?<!\d)(?<number>19\d\d|20\d\d|2100)(?!\d))")]
    private static partial Regex YearMarker();

    [GeneratedRegex(@"\[[^\]]*\]|【[^】]*】|\((?!\d{4}\))[^\)]*\)|\{[^\}]*\}")]
    private static partial Regex BracketTags();

    [GeneratedRegex(@"(?i)(?<![a-z0-9])(?:480p|576p|720p|1080[pi]|1440p|2160p|4320p|(?:bd)?[248]k|bd1080p|uhd|hdr10\+?|hdr|dolby[ ._-]*vision|dv|web[ ._-]*(?:dl|rip)|bluray|blu[ ._-]*ray|b[rd]rip|bdr|hdtv|dvd[ ._-]*rip|(?:x|h[ ._-]*)26[45]|hevc|avc|av1|ddp?(?:[ ._-]*\d(?:\.\d)?)?|aac(?:[ ._-]*\d(?:\.\d)?)?|flac|dts(?:[ ._-]*hd(?:[ ._-]*ma)?)?|truehd|atmos|opus|hi10p|\d{1,2}[ ._-]*bit|remux|proper|repack|extended(?:[ ._-]*cut)?|director'?s[ ._-]*cut|imax|internal|criterion|korean|japanese|chinese|italian|french|3d|hsbs)(?![a-z0-9])|(?:简繁|中英双字|中英字幕|国粤双语|国语中字|韩语中字|韩国|中字|双语)(?=$|[\s._\-])")]
    private static partial Regex ReleaseTags();

    [GeneratedRegex(@"(?i)(?<![a-z0-9])(?:480p|576p|720p|1080[pi]|1440p|2160p|4320p|[248]k|web[ ._-]*(?:dl|rip)|blu[ ._-]*ray|b[rd]rip|hdtv|dvd[ ._-]*rip|remux)(?![a-z0-9])")]
    private static partial Regex ReleaseSuffix();

    [GeneratedRegex(@"[\s._\-–—。]+")]
    private static partial Regex Separators();
}
