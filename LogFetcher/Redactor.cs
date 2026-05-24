using System.Text.RegularExpressions;

namespace LogFetcher
{
    /// <summary>
    /// Best-effort masking of obvious secrets in captured log text. This is a courtesy
    /// to reduce accidental exposure when AppDev logs are shown in a War Room on a shared
    /// screen - it is NOT a security boundary. Anything sensitive that does not match a
    /// pattern still flows through, so treat captured logs as confidential regardless.
    /// </summary>
    public static class Redactor
    {
        private const string Mask = "***REDACTED***";
        private static readonly RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.Compiled;

        // key=value style secrets in connection strings / query strings.
        private static readonly Regex KeyValueSecrets = new Regex(
            @"\b(password|pwd|secret|apikey|api[_-]?key|accountkey|sharedaccesskey|client[_-]?secret|access[_-]?token|sas)\s*[=:]\s*[^;\s""']+",
            Opts);

        // Authorization: Bearer <token> and similar.
        private static readonly Regex BearerTokens = new Regex(
            @"\b(bearer|basic)\s+[A-Za-z0-9\-._~+/]+=*",
            Opts);

        // JWT-shaped tokens (three base64url segments).
        private static readonly Regex Jwt = new Regex(
            @"\beyJ[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+\b",
            Opts);

        public static string Apply(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = KeyValueSecrets.Replace(text, m => RedactValue(m.Value));
            text = BearerTokens.Replace(text, m => RedactValue(m.Value));
            text = Jwt.Replace(text, Mask);
            return text;
        }

        // Keep the key/scheme prefix for readability, mask only the secret value.
        private static string RedactValue(string match)
        {
            int sep = match.IndexOfAny(new[] { '=', ':', ' ' });
            return sep < 0 ? Mask : match.Substring(0, sep + 1) + Mask;
        }
    }
}
