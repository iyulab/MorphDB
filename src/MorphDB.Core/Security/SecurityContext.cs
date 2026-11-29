using System.Security.Claims;

namespace MorphDB.Core.Security;

/// <summary>
/// Represents the security context for the current request.
/// </summary>
public sealed class SecurityContext
{
    /// <summary>
    /// Gets or sets the project ID.
    /// </summary>
    public Guid ProjectId { get; set; }

    /// <summary>
    /// Gets or sets the end-user ID, when the caller supplies one.
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>
    /// Gets or sets the end-user's email, when the caller supplies one.
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// Gets or sets the end-user's role, when the caller supplies one.
    /// </summary>
    public string? Role { get; set; }

    /// <summary>
    /// Gets or sets whether the context carries an identified end-user.
    /// </summary>
    public bool IsAuthenticated { get; set; }

    /// <summary>
    /// Gets or sets the kind of credential the caller was authenticated by. It says how the caller
    /// came in, not who it is: a secret and a token both leave <see cref="IsAuthenticated"/> set, and
    /// only this tells them apart. A table with no active row-level security policy is closed to a
    /// caller that came in with a token.
    /// </summary>
    public CallerCredential Credential { get; set; }

    /// <summary>
    /// Gets or sets who is acting for the end-user, when the caller's token says so: the subject of its
    /// <c>act</c> claim (RFC 8693 §4.1) — the party a token exchange issued the token to, acting on behalf
    /// of <see cref="UserId"/>. Of a nested chain, the outermost: the party acting now.
    /// </summary>
    public string? ActedBy { get; set; }

    /// <summary>
    /// Gets or sets the project the authenticating secret is confined to, or null when it is not
    /// confined. A route that takes its project from somewhere other than the request's project
    /// header compares against this.
    /// </summary>
    public Guid? ConfinedToProjectId { get; set; }

    /// <summary>
    /// Gets or sets whether RLS should be bypassed (trusted in-process callers).
    /// </summary>
    public bool BypassRls { get; set; }

    /// <summary>
    /// Gets or sets the claims principal, when the caller supplies one.
    /// </summary>
    public ClaimsPrincipal? Principal { get; set; }

    /// <summary>
    /// Gets or sets additional custom claims.
    /// </summary>
    public Dictionary<string, string> Claims { get; set; } = [];

    /// <summary>
    /// Creates an anonymous security context.
    /// </summary>
    public static SecurityContext Anonymous(Guid projectId) =>
        new()
        {
            ProjectId = projectId,
            IsAuthenticated = false,
            BypassRls = false
        };

    /// <summary>
    /// Creates a service security context (bypasses RLS) for trusted in-process callers.
    /// </summary>
    public static SecurityContext Service(Guid projectId) =>
        new()
        {
            ProjectId = projectId,
            IsAuthenticated = true,
            BypassRls = true,
            Role = "service"
        };

    /// <summary>
    /// Gets a claim value by name.
    /// </summary>
    public string? GetClaim(string claimType)
    {
        if (Claims.TryGetValue(claimType, out var value))
            return value;

        return Principal?.FindFirst(claimType)?.Value;
    }
}

/// <summary>
/// The kind of credential a caller was authenticated by.
/// </summary>
public enum CallerCredential
{
    /// <summary>
    /// No credential was checked: an in-process caller, or a request to a service that enforces none.
    /// </summary>
    None = 0,

    /// <summary>A connection secret — the master secret or an issued one.</summary>
    Secret = 1,

    /// <summary>A person's access token from an issuer the deployment trusts.</summary>
    Token = 2,
}

/// <summary>
/// Provides access to the current security context.
/// </summary>
public interface ISecurityContextAccessor
{
    /// <summary>
    /// Gets the current security context.
    /// </summary>
    SecurityContext Context { get; }

    /// <summary>
    /// Gets the current security context or null if not available.
    /// </summary>
    SecurityContext? ContextOrNull { get; }

    /// <summary>
    /// Sets the security context for the current request. <c>null</c> clears it: what runs next in
    /// this flow has no caller.
    /// </summary>
    void SetContext(SecurityContext? context);
}
