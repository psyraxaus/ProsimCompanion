using System.Globalization;
using System.Text.RegularExpressions;

namespace ProsimCompanion.Gsx.Protocol;

/// <summary>
/// Text shaping for the GSX wire trace — applied to the TRACE COPY of a received frame only,
/// never to what the client parses.
/// </summary>
internal static partial class GsxWireText
{
    /// <summary>
    /// Replaces every <c>data:&lt;mime&gt;;base64,…</c> URI with <c>data:&lt;mime&gt;(&lt;n&gt; bytes)</c>,
    /// n being the size of the decoded data. GSX inlines its icons into the state it pushes —
    /// <c>menu.icons</c> / <c>menu.iconsSvg</c> on every menu patch, <c>commandIcons</c> /
    /// <c>commandIconsSvg</c> and the SVGs inside <c>statusHtml</c> on the snapshot (GSX manual
    /// 4.1.2 p.272 §8.2, p.273 §8.5 / §8.7) — and the trace wrote them whole: tens of kilobytes
    /// of base64 per frame that say nothing and crowd a support bundle (2026-10-10: a 49 MB
    /// trace in one day). The rest of the frame — every name and every value a reader or the
    /// support reducer looks at — is untouched, and the result is still valid JSON.
    /// </summary>
    public static string StripDataUris(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // The cheap test first: most frames (results, events, service patches) carry none.
        return text.Contains(";base64,", StringComparison.Ordinal)
            ? DataUri().Replace(text, Describe)
            : text;
    }

    private static string Describe(Match match)
    {
        // The JSON writer may have escaped "/" as "\/": two characters for one of base64.
        var encoded = match.Groups["data"].Value.Replace("\\/", "/", StringComparison.Ordinal);
        var padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
        var bytes = Math.Max(0, (encoded.Length * 3 / 4) - padding);
        return string.Create(CultureInfo.InvariantCulture, $"data:{match.Groups["mime"].Value}({bytes} bytes)");
    }

    // data:<type>/<subtype>[;param=value…];base64,<data>. The data stops at the first
    // character that is not base64 — the closing quote of the JSON string, or the backslash of
    // an escaped quote when the URI sits in an HTML attribute inside statusHtml — so the
    // surrounding text keeps its shape.
    [GeneratedRegex(@"data:(?<mime>[A-Za-z0-9.+-]+/[A-Za-z0-9.+-]+)(?:;[A-Za-z0-9.=_-]+)*?;base64,(?<data>(?:[A-Za-z0-9+/=]|\\/)*)", RegexOptions.CultureInvariant)]
    private static partial Regex DataUri();
}
