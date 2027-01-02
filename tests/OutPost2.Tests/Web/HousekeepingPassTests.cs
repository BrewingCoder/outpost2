using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OutPost2.Core.Auth;
using OutPost2.Core.Files;
using OutPost2.Infrastructure.Data;
using OutPost2.Web.Jobs;

namespace OutPost2.Tests.Web;

/// <summary>
/// OP2-329: one housekeeping pass, resolved from the app's own container exactly as the
/// background loop resolves it. Upload tickets and preview links had purges nothing called,
/// and the OAuth tables had none at all.
/// </summary>
[Trait("Category", "Integration")]
public sealed class HousekeepingPassTests : IClassFixture<FormBindingTests.Factory>
{
    private readonly FormBindingTests.Factory _factory;

    public HousekeepingPassTests(FormBindingTests.Factory factory)
    {
        _factory = factory;
        _ = factory.Server;
    }

    [SkippableFact]
    public async Task A_pass_clears_expired_upload_tickets_preview_links_and_dead_oauth_rows()
    {
        Skip.IfNot(_factory.Available, _factory.Why);
        await _factory.EnsureStubUserAsync();

        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("n");
        var clientId = "op2_hk_" + tag[..12];
        Guid user;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
            user = await db.Users.Where(u => u.GitHubUserId == 4242).Select(u => u.Id).SingleAsync();

            db.UploadTickets.Add(new UploadTicket
            {
                TokenHash = "up-old-" + tag, UserId = user, Name = "old", MaxBytes = 1, ExpiresAt = now.AddDays(-2),
            });
            db.UploadTickets.Add(new UploadTicket
            {
                TokenHash = "up-new-" + tag, UserId = user, Name = "new", MaxBytes = 1, ExpiresAt = now.AddHours(1),
            });
            db.PreviewLinks.Add(new PreviewLink
            {
                TokenHash = "pv-old-" + tag, UserId = user, Label = "old", ExpiresAt = now.AddDays(-31),
            });
            db.PreviewLinks.Add(new PreviewLink
            {
                TokenHash = "pv-new-" + tag, UserId = user, Label = "new", ExpiresAt = now.AddHours(1),
            });

            // A grant disconnected a week ago, through a client nobody has used in two months.
            db.OAuthClients.Add(new OAuthClient
            {
                ClientId = clientId, ClientName = "Stale", RedirectUris = "https://claude.ai/cb",
                CreatedAt = now.AddDays(-60),
            });
            db.OAuthTokens.Add(new OAuthToken
            {
                TokenHash = "tok-" + tag, RefreshTokenHash = "ref-" + tag, UserId = user, ClientId = clientId,
                IssuedAt = now.AddDays(-9), ExpiresAt = now.AddDays(-9).AddHours(1), FamilyId = Guid.CreateVersion7(),
                FamilyExpiresAt = now.AddDays(21), RefreshExpiresAt = now.AddDays(5), RevokedAt = now.AddDays(-7),
            });

            await db.SaveChangesAsync();
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var removed = await HousekeepingService.PassAsync(scope.ServiceProvider, now);

            Assert.True(removed.UploadTickets >= 1);
            Assert.True(removed.PreviewLinks >= 1);
            Assert.True(removed.OAuth.Tokens >= 1);
            Assert.True(removed.OAuth.Clients >= 1);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
            Assert.False(await db.UploadTickets.AnyAsync(t => t.TokenHash == "up-old-" + tag));
            Assert.True(await db.UploadTickets.AnyAsync(t => t.TokenHash == "up-new-" + tag));
            Assert.False(await db.PreviewLinks.AnyAsync(l => l.TokenHash == "pv-old-" + tag));
            Assert.True(await db.PreviewLinks.AnyAsync(l => l.TokenHash == "pv-new-" + tag));
            Assert.False(await db.OAuthTokens.AnyAsync(t => t.TokenHash == "tok-" + tag));
            Assert.False(await db.OAuthClients.AnyAsync(c => c.ClientId == clientId));
        }
    }
}
