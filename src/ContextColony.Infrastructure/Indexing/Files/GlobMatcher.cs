using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using ContextColony.Domain.Entities;

namespace ContextColony.Infrastructure.Indexing.Files;

/// <summary>
/// Small glob matcher for repository-relative paths (forward slashes): <c>**</c> spans directories,
/// <c>*</c> and <c>?</c> stay within one segment. A pattern without '/' matches the file name at any depth
/// (gitignore-style), so <c>*.min.js</c> and <c>**/*.min.js</c> behave the same. Case-insensitive, because
/// repositories are edited on case-insensitive file systems too.
/// </summary>
public static class GlobMatcher
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new();

    public static bool IsMatch(string path, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        path = path.Replace('\\', '/').TrimStart('/');
        var p = pattern.Trim().Replace('\\', '/');
        if (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        p = p.TrimStart('/');
        var regex = Cache.GetOrAdd(p, Compile);
        if (regex.IsMatch(path)) return true;
        if (!p.Contains('/'))
        {
            var file = path[(path.LastIndexOf('/') + 1)..];
            return regex.IsMatch(file);
        }
        return false;
    }

    public static bool IsMatchAny(string path, IEnumerable<string> patterns) => patterns.Any(p => IsMatch(path, p));

    /// <summary>Applies an indexing policy's include/exclude globs (empty include = everything).</summary>
    public static bool IsIncluded(string path, IndexingPolicy policy) =>
        (policy.IncludeGlobs.Count == 0 || IsMatchAny(path, policy.IncludeGlobs)) && !IsMatchAny(path, policy.ExcludeGlobs);

    private static Regex Compile(string pattern)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    var atStart = i == 0 || pattern[i - 1] == '/';
                    var followedBySlash = i + 2 < pattern.Length && pattern[i + 2] == '/';
                    var atEnd = i + 2 == pattern.Length;
                    if (atStart && followedBySlash) { sb.Append("(?:.*/)?"); i += 2; continue; }      // "**/" → zero or more directories
                    if (atEnd && i > 0 && pattern[i - 1] == '/') { sb.Length -= 1; sb.Append("(?:/.*)?"); i += 1; continue; } // "/**" → the dir and everything below
                    sb.Append(".*");
                    i++;
                    continue;
                }
                sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else if (c == '[')
            {
                var close = pattern.IndexOf(']', i + 1);
                if (close > i + 1)
                {
                    var cls = pattern[(i + 1)..close].Replace("\\", "\\\\");
                    if (cls.StartsWith('!')) cls = "^" + cls[1..];
                    sb.Append('[').Append(cls).Append(']');
                    i = close;
                }
                else sb.Append("\\[");
            }
            else if (c == '{')
            {
                var close = pattern.IndexOf('}', i + 1);
                if (close > i)
                {
                    var alts = pattern[(i + 1)..close].Split(',').Select(Regex.Escape);
                    sb.Append("(?:").Append(string.Join("|", alts)).Append(')');
                    i = close;
                }
                else sb.Append("\\{");
            }
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
