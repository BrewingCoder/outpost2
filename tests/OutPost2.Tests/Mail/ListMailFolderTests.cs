using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OutPost2.Core.Connections;
using OutPost2.Infrastructure.Calendar;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Files;
using OutPost2.Infrastructure.Jobs;
using OutPost2.Infrastructure.Mail;
using OutPost2.Web;
using OutPost2.Web.Mcp;

namespace OutPost2.Tests.Mail;

/// <summary>
/// Reading a folder other than the Inbox (OP2-300).
/// <para>
/// Reported as "list_mail ignores the folder argument": <c>folder: "Sent Items", limit: 3</c>
/// returned the Inbox's ten newest. The cause was not a lookup that went wrong — list_mail
/// declared neither <c>folder</c> nor <c>limit</c>, and an argument a tool does not declare
/// is dropped by the SDK before the handler runs. So the tool never heard either, and its
/// hard-coded "inbox" stood. The same shape as OP2-298 on read_attachment.
/// </para>
/// <para>
/// Every call here goes through the MCP SDK's own argument binding with the JSON a client
/// sends, not through a C# call with named parameters. That is the layer where the folder
/// vanished, and a C# call would not have compiled against the old signature rather than
/// demonstrating the bug. Behind the tools sit the real Graph and Gmail providers over a
/// fake wire, so what is asserted is the request each provider actually made.
/// </para>
/// </summary>
public sealed class ListMailFolderTests
{
    private static readonly Guid User = Guid.CreateVersion7();

    // ── a fake Graph and a fake Gmail on one wire ────────────────────────────

    private sealed class Wire : HttpMessageHandler
    {
        public List<string> Graph { get; } = [];
        public List<string> Gmail { get; } = [];

        /// <summary>The Graph folder tree, in the shape <c>me/mailFolders?$expand=childFolders</c> returns.</summary>
        public string GraphFolders { get; set; } = EnglishFolders;

        /// <summary>Folder ids and well-known names Graph answers 404 for.</summary>
        public HashSet<string> GraphMissing { get; } = new(StringComparer.Ordinal);

        /// <summary>An account with no Exchange Online mailbox: every folder read is a 404 about the mailbox.</summary>
        public bool NoMailbox { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var uri = r.RequestUri!;
            if (uri.Host == "graph.microsoft.com")
            {
                var url = Uri.UnescapeDataString(uri.PathAndQuery.Replace("/v1.0/", ""));
                lock (Graph) Graph.Add(url);
                return Task.FromResult(GraphAnswer(url));
            }

            var g = Uri.UnescapeDataString(uri.PathAndQuery.Replace("/gmail/v1/users/me/", ""));
            lock (Gmail) Gmail.Add(g);
            return Task.FromResult(GmailAnswer(g));
        }

        private HttpResponseMessage GraphAnswer(string url)
        {
            if (url.StartsWith("me/mailFolders?")) return Ok(GraphFolders);

            const string prefix = "me/mailFolders/";
            if (url.StartsWith(prefix) && url.Contains("/messages"))
            {
                var folder = url[prefix.Length..url.IndexOf("/messages", StringComparison.Ordinal)];
                if (NoMailbox)
                    return Status(HttpStatusCode.NotFound,
                        """{"error":{"code":"MailboxNotEnabledForRESTAPI","message":"The mailbox is either inactive, soft-deleted, or is hosted on-premise."}}""");
                if (GraphMissing.Contains(folder))
                    return Status(HttpStatusCode.NotFound,
                        """{"error":{"code":"ErrorItemNotFound","message":"The specified object was not found in the store."}}""");

                return Ok($$$"""
                    {"value":[{"id":"m-{{{folder}}}","subject":"Kept in {{{folder}}}",
                      "from":{"emailAddress":{"name":"Pat Example","address":"pat@example.com"}},
                      "receivedDateTime":"2026-11-03T09:30:00Z","isRead":true,"hasAttachments":false,
                      "bodyPreview":"","importance":"normal"}]}
                    """);
            }

            return Status(HttpStatusCode.NotFound);
        }

        private static readonly (string Id, string Name, string Type)[] Labels =
        [
            ("INBOX", "INBOX", "system"), ("SENT", "SENT", "system"), ("DRAFT", "DRAFT", "system"),
            ("SPAM", "SPAM", "system"), ("TRASH", "TRASH", "system"), ("STARRED", "STARRED", "system"),
            ("Label_7", "Receipts", "user"), ("Label_8", "Clients", "user"), ("Label_9", "Clients/Acme", "user"),
        ];

