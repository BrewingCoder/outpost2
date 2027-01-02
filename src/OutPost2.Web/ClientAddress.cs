using System.Net;

namespace OutPost2.Web;

/// <summary>
/// Where a request actually came from (OP2-329). One answer for everything that asks: the
/// rate limiter partitions by it, and preview links and upload/download tickets record it.
/// <para>
/// Behind the Cloudflare tunnel the socket address is the tunnel's, the same for every
/// caller, so a limit keyed on it would be one bucket for the whole internet. Cloudflare
/// states the caller's address in <c>CF-Connecting-IP</c> and overwrites any value a client
/// sends, so it is believed first. Then the first <c>X-Forwarded-For</c> entry, for a
/// deployment behind some other proxy — what ForwardedHeaders left there, since it consumes
/// the entry it trusts into <see cref="ConnectionInfo.RemoteIpAddress"/> — and then that
/// address itself.
/// </para>
/// <para>
/// The trust this places in the headers is only sound while the tunnel (or a proxy that
/// sets them) is the sole way in. A deployment reachable directly must strip them at its
/// edge, or a caller can name any address it likes — and, for the rate limiter, a new one
/// for every request.
/// </para>
/// </summary>
public static class ClientAddress
{
    public const string Unknown = "unknown";

    /// <summary>The caller's IP address, normalised, or <see cref="Unknown"/>.</summary>
    public static string ClientIp(this HttpContext ctx)
    {
        if (Parse(ctx.Request.Headers["CF-Connecting-IP"].FirstOrDefault()) is { } cf) return cf;

        var forwarded = ctx.Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (Parse(forwarded?.Split(',')[0]) is { } xff) return xff;

        return ctx.Connection.RemoteIpAddress is { } remote ? Normalise(remote) : Unknown;
    }

    /// <summary>
    /// Parsed rather than passed through: a header is whatever the sender wrote, and a
    /// partition key or a log line should not be.
    /// </summary>
    private static string? Parse(string? value) =>
        IPAddress.TryParse(value?.Trim(), out var ip) ? Normalise(ip) : null;

    // An IPv4 caller reached over a dual-stack socket arrives as ::ffff:a.b.c.d; both forms
    // are one client and must be one partition.
    private static string Normalise(IPAddress ip) =>
        (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
}
