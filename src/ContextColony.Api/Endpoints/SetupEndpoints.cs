using ContextColony.Api.Auth;
using ContextColony.Api.Contracts;
using ContextColony.Api.Hosting;
using ContextColony.Api.Services;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using ContextColony.Domain.Enums;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Endpoints;

/// <summary>First-run setup and dashboard login (cookie auth).</summary>
public static class SetupEndpoints
{
    public static void MapSetupAndAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/setup/status", async (IColonyDbContext db, CancellationToken ct) =>
            new SetupStatusDto(!await db.Users.AnyAsync(ct), AppInfo.Version)).AllowAnonymous();

        // Only works while the database has no users: the first person to open the dashboard becomes admin.
        app.MapPost("/api/setup", async (SetupRequest req, HttpContext http, IColonyDbContext db, AccountService accounts, IAuditLogger audit, CancellationToken ct) =>
        {
            if (await db.Users.AnyAsync(ct))
                return Results.Problem(title: "Setup already completed", detail: "Sign in instead.", statusCode: StatusCodes.Status409Conflict);
            var v = new Validator();
            var email = v.Email("email", req.Email);
            var password = v.Password("password", req.Password);
            var displayName = v.Text("displayName", string.IsNullOrWhiteSpace(req.DisplayName) ? "Administrator" : req.DisplayName, 1, 100);
            var workspaceName = v.Text("workspaceName", string.IsNullOrWhiteSpace(req.WorkspaceName) ? "Default" : req.WorkspaceName, 1, 200);
            if (!v.IsValid) return v.ToProblem();

            var user = accounts.NewUser(email, displayName, password, isAdmin: true);
            user.LastLoginAt = DateTimeOffset.UtcNow;
            db.Users.Add(user);
            var ws = await accounts.NewWorkspaceAsync(workspaceName, null, user.Id, ct);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(new ActorContext(ActorType.User, user.Email, ws.Id, UserId: user.Id, Role: WorkspaceRole.Admin), "setup.complete", "workspace", ws.Id.ToString(), new { ws.Name }, ct);
            await http.SignInUserAsync(user);
            return Results.Ok(await accounts.GetMeAsync(user.Id, ct));
        }).AllowAnonymous().RequireRateLimiting(RateLimitPolicies.Login);

        var auth = app.MapGroup("/api/auth");

        auth.MapPost("/login", async (LoginRequest req, HttpContext http, IColonyDbContext db, AccountService accounts, IAuditLogger audit, CancellationToken ct) =>
        {
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var user = email.Length == 0 ? null : await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
            // Same response for unknown email and wrong password (no account enumeration).
            if (user is null || !accounts.VerifyPassword(user, req.Password ?? ""))
                return Results.Problem(title: "Invalid email or password", statusCode: StatusCodes.Status401Unauthorized);
            user.LastLoginAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(new ActorContext(ActorType.User, user.Email, Guid.Empty, UserId: user.Id), "auth.login", "user", user.Id.ToString(), null, ct);
            await http.SignInUserAsync(user);
            return Results.Ok(await accounts.GetMeAsync(user.Id, ct));
        }).AllowAnonymous().RequireRateLimiting(RateLimitPolicies.Login);

        auth.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(AuthConstants.CookieScheme);
            return Results.NoContent();
        }).AllowAnonymous();

        auth.MapGet("/me", async (HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            if (!http.User.IsUser() || http.User.PrincipalId() is not { } id)
                return Results.Problem(title: "Authentication required", statusCode: StatusCodes.Status401Unauthorized);
            var me = await accounts.GetMeAsync(id, ct);
            if (me is null)
            {
                await http.SignOutAsync(AuthConstants.CookieScheme); // user was deleted
                return Results.Problem(title: "Authentication required", statusCode: StatusCodes.Status401Unauthorized);
            }
            return Results.Ok(me);
        }).AllowAnonymous();
    }
}
