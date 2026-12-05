using ContextColony.Application.Contracts;
using Npgsql;
using NpgsqlTypes;
using Pgvector;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>Small helpers for raw SQL (typed null-able array parameters, scored-id queries).</summary>
internal static class Sql
{
    public static NpgsqlParameter Uuids(string name, IEnumerable<Guid>? values) =>
        new(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = values is null ? DBNull.Value : values.ToArray() };

    public static NpgsqlParameter Ints(string name, IEnumerable<int>? values) =>
        new(name, NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = values is null ? DBNull.Value : values.ToArray() };

    public static NpgsqlParameter Texts(string name, IEnumerable<string>? values) =>
        new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values is null ? DBNull.Value : values.ToArray() };

    public static NpgsqlParameter Uuid(string name, Guid? value) =>
        new(name, NpgsqlDbType.Uuid) { Value = value is { } v ? v : DBNull.Value };

    public static NpgsqlParameter Vec(string name, float[] v) => new(name, new Vector(v));

    /// <summary>Runs a query whose first two columns are (uuid id, float8 score).</summary>
    public static async Task<List<(Guid Id, double Score)>> ScoredAsync(NpgsqlDataSource ds, string sql, IEnumerable<NpgsqlParameter> parameters, CancellationToken ct)
    {
        await using var cmd = ds.CreateCommand(sql);
        foreach (var p in parameters) cmd.Parameters.Add(p);
        var list = new List<(Guid, double)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add((r.GetGuid(0), r.IsDBNull(1) ? 0 : Convert.ToDouble(r.GetValue(1))));
        return list;
    }

    /// <summary>
    /// Effective repository filter = intersection of the actor's allow-list and the requested repositories.
    /// null = no restriction; an empty array = nothing (workspace-level knowledge remains visible).
    /// </summary>
    public static Guid[]? EffectiveRepositories(SearchScope scope)
    {
        var allowed = scope.AllowedRepositoryIds is { Count: > 0 } a ? a : null;
        var requested = scope.RepositoryIds is { Count: > 0 } r ? r : null;
        if (allowed is null) return requested?.Distinct().ToArray();
        if (requested is null) return allowed.Distinct().ToArray();
        return requested.Intersect(allowed).ToArray();
    }
}
