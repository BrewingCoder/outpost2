using OutPost2.Core.Auth;

namespace OutPost2.Tests.Auth;

/// <summary>OP2-329: which redirect URIs a dynamically registered client may have.</summary>
public sealed class RedirectUriPolicyTests
{
    [Theory]
    // What live clients register today. These must never break.
    [InlineData("https://claude.ai/api/mcp/auth_callback")]
    [InlineData("http://localhost:33418/callback")]
    [InlineData("http://127.0.0.1:6274/oauth/callback")]
    // The rest of what RFC 8252 allows.
    [InlineData("http://[::1]:8080/cb")]
    [InlineData("http://LOCALHOST/cb")]
    [InlineData("http://localhost/cb")]
    [InlineData("https://app.example.com/cb?tenant=a")]
    [InlineData("com.example.app:/oauth/cb")]
    [InlineData("com.example.app://oauth/cb")]
    public void Allows(string uri) => Assert.Null(RedirectUriPolicy.Problem(uri));

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JavaScript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("file:///etc/passwd")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("about:blank")]
    [InlineData("http://example.com/cb")]
    [InlineData("http://localhost.example.com/cb")]
    [InlineData("http://127.0.0.2/cb")]
    [InlineData("http://0.0.0.0/cb")]
    [InlineData("https://claude.ai/cb#x")]
    [InlineData("https://claude.ai@evil.example.com/cb")]
    [InlineData("https://claude.ai/ cb")]
    [InlineData("https://claude.ai/\tcb")]
    [InlineData("not a uri")]
    [InlineData("relative/path")]
    [InlineData("myapp:/cb")]
    [InlineData("com..app:/cb")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Refuses(string? uri) => Assert.NotNull(RedirectUriPolicy.Problem(uri));

    [Fact]
    public void Refuses_a_uri_too_long_for_the_code_table_to_store()
    {
        var uri = "https://claude.ai/" + new string('a', RedirectUriPolicy.MaxLength);
        Assert.NotNull(RedirectUriPolicy.Problem(uri));
    }

    [Theory]
    [InlineData("http://localhost:1234/cb", true)]
    [InlineData("http://127.0.0.1/cb", true)]
    [InlineData("http://[::1]:9/cb", true)]
    [InlineData("https://localhost/cb", false)]
    [InlineData("https://claude.ai/cb", false)]
    [InlineData("com.example.app:/cb", false)]
    public void Knows_a_loopback_redirect(string uri, bool loopback) =>
        Assert.Equal(loopback, RedirectUriPolicy.IsLoopback(uri));
}
