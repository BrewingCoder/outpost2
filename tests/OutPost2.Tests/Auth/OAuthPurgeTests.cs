using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OutPost2.Core.Auth;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Auth;

/// <summary>
/// OP2-329: housekeeping for the OAuth tables, and above all that it does not quietly switch
/// off reuse detection (OP2-324, OP2-325) — a rotated token deleted while its family is
/// alive would be refused as merely unknown, and the thief's copy would live on.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OAuthPurgeTests : IAsyncLifetime
{
    private const string Admin = "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";
    private readonly string _dbName = "op2_purge_" + Guid.NewGuid().ToString("n")[..12];

    private OutPostDbContext _db = null!;
    private OAuthService _oauth = null!;
    private OAuthHousekeeping _purge = null!;
    private readonly Guid _alice = Guid.CreateVersion7();
    private bool _ready;
    private string _why = "";

    private const string Redirect = "https://claude.ai/api/mcp/auth_callback";

    public async Task InitializeAsync()
    {
        try
        {
            await using (var a = new OutPostDbContext(
                new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options))
                await a.Database.ExecuteSqlRawAsync($"CREATE DATABASE {_dbName}");

            _db = Context();
            await _db.Database.MigrateAsync();

            _oauth = new OAuthService(_db);
            _purge = new OAuthHousekeeping(_db);
            _ready = true;
        }
        catch (Exception ex) { _why = $"Postgres unavailable: {ex.Message}"; }
    }

    public async Task DisposeAsync()
    {
        if (_db is null) return;
        await _db.DisposeAsync();
        await using var a = new OutPostDbContext(
            new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);
        await a.Database.ExecuteSqlRawAsync($"DROP DATABASE IF EXISTS {_dbName} WITH (FORCE)");
    }

    private OutPostDbContext Context() =>
        new(new DbContextOptionsBuilder<OutPostDbContext>()
            .UseNpgsql(Admin.Replace("Database=postgres", $"Database={_dbName}")).Options);

    private static string B64(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string v) => OAuthService.HashPublic(v);

    private async Task<(string ClientId, string Code, string Verifier, TokenGrant Grant)> GrantAsync()
    {
        var client = await _oauth.RegisterClientAsync("Purge test", [Redirect]);
        var verifier = B64(RandomNumberGenerator.GetBytes(32));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code = await _oauth.IssueAuthCodeAsync(client.ClientId, _alice, Redirect, challenge, ConnectionLimit.All);
        var grant = await _oauth.RedeemCodeAsync(code, client.ClientId, Redirect, verifier);
        return (client.ClientId, code, verifier, grant!);
    }

    /// <summary>Moves every timestamp on the token with this refresh token back by <paramref name="by"/>.</summary>
    private async Task AgeTokenAsync(string refreshToken, TimeSpan by)
    {
        await using var ctx = Context();
        var h = Hash(refreshToken);
        await ctx.OAuthTokens.Where(t => t.RefreshTokenHash == h).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.IssuedAt, t => t.IssuedAt - by)
            .SetProperty(t => t.ExpiresAt, t => t.ExpiresAt - by)
            .SetProperty(t => t.RefreshExpiresAt, t => t.RefreshExpiresAt - by)
            .SetProperty(t => t.RevokedAt, t => t.RevokedAt - by)
            .SetProperty(t => t.RotatedAt, t => t.RotatedAt - by));
    }

    private async Task<bool> TokenExistsAsync(string refreshToken)
    {
        await using var ctx = Context();
        var h = Hash(refreshToken);
        return await ctx.OAuthTokens.AnyAsync(t => t.RefreshTokenHash == h);
    }

    private async Task<bool> ClientExistsAsync(string clientId)
    {
        await using var ctx = Context();
        return await ctx.OAuthClients.AnyAsync(c => c.ClientId == clientId);
    }

    // ── reuse detection survives ─────────────────────────────────────────────

    [SkippableFact]
    public async Task Replaying_a_rotated_token_is_still_detected_after_a_housekeeping_pass()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, _, _, first) = await GrantAsync();
        var second = await _oauth.RefreshAsync(first.RefreshToken, clientId);
        var third = await _oauth.RefreshAsync(second!.RefreshToken, clientId);
        Assert.NotNull(third);

        // The first was spent three days ago — long past any retention margin on its own. A
        // purge that looked at tokens one at a time ("revoked more than a day ago") deletes it.
        await AgeTokenAsync(first.RefreshToken, TimeSpan.FromDays(3));

        var removed = await _purge.PurgeAsync(DateTimeOffset.UtcNow);
        Assert.Equal(0, removed.Tokens);
        Assert.True(await TokenExistsAsync(first.RefreshToken), "a rotated token of a live family was purged");

        // And so the replay is still recognised, and still takes the whole family down.
        Assert.Null(await _oauth.RefreshAsync(first.RefreshToken, clientId));
        Assert.Null(await _oauth.ValidateAsync(third!.AccessToken));
        Assert.Null(await _oauth.RefreshAsync(third.RefreshToken, clientId));
    }

    [SkippableFact]
    public async Task Replaying_a_spent_code_is_still_detected_after_a_housekeeping_pass()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, code, verifier, first) = await GrantAsync();
        var second = await _oauth.RefreshAsync(first.RefreshToken, clientId);

        // Expired two hours ago. Housekeeping used to delete every code an hour past expiry,
        // which made a code replayed after that unrecognisable while its grant lived on.
        await using (var ctx = Context())
            await ctx.OAuthAuthCodes.Where(c => c.Code == code).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow.AddHours(-2))
                .SetProperty(c => c.ConsumedAt, DateTimeOffset.UtcNow.AddHours(-2)));

        var removed = await _purge.PurgeAsync(DateTimeOffset.UtcNow);
        Assert.Equal(0, removed.Codes);

        Assert.Null(await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier));
        Assert.Null(await _oauth.ValidateAsync(second!.AccessToken));
    }

    // ── what does go ─────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task A_dead_family_goes_whole_once_past_retention_and_a_recent_one_stays()
    {
        Skip.IfNot(_ready, _why);

        // Rotated once, then the user disconnected it, three days ago.
        var (oldClient, _, _, oldFirst) = await GrantAsync();
        var oldSecond = await _oauth.RefreshAsync(oldFirst.RefreshToken, oldClient);
        await _oauth.RevokeAsync(_alice, Hash(oldSecond!.AccessToken));
        await AgeTokenAsync(oldFirst.RefreshToken, TimeSpan.FromDays(3));
        await AgeTokenAsync(oldSecond.RefreshToken, TimeSpan.FromDays(3));

        // Disconnected an hour ago: inside the margin, so kept.
        var (_, _, _, recent) = await GrantAsync();
        await _oauth.RevokeAsync(_alice, Hash(recent.AccessToken));
        await AgeTokenAsync(recent.RefreshToken, TimeSpan.FromHours(1));

        // Never revoked, just abandoned: both halves ran out two days ago.
        var (_, _, _, idle) = await GrantAsync();
        await using (var ctx = Context())
        {
            var h = Hash(idle.RefreshToken);
            await ctx.OAuthTokens.Where(t => t.RefreshTokenHash == h).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ExpiresAt, DateTimeOffset.UtcNow.AddDays(-2))
                .SetProperty(t => t.RefreshExpiresAt, DateTimeOffset.UtcNow.AddDays(-2)));
        }

        // Alive.
        var (_, _, _, live) = await GrantAsync();

        var removed = await _purge.PurgeAsync(DateTimeOffset.UtcNow);

        Assert.Equal(3, removed.Tokens);
        Assert.False(await TokenExistsAsync(oldFirst.RefreshToken));
        Assert.False(await TokenExistsAsync(oldSecond.RefreshToken));
        Assert.False(await TokenExistsAsync(idle.RefreshToken));
        Assert.True(await TokenExistsAsync(recent.RefreshToken));
        Assert.True(await TokenExistsAsync(live.RefreshToken));
        Assert.NotNull(await _oauth.ValidateAsync(live.AccessToken));
    }

    [SkippableFact]
    public async Task An_expired_code_that_started_nothing_alive_goes()
    {
        Skip.IfNot(_ready, _why);

        var client = await _oauth.RegisterClientAsync("Purge test", [Redirect]);
        var unused = await _oauth.IssueAuthCodeAsync(client.ClientId, _alice, Redirect, "challenge", ConnectionLimit.All);
        var fresh = await _oauth.IssueAuthCodeAsync(client.ClientId, _alice, Redirect, "challenge", ConnectionLimit.All);

        await using (var ctx = Context())
            await ctx.OAuthAuthCodes.Where(c => c.Code == unused)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow.AddHours(-2)));

        var removed = await _purge.PurgeAsync(DateTimeOffset.UtcNow);

        Assert.Equal(1, removed.Codes);
        await using var check = Context();
        Assert.False(await check.OAuthAuthCodes.AnyAsync(c => c.Code == unused));
        Assert.True(await check.OAuthAuthCodes.AnyAsync(c => c.Code == fresh));
    }

    // ── clients ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task Unused_clients_go_after_a_month_and_used_ones_only_after_a_year_idle()
    {
        Skip.IfNot(_ready, _why);

        var now = DateTimeOffset.UtcNow;

        // Registered 31 days ago and never used: abandoned, or never meant to be used.
        var abandoned = (await _oauth.RegisterClientAsync("Abandoned", [Redirect])).ClientId;
        // Registered 29 days ago and not used yet.
        var newcomer = (await _oauth.RegisterClientAsync("Newcomer", [Redirect])).ClientId;
        // Used 400 days ago, but still holding a live grant.
        var (busy, _, _, _) = await GrantAsync();
        // Used 60 days ago, its grant since revoked and purged. The app behind it still has
        // its client_id cached, and will send it to /oauth/authorize when its person reconnects.
        var (lapsed, _, _, lapsedGrant) = await GrantAsync();
        await _oauth.RevokeAsync(_alice, Hash(lapsedGrant.AccessToken));
        await AgeTokenAsync(lapsedGrant.RefreshToken, TimeSpan.FromDays(60));
        // Used 366 days ago, its last grant long dead: freed in this same pass.
        var (gone, _, _, goneGrant) = await GrantAsync();
        await _oauth.RevokeAsync(_alice, Hash(goneGrant.AccessToken));
        await AgeTokenAsync(goneGrant.RefreshToken, TimeSpan.FromDays(366));

        await using (var ctx = Context())
        {
            async Task Set(string id, int createdDaysAgo, int? usedDaysAgo) =>
                await ctx.OAuthClients.Where(c => c.ClientId == id).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.CreatedAt, now.AddDays(-createdDaysAgo))
                    .SetProperty(c => c.LastUsedAt, usedDaysAgo is { } d ? now.AddDays(-d) : null));

            await Set(abandoned, 31, null);
            await Set(newcomer, 29, null);
            await Set(busy, 500, 400);
            await Set(lapsed, 500, 60);
            await Set(gone, 500, 366);

            // The codes behind those grants are as old as the grants.
            await ctx.OAuthAuthCodes.ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, now.AddDays(-400)));
        }

        var removed = await _purge.PurgeAsync(now);

        Assert.Equal(2, removed.Clients);
        Assert.False(await ClientExistsAsync(abandoned));
        Assert.False(await ClientExistsAsync(gone));
        Assert.True(await ClientExistsAsync(newcomer));

        // Its tokens went; the client it was used through stays, so a reconnect still works.
        Assert.False(await TokenExistsAsync(lapsedGrant.RefreshToken));
        Assert.True(await ClientExistsAsync(lapsed));

        // However long since its client was "used", a grant that is alive keeps it.
        Assert.True(await ClientExistsAsync(busy));

        // Nothing is left pointing at a client that is gone.
        await using var check = Context();
        Assert.False(await check.OAuthTokens.AnyAsync(t => t.ClientId == abandoned || t.ClientId == gone));
        Assert.False(await check.OAuthAuthCodes.AnyAsync(c => c.ClientId == abandoned || c.ClientId == gone));
    }

    [Fact]
    public void A_used_client_cannot_be_set_to_go_sooner_than_an_unused_one()
    {
        Assert.Null(new OAuthOptions().Problem());
        Assert.NotNull(new OAuthOptions { UnusedClientLifetime = TimeSpan.FromDays(30), UsedClientIdleLifetime = TimeSpan.FromDays(7) }.Problem());
        Assert.NotNull(new OAuthOptions { UnusedClientLifetime = TimeSpan.Zero }.Problem());
        Assert.NotNull(new OAuthOptions { UsedClientIdleLifetime = TimeSpan.Zero }.Problem());
    }

    [SkippableFact]
    public async Task Consent_redemption_and_refresh_each_record_that_the_client_was_used()
    {
        Skip.IfNot(_ready, _why);

        var client = await _oauth.RegisterClientAsync("Used", [Redirect]);
        async Task<DateTimeOffset?> LastUsed()
        {
            await using var ctx = Context();
            return await ctx.OAuthClients.Where(c => c.ClientId == client.ClientId).Select(c => c.LastUsedAt).SingleAsync();
        }

        Assert.Null(await LastUsed());

        var verifier = B64(RandomNumberGenerator.GetBytes(32));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code = await _oauth.IssueAuthCodeAsync(client.ClientId, _alice, Redirect, challenge, ConnectionLimit.All);
        var afterConsent = await LastUsed();
        Assert.NotNull(afterConsent);

        await Task.Delay(20);
        var grant = await _oauth.RedeemCodeAsync(code, client.ClientId, Redirect, verifier);
        var afterRedeem = await LastUsed();
        Assert.True(afterRedeem > afterConsent);

        await Task.Delay(20);
        await _oauth.RefreshAsync(grant!.RefreshToken, client.ClientId);
        Assert.True(await LastUsed() > afterRedeem);
    }
}
