using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace OutPost2.Web;

/// <summary>
/// One token bucket: <see cref="Burst"/> requests at once, then <see cref="Refill"/> more
/// every <see cref="Period"/>. A bucket is generous to a client that does a few things
/// together and then goes quiet — which is what every real client does — and strict with
/// one that keeps going.
/// </summary>
public sealed class Bucket
{
    public int Burst { get; set; }
    public int Refill { get; set; }
    public TimeSpan Period { get; set; }

    /// <summary>Requests per hour once the burst is spent, for reading a configuration at a glance.</summary>
    public double SustainedPerHour => Period <= TimeSpan.Zero ? 0 : Refill * (TimeSpan.FromHours(1) / Period);

    public string? Problem(string name) =>
        Burst < 1 ? $"OutPost2:RateLimits:{name}:Burst must be at least 1."
        : Refill < 1 ? $"OutPost2:RateLimits:{name}:Refill must be at least 1."
        : Period <= TimeSpan.Zero ? $"OutPost2:RateLimits:{name}:Period must be positive."
        : null;
}

/// <summary>
/// Request limits on the endpoints anyone can reach (OP2-329).
/// <para>
/// The defaults are set so that no real Claude client ever meets them. What those clients do:
/// claude.ai, Claude Desktop and Claude Code each register once when the connector is added
/// — and again on a reconnect — redeem one code, and then refresh about once an hour. A person
/// reconnecting every app they have in the same minute is a handful of registrations and a
/// handful of redemptions. claude.ai's calls come from Anthropic's servers rather than the
/// person's browser, so several people's registrations can share an address; the bursts
/// leave room for that.
/// </para>
/// <para>
/// What they stop is volume: anonymous registration filling <c>oauth_clients</c> (20 at once
/// and then two a minute is under three thousand a day from one address, against tens of
/// thousands a minute unlimited), and a token endpoint or upload link being hammered.
/// </para>
/// </summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "OutPost2:RateLimits";

    /// <summary>Off switch, for an operator who needs one. Limits are on unless this is set false.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// <c>POST /oauth/register</c>, per client address. 20 at once, then one every 30 s.
    /// </summary>
    public Bucket Register { get; set; } = new() { Burst = 20, Refill = 1, Period = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// <c>POST /oauth/token</c>, per client_id AND address, so one client retrying in a loop
    /// cannot use up another's allowance — even when both sit behind the same address, as
    /// claude.ai's do. 30 at once (the endpoint's own concurrency tests fire eight), then
    /// ten a minute. A healthy client makes about one request an hour.
    /// </summary>
    public Bucket Token { get; set; } = new() { Burst = 30, Refill = 1, Period = TimeSpan.FromSeconds(6) };

    /// <summary>
    /// <c>POST /oauth/token</c>, per address, across every client_id. The ceiling on a caller
    /// who invents a fresh client_id for each request to get a fresh <see cref="Token"/>
    /// bucket. 120 at once, then one a second.
    /// </summary>
    public Bucket TokenPerAddress { get; set; } = new() { Burst = 120, Refill = 1, Period = TimeSpan.FromSeconds(1) };

    /// <summary>
    /// <c>PUT /files/stage/{token}</c> per address, and <c>POST /files/upload</c> per signed-in
    /// user. 30 at once, then ten a minute. Staging a batch of attachments is a few requests.
    /// </summary>
    public Bucket Upload { get; set; } = new() { Burst = 30, Refill = 1, Period = TimeSpan.FromSeconds(6) };

    public string? Problem() =>
        Register.Problem(nameof(Register)) ?? Token.Problem(nameof(Token))
        ?? TokenPerAddress.Problem(nameof(TokenPerAddress)) ?? Upload.Problem(nameof(Upload));
}

/// <summary>Wires <see cref="RateLimitOptions"/> into ASP.NET Core's rate limiter.</summary>
public static class RateLimits
{
    public const string Register = "oauth-register";
    public const string Token = "oauth-token";
    public const string Upload = "uploads";

    /// <summary>Where <see cref="UseOutPostRateLimits"/> leaves a token request's client_id.</summary>
    private const string ClientIdItem = "op2:rate-limit-client-id";

    /// <summary>A token request is a handful of short fields; one bigger than this is not read early.</summary>
    private const long MaxEarlyFormBytes = 16 * 1024;

    public static IServiceCollection AddOutPostRateLimits(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<RateLimitOptions>()
            .Bind(config.GetSection(RateLimitOptions.SectionName))
            .Validate(o => o.Problem() is null,
                "OutPost2:RateLimits is invalid: every bucket needs a Burst and Refill of at least 1 and a positive Period.")
            .ValidateOnStart();

        services.AddRateLimiter(_ => { });
        services.AddOptions<RateLimiterOptions>()
            .Configure<IOptions<RateLimitOptions>, ILoggerFactory>((o, limits, logs) =>
                Configure(o, limits.Value, logs.CreateLogger("OutPost2.RateLimits")));

        return services;
    }

