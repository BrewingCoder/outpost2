using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OutPost2.Core.Auth;
using OutPost2.Core.Connections;
using OutPost2.Infrastructure.Connections;
using OutPost2.Web.Mcp;
using OutPost2.Web.Pages;

namespace OutPost2.Tests.Connections;

/// <summary>
/// The pieces of OP2-323 that need no database: the limit's representation, the store
/// decorator that enforces it, how the consent form becomes a limit, and the words used.
/// The end-to-end proof is <c>ConnectionLimitFlowTests</c>.
/// </summary>
public sealed class ConnectionLimitTests
{
    private static readonly Guid User = Guid.CreateVersion7();

    private static Connection Conn(string label, ProviderKind provider = ProviderKind.YouTrack) => new()
    {
        UserId = User,
        Label = label,
        Provider = provider,
        Instance = $"https://{label}.example.test",
        AuthKind = AuthKind.PersonalAccessToken,
        SealedCredential = "",
        State = ConnectionState.Active,
        Capabilities = [new Capability { Name = Capabilities.IssuesRead, Granted = true, Enabled = true }],
    };

    private sealed class FixedLimit(ConnectionLimit limit) : IConnectionLimitSource
    {
        public ConnectionLimit Current { get; set; } = limit;
    }

    // ── the representation ──────────────────────────────────────────────────

    [Fact]
    public void Stored_forms_round_trip_and_empty_is_the_only_spelling_of_all()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();

        Assert.Equal("", ConnectionLimit.All.ToStored());
        Assert.Equal(ConnectionLimit.StoredNothing, ConnectionLimit.Nothing.ToStored());

        var some = ConnectionLimit.FromStored(ConnectionLimit.Only([a, b]).ToStored());
        Assert.True(some.IsLimited);
        Assert.True(some.Allows(a));
        Assert.True(some.Allows(b));
        Assert.False(some.Allows(Guid.CreateVersion7()));

