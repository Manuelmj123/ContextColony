using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;

namespace ContextColony.Infrastructure.Indexing.Files;

/// <summary>
/// Redacts credentials before anything is stored, embedded or shown to an agent. Indexed content flows into
/// search results, LLM prompts and (optionally) external embedding providers — a leaked key in a repository must
/// never be amplified by ContextColony. Values are replaced with <c>[REDACTED:rule]</c> while line structure is
/// preserved so line numbers in symbols and evidence stay correct.
/// Generic "password = ..." rules require a quoted, high-entropy value to avoid redacting ordinary code.
/// </summary>
public sealed partial class SecretScanner : ISecretScanner
{
    private sealed record Rule(string Name, Regex Regex, bool CheckEntropy = false, double MinEntropy = 3.0);

    private static readonly Rule[] Rules =
    [
        new("private-key", PrivateKeyRegex()),
        new("aws-access-key", AwsAccessKeyRegex()),
        new("aws-secret-key", AwsSecretRegex()),
        new("github-token", GitHubTokenRegex()),
        new("gitlab-token", GitLabTokenRegex()),
        new("slack-token", SlackTokenRegex()),
        new("slack-webhook", SlackWebhookRegex()),
        new("stripe-key", StripeRegex()),
        new("azure-storage-key", AzureKeyRegex()),
        new("azure-sas", AzureSasRegex()),
        new("google-api-key", GoogleKeyRegex()),
        new("openai-key", OpenAiKeyRegex()),
        new("npm-token", NpmTokenRegex()),
        new("sendgrid-key", SendGridRegex()),
        new("twilio-key", TwilioRegex()),
        new("jwt", JwtRegex()),
        new("url-credentials", UrlCredentialsRegex()),
        new("connection-string-password", ConnStringPasswordRegex()),
        new("generic-secret", GenericAssignmentRegex(), CheckEntropy: true, MinEntropy: 3.0),
        new("env-secret", EnvAssignmentRegex(), CheckEntropy: true, MinEntropy: 2.8),
    ];

    public SecretScanResult Scan(string path, string content)
    {
        if (string.IsNullOrEmpty(content)) return new SecretScanResult(content, []);
        var findings = new List<SecretFinding>();
        var current = content;
        foreach (var rule in Rules)
        {
            current = rule.Regex.Replace(current, m =>
            {
                var g = m.Groups["v"].Success ? m.Groups["v"] : m.Groups[0];
                var value = g.Value;
                if (value.Length == 0 || value.StartsWith("[REDACTED", StringComparison.Ordinal) || IsPlaceholder(value)) return m.Value;
                if (rule.CheckEntropy && !LooksRandom(value, rule.MinEntropy)) return m.Value;
                var line = LineAt(current, m.Index + (g.Index - m.Index));
                findings.Add(new SecretFinding(rule.Name, line, Preview(value)));
                // keep newlines so following line numbers don't shift (private key blocks span lines)
                var newlines = new string('\n', value.Count(c => c == '\n'));
                var replacement = $"[REDACTED:{rule.Name}]{newlines}";
                return m.Value[..(g.Index - m.Index)] + replacement + m.Value[(g.Index - m.Index + g.Length)..];
            });
        }
        return new SecretScanResult(current, findings);
    }

    private static readonly Regex[] SensitivePatterns =
    [
        SensitiveRegex(),
    ];

    public bool IsSensitiveFile(string path)
    {
        var file = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (file is ".env.example" or ".env.sample" or ".env.template" or ".env.dist" or ".env.defaults" or "env.example") return false;
        if (file == ".env" || file.StartsWith(".env.", StringComparison.Ordinal) || file.EndsWith(".env", StringComparison.Ordinal) && file != ".env") return true;
        foreach (var p in SensitivePatterns) if (p.IsMatch(file)) return true;
        var lower = path.ToLowerInvariant();
        return lower.Contains("/.ssh/") || lower.StartsWith(".ssh/") || lower.Contains("/.aws/credentials") || lower.StartsWith(".aws/credentials") || lower.Contains("/.docker/config.json");
    }

    private static bool IsPlaceholder(string v)
    {
        var t = v.Trim('"', '\'', ' ');
        if (t.Length == 0) return true;
        if (t.StartsWith("${", StringComparison.Ordinal) || t.StartsWith("{{", StringComparison.Ordinal) || t.StartsWith("$(", StringComparison.Ordinal) || t.StartsWith('%') && t.EndsWith('%')) return true;
        if (t.StartsWith('<') && t.EndsWith('>')) return true;
        if (t.StartsWith("env:", StringComparison.OrdinalIgnoreCase) || t.StartsWith("process.env", StringComparison.Ordinal) || t.StartsWith("os.environ", StringComparison.Ordinal)) return true;
        var l = t.ToLowerInvariant();
        return l is "changeme" or "change-me" or "password" or "secret" or "xxx" or "xxxx" or "xxxxxxxx" or "your-secret-here" or "your_password" or "example" or "redacted" or "none" or "null" or "todo"
               || l.StartsWith("your-") || l.StartsWith("your_") || l.StartsWith("<your") || l.All(c => c == 'x' || c == '*' || c == '.');
    }

