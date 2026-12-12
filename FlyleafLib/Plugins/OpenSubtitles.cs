using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

using FlyleafLib.MediaFramework.MediaStream;

namespace FlyleafLib.Plugins;

public partial class OpenSubtitles : PluginBase, IOpenSubtitles, ISearchLocalSubtitles
{
    public new int Priority { get; set; } = 3000;

    static readonly HashSet<string> LanguageCodes = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .Where(culture => !string.IsNullOrEmpty(culture.Name))
        .SelectMany(culture => new[] { culture.TwoLetterISOLanguageName, culture.ThreeLetterISOLanguageName })
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public OpenSubtitlesResults Open(string url)
    {
        url = FixFileUrl(url);
        var existing = FindSubtitle(url);
        if (existing != null)
            return new(existing);

        bool isLocal = File.Exists(url);
        if (isLocal)
            Selected.FillMediaParts();

        string title = !isLocal && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? Path.GetFileName(uri.LocalPath) : Path.GetFileName(url);
        if (string.IsNullOrWhiteSpace(title))
            title = url;

        return new(AddSubtitle(url, title, ReadSubtitleName(title, GetMediaStem()).Language));
    }

    public OpenSubtitlesResults Open(Stream iostream) => null;

    public void SearchLocalSubtitles()
    {
        try
        {
            string mediaFolder = Path.Combine(Playlist.FolderBase, Selected.Folder);
            string mediaStem = GetMediaStem();
            if (!Directory.Exists(mediaFolder) || string.IsNullOrWhiteSpace(mediaStem))
                return;

            Selected.FillMediaParts();
            string[] siblings = null;
            SearchFolder(Path.Combine(mediaFolder, "Subs"), true);
            SearchFolder(mediaFolder, false);

            void SearchFolder(string folder, bool inSubs)
            {
                if (!Directory.Exists(folder))
                    return;

                foreach (string file in Directory.EnumerateFiles(folder))
                {
                    string title = Path.GetFileName(file);
                    if (!MediaExtensions.SubtitlesList.Contains(GetUrlExtention(title)) || FindSubtitle(file) != null)
                        continue;

                    var name = ReadSubtitleName(title, mediaStem);
                    if (!string.Equals(name.Stem, mediaStem, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!inSubs || GetUrlExtention(title) == "lrc")
                            continue;

                        siblings ??= Directory.EnumerateFiles(mediaFolder)
                            .Where(path => MediaExtensions.VideoList.Contains(GetUrlExtention(Path.GetFileName(path))))
                            .Select(Path.GetFileName)
                            .ToArray();
                        if (!MatchesLegacySubtitle(name.Stem, name.HasUtf8Suffix, mediaStem, siblings))
                            continue;
                    }

                    Log.Debug($"Adding [{name.Language}] {file}");
                    AddSubtitle(file, title, name.Language);
                }
            }
        }
        catch (Exception e) { Log.Error($"SearchLocalSubtitles failed ({e.Message})"); }
    }

    bool MatchesLegacySubtitle(string stem, bool hasUtf8Suffix, string mediaStem, string[] siblings)
    {
        var subtitle = GetMediaParts(stem + ".srt");
        if (subtitle.Episode != Selected.Episode || !MatchesIfKnown(subtitle.Season, Selected.Season))
            return false;

        var others = siblings.Where(file => !string.Equals(Path.GetFileNameWithoutExtension(file), mediaStem, StringComparison.OrdinalIgnoreCase));
        if (MatchesMedia(subtitle, GetMediaParts(Selected.OriginalTitle)))
            return !others.Any(file => MatchesMedia(subtitle, GetMediaParts(file)));

        // Older versions used the subtitle's own name. Retain those copies when the
        // directory contains a single video and the episode metadata agrees.
        return hasUtf8Suffix && siblings.Length == 1 && !others.Any();
    }

    static bool MatchesMedia(MediaParts subtitle, MediaParts media) =>
        !string.IsNullOrEmpty(subtitle.Title) && string.Equals(subtitle.Title, media.Title, StringComparison.OrdinalIgnoreCase) &&
        subtitle.Episode == media.Episode && MatchesIfKnown(subtitle.Season, media.Season) &&
        MatchesIfKnown(subtitle.Year, media.Year);

    static bool MatchesIfKnown(int first, int second) => first == 0 || second == 0 || first == second;

    string GetMediaStem() => GetValidFileName(Path.GetFileNameWithoutExtension(Selected.OriginalTitle));

    static (string Stem, Language Language, bool HasUtf8Suffix) ReadSubtitleName(string title, string mediaStem)
    {
        string stem = Path.GetFileNameWithoutExtension(title);
        bool hasUtf8Suffix = SavedUtf8Suffix().IsMatch(stem);
        if (hasUtf8Suffix)
            stem = SavedUtf8Suffix().Replace(stem, "");

        // A title can itself end in a language code or a subtitle flag.
        if (!hasUtf8Suffix && string.Equals(stem, mediaStem, StringComparison.OrdinalIgnoreCase))
            return (stem, Language.Unknown, false);

        string name = SubtitleFlags().Replace(stem, "");
        int dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            string tag = name[(dot + 1)..].ToLowerInvariant();
            if (tag == "und")
                return (SubtitleFlags().Replace(name[..dot], ""), Language.Unknown, hasUtf8Suffix);

            string code = tag.Split('-')[0];
            if (Language.ISO639_2B_TO_2T.TryGetValue(code, out var canonical))
                tag = canonical + tag[code.Length..];

            if ((LanguageCodes.Contains(code) || canonical != null) && Language.Get(tag) is { Culture: not null } language)
                return (SubtitleFlags().Replace(name[..dot], ""), language, hasUtf8Suffix);
        }

        return (name, Language.Unknown, hasUtf8Suffix);
    }

    ExternalSubtitlesStream FindSubtitle(string url)
    {
        var comparison = Uri.TryCreate(url, UriKind.Absolute, out var uri) && !uri.IsFile
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return Selected.ExternalSubtitlesStreams.FirstOrDefault(stream => string.Equals(stream.Url, url, comparison));
    }

    ExternalSubtitlesStream AddSubtitle(string url, string title, Language language)
    {
        string extension = GetUrlExtention(title);
        ExternalSubtitlesStream stream = new()
        {
            Url = url,
            Title = title,
            Converted = extension == "sup" ||
                (extension == "sub" && (!File.Exists(url) || File.Exists(Path.ChangeExtension(url, ".idx")))),
            Downloaded = true,
            Language = language
        };
        AddExternalStream(stream);
        return stream;
    }

    [GeneratedRegex(@"\.utf8(?: \([0-9]+\))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SavedUtf8Suffix();

    [GeneratedRegex(@"(?:\.(?:forced|sdh|cc))+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubtitleFlags();
}
