using System.Security.Claims;
using ContextColony.Domain.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace ContextColony.Api.Auth;

public static class AuthSetup
{
    public static IServiceCollection AddColonyAuth(this IServiceCollection services)
    {
        services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();

        services.AddAuthentication(AuthConstants.SmartScheme)
            // Routes the request to the right handler: bearer keys (and anything under /mcp) → agent keys, otherwise → cookie.
            .AddPolicyScheme(AuthConstants.SmartScheme, "Cookie or agent key", o =>
            {
                o.ForwardDefaultSelector = ctx =>
                {
                    var header = ctx.Request.Headers.Authorization.ToString();
                    if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthConstants.AgentKeyScheme;
                    return ctx.Request.Path.StartsWithSegments("/mcp") ? AuthConstants.AgentKeyScheme : AuthConstants.CookieScheme;
                };
            })
            .AddCookie(AuthConstants.CookieScheme, o =>
            {
                o.Cookie.Name = "colony.auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // Secure when served over HTTPS (incl. behind a TLS proxy via forwarded headers)
                o.ExpireTimeSpan = TimeSpan.FromDays(14);
                o.SlidingExpiration = true;
                // An SPA + JSON API must never receive 302 redirects to a login page.
                o.Events.OnRedirectToLogin = ctx => WriteStatusAsync(ctx.Response, StatusCodes.Status401Unauthorized, "Authentication required");
                o.Events.OnRedirectToAccessDenied = ctx => WriteStatusAsync(ctx.Response, StatusCodes.Status403Forbidden, "Forbidden");
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthConstants.AgentKeyScheme, _ => { });

        services.AddAuthorizationBuilder()
            .AddPolicy(AuthConstants.UserPolicy, p => p.RequireAuthenticatedUser().RequireClaim(AuthConstants.KindClaim, AuthConstants.KindUser))
            .AddPolicy(AuthConstants.AgentPolicy, p => p
                .AddAuthenticationSchemes(AuthConstants.AgentKeyScheme)
                .RequireAuthenticatedUser().RequireClaim(AuthConstants.KindClaim, AuthConstants.KindAgent));
        return services;
    }

    private static Task WriteStatusAsync(HttpResponse response, int status, string title)
    {
        response.StatusCode = status;
        response.ContentType = "application/problem+json";
        return response.WriteAsJsonAsync(new { title, status }, options: null, contentType: "application/problem+json");
    }

    /// <summary>Issues the dashboard cookie for a user.</summary>
    public static Task SignInUserAsync(this HttpContext http, User user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.DisplayName),
            new(AuthConstants.KindClaim, AuthConstants.KindUser),
            new(AuthConstants.AdminClaim, user.IsAdmin ? "true" : "false"),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, AuthConstants.CookieScheme));
        return http.SignInAsync(AuthConstants.CookieScheme, principal, new AuthenticationProperties { IsPersistent = true });
    }
}