    /// <summary>
    /// After routing and authentication, so endpoint policies are known and an upload can be
    /// counted against the signed-in user.
    /// </summary>
    public static IApplicationBuilder UseOutPostRateLimits(this IApplicationBuilder app)
    {
        // A partitioner is synchronous and cannot read a request body, and the token
        // endpoint's client_id is in its form. So the form is read here first, asynchronously;
        // ASP.NET Core keeps it, and the endpoint's own ReadFormAsync gets the same one back.
        app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method)
                && ctx.Request.Path.Equals("/oauth/token", StringComparison.OrdinalIgnoreCase)
                && ctx.Request.HasFormContentType
                && ctx.Request.ContentLength is > 0 and <= MaxEarlyFormBytes)
            {
                try
                {
                    var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
                    ctx.Items[ClientIdItem] = form["client_id"].ToString();
                }
                catch (InvalidDataException)
                {
                    // Malformed; partitioned by address alone, and the endpoint refuses it.
                }
            }

            await next(ctx);
        });

        return app.UseRateLimiter();
    }

    private static void Configure(RateLimiterOptions o, RateLimitOptions limits, ILogger log)
    {
        o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        o.OnRejected = (context, ct) => RejectAsync(context.HttpContext, context.Lease, log, ct);

        o.AddPolicy(Register, ctx => limits.Enabled
            ? Bucket(limits.Register, "reg:" + PartitionAddress(ctx))
            : RateLimitPartition.GetNoLimiter(""));

        o.AddPolicy(Token, ctx => limits.Enabled
            ? Bucket(limits.Token, $"tok:{PartitionAddress(ctx)}|{ClientIdKey(ctx)}")
            : RateLimitPartition.GetNoLimiter(""));

        o.AddPolicy(Upload, ctx => !limits.Enabled
            ? RateLimitPartition.GetNoLimiter("")
            : ctx.User.FindFirst("op2:uid")?.Value is { Length: > 0 } user
                ? Bucket(limits.Upload, "up-user:" + user)
                : Bucket(limits.Upload, "up-addr:" + PartitionAddress(ctx)));

        // The per-address ceiling on the token endpoint. An endpoint takes one policy, so the
        // second limit is global — and applies to that one path only.
        o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            limits.Enabled && ctx.Request.Path.Equals("/oauth/token", StringComparison.OrdinalIgnoreCase)
                ? Bucket(limits.TokenPerAddress, "tok-addr:" + PartitionAddress(ctx))
                : RateLimitPartition.GetNoLimiter(""));
    }

    /// <summary>
    /// The client_id as far as a partition key needs it. No real one is longer than 64
    /// characters (the column), so anything longer shares one bucket rather than each
    /// caller-chosen string costing a limiter of its own.
    /// </summary>
    private static string ClientIdKey(HttpContext ctx) =>
        ctx.Items[ClientIdItem] as string is { } id ? (id.Length <= 64 ? id : "(too long)") : "";

    private static RateLimitPartition<string> Bucket(Bucket b, string key) =>
        RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = b.Burst,
            TokensPerPeriod = b.Refill,
            ReplenishmentPeriod = b.Period,
            AutoReplenishment = true,
            // Refused at once with a Retry-After, never held open: a queued request is a
            // connection an abusive caller gets to keep.
            QueueLimit = 0,
        });

    /// <summary>
    /// The address a limit is counted against. IPv6 is taken to its /64, the block one
    /// subscriber is normally handed: counting each address separately would give one caller
    /// eighteen quintillion buckets.
    /// </summary>
    public static string PartitionAddress(HttpContext ctx)
    {
        var ip = ctx.ClientIp();
        if (!IPAddress.TryParse(ip, out var parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            return ip;

        var bytes = parsed.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    private static async ValueTask RejectAsync(HttpContext ctx, RateLimitLease lease, ILogger log, CancellationToken ct)
    {
        var wait = lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : TimeSpan.FromSeconds(30);
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));

        ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        log.LogInformation("Rate limit: refused {Method} {Path} from {Address}; retry after {Seconds}s.",
            ctx.Request.Method, ctx.Request.Path.Value, ctx.ClientIp(), seconds);

        var message = $"Too many requests. Try again in {seconds} second{(seconds == 1 ? "" : "s")}.";

        if (ctx.Request.Path.StartsWithSegments("/oauth"))
        {
            // RFC 6749 §5.2's shape. It defines no code for this, and temporarily_unavailable
            // (§4.1.2.1) is the one that means "not now, not never": invalid_grant or
            // invalid_client would tell a client to throw its credentials away.
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.Response.WriteAsJsonAsync(new Dictionary<string, string>
            {
                ["error"] = "temporarily_unavailable",
                ["error_description"] = message,
            }, ct);
            return;
        }

        await ctx.Response.WriteAsJsonAsync(new
        {
            type = "https://www.rfc-editor.org/rfc/rfc6585#section-4",
            title = "Too many requests",
            status = 429,
            detail = message,
        }, options: null, contentType: "application/problem+json", ct);
    }
}
