using Microsoft.AspNetCore.Mvc.Filters;
using MorphDB.Service.Security;

namespace MorphDB.Service.Filters;

/// <summary>
/// Holds every action of a controller that changes something to a secret: a caller authenticated by a
/// token is refused with <c>403</c>, and reads (<c>GET</c>, <c>HEAD</c>) pass.
/// <para>
/// A token is a person, and what it may do is rows: what a policy admits. The structure the rows live in —
/// tables, columns, indexes, relations, views and the policies themselves — is managed by whoever holds a
/// secret. Were a token able to write a policy, a person could rewrite or delete the one that decides which
/// rows that person reads.
/// </para>
/// <para>
/// Set on the controller rather than on each action, so an action added later is held by default, and
/// decided by the request's method rather than by a list of actions, so a new action that changes
/// something cannot be left off one. It runs ahead of model validation: a token learns that the route is
/// not its to use, not what was wrong with the body it sent.
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ManagedBySecretAttribute : ActionFilterAttribute
{
    private readonly string _refusal;

    /// <param name="refusal">What the refusal says.</param>
    public ManagedBySecretAttribute(string refusal)
    {
        _refusal = refusal;

        // Ahead of the filter that answers an invalid model (order -2000).
        Order = -3000;
    }

    /// <inheritdoc />
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var method = context.HttpContext.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
        {
            return;
        }

        context.HttpContext.RequestServices.GetRequiredService<ProjectAccess>().RequireSecret(_refusal);
    }
}
