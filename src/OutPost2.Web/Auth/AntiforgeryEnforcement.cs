using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc.Abstractions;

namespace OutPost2.Web.Auth;

/// <summary>
/// Refuses every state-changing request to a minimal-API endpoint that does not carry a
/// valid antiforgery token, unless that endpoint has opted out with
/// <c>.DisableAntiforgery()</c> (OP2-328).
/// <para>
/// Two framework behaviours make this necessary, and together they left most of the app
/// unprotected while <c>UseAntiforgery()</c> sat in the pipeline looking like it covered
/// everything:
/// </para>
/// <list type="bullet">
/// <item>Only an endpoint that binds <c>[FromForm]</c> gets antiforgery metadata
/// automatically. <c>/connections/{id}/delete</c>, <c>/jobs/{id}/approve</c>,
/// <c>/signout</c> and the rest take nothing from the form, so the middleware never looked
/// at them.</item>
/// <item>Even with the metadata, <c>UseAntiforgery()</c> does not reject anything. It
/// records the verdict in <see cref="IAntiforgeryValidationFeature"/> and carries on; the
/// 400 comes from form BINDING. A handler that never binds the form — or that reads it by
/// hand, like <c>/files/upload</c> — runs regardless.</item>
/// </list>
/// <para>
/// So this is default-deny rather than opt-in: a route added later is protected without
/// anyone remembering to ask, and the exemptions are the explicit, reviewable thing. The
/// test that enumerates every endpoint (AntiforgeryCoverageTests) holds both halves.
/// </para>
/// </summary>
public sealed class AntiforgeryEnforcementMiddleware(
    RequestDelegate next, IAntiforgery antiforgery, ILogger<AntiforgeryEnforcementMiddleware> log)
{
    /// <summary>
    /// Whether a request with this method to this endpoint must carry a valid token.
    /// Public so the coverage test asks the same question the pipeline does.
    /// </summary>
    public static bool Requires(Endpoint endpoint, string method)
    {
        // The methods a browser will send cross-site without a preflight are GET and HEAD,
        // and those must never change anything. OPTIONS and TRACE carry no body to forge.
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method))
            return false;

        // Only routes the app mapped. Routing answers a wrong method or content type with a
        // synthetic plain Endpoint of its own (405, 415) that runs no handler and carries no
        // metadata; enforcing on it would turn those honest answers into a misleading 400.
        if (endpoint is not RouteEndpoint)
            return false;

        // Razor Pages (and MVC, were there any) validate through their own filter, which
        // already covers every unsafe method by default and honours [IgnoreAntiforgeryToken]
        // on the error page. Validating here too would refuse the exception handler's
        // re-execution of a failed POST, replacing the error page with a 400.
        if (endpoint.Metadata.GetMetadata<ActionDescriptor>() is not null)
            return false;

        // The last metadata wins, as in the framework: .DisableAntiforgery() on a route
        // inside a protected group is how a route opts out. Absent metadata means REQUIRED.
        return endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>()?.RequiresValidation ?? true;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var endpoint = ctx.GetEndpoint();
        if (endpoint is null || !Requires(endpoint, ctx.Request.Method))
        {
            await next(ctx);
            return;
        }

        // UseAntiforgery() has already validated when the endpoint carried the metadata;
        // reuse its verdict rather than reading the form twice. Otherwise ask directly.
        var valid = ctx.Features.Get<IAntiforgeryValidationFeature>() is { } verdict
            ? verdict.IsValid
            : await antiforgery.IsRequestValidAsync(ctx);

        if (valid)
        {
            await next(ctx);
            return;
        }

        log.LogWarning("Refused {Method} {Path}: no valid antiforgery token.",
            ctx.Request.Method, ctx.Request.Path.Value);

        await RefuseAsync(ctx);
    }

    /// <summary>
    /// A readable page rather than an empty 400. The person most likely to see this is not
    /// an attacker but someone who left a tab open long enough for their session to change
    /// under it, and "reload and try again" is what they need to know.
    /// </summary>
    private static async Task RefuseAsync(HttpContext ctx)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";

        await ctx.Response.WriteAsync("""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Please try again &middot; Outpost</title>
            <link rel="stylesheet" href="/css/fonts.css"><link rel="stylesheet" href="/css/outpost.css">
            </head><body style="margin:0"><div class="op-app"><main class="op-page">
            <h1 class="op-h1" data-antiforgery-refused>Please try again</h1>
            <p class="op-lede">That request did not come from a current Outpost page, so nothing was changed.
            Go back, reload the page and try again.</p>
            <p><a class="op-btn op-btn--secondary" href="/">Back to Outpost</a></p>
            </main></div></body></html>
            """);
    }
}

public static class AntiforgeryEnforcement
{
    /// <summary>The marker on the refusal page, so a test can tell this 400 from any other.</summary>
    public const string RefusalMarker = "data-antiforgery-refused";

    /// <summary>Goes immediately after <c>UseAntiforgery()</c>, whose verdict it enforces.</summary>
    public static IApplicationBuilder UseAntiforgeryEnforcement(this IApplicationBuilder app) =>
        app.UseMiddleware<AntiforgeryEnforcementMiddleware>();
}
