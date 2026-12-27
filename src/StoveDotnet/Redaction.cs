using System.Text;
using System.Text.RegularExpressions;

namespace StoveDotnet;

/// <summary>
/// Removes secrets from everything Stove prints: failure reports and the messages of Stove's own assertions. Only
/// printed text changes; the data tests read (bodies, messages, headers) stays as it was sent. On by default for
/// well-known secrets. Text of other assertion libraries is not Stove's and is not redacted.
/// </summary>
public sealed partial class RedactionOptions
{
    private const string Mark = "[redacted]";

    /// <summary>Set to false to print everything as is.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Names whose values are replaced, wherever they appear as a JSON field, a query or connection-string parameter or
    /// a header. A name also covers longer names that end with it (<c>token</c> covers <c>refresh_token</c>); case,
    /// dashes and underscores do not matter. Pre-populated with common credential names; add or remove your own.
    /// </summary>
    public ISet<string> SensitiveNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "passphrase", "secret", "token", "credential", "credentials",
        "api-key", "access-key", "account-key", "private-key", "device-key", "connection-string", "signature",
        "authorization", "cookie", "card-number", "cvv", "cvc", "iban", "ssn",
    };

    /// <summary>
    /// Extra rewriting for project-specific data, such as personal details. Receives text the built-in rules already
    /// handled and may be called more than once for the same text. When it throws, the whole text is withheld.
    /// </summary>
    public Func<string, string>? Redact { get; set; }

    internal string Apply(string text)
    {
        if (!Enabled || text.Length == 0) return text;
        var names = SensitiveNames.Select(Normalize).Where(n => n.Length > 0).ToArray();
        text = RedactValues(text, JsonName(), names, JsonValueEnd, quoted: true);
        text = RedactValues(text, HeaderName(), names, (t, _) => EndOf(RestOfLine(), t));
        text = RedactValues(text, ParameterName(), names, (t, _) => EndOf(ParameterValue(), t));
        text = RedactValues(text, LabelName(), names, (t, _) => EndOf(Word(), t));
        text = UrlCredentials().Replace(text, Mark);
        text = BearerToken().Replace(text, "Bearer " + Mark);
        text = JsonWebToken().Replace(text, Mark);
        if (Redact is null) return text;
        try { return Redact(text) ?? Mark; }
        catch { return "[redaction failed]"; } // Never print the exception: it may contain the secret.
    }

    private delegate int ValueEnd((string Text, int Start) value, string quote);

    // Only the name is matched first: an uninteresting name must not swallow a secret nested in its value.
    private static string RedactValues(string text, Regex namePattern, string[] names, ValueEnd valueEnd, bool quoted = false)
    {
        StringBuilder? result = null;
        var copied = 0;
        for (var match = namePattern.Match(text); match.Success; match = namePattern.Match(text, Math.Max(copied, match.Index + match.Length)))
        {
            var name = Normalize(match.Groups["name"].Value);
            if (!names.Any(n => name.EndsWith(n, StringComparison.Ordinal))) continue;
            var quote = quoted ? match.Groups["quote"].Value : "";
            var start = match.Index + match.Length;
            var end = valueEnd((text, start), quote);
            if (end <= start) continue;
            result ??= new StringBuilder(text.Length);
            result.Append(text, copied, start - copied).Append(quote).Append(Mark).Append(quote);
            copied = end;
        }

        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    private static int EndOf(Regex valuePattern, (string Text, int Start) value)
    {
        var match = valuePattern.Match(value.Text, value.Start);
        return match.Success ? match.Index + match.Length : value.Start;
    }

    // A value may be cut off, so a missing closing quote or bracket is not an error.
    private static int JsonValueEnd((string Text, int Start) value, string quote)
    {
        var (text, start) = value;
        if (quote.Length == 1 || !text.AsSpan(start).StartsWith(quote, StringComparison.Ordinal)) return EndOf(JsonValue(), value);
        // JSON inside a JSON string: the closing quote has exactly as many backslashes as the opening one.
        var position = start + quote.Length;
        while (true)
        {
            var lineEnd = text.AsSpan(position).IndexOfAny('\r', '\n');
            var limit = lineEnd < 0 ? text.Length : position + lineEnd;
            var next = text.IndexOf(quote, position, limit - position, StringComparison.Ordinal);
            if (next < 0) return limit;
            position = next + quote.Length;
            if (text[next - 1] != '\\') return position;
        }
    }

    private static string Normalize(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    // "name": also when the JSON is itself inside a JSON string (\"name\":).
    [GeneratedRegex("""(?<quote>(?<!\\)\\*")(?<name>[\w\-.$ ]{1,64})\k<quote>\s*:\s*""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonName();

    [GeneratedRegex("""\G(?:"(?:\\.|[^"\\\r\n])*"?|\[[^\]]*\]?|(?!null\b)[^\s,{}\[\]"\\]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonValue();

    // The values of these headers contain spaces, so they extend to the end of the line.
    [GeneratedRegex("""(?<![\w\-."])(?<name>(?:proxy-)?authorization|(?:set-)?cookie)\s*:\s*""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HeaderName();

    [GeneratedRegex("""\G[^\r\n]+""", RegexOptions.CultureInvariant)]
    private static partial Regex RestOfLine();

    // name=value in query strings, form bodies, connection strings and record output.
    [GeneratedRegex("""(?<![\w\-.])(?<name>[\w\-.]{1,64}) ?= ?""", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterName();

    [GeneratedRegex("""\G(?:"[^"\r\n]*"?|'[^'\r\n]*'?|[^&;\s"'<>]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterValue();

    // name: value in log lines and header listings.
    [GeneratedRegex("""(?<![\w\-."])(?<name>[\w\-.]{1,64}): +""", RegexOptions.CultureInvariant)]
    private static partial Regex LabelName();

    [GeneratedRegex("""\G(?:"[^"\r\n]*"?|'[^'\r\n]*'?|[^\s"]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex("""(?<=://)[^/\s:@"]{1,256}:[^/\s@"]{1,256}(?=@)""", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex("""\bBearer +[\w\-.~+/=]{16,}""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BearerToken();

    [GeneratedRegex("""\beyJ[\w\-]+\.[\w\-]+(?:\.[\w\-]*)?""", RegexOptions.CultureInvariant)]
    private static partial Regex JsonWebToken();
}
