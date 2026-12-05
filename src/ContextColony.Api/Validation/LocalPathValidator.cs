namespace ContextColony.Api.Validation;

/// <summary>
/// Local repositories are read straight from disk, so the path is a security boundary: without checks a user could
/// register <c>/etc</c> or <c>/data</c> (our own secrets) as a "repository" and read it through search.
/// Only paths inside configured roots (default <c>/repos</c>, the read-only mount in docker-compose) are accepted,
/// and any <c>..</c> segment is rejected outright rather than normalized away.
/// </summary>
public static class LocalPathValidator
{
    public static IReadOnlyList<string> DefaultRoots { get; } = ["/repos"];

    public static bool TryValidate(string? path, IEnumerable<string> allowedRoots, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        if (string.IsNullOrWhiteSpace(path)) { error = "Path is required."; return false; }
        var p = path.Trim();
        if (p.Length > 1024) { error = "Path is too long."; return false; }
        if (p.IndexOfAny(['\0', '\n', '\r']) >= 0) { error = "Path contains invalid characters."; return false; }

        var segments = p.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".." || s == "."))
        { error = "Path must not contain '.' or '..' segments."; return false; }
        if (!p.StartsWith('/') && !p.StartsWith('\\') && !Path.IsPathFullyQualified(p))
        { error = "Path must be absolute (e.g. /repos/my-service)."; return false; }

        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)); }
        catch (Exception) { error = "Path is not valid."; return false; }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var roots = allowedRoots.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        foreach (var root in roots)
        {
            string rootFull;
            try { rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Trim())); }
            catch (Exception) { continue; }
            // Must be the root itself or strictly below it (separator boundary: /repos2 is NOT inside /repos).
            if (full.Equals(rootFull, comparison)
                || full.StartsWith(rootFull + Path.DirectorySeparatorChar, comparison)
                || full.StartsWith(rootFull + Path.AltDirectorySeparatorChar, comparison))
            {
                // Keep the user's (container) form with forward slashes; it is what the indexer resolves.
                normalized = "/" + string.Join('/', segments);
                if (Path.IsPathFullyQualified(p) && !p.StartsWith('/')) normalized = full; // Windows drive paths (dev)
                return true;
            }
        }
        error = $"Local repositories must be under an allowed root ({string.Join(", ", roots)}). Mount the directory into the container (e.g. under /repos) or configure Storage:AllowedLocalRoots.";
        return false;
    }

    public static IReadOnlyList<string> GetAllowedRoots(IConfiguration configuration)
    {
        var section = configuration.GetSection("Storage:AllowedLocalRoots");
        var list = section.Get<string[]>();
        if (list is { Length: > 0 }) return list;
        var csv = section.Value;
        if (!string.IsNullOrWhiteSpace(csv)) return csv.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return DefaultRoots;
    }
}
