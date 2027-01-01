using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Auth;

/// <summary>
/// The <c>RefreshTokenFamilies</c> migration (OP2-324), run for real against Postgres: the
/// database is taken to the migration before it, given tokens the way the old build wrote
/// them, then migrated forward and back.
/// <para>
/// What matters most is that the deploy signs nobody out. A refresh token issued before the
/// migration has to keep refreshing after it — it just stops being immortal.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class RefreshTokenFamiliesMigrationTests : IAsyncLifetime
{
    private const string Admin = "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";
    private const string Before = "20261229165730_ConnectionScopeIds";
    private const string Target = "20261231232408_RefreshTokenFamilies";

    private readonly string _name = "op2_familymig_" + Guid.NewGuid().ToString("n")[..12];
    private string Db => Admin.Replace("Database=postgres", $"Database={_name}");
    private string? _unavailable;

    private readonly Guid _alice = Guid.CreateVersion7();

    // Synthetic, and only ever hashed into the rows.
    private const string LiveRefresh = "synthetic-legacy-refresh-live";
    private const string OtherRefresh = "synthetic-legacy-refresh-other";
    private const string RevokedRefresh = "synthetic-legacy-refresh-revoked";

    public async Task InitializeAsync()
    {
        try
        {
            await using var a = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);
            await a.Database.ExecuteSqlRawAsync($"CREATE DATABASE {_name}");
        }
        catch (Exception ex) { _unavailable = "Postgres unavailable: " + ex.Message; }
    }

    public async Task DisposeAsync()
    {
        if (_unavailable is not null) return;
        await using var a = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);
        await a.Database.ExecuteSqlRawAsync($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)");
    }

    private OutPostDbContext Context() =>
        new(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Db).Options);

    /// <summary>
    /// Three tokens as the old build left them: two live — one issued long ago, whose access
    /// token has expired — and one revoked. Written as SQL naming only the columns that
    /// existed then; through the entity, EF would try to write columns this schema lacks.
    /// </summary>
    private async Task SeedAsync()
    {
        await using (var db = Context())
            await db.GetService<IMigrator>().MigrateAsync(Before);

        await using var ctx = Context();
        var now = DateTimeOffset.UtcNow;
        var longAgo = now.AddDays(-700);

        foreach (var (tok, refresh, issued, expires, revoked) in new (string, string, DateTimeOffset, DateTimeOffset, DateTimeOffset?)[]
                 {
                     ("tok-live", LiveRefresh, longAgo, longAgo.AddHours(1), null),
                     ("tok-other", OtherRefresh, now, now.AddHours(1), null),
                     ("tok-revoked", RevokedRefresh, longAgo, longAgo.AddHours(1), longAgo.AddMinutes(5)),
                 })
        {
            var hash = OAuthService.HashPublic(refresh);
            await ctx.Database.ExecuteSqlAsync($"""
                INSERT INTO oauth_tokens ("TokenHash", "RefreshTokenHash", "UserId", "ClientId", "ConnectionScope",
                                          "IssuedAt", "ExpiresAt", "RevokedAt", "Label")
                VALUES ({tok}, {hash}, {_alice}, 'synthetic', '', {issued}, {expires}, {revoked}, 'Synthetic connector')
                """);
        }

        await ctx.Database.ExecuteSqlAsync($"""
            INSERT INTO oauth_auth_codes ("Code", "ClientId", "UserId", "RedirectUri", "CodeChallenge", "ConnectionScope",
                                          "ExpiresAt", "ConsumedAt")
            VALUES ('code-legacy', 'synthetic', {_alice}, 'https://example.test/cb', 'synthetic', '', {now.AddMinutes(5)}, {now})
            """);
    }

    [SkippableFact]
    public async Task Existing_tokens_get_a_family_each_and_thirty_days_from_the_migration()
    {
        Skip.If(_unavailable is not null, _unavailable);

        await SeedAsync();
        var migratedAt = DateTimeOffset.UtcNow;
        await using (var db = Context()) await db.GetService<IMigrator>().MigrateAsync(Target);

        await using var ctx = Context();
        var rows = await ctx.OAuthTokens.AsNoTracking().ToListAsync();
        Assert.Equal(3, rows.Count);

        // One family per row, none of them the zero guid a NOT NULL default would have left —
        // a shared family would let a replay of one legacy token revoke every other one.
        Assert.Equal(3, rows.Select(r => r.FamilyId).Distinct().Count());
        Assert.DoesNotContain(rows, r => r.FamilyId == Guid.Empty);

        // Counted from the migration, not from when the token was issued: the token issued
        // 700 days ago must not come out already expired.
        var thirty = TimeSpan.FromDays(30);
        Assert.All(rows, r =>
        {
            Assert.InRange(r.FamilyExpiresAt, migratedAt + thirty - TimeSpan.FromMinutes(5), migratedAt + thirty + TimeSpan.FromMinutes(5));
            Assert.Equal(r.FamilyExpiresAt, r.RefreshExpiresAt);

            // A revoked row and a rotated one were indistinguishable, so none counts as rotated.
            Assert.Null(r.RotatedAt);
        });

        Assert.NotNull(rows.Single(r => r.TokenHash == "tok-revoked").RevokedAt);
        Assert.Null((await ctx.OAuthAuthCodes.AsNoTracking().SingleAsync()).FamilyId);
    }

    [SkippableFact]
    public async Task A_token_issued_before_the_deploy_still_refreshes_after_it()
    {
        Skip.If(_unavailable is not null, _unavailable);

        await SeedAsync();
        await using (var db = Context()) await db.GetService<IMigrator>().MigrateAsync(Target);

        await using var ctx = Context();
        var oauth = new OAuthService(ctx);
        var legacy = await ctx.OAuthTokens.AsNoTracking().SingleAsync(t => t.TokenHash == "tok-live");

        // The deploy must not be the moment every user has to reconnect Claude.
        var grant = await oauth.RefreshAsync(LiveRefresh, "synthetic");
        Assert.NotNull(grant);
        Assert.NotNull(await oauth.ValidateAsync(grant!.AccessToken));

        // The successor joins the legacy row's family and keeps its deadline: still bounded.
        var hash = OAuthService.HashPublic(grant.RefreshToken);
        var successor = await ctx.OAuthTokens.AsNoTracking().SingleAsync(t => t.RefreshTokenHash == hash);
        Assert.Equal(legacy.FamilyId, successor.FamilyId);
        Assert.Equal(legacy.FamilyExpiresAt, successor.FamilyExpiresAt);
        Assert.Equal("Synthetic connector", successor.Label);

        // The other legacy token is untouched, and the revoked one stays revoked.
        Assert.NotNull(await oauth.RefreshAsync(OtherRefresh, "synthetic"));
        Assert.Null(await oauth.RefreshAsync(RevokedRefresh, "synthetic"));
    }

    [SkippableFact]
    public async Task Rolling_back_drops_the_columns_and_keeps_the_tokens()
    {
        Skip.If(_unavailable is not null, _unavailable);

        await SeedAsync();
        await using (var db = Context()) await db.GetService<IMigrator>().MigrateAsync(Target);
        await using (var db = Context()) await db.GetService<IMigrator>().MigrateAsync(Before);

        await using var ctx = Context();
        var count = await ctx.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM oauth_tokens").SingleAsync();
        Assert.Equal(3, count);

        var columns = await ctx.Database.SqlQuery<string>($"""
            SELECT column_name AS "Value" FROM information_schema.columns
            WHERE table_name IN ('oauth_tokens', 'oauth_auth_codes')
            """).ToListAsync();
        Assert.DoesNotContain("FamilyId", columns);
        Assert.DoesNotContain("RotatedAt", columns);
        Assert.DoesNotContain("RefreshExpiresAt", columns);
    }
}
