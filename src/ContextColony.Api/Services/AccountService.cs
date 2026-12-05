using ContextColony.Api.Contracts;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Services;

/// <summary>
/// Users and workspaces. Passwords are hashed with ASP.NET Core Identity's <see cref="PasswordHasher{TUser}"/>
/// (PBKDF2-HMAC-SHA512, 100k iterations, per-user salt, versioned format so it can be upgraded transparently).
/// </summary>
public sealed class AccountService(IColonyDbContext db, IPasswordHasher<User> hasher)
{
    public User NewUser(string email, string displayName, string password, bool isAdmin)
    {
        var user = new User { Email = email.Trim().ToLowerInvariant(), DisplayName = displayName.Trim(), IsAdmin = isAdmin };
        user.PasswordHash = hasher.HashPassword(user, password);
        return user;
    }

    /// <summary>Verifies a password; transparently re-hashes if the stored hash uses older parameters.</summary>
    public bool VerifyPassword(User user, string password)
    {
        if (string.IsNullOrEmpty(user.PasswordHash)) return false;
        var result = hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (result == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = hasher.HashPassword(user, password);
        return result != PasswordVerificationResult.Failed;
    }

    public async Task<Workspace> NewWorkspaceAsync(string name, string? description, Guid ownerUserId, CancellationToken ct)
    {
        var baseSlug = Slug.From(name);
        var slug = baseSlug;
        for (var i = 2; await db.Workspaces.AnyAsync(w => w.Slug == slug, ct); i++) slug = $"{baseSlug}-{i}";
        var ws = new Workspace { Name = name.Trim(), Slug = slug, Description = description?.Trim() };
        db.Workspaces.Add(ws);
        db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = ws.Id, UserId = ownerUserId, Role = WorkspaceRole.Admin });
        return ws;
    }

    public async Task<MeDto?> GetMeAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return null;
        var workspaces = await db.WorkspaceMembers.AsNoTracking().Where(m => m.UserId == userId)
            .OrderBy(m => m.Workspace!.Name)
            .Select(m => new MeWorkspaceDto(m.WorkspaceId, m.Workspace!.Name, m.Workspace.Slug, m.Role))
            .ToListAsync(ct);
        return new MeDto(new MeUserDto(user.Id, user.Email, user.DisplayName, user.IsAdmin), workspaces);
    }
}
