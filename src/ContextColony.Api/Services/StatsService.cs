using ContextColony.Api.Contracts;
using ContextColony.Application.Abstractions;
using ContextColony.Application.AI;
using ContextColony.Application.Contracts;
using ContextColony.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ContextColony.Api.Services;

/// <summary>
/// Dashboard overview numbers, computed from real data on each request (cheap COUNTs over indexed columns,
/// plus 30-day series grouped with <c>date_trunc</c> in SQL). Days without activity are filled with zeros.
/// </summary>
public sealed class StatsService(IColonyDbContext db, NpgsqlDataSource dataSource, IServiceProvider services, ILogger<StatsService> logger)
{
    private const int SeriesDays = 30;

    public async Task<OverviewStatsDto> GetAsync(ActorContext actor, CancellationToken ct)
    {
        var ws = actor.WorkspaceId;
        var now = DateTimeOffset.UtcNow;
        var since24h = now.AddHours(-24);
        var since7d = now.AddDays(-7);

        var repos = await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == ws).OrderBy(r => r.Name).ToListAsync(ct);
        repos = repos.Where(r => actor.CanAccessRepository(r.Id)).ToList();

        var agents = await db.Agents.CountAsync(a => a.WorkspaceId == ws && !a.Revoked, ct);
        var activeAgents = await db.ToolInvocations.Where(t => t.WorkspaceId == ws && t.AgentId != null && t.CreatedAt >= since24h)
            .Select(t => t.AgentId).Distinct().CountAsync(ct);
        var files = await db.SourceFiles.CountAsync(f => f.WorkspaceId == ws, ct);
        var symbols = await db.CodeSymbols.CountAsync(s => s.WorkspaceId == ws, ct);

        var byStatusRaw = await db.KnowledgeEntries.Where(k => k.WorkspaceId == ws)
            .GroupBy(k => k.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        var byStatus = Enum.GetValues<KnowledgeStatus>().ToDictionary(s => s.ToString(), s => byStatusRaw.FirstOrDefault(x => x.Status == s)?.Count ?? 0);
        var activeKnowledge = byStatus[nameof(KnowledgeStatus.Active)] + byStatus[nameof(KnowledgeStatus.NeedsReview)];
        var pendingReview = byStatus[nameof(KnowledgeStatus.Proposed)] + byStatus[nameof(KnowledgeStatus.NeedsReview)];

        var graphNodes = await db.GraphNodes.CountAsync(n => n.WorkspaceId == ws, ct);
        var graphEdges = await db.GraphEdges.CountAsync(e => e.WorkspaceId == ws, ct);
        var crossRepo = await ScalarAsync("""
            SELECT count(*) FROM graph_edges e
            JOIN graph_nodes s ON s.id = e.source_node_id
            JOIN graph_nodes t ON t.id = e.target_node_id
            WHERE e.workspace_id = @ws AND s.repository_id IS NOT NULL AND t.repository_id IS NOT NULL AND s.repository_id <> t.repository_id
            """, ws, ct);

        var openConflicts = await db.KnowledgeConflicts.CountAsync(c => c.WorkspaceId == ws && c.Status == ConflictStatus.Open, ct);
        var retrievals24h = await db.ToolInvocations.CountAsync(t => t.WorkspaceId == ws && t.CreatedAt >= since24h, ct);
        var retrievals7d = await db.ToolInvocations.CountAsync(t => t.WorkspaceId == ws && t.CreatedAt >= since7d, ct);
        var tokens7d = await db.ToolInvocations.Where(t => t.WorkspaceId == ws && t.CreatedAt >= since7d).SumAsync(t => (long)t.EstimatedTokens, ct);

        var (aiCost, aiBudget) = await GetAiCostAsync(ws, ct);

        var health = repos.Select(r => new IndexingHealthDto(r.Id, r.Name, r.Status, r.LastIndexedAt,
            r.LastIndexedAt is null ? null : Math.Round((now - r.LastIndexedAt.Value).TotalHours, 1), r.LastError)).ToList();

        var growth = await SeriesAsync("""
            WITH days AS (
              SELECT generate_series(date_trunc('day', now() AT TIME ZONE 'UTC') - interval '29 days', date_trunc('day', now() AT TIME ZONE 'UTC'), interval '1 day') AS d)
            SELECT d::date, (SELECT count(*) FROM knowledge_entries k
                             WHERE k.workspace_id = @ws AND k.status IN (1, 2) AND (k.created_at AT TIME ZONE 'UTC') < d + interval '1 day')
            FROM days
            """, ws, ct);
        var contributions = await SeriesAsync("""
            SELECT date_trunc('day', created_at AT TIME ZONE 'UTC')::date, count(*) FROM knowledge_entries
            WHERE workspace_id = @ws AND origin IN (2, 3) AND created_at >= now() - interval '30 days' GROUP BY 1
            """, ws, ct);
        var retrievals = await SeriesAsync("""
            SELECT date_trunc('day', created_at AT TIME ZONE 'UTC')::date, count(*) FROM tool_invocations
            WHERE workspace_id = @ws AND created_at >= now() - interval '30 days' GROUP BY 1
            """, ws, ct);

        var recentJobs = await db.Jobs.Where(j => j.WorkspaceId == ws).OrderByDescending(j => j.CreatedAt).Take(10).ToDtosAsync(db, ct);

        return new OverviewStatsDto(
            repos.Count, repos.Count(r => r.Status == RepositoryStatus.Ready), agents, activeAgents, files, symbols, activeKnowledge,
            byStatus, crossRepo, graphNodes, graphEdges, openConflicts, pendingReview, retrievals24h, retrievals7d, tokens7d,
            aiCost, aiBudget, health, growth, contributions, retrievals, recentJobs);
    }

    private async Task<(decimal Cost, decimal Budget)> GetAiCostAsync(Guid ws, CancellationToken ct)
    {
        try
        {
            var usage = services.GetService<IAiUsageService>();
            if (usage is not null)
            {
                var summary = await usage.GetSummaryAsync(ws, 30, ct);
                return (summary.MonthToDateCostUsd, summary.MonthlyBudgetUsd);
            }
            var settings = services.GetService<IAiSettingsStore>();
            return (0m, settings is null ? new AiSettings().MonthlyBudgetUsd : (await settings.GetAsync(ct)).MonthlyBudgetUsd);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "AI usage summary unavailable");
            return (0m, new AiSettings().MonthlyBudgetUsd);
        }
    }

    private async Task<int> ScalarAsync(string sql, Guid ws, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("ws", ws);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    /// <summary>Runs a (day, value) query and returns exactly 30 points ending today (UTC), zero-filled.</summary>
    private async Task<IReadOnlyList<TimeSeriesPointDto>> SeriesAsync(string sql, Guid ws, CancellationToken ct)
    {
        var values = new Dictionary<DateOnly, double>();
        await using (var cmd = dataSource.CreateCommand(sql))
        {
            cmd.Parameters.AddWithValue("ws", ws);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                values[DateOnly.FromDateTime(reader.GetDateTime(0))] = Convert.ToDouble(reader.GetValue(1));
        }
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return Enumerable.Range(0, SeriesDays).Select(i => today.AddDays(i - SeriesDays + 1))
            .Select(d => new TimeSeriesPointDto(d, values.GetValueOrDefault(d))).ToList();
    }
}
