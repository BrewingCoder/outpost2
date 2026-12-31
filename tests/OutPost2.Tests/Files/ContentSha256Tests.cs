using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OutPost2.Core.Files;
using OutPost2.Core.Users;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Data;
using OutPost2.Infrastructure.Files;
using OutPost2.Infrastructure.Jobs;
using OutPost2.Infrastructure.Mail;
using OutPost2.Web.Files;
using OutPost2.Web.Files.Internal;

namespace OutPost2.Tests.Files;

/// <summary>
/// The optional <c>X-Content-SHA256</c> header on <c>PUT /files/stage/{token}</c> (OP2-307,
/// for the desktop extension in OP2-308): present and wrong is a 400 with nothing kept,
/// malformed is a 400, absent changes nothing.
/// <para>
/// The endpoint tests run the real endpoint on a test server, with the ticket and staging
/// services standing in. The staging stand-in reads the body to its end before it keeps
/// anything, which is what the real one does — and the last test proves that on the real
/// one, against Postgres.
/// </para>
/// </summary>
public sealed class ContentSha256Tests
{
    private static readonly byte[] Body = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 13))];
    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    // ── the header's value ──────────────────────────────────────────────────

    [Fact]
    public void A_lower_case_hex_digest_is_read_and_upper_case_is_forgiven()
    {
        var hex = Hex(Body);
        Assert.Equal(SHA256.HashData(Body), Sha256CheckedStream.Parse(hex));
        Assert.Equal(SHA256.HashData(Body), Sha256CheckedStream.Parse(hex.ToUpperInvariant()));
        Assert.Equal(SHA256.HashData(Body), Sha256CheckedStream.Parse($"  {hex} "));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zz00000000000000000000000000000000000000000000000000000000000000")]   // 64, not hex
    [InlineData("00000000000000000000000000000000000000000000000000000000000000000")]  // 65
    [InlineData("sha256=0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]                         // base64 of 32 bytes
    public void Anything_but_64_hex_digits_is_not_a_digest(string header)
    {
        Assert.Null(Sha256CheckedStream.Parse(header));
    }

    // ── the stream ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_matching_body_passes_through_untouched()
    {
        await using var s = new Sha256CheckedStream(new MemoryStream(Body), SHA256.HashData(Body));
        using var copy = new MemoryStream();
        await s.CopyToAsync(copy);
        Assert.Equal(Body, copy.ToArray());
    }

    [Fact]
    public async Task A_different_body_throws_at_its_end_and_not_before()
    {
        var other = (byte[])Body.Clone();
        other[^1] ^= 0xFF;
        await using var s = new Sha256CheckedStream(new MemoryStream(other), SHA256.HashData(Body));

        var buffer = new byte[other.Length];
        var read = 0;
        while (read < other.Length) read += await s.ReadAsync(buffer.AsMemory(read));   // every byte, no throw yet

        await Assert.ThrowsAsync<ContentHashMismatchException>(async () => await s.ReadAsync(new byte[16]));
    }

    [Fact]
    public void An_empty_read_buffer_is_not_mistaken_for_the_end()
    {
        using var s = new Sha256CheckedStream(new MemoryStream(Body), SHA256.HashData(Body));
        Assert.Equal(0, s.Read(Span<byte>.Empty));   // would throw if taken as the end
        using var copy = new MemoryStream();
        s.CopyTo(copy);
        Assert.Equal(Body, copy.ToArray());
    }

    // ── the endpoint ────────────────────────────────────────────────────────

    private const string GoodToken = "good-ticket";

    /// <summary>Holds what the endpoint kept and whether the ticket was spent.</summary>
    private sealed class World
    {
        public List<byte[]> Kept { get; } = [];
        public int Redeemed { get; set; }
        public int UploadCalls { get; set; }
    }

    private static async Task<(HttpClient Client, World World, IAsyncDisposable App)> EndpointAsync()
    {
        var world = new World();

        var (tickets, _) = Stub<IUploadTicketService>.Create(new()
        {
            ["RedeemAsync"] = a =>
            {
                if ((string)a[0]! != GoodToken) return Task.FromResult<UploadTicket?>(null);
                world.Redeemed++;
                return Task.FromResult<UploadTicket?>(new UploadTicket
                {
                    TokenHash = "h", UserId = Guid.Empty, Name = "shot", FileName = "shot.png",
                    MaxBytes = 1_000_000, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
                });
            },
            ["RecordAsync"] = _ => Task.CompletedTask,
        });

        var (staging, _) = Stub<IStagingService>.Create(new()
        {
            ["UploadAsync"] = a => Task.Run(async () =>
            {
                world.UploadCalls++;
                // As the real service does: the whole body first, then keep it.
                using var buffer = new MemoryStream();
                await ((Stream)a[4]!).CopyToAsync(buffer, (CancellationToken)a[5]!);
                world.Kept.Add(buffer.ToArray());
                return new StagedFile
                {
                    UserId = (Guid)a[0]!, Name = (string)a[1]!, FileName = (string)a[2]!, ContentType = (string)a[3]!,
                    SizeBytes = buffer.Length, StorageKey = "k", ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                    Sha256 = Convert.ToHexString(SHA256.HashData(buffer.ToArray())),   // upper case, as stored
                };
            }),
        });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(tickets);
        builder.Services.AddSingleton(staging);
        builder.Services.AddSingleton(Stub<IDownloadTicketService>.Create([]).Proxy);
        builder.Services.AddSingleton(Stub<IConnectionStore>.Create([]).Proxy);
        builder.Services.AddSingleton(Stub<IMailService>.Create([]).Proxy);
        builder.Services.AddSingleton(Stub<OutPost2.Infrastructure.Issues.IYouTrackService>.Create([]).Proxy);
        builder.Services.AddSingleton(Stub<IJobService>.Create([]).Proxy);

        var app = builder.Build();
        app.MapFileEndpoints();
        await app.StartAsync();

        return (app.GetTestClient(), world, app);
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string? sha, string token = GoodToken)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"/files/stage/{token}") { Content = new ByteArrayContent(Body) };
        req.Content.Headers.ContentType = new("image/png");
        if (sha is not null) req.Headers.TryAddWithoutValidation(FileEndpoints.ContentSha256Header, sha);
        return await client.SendAsync(req);
    }

    [Fact]
    public async Task Without_the_header_an_upload_is_staged_as_before()
    {
        var (client, world, app) = await EndpointAsync();
        await using var _ = app;

        using var resp = await PutAsync(client, sha: null);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(Body, Assert.Single(world.Kept));
    }

    [Fact]
    public async Task A_matching_digest_is_staged()
    {
        var (client, world, app) = await EndpointAsync();
        await using var _ = app;

        using var resp = await PutAsync(client, Hex(Body));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(Body, Assert.Single(world.Kept));

        // The server's own digest comes back, in the header's case, for the sender to compare.
        Assert.Contains($"\"sha256\":\"{Hex(Body)}\"", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_digest_that_does_not_match_is_refused_and_nothing_is_kept()
    {
        var (client, world, app) = await EndpointAsync();
        await using var _ = app;

        using var resp = await PutAsync(client, Hex([1, 2, 3]));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.Contains("does not match the SHA-256", text);
        Assert.Contains("not kept", text);
        Assert.Empty(world.Kept);
        Assert.Equal(1, world.Redeemed);   // a body was read, so the ticket is spent
    }

    [Theory]
    [InlineData("not-a-digest")]
    [InlineData("0000")]
    public async Task A_malformed_digest_is_refused_without_reading_the_body(string sha)
    {
        var (client, world, app) = await EndpointAsync();
        await using var _ = app;

        using var resp = await PutAsync(client, sha);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("64 hex digits", await resp.Content.ReadAsStringAsync());
        Assert.Equal(0, world.UploadCalls);
        Assert.Empty(world.Kept);

        // Claimed first, like everything else on this endpoint, and the reply says so.
        Assert.Equal(1, world.Redeemed);
        Assert.Contains("link is spent", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_unknown_token_gets_the_same_403_whatever_digest_comes_with_it()
    {
        var (client, world, app) = await EndpointAsync();
        await using var _ = app;

        using var malformed = await PutAsync(client, "garbage", token: "guessed");
        using var wrong = await PutAsync(client, Hex([9]), token: "guessed");

        Assert.Equal(HttpStatusCode.Forbidden, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Empty(world.Kept);
    }

    // ── the real staging service keeps nothing on a mismatch ────────────────

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task The_real_staging_service_stores_no_object_and_no_row_when_the_digest_fails()
    {
        const string admin = "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";
        var dbName = "op2_sha_" + Guid.NewGuid().ToString("n")[..12];

        try
        {
            await using (var a = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(admin).Options))
                await a.Database.ExecuteSqlRawAsync($"CREATE DATABASE {dbName}");
        }
        catch (Exception ex) { Skip.If(true, $"Postgres unavailable: {ex.Message}"); }

        try
        {
            await using var db = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>()
                .UseNpgsql(admin.Replace("Database=postgres", $"Database={dbName}")).Options);
            await db.Database.MigrateAsync();

            var user = new User { GitHubUserId = 31, GitHubLogin = "sha" };
            db.Users.Add(user);
            await db.SaveChangesAsync();

            var (store, storeStub) = Stub<IObjectStore>.Create(new()
            {
                ["PutAsync"] = _ => Task.CompletedTask,
            });
            var staging = new StagingService(db, store,
                Microsoft.Extensions.Options.Options.Create(new StorageOptions { PerUserQuotaBytes = 1_000_000 }),
                NullLogger<StagingService>.Instance);

            await using var body = new Sha256CheckedStream(new MemoryStream(Body), SHA256.HashData([1, 2, 3]));
            await Assert.ThrowsAsync<ContentHashMismatchException>(() =>
                staging.UploadAsync(user.Id, "shot", "shot.png", "image/png", body));

            Assert.Equal(0, storeStub.Count("PutAsync"));
            Assert.Equal(0, await db.StagedFiles.CountAsync());

            // And the same service with a matching digest does store it, so the zero above is
            // the check and not a harness that never stores anything.
            await using var good = new Sha256CheckedStream(new MemoryStream(Body), SHA256.HashData(Body));
            var staged = await staging.UploadAsync(user.Id, "shot", "shot.png", "image/png", good);
            Assert.Equal(Body.Length, staged.SizeBytes);
            Assert.Equal(1, storeStub.Count("PutAsync"));
        }
        finally
        {
            await using var a = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(admin).Options);
            await a.Database.ExecuteSqlRawAsync($"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)");
        }
    }
}
