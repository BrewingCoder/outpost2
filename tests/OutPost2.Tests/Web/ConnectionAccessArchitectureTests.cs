using System.Reflection;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Web;

/// <summary>
/// A Claude app's connection limit is enforced in one place: the <see cref="IConnectionStore"/>
/// the container hands out (OP2-323). These fail if code grows a way to reach connections
/// that goes around it.
/// </summary>
public sealed class ConnectionAccessArchitectureTests
{
    private static readonly Type[] Bypasses =
        [typeof(OutPostDbContext), typeof(ConnectionStore), typeof(SerialisedConnectionStore)];

    [Fact]
    public void No_tool_takes_anything_that_reads_connections_around_the_limited_store()
    {
        var tools = typeof(OutPost2.Web.Mcp.MailTools).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .ToList();

        Assert.NotEmpty(tools);

        foreach (var tool in tools)
        foreach (var ctor in tool.GetConstructors())
        foreach (var p in ctor.GetParameters())
            Assert.False(Bypasses.Contains(p.ParameterType) || p.ParameterType.Name.StartsWith("IDbContextFactory", StringComparison.Ordinal),
                $"{tool.Name} takes {p.ParameterType.Name} {p.Name}: MCP tools reach connections only through IConnectionStore");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OutPost2.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not find the repository root.");
    }

    [Fact]
    public void Nothing_in_the_mcp_layer_touches_the_database_directly()
    {
        var mcp = Path.Combine(RepoRoot(), "src", "OutPost2.Web", "Mcp");

        foreach (var file in Directory.EnumerateFiles(mcp, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.False(text.Contains("OutPostDbContext", StringComparison.Ordinal),
                $"{Path.GetFileName(file)} uses OutPostDbContext; tools go through IConnectionStore");
            Assert.False(Regex.IsMatch(text, @"\bnew\s+(Serialised)?ConnectionStore\s*\("),
                $"{Path.GetFileName(file)} builds its own connection store");
        }
    }

    /// <summary>
    /// The places allowed to query the connections table themselves, and why each is safe.
    /// Anything new has to earn a line here.
    /// </summary>
    private static readonly Dictionary<string, string> DirectQueriesAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        [Path.Combine("src", "OutPost2.Infrastructure", "Connections", "ConnectionStore.cs")] =
            "the store itself, underneath the limit",
        [Path.Combine("src", "OutPost2.Infrastructure", "Data", "OutPostDbContext.cs")] =
            "where the table is declared",
        [Path.Combine("src", "OutPost2.Web", "Jobs", "JobRunner.cs")] =
            "background worker, no request; a job carries the one connection id it was minted with",
        [Path.Combine("src", "OutPost2.Web", "Code", "RepoNameEndpoints.cs")] =
            "cookie-signed settings page, checks ownership only",
        [Path.Combine("src", "OutPost2.Infrastructure", "Security", "LegacyCredentialUpgrader.cs")] =
            "startup re-seal pass (OP2-331), no request; rewrites SealedCredential in place and returns nothing",
    };

    [Fact]
    public void Only_known_places_query_the_connections_table_directly()
    {
        var root = RepoRoot();

        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\b(db|ctx|context|_db)\.Connections\b|Set<Connection>\s*\("))
            .Select(f => Path.GetRelativePath(root, f))
            .Where(f => !DirectQueriesAllowed.ContainsKey(f))
            .ToList();

        Assert.True(offenders.Count == 0,
            "Querying connections around IConnectionStore skips the app's connection limit: " + string.Join(", ", offenders));
    }
}
