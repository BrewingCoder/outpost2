using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Auth;

/// <summary>
/// The <c>OAuthClientLastUsed</c> migration (OP2-329), run for real: clients that existed
/// before it get a last-used time from their tokens, so housekeeping does not count a client
/// used last week as idle since the day it registered.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OAuthClientLastUsedMigrationTests : IAsyncLifetime
{
    private const string Admin = "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";
    private const string Before = "20261231232408_RefreshTokenFamilies";
    private const string Target = "20270102025609_OAuthClientLastUsed";

    private readonly string _name = "op2_lastusedmig_" + Guid.NewGuid().ToString("n")[..12];
    private string Db => Admin.Replace("Database=postgres", $"Database={_name}");
    private string? _unavailable;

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

    [SkippableFact]
    public async Task Existing_clients_take_their_last_use_from_their_newest_token()
    {
        Skip.If(_unavailable is not null, _unavailable);

        await using (var db = Context())
            await db.GetService<IMigrator>().MigrateAsync(Before);

        var now = DateTimeOffset.UtcNow;
        var issued = now.AddDays(-20);
        var used = now.AddDays(-3);
        var user = Guid.CreateVersion7();

        await using (var ctx = Context())
        {
            // Written as SQL naming only the columns that existed then.
            foreach (var id in (string[])["op2_mig_used", "op2_mig_never"])
                await ctx.Database.ExecuteSqlAsync($"""
                    INSERT INTO oauth_clients ("ClientId", "ClientName", "RedirectUris", "CreatedAt")
                    VALUES ({id}, 'Migration test', 'https://claude.ai/cb', {now.AddDays(-90)})
                    """);

            // Two tokens: an old one, and one issued earlier still but used three days ago.
            await ctx.Database.ExecuteSqlAsync($"""
                INSERT INTO oauth_tokens ("TokenHash", "UserId", "ClientId", "ConnectionScope", "IssuedAt", "ExpiresAt",
                                          "FamilyId", "FamilyExpiresAt", "RefreshExpiresAt", "LastUsedAt")
                VALUES ('mig-a', {user}, 'op2_mig_used', '', {issued}, {issued.AddHours(1)},
                        {Guid.CreateVersion7()}, {now}, {now}, NULL),
                       ('mig-b', {user}, 'op2_mig_used', '', {issued.AddDays(-5)}, {issued.AddDays(-5).AddHours(1)},
                        {Guid.CreateVersion7()}, {now}, {now}, {used})
                """);
        }

        await using (var db = Context())
            await db.GetService<IMigrator>().MigrateAsync(Target);

        await using (var ctx = Context())
        {
            var last = await ctx.OAuthClients.ToDictionaryAsync(c => c.ClientId, c => c.LastUsedAt);
            Assert.NotNull(last["op2_mig_used"]);
            Assert.InRange(last["op2_mig_used"]!.Value, used.AddSeconds(-1), used.AddSeconds(1));

            // No tokens, no evidence of use: idle since registration, as the purge assumes.
            Assert.Null(last["op2_mig_never"]);
        }

        // And it comes back out cleanly.
        await using (var db = Context())
            await db.GetService<IMigrator>().MigrateAsync(Before);
    }
}
