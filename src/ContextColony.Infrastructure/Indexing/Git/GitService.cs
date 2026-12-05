using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ContextColony.Infrastructure.Indexing.Git;

/// <summary>Where clones live and which local roots may be indexed.</summary>
public sealed class GitStorageOptions
{
    public string RepositoriesPath { get; init; } = "";
    /// <summary>Optional allow-list for Local repositories (<c>Storage:LocalRoots</c>, ';'-separated). Empty = any path.</summary>
    public IReadOnlyList<string> LocalRoots { get; init; } = [];
    public TimeSpan CloneTimeout { get; init; } = TimeSpan.FromMinutes(20);
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromMinutes(3);

    public static GitStorageOptions From(IConfiguration configuration)
    {
        var path = configuration["Storage:RepositoriesPath"];
        if (string.IsNullOrWhiteSpace(path))
            path = OperatingSystem.IsWindows() ? Path.Combine(Path.GetTempPath(), "contextcolony", "repos") : "/data/repos";
        // Single source of truth shared with the API's LocalPathValidator: Storage:AllowedLocalRoots (array).
        // Storage:LocalRoots (';'-separated) is accepted as a legacy/env-friendly alternative.
        var roots = configuration.GetSection("Storage:AllowedLocalRoots").GetChildren()
            .Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim())
            .Concat((configuration["Storage:LocalRoots"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct().ToArray();
        return new GitStorageOptions
        {
            RepositoriesPath = path,
            LocalRoots = roots,
            CloneTimeout = TimeSpan.FromMinutes(configuration.GetValue("Storage:CloneTimeoutMinutes", 20)),
            CommandTimeout = TimeSpan.FromMinutes(configuration.GetValue("Storage:GitTimeoutMinutes", 3)),
        };
    }
}

/// <summary>Thrown when the previously indexed commit is not in the local history (force-push, shallow clone) — callers fall back to a full index.</summary>
public sealed class GitHistoryUnavailableException(string message) : Exception(message);

public sealed class GitCommandException(string message) : Exception(message);

/// <summary>
/// Git access through the <c>git</c> CLI. Design decisions:
/// <list type="bullet">
/// <item>CLI instead of LibGit2Sharp: partial clones (<c>--filter=blob:none</c>), modern auth and native performance, no native binaries to ship.</item>
/// <item>Arguments go through <see cref="ProcessStartInfo.ArgumentList"/> (never a shell string) and remote URLs follow <c>--</c>, so a malicious
///       "URL" like <c>--upload-pack=...</c> cannot become an option.</item>
/// <item>Tokens are injected per command as an <c>http.extraHeader</c> via <c>GIT_CONFIG_COUNT/KEY/VALUE</c> environment variables — never in the URL,
///       never in <c>.git/config</c>, and not visible in the process argument list. Error messages are redacted.</item>
/// <item>Repository code is never executed: hooks are pointed at an empty path, <c>protocol.file</c>/<c>ext</c> are disabled for remotes,
///       <c>GIT_TERMINAL_PROMPT=0</c> prevents hanging on credential prompts, and LFS smudge filters are skipped.</item>
/// <item>Local folders that are not git repositories (e.g. the bundled examples) get a deterministic pseudo-commit
///       <c>local-&lt;sha256(path|size|mtime …)&gt;</c>; change detection then compares stored content hashes.</item>
/// </list>
/// </summary>
public sealed partial class GitService(
    ColonyDbContext db,
    ISecretProtector protector,
    GitStorageOptions options,
    ILogger<GitService> logger) : IGitService
{
    private const string LocalShaPrefix = "local-";
    private static readonly string NullHooksPath = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    /// <summary>Directories never walked for non-git local folders (they are excluded by default policy anyway and can be huge).</summary>
    private static readonly HashSet<string> PrunedDirectories = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", ".venv", "venv", "__pycache__", ".idea", ".vs", ".gradle", ".terraform", ".next", ".nuxt", "bin", "obj" };

    public static bool IsLocalSha(string? sha) => sha?.StartsWith(LocalShaPrefix, StringComparison.Ordinal) == true;

    public async Task<CheckoutInfo> SyncAsync(Repository repository, CancellationToken ct)
    {
        if (repository.Provider == RepositoryProvider.Local) return await SyncLocalAsync(repository, ct);
        return await SyncRemoteAsync(repository, ct);
    }

    // ------------------------------------------------------------------ local

    private async Task<CheckoutInfo> SyncLocalAsync(Repository repository, CancellationToken ct)
    {
        var path = Path.GetFullPath(repository.Source);
        if (!Directory.Exists(path)) throw new GitCommandException($"Local repository path '{repository.Source}' does not exist or is not mounted.");
        if (options.LocalRoots.Count > 0 && !options.LocalRoots.Any(r => IsUnder(path, Path.GetFullPath(r))))
            throw new GitCommandException($"Local path '{repository.Source}' is outside the allowed roots (Storage:LocalRoots).");

        if (IsGitWorkTreeRoot(path))
        {
            try
            {
                var head = (await RunGitAsync(path, ["rev-parse", "HEAD"], null, false, options.CommandTimeout, ct)).Trim();
                var branch = (await RunGitAsync(path, ["rev-parse", "--abbrev-ref", "HEAD"], null, false, options.CommandTimeout, ct)).Trim();
                return new CheckoutInfo(path, head, branch);
            }
            catch (GitCommandException ex)
            {
                // e.g. a freshly `git init`-ed folder without commits: index it as a plain folder
                logger.LogInformation("Local path {Path} is a git work tree without usable HEAD ({Error}); indexing as plain folder.", path, ex.Message);
            }
        }
        var files = WalkDirectory(path);
        return new CheckoutInfo(path, PseudoSha(path, files), "local");
    }

    private static bool IsGitWorkTreeRoot(string path) => Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"));

    private static bool IsUnder(string path, string root)
    {
        var p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return p.StartsWith(r, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>Deterministic fingerprint of a plain folder: sorted (path, size, mtime) triples.</summary>
    private static string PseudoSha(string root, IReadOnlyList<string> files)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var rel in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var fi = new FileInfo(Path.Combine(root, rel));
            if (!fi.Exists) continue;
            sha.AppendData(Encoding.UTF8.GetBytes($"{rel}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}\n"));
        }
        return LocalShaPrefix + Convert.ToHexStringLower(sha.GetHashAndReset())[..40];
    }

    /// <summary>Walks a non-git folder; symlinks/reparse points are skipped so indexing can never escape the root.</summary>
    private static List<string> WalkDirectory(string root)
    {
        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }
            foreach (var e in entries)
            {
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (e is DirectoryInfo d)
                {
                    if (!PrunedDirectories.Contains(d.Name)) stack.Push(d.FullName);
                }
                else
                {
                    result.Add(Path.GetRelativePath(root, e.FullName).Replace('\\', '/'));
                }
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ remote

    private async Task<CheckoutInfo> SyncRemoteAsync(Repository repository, CancellationToken ct)
    {
        var url = repository.Source.Trim();
        ValidateRemoteUrl(url);
        var token = await ResolveTokenAsync(repository, ct);
        var auth = AuthHeader(repository.Provider, url, token);
        var dir = Path.Combine(options.RepositoriesPath, repository.Id.ToString("N"));
        Directory.CreateDirectory(options.RepositoriesPath);
        var branch = string.IsNullOrWhiteSpace(repository.Branch) ? null : repository.Branch.Trim();
        if (branch != null && (branch.StartsWith('-') || branch.Contains("..") || branch.Any(char.IsWhiteSpace))) throw new GitCommandException($"Invalid branch name '{branch}'.");

        var redact = new[] { token, url };
        if (!IsGitWorkTreeRoot(dir))
        {
            if (Directory.Exists(dir)) TryDeleteDirectory(dir); // half-finished clone from a crash
            var args = new List<string> { "clone", "--filter=blob:none", "--no-tags", "--single-branch" };
            if (branch != null) { args.Add("--branch"); args.Add(branch); }
            args.AddRange(["--", url, dir]);
            try
            {
                await RunGitAsync(options.RepositoriesPath, args, auth, true, options.CloneTimeout, ct, redact);
            }
            catch
            {
                TryDeleteDirectory(dir);
                throw;
            }
        }
        else
        {
            // keep origin in sync with the configured URL (never containing credentials)
            await RunGitAsync(dir, ["remote", "set-url", "--", "origin", url], null, true, options.CommandTimeout, ct, redact);
            var refspec = branch is null ? "HEAD" : $"+refs/heads/{branch}:refs/remotes/origin/{branch}";
            await RunGitAsync(dir, ["fetch", "--prune", "--no-tags", "--filter=blob:none", "origin", refspec], auth, true, options.CloneTimeout, ct, redact);
            var target = branch is null ? "FETCH_HEAD" : $"origin/{branch}";
            await RunGitAsync(dir, ["reset", "--hard", "--quiet", target], auth, true, options.CloneTimeout, ct, redact);
            await RunGitAsync(dir, ["clean", "-fdxq"], null, true, options.CommandTimeout, ct, redact);
        }
        var head = (await RunGitAsync(dir, ["rev-parse", "HEAD"], null, true, options.CommandTimeout, ct)).Trim();
        var actualBranch = branch ?? (await RunGitAsync(dir, ["rev-parse", "--abbrev-ref", "HEAD"], null, true, options.CommandTimeout, ct)).Trim();
        return new CheckoutInfo(dir, head, actualBranch);
    }

    private static void ValidateRemoteUrl(string url)
    {
        if (url.StartsWith('-')) throw new GitCommandException("Invalid repository URL.");
        var ok = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                 || url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) || ScpLikeRegex().IsMatch(url);
        if (!ok) throw new GitCommandException("Unsupported repository URL. Use https://, ssh:// or git@host:path (use provider Local for folders).");
        if (PasswordInUrlRegex().IsMatch(url)) throw new GitCommandException("Repository URLs must not embed credentials; store a token credential instead.");
    }

    private async Task<string?> ResolveTokenAsync(Repository repository, CancellationToken ct)
    {
        if (repository.CredentialId is null) return null;
        var credential = await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == repository.CredentialId, ct);
        if (credential is null) throw new GitCommandException("The repository's credential no longer exists.");
        if (credential.WorkspaceId != null && credential.WorkspaceId != repository.WorkspaceId) throw new GitCommandException("The repository's credential belongs to another workspace.");
        try { return protector.Unprotect(credential.EncryptedValue); }
        catch (Exception) { throw new GitCommandException("The repository's credential could not be decrypted (data-protection keys changed?)."); }
    }

    /// <summary>HTTP basic auth header per provider: GitHub <c>x-access-token:TOKEN</c>, Azure DevOps <c>:PAT</c>, generic <c>oauth2:TOKEN</c>.</summary>
    public static string? AuthHeader(RepositoryProvider provider, string url, string? token)
    {
        if (string.IsNullOrEmpty(token) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        var user = provider switch
        {
            RepositoryProvider.GitHub => "x-access-token",
            RepositoryProvider.AzureDevOps => "",
            _ => "oauth2",
        };
        return "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{token}"));
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); // git object files are read-only on Windows
            Directory.Delete(dir, true);
        }
        catch (Exception)
        {
            // best effort
        }
    }

    // ------------------------------------------------------------------ queries

    public async Task<IReadOnlyList<FileChange>> GetChangesAsync(string localPath, string fromSha, string toSha, CancellationToken ct)
    {
        if (IsLocalSha(fromSha) || IsLocalSha(toSha) || !IsGitWorkTreeRoot(localPath))
            throw new GitHistoryUnavailableException("Not a git repository: changes are computed from content hashes.");
        if (!ShaRegex().IsMatch(fromSha) || !ShaRegex().IsMatch(toSha)) throw new GitHistoryUnavailableException("Invalid commit id.");
        try
        {
            await RunGitAsync(localPath, ["cat-file", "-e", fromSha + "^{commit}"], null, false, options.CommandTimeout, ct);
        }
        catch (GitCommandException)
        {
            throw new GitHistoryUnavailableException($"Commit {fromSha[..Math.Min(12, fromSha.Length)]} is not in the local history.");
        }
        var output = await RunGitAsync(localPath, ["-c", "core.quotePath=false", "diff", "--name-status", "-z", "--no-ext-diff", "--no-renames", fromSha, toSha, "--"], null, false, options.CommandTimeout, ct);
        var parts = output.Split('\0');
        var changes = new List<FileChange>();
        for (var i = 0; i < parts.Length; i++)
        {
            var status = parts[i];
            if (status.Length == 0) continue;
            switch (status[0])
            {
                case 'R' or 'C' when i + 2 < parts.Length:
                    changes.Add(status[0] == 'R' ? new FileChange(FileChangeType.Renamed, parts[i + 2], parts[i + 1]) : new FileChange(FileChangeType.Added, parts[i + 2]));
                    i += 2;
                    break;
                case 'A' when i + 1 < parts.Length: changes.Add(new FileChange(FileChangeType.Added, parts[++i])); break;
                case 'D' when i + 1 < parts.Length: changes.Add(new FileChange(FileChangeType.Deleted, parts[++i])); break;
                case 'M' or 'T' when i + 1 < parts.Length: changes.Add(new FileChange(FileChangeType.Modified, parts[++i])); break;
                default: if (i + 1 < parts.Length) i++; break;
            }
        }
        return changes;
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(string localPath, CancellationToken ct)
    {
        if (!IsGitWorkTreeRoot(localPath)) return WalkDirectory(localPath);
        try
        {
            var output = await RunGitAsync(localPath, ["-c", "core.quotePath=false", "ls-files", "-z", "--cached"], null, false, options.CommandTimeout, ct);
            return output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (GitCommandException ex)
        {
            logger.LogWarning("git ls-files failed in {Path} ({Error}); walking the directory instead.", localPath, ex.Message);
            return WalkDirectory(localPath);
        }
    }

    public async Task<IReadOnlyList<CommitInfo>> GetCommitsAsync(string localPath, string? sinceSha, string toSha, int max, CancellationToken ct)
    {
        if (IsLocalSha(toSha) || !IsGitWorkTreeRoot(localPath) || !ShaRegex().IsMatch(toSha)) return [];
        var range = toSha;
        if (sinceSha != null && !IsLocalSha(sinceSha) && ShaRegex().IsMatch(sinceSha))
        {
            try
            {
                await RunGitAsync(localPath, ["cat-file", "-e", sinceSha + "^{commit}"], null, false, options.CommandTimeout, ct);
                range = $"{sinceSha}..{toSha}";
            }
            catch (GitCommandException) { /* history rewritten — take the latest `max` commits */ }
        }
        var output = await RunGitAsync(localPath,
            ["-c", "core.quotePath=false", "log", "--no-color", "--no-renames", "--name-only", $"-n{Math.Clamp(max, 1, 5000)}", "--format=%x1e%H%x1f%an%x1f%aI%x1f%P%x1f%s%x1f%b%x1f", range, "--"],
            null, false, options.CommandTimeout, ct);
        var commits = new List<CommitInfo>();
        foreach (var record in output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = record.Split('\x1f');
            if (f.Length < 7) continue;
            var files = f[6].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            DateTimeOffset.TryParse(f[2], out var date);
            commits.Add(new CommitInfo(f[0].Trim(), f[1], date, f[4], f[5].Trim(), f[3].Trim().Contains(' '), files));
        }
        return commits;
    }

    // ------------------------------------------------------------------ process

    /// <summary>
    /// Runs git with hardened configuration. <paramref name="authHeader"/> is passed via GIT_CONFIG_* environment
    /// variables (git ≥ 2.31), so it never appears in argv, logs or on disk.
    /// </summary>
    private async Task<string> RunGitAsync(string workingDirectory, IReadOnlyList<string> args, string? authHeader, bool remote, TimeSpan timeout, CancellationToken ct, IReadOnlyList<string?>? redact = null)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // hardening applied to every invocation
        foreach (var c in new[]
                 {
                     $"core.hooksPath={NullHooksPath}", "safe.directory=*", "core.fsmonitor=false", "credential.helper=",
                     "protocol.ext.allow=never", "core.longpaths=true", "advice.detachedHead=false", "gc.auto=0", "core.symlinks=false",
                 })
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(c);
        }
        if (remote)
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("protocol.file.allow=never");
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (!OperatingSystem.IsWindows())
        {
            psi.Environment["GIT_ASKPASS"] = "/bin/true";
            psi.Environment["SSH_ASKPASS"] = "/bin/true";
        }
        psi.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes -o StrictHostKeyChecking=accept-new";
        psi.Environment["LC_ALL"] = "C";
        if (authHeader != null)
        {
            psi.Environment["GIT_CONFIG_COUNT"] = "1";
            psi.Environment["GIT_CONFIG_KEY_0"] = "http.extraHeader";
            psi.Environment["GIT_CONFIG_VALUE_0"] = authHeader;
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) throw new GitCommandException("Failed to start git.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new GitCommandException($"git is not installed or not on PATH: {ex.Message}");
        }
        process.StandardInput.Close();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                var verb = args.FirstOrDefault(a => !a.StartsWith('-') && !a.Contains('=')) ?? "git";
                throw new GitCommandException($"git {verb} failed (exit {process.ExitCode}): {Redact(stderr.Trim(), redact, authHeader)}");
            }
            return stdout;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new GitCommandException($"git {args.FirstOrDefault()} timed out after {timeout.TotalSeconds:0}s.");
        }
    }

    /// <summary>Strips tokens, auth headers and URL user-info from git output before it can reach logs, job errors or the UI.</summary>
    public static string Redact(string message, IReadOnlyList<string?>? secrets, string? authHeader)
    {
        var m = message;
        if (secrets != null)
            foreach (var s in secrets)
                if (!string.IsNullOrEmpty(s) && s.Length >= 4 && !s.StartsWith("http", StringComparison.OrdinalIgnoreCase)) m = m.Replace(s, "***", StringComparison.Ordinal);
        if (authHeader != null)
        {
            m = m.Replace(authHeader, "Authorization: ***", StringComparison.Ordinal);
            var b64 = authHeader[(authHeader.LastIndexOf(' ') + 1)..];
            m = m.Replace(b64, "***", StringComparison.Ordinal);
        }
        m = UserInfoRegex().Replace(m, "://***@");
        return m.Length > 2000 ? m[..2000] : m;
    }

    [GeneratedRegex(@"^[\w.\-]+@[\w.\-]+:[\w./\-~]+$")]
    private static partial Regex ScpLikeRegex();
    [GeneratedRegex(@"://[^/@\s]+@")]
    private static partial Regex UserInfoRegex();
    [GeneratedRegex(@"://[^/@\s:]+:[^/@\s]+@")]
    private static partial Regex PasswordInUrlRegex();
    [GeneratedRegex(@"^[0-9a-fA-F]{7,64}$")]
    private static partial Regex ShaRegex();
}
