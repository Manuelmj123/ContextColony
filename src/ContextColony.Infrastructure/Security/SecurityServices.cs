using System.Text.Json;
using ContextColony.Application.Abstractions;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;

namespace ContextColony.Infrastructure.Security;

public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("ContextColony.Secrets.v1");
    public string Protect(string plaintext) => _protector.Protect(plaintext);
    public string Unprotect(string ciphertext) => _protector.Unprotect(ciphertext);
}

public sealed class AuditLogger(ColonyDbContext db) : IAuditLogger
{
    public async Task LogAsync(ActorContext? actor, string action, string? targetType = null, string? targetId = null, object? details = null, CancellationToken ct = default)
    {
        db.AuditLogs.Add(new AuditLog
        {
            WorkspaceId = actor?.WorkspaceId == Guid.Empty ? null : actor?.WorkspaceId,
            ActorType = actor?.Type ?? ActorType.System,
            Actor = actor?.Name ?? "system",
            ActorId = actor?.UserId ?? actor?.AgentId,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Details = details is null ? null : JsonSerializer.Serialize(details, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        });
        await db.SaveChangesAsync(ct);
    }
}