        private static string LabelJson((string Id, string Name, string Type) l) =>
            $$"""{"id":"{{l.Id}}","name":"{{l.Name}}","type":"{{l.Type}}","messagesTotal":3,"messagesUnread":0}""";

        private static HttpResponseMessage GmailAnswer(string url)
        {
            if (url == "labels")
                return Ok($$"""{"labels":[{{string.Join(",", Labels.Select(LabelJson))}}]}""");

            if (url.StartsWith("labels/"))
            {
                var id = url["labels/".Length..];
                var l = Labels.FirstOrDefault(x => x.Id == id);
                return l.Id is null ? Status(HttpStatusCode.NotFound) : Ok(LabelJson(l));
            }

            if (url.StartsWith("messages?"))
                return Ok("""{"messages":[{"id":"g1","threadId":"g1"}],"resultSizeEstimate":1}""");

            if (url.StartsWith("messages/g1?"))
                return Ok("""
                    {"id":"g1","threadId":"g1","labelIds":["SENT"],"snippet":"","internalDate":"1762162200000",
                     "payload":{"partId":"","mimeType":"text/plain","filename":"",
                       "headers":[{"name":"From","value":"Pat Example <pat@example.com>"},{"name":"Subject","value":"From Gmail"}]}}
                    """);

            return Status(HttpStatusCode.NotFound);
        }
    }

    private const string EnglishFolders = """
        {"value":[
          {"id":"AAMkInbox","displayName":"Inbox","wellKnownName":"inbox","totalItemCount":5,"childFolderCount":1,
           "childFolders":[{"id":"AAMkInboxReceipts","displayName":"Receipts","totalItemCount":2,"childFolderCount":0}]},
          {"id":"AAMkSent","displayName":"Sent Items","wellKnownName":"sentitems","totalItemCount":16648,"childFolderCount":0},
          {"id":"AAMkOutbox","displayName":"Outbox","wellKnownName":"outbox","totalItemCount":0,"childFolderCount":0},
          {"id":"AAMkClients","displayName":"Clients","totalItemCount":0,"childFolderCount":1,
           "childFolders":[{"id":"AAMkClientsAcme","displayName":"Acme","totalItemCount":4,"childFolderCount":0}]},
          {"id":"AAMkOld","displayName":"Old","totalItemCount":0,"childFolderCount":1,
           "childFolders":[{"id":"AAMkOldAcme","displayName":"Acme","totalItemCount":9,"childFolderCount":0}]}
        ]}
        """;

    /// <summary>A mailbox whose Outlook runs in German: the display names are the mailbox's own.</summary>
    private const string GermanFolders = """
        {"value":[
          {"id":"AAMkPosteingang","displayName":"Posteingang","wellKnownName":"inbox","totalItemCount":5,"childFolderCount":0},
          {"id":"AAMkGesendet","displayName":"Gesendete Elemente","wellKnownName":"sentitems","totalItemCount":7,"childFolderCount":0},
          {"id":"AAMkEntwuerfe","displayName":"Entwürfe","wellKnownName":"drafts","totalItemCount":1,"childFolderCount":0}
        ]}
        """;

