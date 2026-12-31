using System.Security.Cryptography;
using System.Text;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using OutPost2.Core.Auth;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Auth;

/// <summary>
/// The token we mint for an MCP client transitively unlocks every connection its owner
/// has, and it lives on someone else's infrastructure. These tests pin the properties
/// that make that acceptable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OAuthServiceTests : IAsyncLifetime
{
    private const string Admin = "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";
    private readonly string _dbName = "op2_oauth_" + Guid.NewGuid().ToString("n")[..12];

    private OutPostDbContext _db = null!;
    private OAuthService _oauth = null!;
    private readonly Guid _alice = Guid.CreateVersion7();
    private readonly Guid _bob = Guid.CreateVersion7();

    // Connection ids. The limit holds ids, so no connection rows are needed to test it.
    private readonly Guid _home = Guid.CreateVersion7();
    private readonly Guid _work = Guid.CreateVersion7();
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

            _db = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>()
                .UseNpgsql(Admin.Replace("Database=postgres", $"Database={_dbName}")).Options);
            await _db.Database.MigrateAsync();

            _oauth = new OAuthService(_db);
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

    private string Db => Admin.Replace("Database=postgres", $"Database={_dbName}");

    /// <summary>
    /// A context of its own, for a request that has to run alongside others. A DbContext is
    /// not safe to share between concurrent operations, and two requests in production never
    /// share one either — each gets its own scope.
    /// </summary>
    private OutPostDbContext Context() =>
        new(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Db).Options);

    /// <summary>
    /// Runs <paramref name="n"/> copies of <paramref name="call"/> at once, each with its own
    /// context and service, and returns what each got back. Every connection is opened before
    /// any of them is released, so they reach Postgres together rather than in the order the
    /// thread pool happens to start them.
    /// </summary>
    private async Task<T?[]> RaceAsync<T>(int n, Func<OAuthService, Task<T?>> call) where T : class
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;

        var runs = Enumerable.Range(0, n).Select(_ => Task.Run(async () =>
        {
            await using var ctx = Context();
            await ctx.Database.OpenConnectionAsync();
            var svc = new OAuthService(ctx);
            if (Interlocked.Increment(ref ready) == n) go.SetResult();
            await go.Task;
            return await call(svc);
        })).ToList();

        return await Task.WhenAll(runs);
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = B64(RandomNumberGenerator.GetBytes(32));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static string B64(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<(string ClientId, string Verifier, string Code)> SetupGrantAsync(
        Guid user, ConnectionLimit? limit = null)
    {
        var client = await _oauth.RegisterClientAsync("Test client", [Redirect]);
        var (verifier, challenge) = Pkce();
        var code = await _oauth.IssueAuthCodeAsync(
            client.ClientId, user, Redirect, challenge, limit ?? ConnectionLimit.All);
        return (client.ClientId, verifier, code);
    }

    // ── the happy path ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task Redeems_a_code_for_a_usable_token()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        Assert.NotNull(grant);
        var token = await _oauth.ValidateAsync(grant!.AccessToken);
        Assert.NotNull(token);
        Assert.Equal(_alice, token!.UserId);
    }

    // ── replay, substitution and interception ────────────────────────────────

    [SkippableFact]
    public async Task A_code_cannot_be_redeemed_twice()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);

        Assert.NotNull(await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier));
        Assert.Null(await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier));
    }

    [SkippableFact]
    public async Task A_code_cannot_be_redeemed_by_a_different_client()
    {
        Skip.IfNot(_ready, _why);

        var (_, verifier, code) = await SetupGrantAsync(_alice);
        var other = await _oauth.RegisterClientAsync("Impostor", [Redirect]);

        Assert.Null(await _oauth.RedeemCodeAsync(code, other.ClientId, Redirect, verifier));
    }

    [SkippableFact]
    public async Task A_code_cannot_be_redeemed_against_a_different_redirect_uri()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);

        Assert.Null(await _oauth.RedeemCodeAsync(code, clientId, "https://evil.example/cb", verifier));
    }

    [SkippableFact]
    public async Task A_code_is_useless_without_the_PKCE_verifier()
    {
        Skip.IfNot(_ready, _why);

        // This is what makes an intercepted code worthless to the interceptor.
        var (clientId, _, code) = await SetupGrantAsync(_alice);

        Assert.Null(await _oauth.RedeemCodeAsync(code, clientId, Redirect, B64(RandomNumberGenerator.GetBytes(32))));
    }

    // ── token storage and lifecycle ──────────────────────────────────────────

    [SkippableFact]
    public async Task Tokens_are_not_stored_in_the_clear()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        // A database leak must not hand an attacker working credentials to every mailbox.
        var rows = await _db.OAuthTokens.AsNoTracking().ToListAsync();
        Assert.All(rows, r =>
        {
            Assert.NotEqual(grant!.AccessToken, r.TokenHash);
            Assert.NotEqual(grant.RefreshToken, r.RefreshTokenHash);
        });
    }

    [SkippableFact]
    public async Task Refresh_rotates_and_kills_the_old_pair()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        var second = await _oauth.RefreshAsync(first!.RefreshToken, clientId);
        Assert.NotNull(second);
        Assert.NotEqual(first.AccessToken, second!.AccessToken);

        // A refresh token that still works after use cannot be told apart from a stolen
        // one being replayed, so the old pair must die.
        Assert.Null(await _oauth.ValidateAsync(first.AccessToken));
        Assert.Null(await _oauth.RefreshAsync(first.RefreshToken, clientId));
        Assert.NotNull(await _oauth.ValidateAsync(second.AccessToken));
    }

    [SkippableFact]
    public async Task Refresh_requires_the_owning_client()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var other = await _oauth.RegisterClientAsync("Impostor", [Redirect]);

        Assert.Null(await _oauth.RefreshAsync(grant!.RefreshToken, other.ClientId));
    }

    [SkippableFact]
    public async Task Revocation_takes_effect_immediately()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        var token = await _oauth.ValidateAsync(grant!.AccessToken);
        await _oauth.RevokeAsync(_alice, token!.TokenHash);

        // "Disconnect Claude" has to mean it, on the very next call.
        Assert.Null(await _oauth.ValidateAsync(grant.AccessToken));
    }

    [SkippableFact]
    public async Task One_user_cannot_revoke_another_users_token()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var token = await _oauth.ValidateAsync(grant!.AccessToken);

        await _oauth.RevokeAsync(_bob, token!.TokenHash);

        Assert.NotNull(await _oauth.ValidateAsync(grant.AccessToken));
    }

    [SkippableFact]
    public async Task An_expired_token_is_refused()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        var token = await _db.OAuthTokens.FirstAsync();
        token.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await _db.SaveChangesAsync();

        Assert.Null(await _oauth.ValidateAsync(grant!.AccessToken));
    }

    [SkippableFact]
    public async Task A_garbage_token_is_refused_without_throwing()
    {
        Skip.IfNot(_ready, _why);

        Assert.Null(await _oauth.ValidateAsync("not-a-token"));
        Assert.Null(await _oauth.ValidateAsync(""));
    }

    // ── per-connection scoping: the OP2-5 recommendation taken at launch ─────

    [SkippableFact]
    public async Task An_unscoped_token_reaches_every_connection()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice, ConnectionLimit.All);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var token = await _oauth.ValidateAsync(grant!.AccessToken);

        Assert.False(token!.Limit().IsLimited);
        Assert.True(token.Allows(_work));
        Assert.True(token.Allows(_home));
        Assert.True(token.Allows(Guid.CreateVersion7()));   // one added later
    }

    [SkippableFact]
    public async Task A_scoped_token_cannot_reach_a_connection_outside_its_scope()
    {
        Skip.IfNot(_ready, _why);

        // The honest answer to "do I want work mail reachable from my personal assistant".
        var (clientId, verifier, code) = await SetupGrantAsync(_alice, ConnectionLimit.Only([_home]));
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var token = await _oauth.ValidateAsync(grant!.AccessToken);

        Assert.True(token!.Allows(_home));
        Assert.False(token.Allows(_work));
        Assert.False(token.Allows(Guid.CreateVersion7()));   // one added later is NOT included
    }

    [SkippableFact]
    public async Task A_limit_to_nothing_survives_the_round_trip_and_reaches_nothing()
    {
        Skip.IfNot(_ready, _why);

        // What a limit becomes when every connection it named has gone (OP2-323). Stored
        // as anything but the empty string, because empty means everything.
        var (clientId, verifier, code) = await SetupGrantAsync(_alice, ConnectionLimit.Nothing);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var token = await _oauth.ValidateAsync(grant!.AccessToken);

        Assert.NotEqual("", token!.ConnectionScope);
        Assert.True(token.Limit().IsLimited);
        Assert.False(token.Allows(_home));
        Assert.False(token.Allows(_work));
    }

    [SkippableFact]
    public async Task Scope_survives_a_refresh()
    {
        Skip.IfNot(_ready, _why);

        // A scope that silently widened on renewal would be a privilege-escalation bug
        // nobody would notice until it mattered.
        var (clientId, verifier, code) = await SetupGrantAsync(_alice, ConnectionLimit.Only([_home]));
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var second = await _oauth.RefreshAsync(first!.RefreshToken, clientId);

        var token = await _oauth.ValidateAsync(second!.AccessToken);
        Assert.False(token!.Allows(_work));
        Assert.True(token.Allows(_home));
    }

    // ── refresh-token lifetime: OP2-324 ──────────────────────────────────────

    /// <summary>The token row a refresh token belongs to, read fresh.</summary>
    private async Task<OAuthToken> RowForAsync(string refreshToken)
    {
        await using var ctx = Context();
        var hash = OAuthService.HashPublic(refreshToken);
        return await ctx.OAuthTokens.AsNoTracking().SingleAsync(t => t.RefreshTokenHash == hash);
    }

    /// <summary>Moves when a token was spent into the past, beyond any rotation grace.</summary>
    private async Task BackdateRotationAsync(string refreshToken, TimeSpan by)
    {
        await using var ctx = Context();
        var hash = OAuthService.HashPublic(refreshToken);
        var moved = await ctx.OAuthTokens.Where(t => t.RefreshTokenHash == hash)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RotatedAt, t => t.RotatedAt - by)
                .SetProperty(t => t.RevokedAt, t => t.RevokedAt - by));
        Assert.Equal(1, moved);
    }

    [SkippableFact]
    public async Task A_refresh_token_past_its_idle_deadline_is_refused()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        await using (var ctx = Context())
            await ctx.OAuthTokens.ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.RefreshExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));

        // Measured before the fix: a refresh token two years old still refreshed.
        Assert.Null(await _oauth.RefreshAsync(grant!.RefreshToken, clientId));
    }

    [SkippableFact]
    public async Task A_refresh_token_past_its_grants_absolute_deadline_is_refused_however_fresh()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        // Its own idle deadline is a fortnight off; the grant it belongs to has ended.
        await using (var ctx = Context())
            await ctx.OAuthTokens.ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.FamilyExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));

        Assert.Null(await _oauth.RefreshAsync(grant!.RefreshToken, clientId));
    }

    [SkippableFact]
    public async Task Rotation_renews_the_idle_deadline_but_never_the_absolute_one()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var before = await RowForAsync(first!.RefreshToken);

        var defaults = new OAuthOptions();
        var now = DateTimeOffset.UtcNow;
        Assert.InRange(before.FamilyExpiresAt, now + defaults.RefreshAbsoluteLifetime - TimeSpan.FromMinutes(1), now + defaults.RefreshAbsoluteLifetime);
        Assert.InRange(before.RefreshExpiresAt, now + defaults.RefreshIdleLifetime - TimeSpan.FromMinutes(1), now + defaults.RefreshIdleLifetime);

        await Task.Delay(50);
        var second = await _oauth.RefreshAsync(first.RefreshToken, clientId);
        var after = await RowForAsync(second!.RefreshToken);

        // If rotation renewed the absolute deadline, a token used once a fortnight would live
        // forever — which is exactly how a stolen one would be used.
        Assert.Equal(before.FamilyId, after.FamilyId);
        Assert.Equal(before.FamilyExpiresAt, after.FamilyExpiresAt);
        Assert.True(after.RefreshExpiresAt > before.RefreshExpiresAt);
    }

    [SkippableFact]
    public async Task Nothing_issued_outlives_the_grant_it_came_from()
    {
        Skip.IfNot(_ready, _why);

        // A grant with less than an hour left: the access token must not get its full hour,
        // and the idle deadline must not run past the end either.
        var shortLived = new OAuthService(_db, Options.Create(new OAuthOptions
        {
            RefreshAbsoluteLifetime = TimeSpan.FromMinutes(20),
            RefreshIdleLifetime = TimeSpan.FromDays(14),
        }));

        var client = await shortLived.RegisterClientAsync("Test client", [Redirect]);
        var (verifier, challenge) = Pkce();
        var code = await shortLived.IssueAuthCodeAsync(client.ClientId, _alice, Redirect, challenge, ConnectionLimit.All);
        var grant = await shortLived.RedeemCodeAsync(code, client.ClientId, Redirect, verifier);

        var row = await RowForAsync(grant!.RefreshToken);
        Assert.Equal(row.FamilyExpiresAt, row.RefreshExpiresAt);
        Assert.Equal(row.FamilyExpiresAt, row.ExpiresAt);
        Assert.InRange(grant.ExpiresInSeconds, 19 * 60, 20 * 60);
    }

    [SkippableFact]
    public async Task Listing_leaves_out_a_grant_that_can_no_longer_be_refreshed()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        await using (var ctx = Context())
            await ctx.OAuthTokens.ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RefreshExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1))
                .SetProperty(t => t.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));

        Assert.Empty(await _oauth.ListTokensAsync(_alice));
    }

    // ── reuse detection: OP2-324 ─────────────────────────────────────────────

    [SkippableFact]
    public async Task Replaying_a_rotated_refresh_token_revokes_the_whole_family()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var second = await _oauth.RefreshAsync(first!.RefreshToken, clientId);
        var third = await _oauth.RefreshAsync(second!.RefreshToken, clientId);
        Assert.NotNull(third);

        // A second, unrelated grant of the same user: a different consent, a different family.
        var (otherClient, otherVerifier, otherCode) = await SetupGrantAsync(_alice);
        var unrelated = await _oauth.RedeemCodeAsync(otherCode, otherClient, Redirect, otherVerifier);

        // Spent a minute ago, so nothing about this replay looks like a client racing itself.
        await BackdateRotationAsync(first.RefreshToken, TimeSpan.FromMinutes(1));

        Assert.Null(await _oauth.RefreshAsync(first.RefreshToken, clientId));

        // Measured before the fix: the replay was refused but the token it had become kept
        // working, so a token stolen and used once lived on in its successor. Now the
        // newest generation dies too — both halves of it.
        Assert.Null(await _oauth.ValidateAsync(third!.AccessToken));
        Assert.Null(await _oauth.RefreshAsync(third.RefreshToken, clientId));

        Assert.NotNull(await _oauth.ValidateAsync(unrelated!.AccessToken));
        Assert.NotNull(await _oauth.RefreshAsync(unrelated.RefreshToken, otherClient));
    }

    /// <summary>Holds the first commit on its context until released.</summary>
    private sealed class HoldCommit : DbTransactionInterceptor
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Reached.TrySetResult()) await Release.Task;
            return result;
        }
    }

    [SkippableFact]
    public async Task A_revocation_racing_a_rotation_still_catches_the_new_token()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var second = await _oauth.RefreshAsync(first!.RefreshToken, clientId);
        await BackdateRotationAsync(first.RefreshToken, TimeSpan.FromMinutes(1));

        // The real client rotates `second`, and is stopped with its successor inserted but
        // not yet committed — the moment an UPDATE elsewhere cannot see that successor.
        var hold = new HoldCommit();
        await using var rotating = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>()
            .UseNpgsql(Db).AddInterceptors(hold).Options);
        var rotation = new OAuthService(rotating).RefreshAsync(second!.RefreshToken, clientId);
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Meanwhile the stolen `first` is replayed, and the family is revoked.
        await using var replaying = Context();
        var replay = new OAuthService(replaying).RefreshAsync(first.RefreshToken, clientId);

        // Release the rotation only once the replay is provably blocked inside Postgres —
        // on the family lock with the fix, on the rotated row's lock without it. Releasing on
        // a timer let the replay sometimes start its UPDATE after the commit, which proves
        // nothing either way.
        await using (var probe = Context())
        {
            var blocked = 0;
            for (var i = 0; i < 300 && blocked == 0 && !replay.IsCompleted; i++)
            {
                blocked = await probe.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value" FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock'
                    """).SingleAsync();
                if (blocked == 0) await Task.Delay(50);
            }
            Assert.True(blocked > 0, "the replay never blocked behind the in-flight rotation");
        }

        hold.Release.SetResult();
        var third = await rotation;
        Assert.Null(await replay);
        Assert.NotNull(third);

        // Without serialising the two, the revocation ran against a snapshot that did not
        // hold `third`, and `third` committed afterwards alive: the one token the revocation
        // existed to kill.
        Assert.Null(await _oauth.ValidateAsync(third!.AccessToken));
        Assert.Null(await _oauth.RefreshAsync(third.RefreshToken, clientId));
    }

    [SkippableFact]
    public async Task A_replay_inside_the_rotation_grace_is_refused_but_keeps_the_family()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var second = await _oauth.RefreshAsync(first!.RefreshToken, clientId);

        // A client that sent its refresh again before the first answer arrived.
        Assert.Null(await _oauth.RefreshAsync(first.RefreshToken, clientId));

        Assert.NotNull(await _oauth.ValidateAsync(second!.AccessToken));
        Assert.NotNull(await _oauth.RefreshAsync(second.RefreshToken, clientId));
    }

    [SkippableFact]
    public async Task With_no_grace_an_immediate_replay_revokes_the_family()
    {
        Skip.IfNot(_ready, _why);

        var strict = new OAuthService(_db, Options.Create(new OAuthOptions { RotationGrace = TimeSpan.Zero }));
        var client = await strict.RegisterClientAsync("Test client", [Redirect]);
        var (verifier, challenge) = Pkce();
        var code = await strict.IssueAuthCodeAsync(client.ClientId, _alice, Redirect, challenge, ConnectionLimit.All);
        var first = await strict.RedeemCodeAsync(code, client.ClientId, Redirect, verifier);
        var second = await strict.RefreshAsync(first!.RefreshToken, client.ClientId);

        await Task.Delay(20);
        Assert.Null(await strict.RefreshAsync(first.RefreshToken, client.ClientId));
        Assert.Null(await strict.ValidateAsync(second!.AccessToken));
    }

    [SkippableFact]
    public async Task Another_client_presenting_a_rotated_token_revokes_nothing()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var second = await _oauth.RefreshAsync(first!.RefreshToken, clientId);
        await BackdateRotationAsync(first.RefreshToken, TimeSpan.FromMinutes(1));

        var other = await _oauth.RegisterClientAsync("Impostor", [Redirect]);
        Assert.Null(await _oauth.RefreshAsync(first.RefreshToken, other.ClientId));

        Assert.NotNull(await _oauth.ValidateAsync(second!.AccessToken));
    }

    [SkippableFact]
    public async Task Replaying_a_spent_code_revokes_every_token_it_led_to()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);
        var second = await _oauth.RefreshAsync(first!.RefreshToken, clientId);

        await using (var ctx = Context())
            await ctx.OAuthAuthCodes.Where(c => c.Code == code)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, c => c.ConsumedAt - TimeSpan.FromMinutes(1)));

        // RFC 9700 §4.2.4: a code used twice has leaked, and what it minted goes with it —
        // including the generations rotated out of it since.
        Assert.Null(await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier));
        Assert.Null(await _oauth.ValidateAsync(second!.AccessToken));
        Assert.Null(await _oauth.RefreshAsync(second.RefreshToken, clientId));
    }

    [SkippableFact]
    public async Task A_spent_code_shown_without_its_verifier_revokes_nothing()
    {
        Skip.IfNot(_ready, _why);

        // Otherwise anyone who saw a used code in a log or a referrer could sign its owner out.
        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var grant = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        await using (var ctx = Context())
            await ctx.OAuthAuthCodes.Where(c => c.Code == code)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, c => c.ConsumedAt - TimeSpan.FromMinutes(1)));

        Assert.Null(await _oauth.RedeemCodeAsync(code, clientId, Redirect, B64(RandomNumberGenerator.GetBytes(32))));
        Assert.NotNull(await _oauth.ValidateAsync(grant!.AccessToken));
    }

    // ── racing: OP2-325 ──────────────────────────────────────────────────────

    [SkippableFact]
    public async Task Of_parallel_refreshes_of_one_token_exactly_one_succeeds()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);
        var first = await _oauth.RedeemCodeAsync(code, clientId, Redirect, verifier);

        // Measured before the fix: 12 of 12 succeeded, each minting a live pair, so one
        // stolen refresh token could be fanned out into as many sessions as requests.
        var results = await RaceAsync(12, svc => svc.RefreshAsync(first!.RefreshToken, clientId));

        var winners = results.Where(r => r is not null).ToList();
        Assert.Single(winners);

        // The loser was a race, not a theft, so the session it raced must survive it — a
        // client that fired two refreshes at once keeps whichever answer came back good.
        await using var check = Context();
        var live = await check.OAuthTokens.AsNoTracking()
            .Where(t => t.UserId == _alice && t.RevokedAt == null).CountAsync();
        Assert.Equal(1, live);
        Assert.NotNull(await new OAuthService(check).ValidateAsync(winners[0]!.AccessToken));
    }

    [SkippableFact]
    public async Task Of_parallel_redemptions_of_one_code_exactly_one_succeeds()
    {
        Skip.IfNot(_ready, _why);

        var (clientId, verifier, code) = await SetupGrantAsync(_alice);

        var results = await RaceAsync(12, svc => svc.RedeemCodeAsync(code, clientId, Redirect, verifier));

        Assert.Single(results, r => r is not null);

        await using var check = Context();
        Assert.Equal(1, await check.OAuthTokens.AsNoTracking().CountAsync(t => t.UserId == _alice));
    }

    [SkippableFact]
    public async Task Listing_tokens_shows_only_the_users_own_live_ones()
    {
        Skip.IfNot(_ready, _why);

        var (c1, v1, code1) = await SetupGrantAsync(_alice);
        await _oauth.RedeemCodeAsync(code1, c1, Redirect, v1);

        var (c2, v2, code2) = await SetupGrantAsync(_bob);
        await _oauth.RedeemCodeAsync(code2, c2, Redirect, v2);

        Assert.Single(await _oauth.ListTokensAsync(_alice));
        Assert.Single(await _oauth.ListTokensAsync(_bob));
    }
}
