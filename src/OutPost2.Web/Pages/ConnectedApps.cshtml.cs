using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OutPost2.Core.Auth;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Connections;
using OutPost2.Web.Connections;

namespace OutPost2.Web.Pages;

/// <summary>
/// What currently holds a token to this account, and the means to cut it off.
/// <para>
/// This did not exist. Everything needed for it did — tokens are listed, revocation is
/// immediate and already tested — but with no page, connecting Claude was a one-way door
/// from the browser's point of view. A consent screen that cannot point at a way to
/// undo the consent is only telling half the story.
/// </para>
/// </summary>
[Authorize]
public class ConnectedAppsModel(IOAuthService oauth, IConnectionStore store) : PageModel
{
    public IReadOnlyList<OAuthToken> Tokens { get; private set; } = [];

    /// <summary>The user's connections by id, so a limit can be shown by today's names.</summary>
    public IReadOnlyDictionary<Guid, string> Names { get; private set; } = new Dictionary<Guid, string>();

    public async Task OnGetAsync()
    {
        Tokens = await oauth.ListTokensAsync(User.UserId());
        Names = (await store.ListAsync(User.UserId())).ToDictionary(c => c.Id, c => c.Label);
    }

    /// <summary>
    /// What a token can reach, in words (OP2-323). By the connection's CURRENT name, because
    /// the limit is held by id: a rename changes what this says, not what the app can reach.
    /// A connection deleted since consent is said as such rather than silently dropped, so
    /// "limited to two" never reads as "limited to one" with no explanation.
    /// </summary>
    public static string Reach(ConnectionLimit limit, IReadOnlyDictionary<Guid, string> names)
    {
        if (!limit.IsLimited) return "Can reach every connection, including ones added later.";
        if (limit.Ids.Count == 0) return "Can't reach any connection — the ones it was allowed no longer exist.";

        var parts = limit.Ids
            .Select(id => names.TryGetValue(id, out var label) ? $"“{label}”" : "(removed connection)")
            .OrderBy(p => p.StartsWith('('))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase);

        return $"Limited to {string.Join(", ", parts)}.";
    }

    public static string Ago(DateTimeOffset t) => ConnectionsModel.Ago(t);
}