    private static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(HttpStatusCode code, string json = "{}") =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class OneClient(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private sealed class GraphTokens : IMicrosoftConnectionServiceAccessor
    {
        public Task<string?> GetAccessTokenAsync(Connection c, CancellationToken ct = default) => Task.FromResult<string?>("token");
    }

    private sealed class GoogleTokens : IGoogleTokenAccessor
    {
        public Task<string?> GetAccessTokenAsync(Connection c, CancellationToken ct = default) => Task.FromResult<string?>("token");
    }

    private static Connection Conn(string label, ProviderKind provider)
    {
        var c = new Connection
        {
            UserId = User, Label = label, Provider = provider, Instance = "x",
            AuthKind = AuthKind.OAuth2, SealedCredential = "sealed", State = ConnectionState.Active,
        };
        foreach (var name in CapabilityCatalog.DeclaredFor(provider))
            c.Capabilities.Add(new Capability { Name = name, Granted = true, Enabled = true });
        return c;
    }

    private static (MailTools Tools, Wire Wire) Build()
    {
        var wire = new Wire();
        var client = new OneClient(wire);
        IReadOnlyList<Connection> all = [Conn("work", ProviderKind.Microsoft), Conn("personal", ProviderKind.Google)];

        var router = new MailServiceRouter(
        [
            new MailService(new GraphTokens(), client, NullLogger<MailService>.Instance),
            new GmailService(new GoogleTokens(), client, NullLogger<GmailService>.Instance),
        ]);

        var (store, _) = Stub<IConnectionStore>.Create(new()
        {
            ["ListAsync"] = _ => Task.FromResult(all),
            ["FindByLabelAsync"] = a => Task.FromResult(all.FirstOrDefault(c => c.Label == (string)a[1]!)),
        });
        var (jobs, _) = Stub<IJobService>.Create([]);
        var (downloads, _) = Stub<IDownloadTicketService>.Create([]);
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("op2:uid", User.ToString())], "test")),
            },
        };

        var tools = new MailTools(http, store, router, new ItemIndex(), new SearchContinuations(),
            new AttachmentExtractor(NullLogger<AttachmentExtractor>.Instance), jobs,
            new MailboxZones([], NullLogger<MailboxZones>.Instance), downloads,
            new PublicUrls("https://op2.example"));
        return (tools, wire);
    }

    /// <summary>
    /// Calls a tool the way a client does: by name, with JSON arguments, bound by the SDK.
    /// An argument the tool does not declare is dropped here, exactly as in production.
    /// </summary>
    private static async Task<string> Call(MailTools tools, string method, string json)
    {
        var tool = McpServerTool.Create(typeof(MailTools).GetMethod(method)!, tools);
        await using var server = McpServer.Create(
            new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());

        var request = new CallToolRequestParams
        {
            Name = tool.ProtocolTool.Name,
            Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!,
        };
        var ctx = new RequestContext<CallToolRequestParams>(
            server, new JsonRpcRequest { Id = new RequestId(1), Method = "tools/call" }, request);

        var result = await tool.InvokeAsync(ctx);
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        Assert.False(result.IsError == true, text);
        return text;
    }

    private static Task<string> List(MailTools tools, string json) => Call(tools, nameof(MailTools.ListMail), json);

    private static IEnumerable<string> MessageRequests(Wire w) => w.Graph.Where(u => u.Contains("/messages"));

    // ── the report ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Sent_Items_as_list_folders_names_it_lists_sent_items_not_the_inbox()
    {
        var (tools, wire) = Build();

        var said = await List(tools, """{"connection":"work","folder":"Sent Items","limit":3}""");

        var asked = Assert.Single(MessageRequests(wire));
        Assert.StartsWith("me/mailFolders/sentitems/messages?$top=3&", asked);
        Assert.DoesNotContain(wire.Graph, u => u.Contains("mailFolders/inbox"));
        Assert.Contains("Kept in sentitems", said);

        // Said back, so an Inbox listing can never again pass for a Sent Items one.
        Assert.StartsWith("1 message in Sent Items:", said);
    }

    [Fact]
    public void The_published_schema_declares_folder_and_limit()
    {
        // The root cause, pinned at its own layer: what a client is told it may send.
        var schema = McpServerTool.Create(typeof(MailTools).GetMethod(nameof(MailTools.ListMail))!, Build().Tools)
            .ProtocolTool.InputSchema.GetProperty("properties");

        Assert.True(schema.TryGetProperty("folder", out _));
        Assert.True(schema.TryGetProperty("limit", out _));
        Assert.True(schema.TryGetProperty("count", out _));
    }

    [Fact]
    public async Task No_folder_still_means_the_inbox_and_says_so()
    {
        var (tools, wire) = Build();

        var said = await List(tools, """{"connection":"work"}""");

        Assert.StartsWith("me/mailFolders/inbox/messages?$top=10&", Assert.Single(MessageRequests(wire)));
        Assert.StartsWith("1 message in the Inbox:", said);
    }

    [Theory]
    [InlineData("""{"connection":"work","limit":3}""", 3)]
    [InlineData("""{"connection":"work","count":7}""", 7)]
    [InlineData("""{"connection":"work","count":7,"limit":2}""", 2)]
    public async Task Limit_and_count_both_set_how_many(string json, int top)
    {
        var (tools, wire) = Build();
        await List(tools, json);
        Assert.Contains($"$top={top}&", Assert.Single(MessageRequests(wire)));
    }

    // ── Graph: by well-known name, display name, path and id ─────────────────

    [Theory]
    [InlineData("inbox", "inbox")]
    [InlineData("sentitems", "sentitems")]
    [InlineData("Sent Items", "sentitems")]
    [InlineData("sent", "sentitems")]
    [InlineData("drafts", "drafts")]
    [InlineData("deleteditems", "deleteditems")]
    [InlineData("Deleted Items", "deleteditems")]
    [InlineData("trash", "deleteditems")]
    [InlineData("archive", "archive")]
    [InlineData("junkemail", "junkemail")]
    [InlineData("Junk Email", "junkemail")]
    [InlineData("SENTITEMS", "sentitems")]
    public async Task A_standard_folder_goes_to_graph_by_its_well_known_name(string folder, string wellKnown)
    {
        var (tools, wire) = Build();

        await List(tools, $$"""{"connection":"work","folder":"{{folder}}"}""");

        Assert.StartsWith($"me/mailFolders/{wellKnown}/messages?", Assert.Single(MessageRequests(wire)));
        // Graph takes these wherever it takes an id, so there is nothing to look up.
        Assert.DoesNotContain(wire.Graph, u => u.StartsWith("me/mailFolders?"));
    }

    [Theory]
    [InlineData("Receipts", "AAMkInboxReceipts", "Inbox/Receipts")]          // nested, by its own name
    [InlineData("Inbox/Receipts", "AAMkInboxReceipts", "Inbox/Receipts")]    // by path
    [InlineData("Clients/Acme", "AAMkClientsAcme", "Clients/Acme")]
    [InlineData("old/acme", "AAMkOldAcme", "Old/Acme")]                      // case is not significant
    [InlineData("AAMkClientsAcme", "AAMkClientsAcme", "Clients/Acme")]       // by id
    [InlineData("outbox", "AAMkOutbox", "Outbox")]                           // any other well-known name
    public async Task A_folder_of_your_own_is_found_by_name_path_or_id(string folder, string id, string spoken)
    {
        var (tools, wire) = Build();

        var said = await List(tools, $$"""{"connection":"work","folder":"{{folder}}"}""");

        Assert.StartsWith($"me/mailFolders/{id}/messages?", Assert.Single(MessageRequests(wire)));
        Assert.StartsWith($"1 message in {spoken}:", said);
    }

    [Theory]
    [InlineData("Gesendete Elemente", "AAMkGesendet")]
    [InlineData("Entwürfe", "AAMkEntwuerfe")]
    [InlineData("sentitems", "sentitems")]
    public async Task A_mailbox_in_another_language_is_found_by_its_own_names(string folder, string expected)
    {
        var (tools, wire) = Build();
        wire.GraphFolders = GermanFolders;

        await List(tools, $$"""{"connection":"work","folder":"{{folder}}"}""");

        Assert.StartsWith($"me/mailFolders/{expected}/messages?", Assert.Single(MessageRequests(wire)));
    }

    [Fact]
    public async Task A_graph_id_not_in_the_listing_is_passed_through_for_graph_to_judge()
    {
        // Hidden folders and very deep ones can be real without being listed.
        const string id = "AAMkADAwATM0MDAAMS1iNTcwLWI2NTEtMDACLTAwCgAuAAAAAAA1qvSyntheticFolderId0001";
        var (tools, wire) = Build();

        await List(tools, $$"""{"connection":"work","folder":"{{id}}"}""");

        Assert.StartsWith($"me/mailFolders/{id}/messages?", Assert.Single(MessageRequests(wire)));
    }

    // ── refusing, never falling back ─────────────────────────────────────────

    [Fact]
    public async Task An_unknown_folder_is_refused_by_name_and_nothing_is_listed()
    {
        var (tools, wire) = Build();

        var said = await List(tools, """{"connection":"work","folder":"Sent Itemz"}""");

        Assert.Empty(MessageRequests(wire));
        Assert.Contains("No folder called \"Sent Itemz\" in work", said);
        Assert.Contains("list_folders", said);
        Assert.DoesNotContain("Kept in", said);
    }

    [Fact]
    public async Task A_name_shared_by_two_folders_is_refused_with_both_paths()
    {
        var (tools, wire) = Build();

        var said = await List(tools, """{"connection":"work","folder":"Acme"}""");

        Assert.Empty(MessageRequests(wire));
        Assert.Contains("Clients/Acme", said);
        Assert.Contains("Old/Acme", said);
        Assert.Contains("full path", said);
    }

    [Theory]
    [InlineData("archive")]                                                               // a mailbox with no Archive
    [InlineData("AAMkADAwATM0MDAAMS1iNTcwLWI2NTEtMDACLTAwCgAuAAAAAAA1qvSyntheticGoneId0002")]  // an id that is gone
    public async Task A_folder_graph_says_is_not_there_is_refused_not_swapped(string folder)
    {
        var (tools, wire) = Build();
        wire.GraphMissing.Add(folder);

        var said = await List(tools, $$"""{"connection":"work","folder":"{{folder}}"}""");

        Assert.Contains($"No folder called \"{folder}\" in work", said);
        Assert.Contains("list_folders", said);
        Assert.DoesNotContain(wire.Graph, u => u.Contains("mailFolders/inbox"));
        Assert.DoesNotContain("404", said);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sentitems")]
    public async Task A_404_about_the_mailbox_is_not_called_a_missing_folder(string? folder)
    {
        // MailboxNotEnabledForRESTAPI is a 404 too, for the Inbox as much as anything else.
        // "No folder called inbox" would send the caller to list_folders for nothing.
        var (tools, wire) = Build();
        wire.NoMailbox = true;

        var said = await List(tools, folder is null
            ? """{"connection":"work"}"""
            : $$"""{"connection":"work","folder":"{{folder}}"}""");

        Assert.DoesNotContain("No folder called", said);
        Assert.Contains("work", said);
    }

    [Fact]
    public async Task Across_every_mailbox_a_missing_folder_is_noted_for_that_one_only()
    {
        // Outbox is a Graph folder and not a Gmail label.
        var (tools, wire) = Build();

        var said = await List(tools, """{"connection":"all","folder":"Outbox"}""");

        Assert.Contains("Kept in AAMkOutbox", said);
        Assert.Contains("Note: No label called \"Outbox\" in personal", said);
        Assert.DoesNotContain(wire.Gmail, u => u.StartsWith("messages?"));
    }

    // ── Gmail: system labels and user labels ─────────────────────────────────

    [Theory]
    [InlineData("Sent Items", "SENT")]
    [InlineData("sent", "SENT")]
    [InlineData("SENT", "SENT")]
    [InlineData("sentitems", "SENT")]
    [InlineData("drafts", "DRAFT")]
    [InlineData("DRAFT", "DRAFT")]
    [InlineData("trash", "TRASH")]
    [InlineData("deleteditems", "TRASH")]
    [InlineData("spam", "SPAM")]
    [InlineData("junkemail", "SPAM")]
    [InlineData("INBOX", "INBOX")]
    [InlineData("Receipts", "Label_7")]
    [InlineData("Clients/Acme", "Label_9")]
    [InlineData("acme", "Label_9")]
    public async Task On_gmail_a_folder_is_a_label(string folder, string label)
    {
        var (tools, wire) = Build();

        await List(tools, $$"""{"connection":"personal","folder":"{{folder}}","limit":4}""");

        var asked = Assert.Single(wire.Gmail, u => u.StartsWith("messages?"));
        Assert.Equal($"messages?maxResults=4&labelIds={label}", asked);
    }

    [Fact]
    public async Task On_gmail_an_unknown_label_is_refused_in_gmails_words()
    {
        var (tools, wire) = Build();

        var said = await List(tools, """{"connection":"personal","folder":"Taxes"}""");

        Assert.DoesNotContain(wire.Gmail, u => u.StartsWith("messages?"));
        Assert.Contains("No label called \"Taxes\" in personal", said);
        Assert.Contains("list_folders", said);
    }

    // ── search_mail takes a folder the same way ──────────────────────────────

    [Theory]
    [InlineData("sentitems", "sentitems")]
    [InlineData("deleteditems", "deleteditems")]
    [InlineData("junkemail", "junkemail")]
    [InlineData("outbox", "AAMkOutbox")]
    public async Task Search_takes_graphs_own_folder_names(string folder, string expected)
    {
        // Before OP2-300 these fell through to a lookup by display name, where no folder is
        // called "sentitems", and were refused as missing.
        var (tools, wire) = Build();

        var said = await Call(tools, nameof(MailTools.SearchMail),
            $$"""{"query":"invoice","connection":"work","folder":"{{folder}}"}""");

        Assert.Contains(wire.Graph, u => u.StartsWith($"me/mailFolders/{expected}/messages?"));
        Assert.Contains($"Kept in {expected}", said);
    }

    [Fact]
    public async Task Search_in_an_unknown_folder_is_refused_and_points_at_list_folders()
    {
        var (tools, wire) = Build();

        var said = await Call(tools, nameof(MailTools.SearchMail),
            """{"query":"invoice","connection":"work","folder":"Sent Itemz"}""");

        Assert.Empty(MessageRequests(wire));
        Assert.Contains("No folder called \"Sent Itemz\" in work", said);
        Assert.Contains("list_folders", said);
    }
}