    private static int LineAt(string s, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < s.Length; i++) if (s[i] == '\n') line++;
        return line;
    }

    private static string Preview(string value)
    {
        var v = value.Trim();
        var keep = Math.Min(4, v.Length / 4);
        return keep <= 0 ? $"*** ({v.Length} chars)" : $"{v[..keep]}*** ({v.Length} chars)";
    }

    /// <summary>Secrets look random: high entropy and either a digit or long. Keeps header names like "X-Api-Key" readable.</summary>
    private static bool LooksRandom(string v, double minEntropy) =>
        ShannonEntropy(v) >= minEntropy && (v.Any(char.IsDigit) || v.Length >= 20) && !v.Contains(' ');

    public static double ShannonEntropy(string s)
    {
        if (s.Length == 0) return 0;
        var counts = new Dictionary<char, int>();
        foreach (var c in s) counts[c] = counts.GetValueOrDefault(c) + 1;
        double entropy = 0;
        foreach (var n in counts.Values)
        {
            var p = (double)n / s.Length;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY(?: BLOCK)?-----(?<v>[\s\S]*?)-----END (?:[A-Z0-9 ]+ )?PRIVATE KEY(?: BLOCK)?-----")]
    private static partial Regex PrivateKeyRegex();
    [GeneratedRegex(@"\b(?<v>(?:AKIA|ASIA|ABIA|ACCA|AGPA|AIDA|AROA|ANPA|ANVA|APKA)[0-9A-Z]{16})\b")]
    private static partial Regex AwsAccessKeyRegex();
    [GeneratedRegex(@"(?i)aws.{0,20}?(?:secret|private).{0,20}?['""\s:=]+(?<v>[A-Za-z0-9/+=]{40})(?![A-Za-z0-9/+=])")]
    private static partial Regex AwsSecretRegex();
    [GeneratedRegex(@"\b(?<v>(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36,255}|github_pat_[A-Za-z0-9_]{22,255})\b")]
    private static partial Regex GitHubTokenRegex();
    [GeneratedRegex(@"\b(?<v>glpat-[A-Za-z0-9_\-]{20,})")]
    private static partial Regex GitLabTokenRegex();
    [GeneratedRegex(@"\b(?<v>xox[baprs]-[A-Za-z0-9-]{10,})")]
    private static partial Regex SlackTokenRegex();
    [GeneratedRegex(@"https://hooks\.slack\.com/services/(?<v>[A-Za-z0-9/_-]{20,})")]
    private static partial Regex SlackWebhookRegex();
    [GeneratedRegex(@"\b(?<v>(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,})")]
    private static partial Regex StripeRegex();
    [GeneratedRegex(@"(?i)(?:AccountKey|SharedAccessKey|SharedSecretValue)\s*=\s*(?<v>[A-Za-z0-9+/=]{20,})")]
    private static partial Regex AzureKeyRegex();
    [GeneratedRegex(@"[?&]sig=(?<v>[A-Za-z0-9%+/=]{20,})")]
    private static partial Regex AzureSasRegex();
    [GeneratedRegex(@"\b(?<v>AIza[0-9A-Za-z_\-]{35})")]
    private static partial Regex GoogleKeyRegex();
    [GeneratedRegex(@"\b(?<v>sk-(?:proj-|ant-(?:api|admin)\d{2}-|svcacct-)?[A-Za-z0-9_\-]{32,})")]
    private static partial Regex OpenAiKeyRegex();
    [GeneratedRegex(@"\b(?<v>npm_[A-Za-z0-9]{36})\b")]
    private static partial Regex NpmTokenRegex();
    [GeneratedRegex(@"\b(?<v>SG\.[A-Za-z0-9_\-]{22}\.[A-Za-z0-9_\-]{43})")]
    private static partial Regex SendGridRegex();
    [GeneratedRegex(@"\b(?<v>SK[0-9a-fA-F]{32})\b")]
    private static partial Regex TwilioRegex();
    [GeneratedRegex(@"\b(?<v>eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})")]
    private static partial Regex JwtRegex();
    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://[^/\s:@'""]+:(?<v>[^@\s/'""]{1,200})@", RegexOptions.IgnoreCase)]
    private static partial Regex UrlCredentialsRegex();
    [GeneratedRegex(@"(?i)(?:\b(?:server|host|data source|user id|uid|username|user|database|initial catalog|port|address)\s*=[^;'""\n]*;[^'""\n]*?\b(?:password|pwd)\s*=\s*(?<v>[^;'""\s]{1,200})|\b(?:password|pwd)\s*=\s*(?<v>[^;'""\s]{1,200})(?=;\s*(?:server|host|data source|user id|uid|username|user|database|initial catalog|port)\s*=))")]
    private static partial Regex ConnStringPasswordRegex();
    [GeneratedRegex(@"(?i)\b[\w.\-]*(?:password|passwd|secret|api[_\-]?key|apikey|access[_\-]?token|auth[_\-]?token|client[_\-]?secret|private[_\-]?key|signing[_\-]?key|encryption[_\-]?key)[\w.\-]*[""']?\s*[:=]>?\s*[""'](?<v>[^""'\s]{8,})[""']")]
    private static partial Regex GenericAssignmentRegex();
    [GeneratedRegex(@"(?im)^\s*(?:export\s+)?[A-Z0-9_]*(?:PASSWORD|PASSWD|SECRET|API_KEY|APIKEY|TOKEN|PRIVATE_KEY|ACCESS_KEY)[A-Z0-9_]*\s*=\s*(?<v>[^\s#'""]{8,})")]
    private static partial Regex EnvAssignmentRegex();
    [GeneratedRegex(@"^(?:.*\.(?:pem|key|p12|pfx|jks|keystore|ppk|kdbx|asc|gpg|tfstate|tfstate\.backup|tfvars)|id_(?:rsa|dsa|ecdsa|ed25519)|credentials(?:\.json)?|secrets?\.(?:json|ya?ml|toml|ini|env|txt|xml)|\.npmrc|\.pypirc|\.netrc|\.git-credentials|\.htpasswd|service[-_]?account.*\.json|.*-credentials\.json|client_secret.*\.json|usersecrets\.json|secrets\.dev\.ya?ml)$")]
    private static partial Regex SensitiveRegex();
}
