using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// DL-09: reads subtitle files with a character-set fallback.
/// <para>
/// The download path has had the fallback since DL-09/QA-02 (<c>DownloadPipeline.DecodeSrt</c>). The
/// files that already sit in the library have so far bypassed it: <c>File.ReadAllTextAsync</c>
/// reads UTF-8 and replaces every invalid sequence with <c>U+FFFD</c>. Measured on a Russian
/// file in cp1251: of 1,547 lines, 31 remained as speech lines, because the noise rule checks for
/// letters and the replacement character is not one.
/// </para>
/// </summary>
public static class SubtitleTextDecoding
{
    private static readonly object GateLock = new();
    private static bool _registriert;

    /// <summary>
    /// Gets the strict UTF-8 decoder — invalid sequences throw instead of turning into <c>U+FFFD</c>.
    /// </summary>
    private static Encoding StrictUtf8 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    /// <summary>
    /// Decodes subtitle bytes: BOM first, then strict UTF-8, then the legacy codepage of the
    /// language, then a heuristic over the common single-byte codepages.
    /// </summary>
    /// <param name="bytes">Payload as read from disk or fetched.</param>
    /// <param name="language">ISO-639-1, ISO-639-2 or SubDL language name; null when unknown.</param>
    /// <returns>The subtitle text.</returns>
    public static string Decode(byte[] bytes, string? language = null)
    {
        if (bytes is not { Length: > 0 })
        {
            return string.Empty;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }

            if (bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8 — now the fallback takes effect.
        }

        int codepage = CodepageFor(language);
        if (codepage != 0)
        {
            return Codepage(codepage).GetString(bytes);
        }

        return BestGuess(bytes);
    }

    /// <summary>
    /// Reads a subtitle file with <see cref="Decode(byte[], string?)"/>; the language is taken from
    /// the file name suffix (<c>.ru.srt</c>, <c>.rus.srt</c>) when the caller does not know it.
    /// </summary>
    /// <param name="path">Path of the subtitle file.</param>
    /// <param name="language">Known language, or null to infer it from the name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The subtitle text.</returns>
    public static async Task<string> ReadAsync(string path, string? language = null, CancellationToken ct = default)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        return Decode(bytes, language ?? LanguageFromFileName(path));
    }

    /// <summary>
    /// Picks the codepage of a language from the conventional mapping of the subtitle sites.
    /// </summary>
    /// <param name="language">Language code or name.</param>
    /// <returns>The codepage, or 0 when the language is unknown.</returns>
    public static int CodepageFor(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return 0;
        }

        string k = language.Trim().ToLowerInvariant();

        // DL-09: region forms reach this helper unchanged (`ar-SA`, `pt-BR`). Traditional Chinese is
        // the one case where the region decides the codepage, so it is answered before the suffix
        // falls away; every other form keeps the language part only.
        if (k is "zh-tw" or "cht" or "big5")
        {
            return 950;
        }

        int dashIndex = k.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex > 0)
        {
            k = k[..dashIndex];
        }

        return k switch
        {
            "ru" or "rus" or "russian" or "uk" or "ukr" or "ukrainian" or "bg" or "bul" or "bulgarian"
                or "mk" or "sr" or "srp" or "be" or "bel" or "belarusian" => 1251,
            "pl" or "pol" or "polish" or "cs" or "cze" or "ces" or "czech" or "sk" or "slo" or "slk"
                or "slovak" or "hu" or "hun" or "hungarian" or "ro" or "rum" or "ron" or "romanian"
                or "hr" or "hrv" or "croatian" or "sl" or "slv" or "slovenian" or "sq" => 1250,
            "el" or "gre" or "ell" or "greek" => 1253,
            "ar" or "ara" or "arabic" or "fa" or "per" or "fas" or "persian" or "ur" or "urd" => 1256,
            "he" or "heb" or "hebrew" or "iw" => 1255,
            "ja" or "jpn" or "japanese" => 932,
            "ko" or "kor" or "korean" => 949,
            "zh" or "chi" or "zho" or "chinese" or "zh-cn" or "chs" => 936,
            "th" or "tha" or "thai" => 874,
            "vi" or "vie" or "vietnamese" => 1258,
            _ => 1252,
        };
    }

    /// <summary>
    /// The codepage from the file name, e.g. <c>…​.ru.srt</c>.
    /// </summary>
    /// <param name="path">File path.</param>
    /// <returns>The language token, or null.</returns>
    private static string? LanguageFromFileName(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        int point = name.LastIndexOf('.');
        if (point < 0 || point == name.Length - 1)
        {
            return null;
        }

        string rest = name[(point + 1)..];
        int weiterer = rest.IndexOf('.', StringComparison.Ordinal);
        string token = weiterer >= 0 ? rest[..weiterer] : rest;
        return token.Length is >= 2 and <= 12 ? token : null;
    }

    /// <summary>
    /// Heuristic for an unknown language: the codepage whose decoding yields the most letters and
    /// the fewest control characters wins.
    /// </summary>
    /// <param name="bytes">Payload.</param>
    /// <returns>The best text among the common single-byte codepages.</returns>
    private static string BestGuess(byte[] bytes)
    {
        string bestes = Encoding.UTF8.GetString(bytes);
        int besterValue = -1;
        foreach (int codepage in new[] { 1251, 1250, 1252 })
        {
            string text;
            try
            {
                text = Codepage(codepage).GetString(bytes);
            }
            catch (ArgumentException)
            {
                continue;
            }

            int value = 0;
            foreach (char c in text)
            {
                if (char.IsLetter(c))
                {
                    value += 2;
                }
                else if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
                {
                    value -= 5;
                }
            }

            if (value > besterValue)
            {
                besterValue = value;
                bestes = text;
            }
        }

        return bestes;
    }

    private static Encoding Codepage(int codepage)
    {
        Registriere();
        return Encoding.GetEncoding(codepage);
    }

    private static void Registriere()
    {
        if (_registriert)
        {
            return;
        }

        lock (GateLock)
        {
            if (_registriert)
            {
                return;
            }

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _registriert = true;
        }
    }
}
