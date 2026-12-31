using OutPost2.Core.Mail;
using OutPost2.Web.Mcp;

namespace OutPost2.Tests.Mail;

/// <summary>
/// Choosing which attachment was meant (OP2-298, OP2-299, OP2-304).
/// <para>
/// Reported twice, two days apart. <c>read_attachment</c> returned attachment #1 whatever
/// was asked for, while <c>save_attachment</c> resolved the same message correctly — the
/// difference being the parameter name each tool exposed. An unrecognised argument is
/// dropped before it reaches us, so the selector simply vanished and the default stood.
/// </para>
/// <para>
/// The damage was not only that it was wrong, but that it was wrong SILENTLY and
/// expensively: on a six-attachment message it returned a 10 MB PDF, roughly 94k
/// characters of extracted text, under the name of the file that had been asked for.
/// Wrong data presented as an answer is worse than a refusal, so nothing here is allowed
/// to fall back to the first attachment once a selector has been given.
/// </para>
/// </summary>
public sealed class AttachmentSelectorTests
{
    private static MailAttachment A(string name) => new()
    {
        Id = name, Name = name, ContentType = "application/octet-stream", SizeBytes = 1,
    };

    // The message from OP2-304, as list_attachments reported it.
    private static readonly IReadOnlyList<MailAttachment> Six =
    [
        A("Dominion Valley Post Orders with edits in red 8.7 v3.pdf"),
        A("Draft TownSQ Transition Doc.docx"),
        A("Budget 2027.xlsx"),
        A("minutes.pdf"),
        A("image001.png"),
        A("image002.png"),
    ];

    [Fact]
    public void No_selector_still_means_the_first()
    {
        Assert.Equal((0, null), MailTools.PickAttachment(Six, null));
        Assert.Equal((0, null), MailTools.PickAttachment(Six, "   "));
    }

    [Theory]
    [InlineData("1", 0)]
    [InlineData("2", 1)]
    [InlineData("6", 5)]
    [InlineData(" 3 ", 2)]
    public void A_number_picks_that_one(string selector, int expected)
    {
        var (i, problem) = MailTools.PickAttachment(Six, selector);

        Assert.Null(problem);
        Assert.Equal(expected, i);
    }

    [Fact]
    public void A_filename_picks_that_one()
    {
        // Both reports passed a filename before falling back to a number — it is what
        // list_attachments prints, so it is the obvious thing to pass.
        var (i, problem) = MailTools.PickAttachment(Six, "Draft TownSQ Transition Doc.docx");

        Assert.Null(problem);
        Assert.Equal(1, i);
    }

    [Fact]
    public void A_filename_matches_whatever_its_case()
    {
        var (i, problem) = MailTools.PickAttachment(Six, "draft townsq transition doc.DOCX");

        Assert.Null(problem);
        Assert.Equal(1, i);
    }

    [Fact]
    public void Part_of_a_filename_is_enough_when_it_is_unambiguous()
    {
        var (i, problem) = MailTools.PickAttachment(Six, "Budget");

        Assert.Null(problem);
        Assert.Equal(2, i);
    }

    [Fact]
    public void An_ambiguous_name_asks_rather_than_guesses()
    {
        var (i, problem) = MailTools.PickAttachment(Six, "image00");

        Assert.Equal(-1, i);
        Assert.NotNull(problem);
        Assert.Contains("image001.png", problem);
        Assert.Contains("image002.png", problem);
    }

    [Fact]
    public void A_name_that_matches_nothing_says_what_is_there()
    {
        var (i, problem) = MailTools.PickAttachment(Six, "nonexistent.pdf");

        Assert.Equal(-1, i);
        Assert.NotNull(problem);

        // Listing the real names is what turns a refusal into something actionable.
        Assert.Contains("Budget 2027.xlsx", problem);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("-1")]
    public void A_number_out_of_range_is_refused(string selector)
    {
        var (i, problem) = MailTools.PickAttachment(Six, selector);

        Assert.Equal(-1, i);
        Assert.Contains("only 6 attachments", problem);
    }

    [Fact]
    public void Nothing_ever_falls_back_to_the_first()
    {
        // The regression that matters. Every selector that cannot be honoured must answer
        // with a problem, never with index 0 — returning #1 under another file's name is
        // how this went unnoticed for two days and two reports.
        foreach (var selector in new[] { "0", "7", "99", "nonexistent.pdf", "image00" })
        {
            var (i, problem) = MailTools.PickAttachment(Six, selector);

            Assert.NotNull(problem);
            Assert.NotEqual(0, i);
        }
    }

    [Fact]
    public void A_single_attachment_message_says_so_in_the_singular()
    {
        var (_, problem) = MailTools.PickAttachment([A("only.pdf")], "2");

        Assert.Equal("There is only 1 attachment.", problem);
    }
}