        Assert.False(ConnectionLimit.FromStored("").IsLimited);
        Assert.False(ConnectionLimit.FromStored(null).IsLimited);
        Assert.False(ConnectionLimit.FromStored(" \n ").IsLimited);
    }

    [Theory]
    [InlineData("home")]                    // a label left by an older build
    [InlineData("home\nwork")]
    [InlineData("none")]
    [InlineData("not-a-guid, either")]
    public void A_stored_value_with_no_ids_in_it_is_a_limit_to_nothing_never_all(string stored)
    {
        var limit = ConnectionLimit.FromStored(stored);

        Assert.True(limit.IsLimited);
        Assert.Empty(limit.Ids);
        Assert.False(limit.Allows(Guid.CreateVersion7()));
    }

    [Fact]
    public void A_missing_claim_is_nothing_and_only_the_word_all_is_all()
    {
        Assert.True(ConnectionLimit.FromClaim(null).IsLimited);
        Assert.True(ConnectionLimit.FromClaim("").IsLimited);
        Assert.False(ConnectionLimit.FromClaim(ConnectionLimit.ClaimAll).IsLimited);

        var a = Guid.CreateVersion7();
        var round = ConnectionLimit.FromClaim(ConnectionLimit.Only([a]).ToClaim());
        Assert.True(round.Allows(a));
        Assert.False(round.Allows(Guid.CreateVersion7()));

        Assert.True(ConnectionLimit.FromClaim(ConnectionLimit.Nothing.ToClaim()).IsLimited);
    }

    // ── where the limit comes from ──────────────────────────────────────────

    private static RequestConnectionLimit Source(HttpContext? ctx) =>
        new(new HttpContextAccessor { HttpContext = ctx });

    private static ClaimsPrincipal Mcp(string? claim)
    {
        var id = new ClaimsIdentity(McpBearerMiddleware.AuthenticationType);
        if (claim is not null) id.AddClaim(new Claim(McpBearerMiddleware.LimitClaim, claim));
        return new ClaimsPrincipal(id);
    }

    [Fact]
    public void Only_an_mcp_principal_is_limited_and_one_without_the_claim_reaches_nothing()
    {
        // No request: a job, a background service.
        Assert.False(Source(null).Current.IsLimited);

        // A cookie-signed page.
        var cookie = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity("Cookies")) };
        Assert.False(Source(cookie).Current.IsLimited);

        // An MCP principal that somehow lacks the claim fails closed.
        Assert.True(Source(new DefaultHttpContext { User = Mcp(null) }).Current.IsLimited);
        Assert.Empty(Source(new DefaultHttpContext { User = Mcp(null) }).Current.Ids);

        var a = Guid.CreateVersion7();
        var limited = Source(new DefaultHttpContext { User = Mcp(ConnectionLimit.Only([a]).ToClaim()) }).Current;
        Assert.True(limited.Allows(a));
        Assert.False(limited.Allows(Guid.CreateVersion7()));
    }

    [Fact]
    public void Work_outliving_its_request_keeps_the_limit_it_started_with()
    {
        var a = Guid.CreateVersion7();
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = Mcp(ConnectionLimit.Only([a]).ToClaim()) },
        };
        var source = new RequestConnectionLimit(accessor);

        Assert.True(source.Current.IsLimited);

        accessor.HttpContext = null;   // the request has finished
        Assert.True(source.Current.IsLimited);
        Assert.False(source.Current.Allows(Guid.CreateVersion7()));
    }

    // ── the decorator ───────────────────────────────────────────────────────

    private static (LimitedConnectionStore Store, Stub<IConnectionStore> Inner, Connection In, Connection Out) Limited()
    {
        var inside = Conn("home");
        var outside = Conn("work");

        var (inner, stub) = Stub<IConnectionStore>.Create(new()
        {
            ["ListAsync"] = _ => Task.FromResult<IReadOnlyList<Connection>>([inside, outside]),
            ["FindByLabelAsync"] = args => Task.FromResult<Connection?>(
                (string)args[1]! == "home" ? inside : outside),
            ["GetAsync"] = args => Task.FromResult<Connection?>((Guid)args[1]! == inside.Id ? inside : outside),
            ["GetCredentialAsync"] = _ => Task.FromResult<string?>("synthetic-credential"),
            ["TouchAsync"] = _ => Task.CompletedTask,
        });

        return (new LimitedConnectionStore(inner, new FixedLimit(ConnectionLimit.Only([inside.Id]))), stub, inside, outside);
    }

    [Fact]
    public async Task Reads_hand_out_only_allowed_connections()
    {
        var (store, inner, inside, outside) = Limited();

        var all = await store.ListAsync(User);
        Assert.Equal([inside], all);
        Assert.True(LimitedConnections.AreLimited(all));

        Assert.Same(inside, await store.GetAsync(User, inside.Id));
        Assert.Null(await store.GetAsync(User, outside.Id));

        // An out-of-limit id is not even looked up.
        Assert.Equal(1, inner.Count("GetAsync"));

        Assert.Same(inside, await store.FindByLabelAsync(User, "home"));
        Assert.Null(await store.FindByLabelAsync(User, "work"));
    }

    [Fact]
    public async Task A_label_is_resolved_first_and_the_id_checked_after()
    {
        // "home" now names the OTHER connection — what a rename would do.
        var inside = Conn("home");
        var renamedOnto = Conn("home");
        var (inner, _) = Stub<IConnectionStore>.Create(new()
        {
            ["FindByLabelAsync"] = _ => Task.FromResult<Connection?>(renamedOnto),
        });
        var store = new LimitedConnectionStore(inner, new FixedLimit(ConnectionLimit.Only([inside.Id])));

        Assert.Null(await store.FindByLabelAsync(User, "home"));
    }

    [Fact]
    public async Task Per_connection_operations_refuse_a_connection_outside_the_limit()
    {
        var (store, inner, inside, outside) = Limited();

        Assert.Equal("synthetic-credential", await store.GetCredentialAsync(inside));
        await Assert.ThrowsAsync<ConnectionOutOfLimitException>(() => store.GetCredentialAsync(outside));
        await Assert.ThrowsAsync<ConnectionOutOfLimitException>(() => store.TouchAsync(outside.Id));

        Assert.Equal(1, inner.Count("GetCredentialAsync"));
        Assert.Equal(0, inner.Count("TouchAsync"));
    }

    /// <summary>
    /// Every method on the interface, called under a limit against a connection outside it.
    /// Each must either filter it out or refuse — never pass it to the real store. A method
    /// added to the interface later is covered without anyone remembering to add it here.
    /// </summary>
    [Fact]
    public async Task No_method_on_the_store_lets_an_out_of_limit_connection_through()
    {
        var (store, inner, _, outside) = Limited();
        var filtered = new HashSet<string> { "ListAsync", "GetAsync", "FindByLabelAsync" };

        foreach (var method in typeof(IConnectionStore).GetMethods())
        {
            var args = method.GetParameters().Select(p => Arg(p, outside)).ToArray();

            object? result = null;
            try
            {
                var task = (Task)method.Invoke(store, args)!;
                await task;
                result = task.GetType().GetProperty("Result")?.GetValue(task);
            }
            catch (ConnectionOutOfLimitException) { continue; }
            catch (TargetInvocationException e) when (e.InnerException is ConnectionOutOfLimitException) { continue; }

            Assert.True(filtered.Contains(method.Name), $"{method.Name} ran under a limit against an out-of-limit connection");
            Assert.False(result is Connection c && c.Id == outside.Id, $"{method.Name} handed out the out-of-limit connection");
            Assert.False(result is IEnumerable<Connection> cs && cs.Any(c => c.Id == outside.Id),
                $"{method.Name} listed the out-of-limit connection");
        }

        // Nothing but the reads ever reached the real store.
        lock (inner.Calls)
            Assert.All(inner.Calls, c => Assert.Contains(c.Name, filtered));
    }

    private static object? Arg(ParameterInfo p, Connection target) => p.ParameterType switch
    {
        var t when t == typeof(Guid) => p.Name == "userId" ? User : target.Id,
        var t when t == typeof(Connection) => target,
        var t when t == typeof(string) => target.Label,
        var t when t == typeof(ProviderKind) => target.Provider,
        var t when t == typeof(AuthKind) => target.AuthKind,
        var t when t == typeof(ConnectionState) => ConnectionState.Active,
        var t when t == typeof(bool) => true,
        var t when t == typeof(DateTimeOffset?) => null,
        var t when t == typeof(IEnumerable<Capability>) => Array.Empty<Capability>(),
        var t when t == typeof(Func<Guid, string>) => (Func<Guid, string>)(_ => ""),
        var t when t == typeof(CancellationToken) => CancellationToken.None,
        _ => p.HasDefaultValue ? p.DefaultValue
            : throw new NotSupportedException($"No test value for {p.ParameterType.Name} {p.Name}; add one."),
    };

    [Fact]
    public async Task Without_a_limit_everything_passes_through_untouched()
    {
        var inside = Conn("home");
        var outside = Conn("work");
        IReadOnlyList<Connection> list = [inside, outside];
        var (inner, stub) = Stub<IConnectionStore>.Create(new()
        {
            ["ListAsync"] = _ => Task.FromResult(list),
            ["RenameAsync"] = _ => Task.CompletedTask,
        });
        var store = new LimitedConnectionStore(inner, new FixedLimit(ConnectionLimit.All));

        var all = await store.ListAsync(User);
        Assert.Same(list, all);
        Assert.False(LimitedConnections.AreLimited(all));

        await store.RenameAsync(User, outside.Id, "elsewhere");
        Assert.Equal(1, stub.Count("RenameAsync"));
    }

    [Fact]
    public async Task The_limit_is_read_per_call_not_when_the_store_was_built()
    {
        var inside = Conn("home");
        var outside = Conn("work");
        var (inner, _) = Stub<IConnectionStore>.Create(new()
        {
            ["ListAsync"] = _ => Task.FromResult<IReadOnlyList<Connection>>([inside, outside]),
        });
        var source = new FixedLimit(ConnectionLimit.All);
        var store = new LimitedConnectionStore(inner, source);

        Assert.Equal(2, (await store.ListAsync(User)).Count);

        source.Current = ConnectionLimit.Only([inside.Id]);
        Assert.Equal([inside], await store.ListAsync(User));
    }

    // ── what the consent form means ─────────────────────────────────────────

    [Fact]
    public void The_consent_form_must_choose_and_only_the_users_own_ids_count()
    {
        var home = Conn("home");
        var work = Conn("work");
        IReadOnlyList<Connection> owned = [home, work];

        Assert.False(OAuthEndpoints.ConsentedLimit("all", [], owned).Limit!.IsLimited);

        var some = OAuthEndpoints.ConsentedLimit("some", [home.Id.ToString()], owned).Limit!;
        Assert.True(some.Allows(home.Id));
        Assert.False(some.Allows(work.Id));

        // Nothing chosen, nothing ticked, a stranger's id, labels, or both answers at once:
        // each is sent back, and none of them is "all".
        Assert.Null(OAuthEndpoints.ConsentedLimit(null, [], owned).Limit);
        Assert.Null(OAuthEndpoints.ConsentedLimit("some", [], owned).Limit);
        Assert.Null(OAuthEndpoints.ConsentedLimit("some", [Guid.CreateVersion7().ToString()], owned).Limit);
        Assert.Null(OAuthEndpoints.ConsentedLimit("some", ["home"], owned).Limit);
        Assert.Null(OAuthEndpoints.ConsentedLimit("all", [home.Id.ToString()], owned).Limit);
        Assert.True(OAuthEndpoints.ConsentProblems.ContainsKey(OAuthEndpoints.ConsentedLimit(null, [], owned).Problem!));
    }

    // ── the words ───────────────────────────────────────────────────────────

    [Fact]
    public void A_limited_app_hears_the_same_refusal_for_an_unknown_name_and_an_out_of_limit_one()
    {
        var home = Conn("home");
        var canUse = new LimitedConnections([home]);

        var outOfLimit = ConnectionResolver.Resolve(canUse, Capabilities.IssuesRead, "work", isWrite: false);
        var unknown = ConnectionResolver.Resolve(canUse, Capabilities.IssuesRead, "no-such", isWrite: false);

        Assert.Equal("That connection isn't available to this app. It can use: home.", outOfLimit.SpokenSummary);
        Assert.Equal(outOfLimit.SpokenSummary, unknown.SpokenSummary);

        // The owner still hears the plain version, name and all.
        var owner = ConnectionResolver.Resolve([home], Capabilities.IssuesRead, "work", isWrite: false);
        Assert.Equal("No connection called work. You have home.", owner.SpokenSummary);
    }

    [Fact]
    public void A_limited_app_with_nothing_that_can_do_it_is_not_told_nothing_is_set_up()
    {
        var none = ConnectionResolver.Resolve(new LimitedConnections([]), Capabilities.MailRead, null, isWrite: false);
        Assert.Equal("None of the connections this app can use can do that.", none.SpokenSummary);

        var named = ConnectionResolver.Resolve(new LimitedConnections([]), Capabilities.MailRead, "work", isWrite: false);
        Assert.StartsWith(LimitedConnections.NotAvailable, named.SpokenSummary);
        Assert.DoesNotContain("work", named.SpokenSummary);
    }

    [Fact]
    public void Narrowing_a_limited_list_keeps_it_limited()
    {
        var limited = new LimitedConnections([Conn("home"), Conn("mail", ProviderKind.Microsoft)]);
        var narrowed = limited.Narrow(c => c.Provider == ProviderKind.YouTrack);

        Assert.True(LimitedConnections.AreLimited(narrowed));
        Assert.Single(narrowed);
        Assert.False(LimitedConnections.AreLimited(((IReadOnlyList<Connection>)[Conn("home")]).Narrow(_ => true)));
    }

    [Fact]
    public void Connected_apps_shows_current_names_and_says_when_one_has_gone()
    {
        var home = Guid.CreateVersion7();
        var gone = Guid.CreateVersion7();
        var names = new Dictionary<Guid, string> { [home] = "house" };

        Assert.Equal("Limited to “house”, (removed connection).",
            ConnectedAppsModel.Reach(ConnectionLimit.Only([gone, home]), names));
        Assert.Contains("every connection, including ones added later",
            ConnectedAppsModel.Reach(ConnectionLimit.All, names));
        Assert.Contains("Can't reach any connection", ConnectedAppsModel.Reach(ConnectionLimit.Nothing, names));
    }
}
