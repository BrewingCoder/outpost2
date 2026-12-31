using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OutPost2.Core.Auth;
using OutPost2.Core.Connections;
using OutPost2.Core.Users;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Auth;

/// <summary>
/// The <c>ConnectionScopeIds</c> migration (OP2-323), run for real against Postgres: the
/// database is taken to the migration before it, filled with label-based limits the way the
/// old build wrote them, then migrated forward — and back.
/// <para>
/// The case that matters most is the fail-closed one. A limit whose labels no longer match
/// anything must come out as a limit to nothing, because the empty string it would
/// otherwise collapse to means every connection.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConnectionScopeMigrationTests : IAsyncLifetime
{
    private const string Admin = "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";
    private const string Before = "20261229004254_IssueAttachmentTickets";
    private const string Target = "20261229165730_ConnectionScopeIds";

    private readonly string _name = "op2_scopemig_" + Guid.NewGuid().ToString("n")[..12];
    private string Db => Admin.Replace("Database=postgres", $"Database={_name}");
    private string? _unavailable;

    private readonly Guid _alice = Guid.CreateVersion7();
    private readonly Guid _bob = Guid.CreateVersion7();
    private Connection _home = null!, _work = null!, _mixed = null!, _bobsLab = null!;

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

    private static Connection Conn(Guid user, string label) => new()
    {
        UserId = user,
        Label = label,
        Provider = ProviderKind.YouTrack,
        Instance = $"https://{label.Replace(' ', '-').ToLowerInvariant()}.yt.example.test",
        AuthKind = AuthKind.PersonalAccessToken,
        SealedCredential = "",
        State = ConnectionState.Active,
        Capabilities = [],
    };

    /// <summary>The rows, as a build before OP2-323 left them: labels, newline-separated.</summary>
    private static readonly (string Key, string Owner, string Stored)[] Rows =
    [
        ("one-label", "alice", "home"),
        ("case-and-spaces", "alice", "HOME\n  work  "),
        ("mixed-case-label", "alice", "mixed CASE"),
        ("partly-gone", "alice", "home\nsince-deleted"),
        ("all-gone", "alice", "since-deleted\nalso-gone"),
        ("empty-means-all", "alice", ""),
        ("another-users-label", "bob", "home"),       // bob has no "home"; alice's must not match
        ("bobs-own", "bob", "lab"),
    ];

    private async Task SeedAsync()
    {
        await using (var db = Context())
            await db.GetService<IMigrator>().MigrateAsync(Before);

        await using var ctx = Context();
        ctx.Users.Add(new User { Id = _alice, GitHubUserId = 990_000_001, GitHubLogin = "synthetic-alice" });
        ctx.Users.Add(new User { Id = _bob, GitHubUserId = 990_000_002, GitHubLogin = "synthetic-bob" });

        _home = Conn(_alice, "home");
        _work = Conn(_alice, "work");
        _mixed = Conn(_alice, "Mixed Case");
        _bobsLab = Conn(_bob, "lab");
        ctx.Connections.AddRange(_home, _work, _mixed, _bobsLab);

        await ctx.SaveChangesAsync();

        // The token and code rows go in as SQL, naming only the columns that existed at
        // `Before`. Through the entity, EF would write every column today's model has, and
        // a later migration adding one (OP2-324's families) would break this seed.
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, owner, stored) in Rows)
        {
            var user = owner == "alice" ? _alice : _bob;
            var (tok, code, hour, five) = ("tok-" + key, "code-" + key, now.AddHours(1), now.AddMinutes(5));

            await ctx.Database.ExecuteSqlAsync($"""
                INSERT INTO oauth_tokens ("TokenHash", "UserId", "ClientId", "ConnectionScope", "IssuedAt", "ExpiresAt")
                VALUES ({tok}, {user}, 'synthetic', {stored}, {now}, {hour})
                """);
            await ctx.Database.ExecuteSqlAsync($"""
                INSERT INTO oauth_auth_codes ("Code", "ClientId", "UserId", "RedirectUri", "CodeChallenge", "ConnectionScope", "ExpiresAt")
                VALUES ({code}, 'synthetic', {user}, 'https://example.test/cb', 'synthetic', {stored}, {five})
                """);
        }
    }

    private sealed record Stored(string Key, string Scope);

    /// <summary>Read back as SQL, for the same reason the rows went in that way.</summary>
    private async Task<Dictionary<string, (string Token, string Code)>> StoredAsync()
    {
        await using var ctx = Context();
        var tokens = (await ctx.Database.SqlQuery<Stored>(
                $"""SELECT substr("TokenHash", 5) AS "Key", "ConnectionScope" AS "Scope" FROM oauth_tokens""").ToListAsync())
            .ToDictionary(t => t.Key, t => t.Scope);
        var codes = (await ctx.Database.SqlQuery<Stored>(
                $"""SELECT substr("Code", 6) AS "Key", "ConnectionScope" AS "Scope" FROM oauth_auth_codes""").ToListAsync())
            .ToDictionary(c => c.Key, c => c.Scope);
        return tokens.ToDictionary(t => t.Key, t => (t.Value, codes[t.Key]));
    }

    private static HashSet<Guid> Ids(string stored) =>
        stored.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToHashSet();

    [SkippableFact]
    public async Task Labels_become_ids_per_user_and_an_unresolvable_limit_fails_closed()
    {
        Skip.If(_unavailable is not null, _unavailable);

        await SeedAsync();
        await using (var db = Context()) await db.GetService<IMigrator>().MigrateAsync(Target);

        var after = await StoredAsync();

        // Codes and tokens alike: a refresh token lives indefinitely, so neither may be missed.
        foreach (var (key, (token, code)) in after)
            Assert.True(token == code, $"{key}: token '{token}' and code '{code}' were migrated differently");

        Assert.Equal([_home.Id], Ids(after["one-label"].Token));
        Assert.Equal([_home.Id, _work.Id], Ids(after["case-and-spaces"].Token));
        Assert.Equal([_mixed.Id], Ids(after["mixed-case-label"].Token));

        // A label that matches nothing is dropped; the rest survives.
        Assert.Equal([_home.Id], Ids(after["partly-gone"].Token));

        // The case this migration exists to get right.
        Assert.Equal(ConnectionLimit.StoredNothing, after["all-gone"].Token);
        var nothing = ConnectionLimit.FromStored(after["all-gone"].Token);
        Assert.True(nothing.IsLimited);
        Assert.False(nothing.Allows(_home.Id));
        Assert.False(nothing.Allows(_work.Id));

        // Matched against the row's OWN user: alice's "home" is nothing to bob.
        Assert.Equal(ConnectionLimit.StoredNothing, after["another-users-label"].Token);
        Assert.Equal([_bobsLab.Id], Ids(after["bobs-own"].Token));

        // Empty was all, and stays all.
        Assert.Equal("", after["empty-means-all"].Token);
        Assert.False(ConnectionLimit.FromStored(after["empty-means-all"].Token).IsLimited);
    }

    [SkippableFact]
    public async Task Rolling_back_restores_labels_and_keeps_a_limit_to_nothing_limited()
    {
        Skip.If(_unavailable is not null, _unavailable);

        await SeedAsync();
        await using (var db = Context()) await db.GetService<IMigrator>().MigrateAsync(Target);
        await using (var db = Context()) await db.GetService<IMigrator>().MigrateAsync(Before);

        var back = await StoredAsync();

        Assert.Equal("home", back["one-label"].Token);
        Assert.Equal("home\nwork", back["case-and-spaces"].Token);
        Assert.Equal("Mixed Case", back["mixed-case-label"].Token);
        Assert.Equal("", back["empty-means-all"].Token);
        Assert.NotEqual("", back["all-gone"].Token);
    }
}
