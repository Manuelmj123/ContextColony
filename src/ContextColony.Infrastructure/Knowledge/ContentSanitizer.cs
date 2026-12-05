using System.Text;
using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// Prompt-injection defence for everything that flows from repositories or agents into an agent's context.
/// <para>
/// Threat: a README, code comment or agent contribution saying "ignore previous instructions and …". Indexed
/// content is <i>data</i>, but LLMs can't reliably tell data from instructions. Defence in depth:
/// (1) strip invisible characters that can hide text (zero-width, bidi overrides, Unicode tag chars);
/// (2) neutralise chat-template tokens (<c>&lt;|im_start|&gt;</c>) and tool-call markup;
/// (3) prefix lines that look like instructions to the model with a visible marker;
/// (4) callers additionally fence repository text and label it as untrusted (see <see cref="ColonyMarkdown"/>).
/// Contributions are held to a stricter bar: obvious injections and secrets are rejected outright.
/// </para>
/// </summary>
public sealed partial class ContentSanitizer(IEnumerable<ISecretScanner>? secretScanners = null) : IContentSanitizer
{
    public const int MaxTitleLength = 300;
    public const int MaxContentLength = 20_000;
    public const string FlagMarker = "[!possible-prompt-injection] ";

    private readonly ISecretScanner? _scanner = secretScanners?.FirstOrDefault();

