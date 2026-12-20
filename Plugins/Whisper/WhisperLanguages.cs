using System;
using System.Collections.Generic;
using System.Linq;

namespace FlyleafLib.Plugins.Whisper;

internal static class WhisperLanguages
{
    // Whisper's standard multilingual vocabulary. Names and aliases come from FlyleafLib.Language.
    const string Supported = "en zh de es ru ko fr ja pt tr pl ca nl ar sv it id hi fi vi he uk el ms cs ro da hu ta no th ur hr bg lt la mi ml cy sk te fa lv bn sr az sl kn et mk br eu is hy ne mn bs kk sq sw gl mr pa si km sn yo so af oc ka be tg sd gu am yi lo uz fo ht ps tk nn mt sa lb my bo tl mg as tt haw ln ha ba jw su";
    static readonly HashSet<string> Codes = new(Supported.Split(' '), StringComparer.OrdinalIgnoreCase);
    static readonly SubtitleTranscriberChoice[] Choices = CreateChoices(Codes);
    static readonly SubtitleTranscriberChoice[] CustomChoices = CreateChoices(Codes.Append("yue"));

    internal static IReadOnlyList<SubtitleTranscriberChoice> GetChoices(bool custom) => custom ? CustomChoices : Choices;

    internal static string GetCode(string value, bool custom)
    {
        string code = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(code) || code is "auto" or "und")
            return "auto";
        if (Codes.Contains(code) || custom && code == "yue")
            return code;

        code = Language.ISO639_2B_TO_2T.GetValueOrDefault(code) ?? code;
        var language = Language.Get(code.Replace('_', '-'));
        code = language.Culture?.TwoLetterISOLanguageName;
        code = code switch
        {
            "jv" => "jw",
            "fil" => "tl",
            "nb" => "no",
            _ => code
        };
        return Codes.Contains(code) || custom && code == "yue" ? code : null;
    }

    static SubtitleTranscriberChoice[] CreateChoices(IEnumerable<string> codes)
        => [new("auto", "Automatic"), .. codes.Select(code =>
        {
            var language = Language.Get(code == "jw" ? "jv" : code);
            return new SubtitleTranscriberChoice(code, language.TopCulture?.EnglishName ?? code);
        }).OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase)];
}
