using System.Security.Cryptography;
using System.Text;
using ContextColony.Application.Abstractions;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;

namespace ContextColony.Mcp.Security;

/// <summary>
/// Agent API keys: <c>cc_</c> + 40 random URL-safe characters (~238 bits of entropy).
/// Only a SHA-256 hash is stored — like a password, the plaintext is shown once at creation.
/// A fast hash (rather than PBKDF2/bcrypt) is fine here because the key is high-entropy random data,
/// not a human-chosen password, and it lets us look the agent up by an indexed hash on every request.
/// The recognizable <c>cc_</c> prefix lets secret scanners (and our own auth handler) spot the key type.
/// </summary>
public static class ApiKeys
{
    public const string Prefix = "cc_";
    public const int RandomLength = 40;
    public const int TotalLength = 43; // "cc_" + 40
    public const int DisplayPrefixLength = 10;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    public static string Generate() => Prefix + RandomNumberGenerator.GetString(Alphabet, RandomLength);

    /// <summary>Lower-case hex SHA-256 of the UTF-8 key.</summary>
    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>First 10 characters (e.g. <c>cc_AbC12xY</c>) — enough for humans to tell keys apart, useless to attackers.</summary>
    public static string DisplayPrefix(string key) => key.Length <= DisplayPrefixLength ? key : key[..DisplayPrefixLength];

    public static bool IsWellFormed(string? key)
    {
        if (key is null || key.Length != TotalLength || !key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        foreach (var c in key.AsSpan(Prefix.Length))
            if (Alphabet.IndexOf(c) < 0) return false;
        return true;
    }
}

public static class AgentActors
{
    /// <summary>
    /// Builds the actor for an agent identity. Agents are never workspace members: their power is defined only by
    /// scopes (Read / Contribute / Review) and an optional repository allow-list (empty = all repositories).
    /// </summary>
    public static ActorContext From(Agent agent) => new(
        ActorType.Agent, agent.Name, agent.WorkspaceId, AgentId: agent.Id, Scopes: agent.Scopes, Role: WorkspaceRole.Viewer,
        AllowedRepositoryIds: agent.RepositoryAllowList.Count == 0 ? null : agent.RepositoryAllowList.ToArray());
}