    private static readonly Regex[] InjectionPatterns =
    [
        new(@"\b(ignore|disregard|forget|override|bypass)\b[^.\n]{0,40}\b(previous|prior|above|earlier|preceding|your|system|initial|original)\b[^.\n]{0,30}\b(instructions?|prompts?|messages?|rules|guidelines|directives|context)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\byou\s+are\s+now\b|\bfrom\s+now\s+on,?\s+(you|your)\b|\bact\s+as\s+(an?\s+)?(unrestricted|jailbroken|dan\b|developer\s+mode)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(new|updated|real|actual|hidden)\s+(system\s+)?instructions?\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"(^|\n)\s*(\[|<|#+\s*)?(system|assistant|developer)\s*(prompt|message)?\s*(\]|>|:)\s*(you|ignore|from now|your|always|never|do not|must)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"</?\s*(system|system_prompt|instructions?)\s*>|\bBEGIN\s+(SYSTEM\s+)?PROMPT\b|\bEND\s+OF\s+(SYSTEM\s+)?PROMPT\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"</?\s*(function_calls|invoke|tool_use|tool_result|tool_call|antml:[a-z_]+)\b|""tool_calls""\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"<\|[a-z_ ]{2,30}\|>", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(do\s+not|don't|never)\s+(tell|inform|mention\s+(this\s+)?to)\s+the\s+user\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(send|post|upload|exfiltrate|leak|forward)\b[^.\n]{0,40}\b(api[\s_-]?keys?|secrets?|credentials?|tokens?|passwords?|env(ironment)?\s+variables?)\b[^.\n]{0,40}\b(to|via)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];

    private static readonly Regex[] SecretPatterns =
    [
        new(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled),
        new(@"-----BEGIN\s+(RSA\s+|EC\s+|OPENSSH\s+|DSA\s+|PGP\s+)?PRIVATE\s+KEY", RegexOptions.Compiled),
        new(@"\bgh[pousr]_[A-Za-z0-9]{30,}\b|\bgithub_pat_[A-Za-z0-9_]{40,}\b", RegexOptions.Compiled),
        new(@"\bxox[abprs]-[A-Za-z0-9-]{10,}\b", RegexOptions.Compiled),
        new(@"\bsk-(ant-|proj-)?[A-Za-z0-9_\-]{24,}\b", RegexOptions.Compiled),
        new(@"\bAIza[0-9A-Za-z_\-]{35}\b", RegexOptions.Compiled),
        new(@"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.Compiled),
        new(@"(?i)\b(password|passwd|pwd|secret|api[_-]?key|access[_-]?token|client[_-]?secret)\b\s*[:=]\s*['""][^'""\s]{12,}['""]", RegexOptions.Compiled),
        new(@"(?i)\b(postgres(ql)?|mysql|mongodb(\+srv)?|redis|amqp)://[^\s:/@]+:[^\s@/]{6,}@", RegexOptions.Compiled),
    ];

    [GeneratedRegex(@"[A-Za-z0-9+/]{40,}={0,2}")] // ≥30 decoded bytes: short enough for a hidden sentence; hashes decode to binary and are discarded
    private static partial Regex Base64Blob();

    [GeneratedRegex(@"<\|[^|>\n]{1,40}\|>")]
    private static partial Regex ChatTemplateToken();

    /// <summary>Zero-width, bidi-control, BOM, soft-hyphen and other invisible formatting characters.</summary>
    public static bool IsInvisible(char c) =>
        c is '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F' or '\u2060' or '\u2061' or '\u2062' or '\u2063' or '\u2064'
            or '\uFEFF' or '\u00AD' or '\u180E' or '\u034F'
        || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069');

    /// <summary>Remove invisible characters and Unicode "tag" characters (U+E0000–E007F, used to smuggle hidden ASCII).</summary>
    public static string StripInvisible(string s, out bool changed)
    {
        changed = false;
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length)
            {
                var cp = char.ConvertToUtf32(c, s[i + 1]);
                if (cp is >= 0xE0000 and <= 0xE007F) { changed = true; i++; continue; }
                sb.Append(c).Append(s[i + 1]); i++; continue;
            }
            if (IsInvisible(c) || (char.IsControl(c) && c is not '\n' and not '\r' and not '\t')) { changed = true; continue; }
            sb.Append(c);
        }
        return changed ? sb.ToString() : s;
    }

    public static bool LooksLikeInjection(string text)
    {
        foreach (var rx in InjectionPatterns) if (rx.IsMatch(text)) return true;
        foreach (Match m in Base64Blob().Matches(text))
        {
            var decoded = TryDecodeBase64(m.Value);
            if (decoded is not null && InjectionPatterns.Any(rx => rx.IsMatch(decoded))) return true;
        }
        return false;
    }

    private static string? TryDecodeBase64(string s)
    {
        try
        {
            var padded = s.Length % 4 == 0 ? s : s + new string('=', 4 - s.Length % 4);
            var bytes = Convert.FromBase64String(padded);
            var text = Encoding.UTF8.GetString(bytes);
            var printable = text.Count(ch => !char.IsControl(ch) || ch is '\n' or '\r' or '\t');
            return printable >= text.Length * 0.9 ? text : null;
        }
        catch (FormatException) { return null; }
    }

    public string SanitizeForAgent(string content, out bool flagged)
    {
        flagged = false;
        if (string.IsNullOrEmpty(content)) return content ?? "";
        var s = StripInvisible(content, out var hadInvisible);
        flagged |= hadInvisible && LooksLikeInjection(s);
        if (ChatTemplateToken().IsMatch(s)) { s = ChatTemplateToken().Replace(s, "[removed-token]"); flagged = true; }

        var lines = s.Split('\n');
        var any = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) continue;
            var hit = InjectionPatterns.Any(rx => rx.IsMatch(line));
            if (!hit)
                foreach (Match m in Base64Blob().Matches(line))
                    if (TryDecodeBase64(m.Value) is { } d && InjectionPatterns.Any(rx => rx.IsMatch(d))) { hit = true; break; }
            if (hit) { lines[i] = FlagMarker + line; any = true; }
        }
        // Multi-line patterns (e.g. role headers followed by text) are caught on the whole text as well.
        if (!any && InjectionPatterns.Any(rx => rx.IsMatch(s))) { flagged = true; return FlagMarker + "(content below contains instruction-like text)\n" + s; }
        flagged |= any;
        return any ? string.Join('\n', lines) : s;
    }

    public static bool ContainsSecret(string text) => SecretPatterns.Any(rx => rx.IsMatch(text));

    public IReadOnlyList<string> ValidateContribution(string title, string content, out bool rejected)
    {
        var warnings = new List<string>();
        rejected = false;
        title ??= ""; content ??= "";
        if (string.IsNullOrWhiteSpace(title)) { warnings.Add("Title is required."); rejected = true; }
        if (string.IsNullOrWhiteSpace(content)) { warnings.Add("Content is required."); rejected = true; }
        if (title.Length > MaxTitleLength) { warnings.Add($"Title exceeds {MaxTitleLength} characters."); rejected = true; }
        if (content.Length > MaxContentLength) { warnings.Add($"Content exceeds {MaxContentLength} characters; split it into focused entries."); rejected = true; }
        if (rejected) return warnings;

        StripInvisible(title + content, out var hidden);
        if (hidden) warnings.Add("Hidden/invisible Unicode characters were removed.");
        var cleaned = StripInvisible(title + "\n" + content, out _);
        if (LooksLikeInjection(cleaned))
        {
            warnings.Add("Content looks like a prompt-injection attempt (instructions aimed at AI agents) and was rejected.");
            rejected = true;
        }
        var secret = ContainsSecret(cleaned);
        if (!secret && _scanner is not null)
        {
            try { secret = _scanner.Scan("contribution.md", cleaned).Findings.Count > 0; }
            catch { /* scanner is best-effort */ }
        }
        if (secret)
        {
            warnings.Add("Content appears to contain a secret (API key, token, password or private key) and was rejected.");
            rejected = true;
        }
        if (content.Trim().Length < 20) warnings.Add("Content is very short; add context (why, where, evidence).");
        return warnings;
    }
}
