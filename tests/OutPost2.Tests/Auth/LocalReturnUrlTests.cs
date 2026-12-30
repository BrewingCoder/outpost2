using OutPost2.Web.Auth;

namespace OutPost2.Tests.Auth;

/// <summary>
/// The rule every sign-in entry point applies to a return address (OP2-343). Pure, so it
/// lives apart from <c>SignInReturnTests</c>: those need the dev stack and skip without
/// it, and the rule that keeps sign-in from being an open redirect should never skip.
/// </summary>
public sealed class LocalReturnUrlTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/connections")]
    [InlineData("/oauth/authorize?client_id=a&redirect_uri=https%3A%2F%2Fclaude.ai%2Fcb")]
    [InlineData("/%2F%2Fevil.example")]   // a path with percent signs; never a second slash
    [InlineData("/%5Cevil.example")]
    public void A_local_path_is_kept(string url) => Assert.Equal(url, LocalReturnUrl.Sanitize(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost/connections")]  // even this host, written absolutely
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("\\\\evil.example")]
    [InlineData("/\t/evil.example")]
    [InlineData("/\r\n/evil.example")]
    [InlineData("/x\u0000")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("~/connections")]
    [InlineData("~//evil.example")]
    [InlineData("connections")]
    [InlineData(" /connections")]
    public void Anything_else_becomes_home(string? url) => Assert.Equal("/", LocalReturnUrl.Sanitize(url));

    [Fact]
    public void Home_needs_no_query_and_anything_else_is_escaped()
    {
        Assert.Equal("", LocalReturnUrl.AsQuery(null));
        Assert.Equal("", LocalReturnUrl.AsQuery("/"));
        Assert.Equal("", LocalReturnUrl.AsQuery("//evil.example"));
        Assert.Equal("returnUrl=%2Fa%3Fb%3Dc%26d%3De", LocalReturnUrl.AsQuery("/a?b=c&d=e"));
    }
}
