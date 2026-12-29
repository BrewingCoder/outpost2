using OutPost2.Core.Auth;

namespace OutPost2.Web.Mcp;

/// <summary>
/// The connection limit of the request in flight (OP2-323), read from the principal
/// <see cref="McpBearerMiddleware"/> builds for <c>/mcp</c>.
/// <para>
/// From the claim rather than a second lookup of the token: the middleware has just read the
/// token row — fresh, untracked, on every request, which is what makes revocation immediate
/// — so the claim is already the current value and costs nothing more. And because the
/// limit is connection ids, nothing in it can contain the comma the claim is joined with.
/// </para>
/// <para>
/// Only an MCP principal is ever limited. A cookie-signed page is the user themselves, and
/// no request at all (a job, a background service) is the server acting on something a
/// request already chose. An MCP principal with the claim missing reads as
/// <see cref="ConnectionLimit.Nothing"/>, never as everything.
/// </para>
/// </summary>
public sealed class RequestConnectionLimit(IHttpContextAccessor http) : IConnectionLimitSource
{
    // Scoped, so this is one request's. Remembered so that work continuing after the
    // HttpContext has been let go of keeps the limit it started with rather than widening.
    private ConnectionLimit? _seen;

    public ConnectionLimit Current
    {
        get
        {
            var mcp = http.HttpContext?.User.Identities
                .FirstOrDefault(i => i.AuthenticationType == McpBearerMiddleware.AuthenticationType);

            if (mcp is null) return _seen ?? ConnectionLimit.All;

            return _seen = ConnectionLimit.FromClaim(mcp.FindFirst(McpBearerMiddleware.LimitClaim)?.Value);
        }
    }
}
