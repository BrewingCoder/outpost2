using OutPost2.Infrastructure.Mail;

namespace OutPost2.Tests.Mail;

/// <summary>
/// Forward detection on the subject line (OP2-303 follow-up). A forward that is missed is
/// read as a reply, and its original - the whole point of it - is cut as quoted history.
/// Outlook localises the prefix, so English-only detection failed every non-English sender.
/// </summary>
public sealed class MailSubjectTests
{
    [Theory]
    // English
    [InlineData("FW: budget")]
    [InlineData("Fwd: budget")]
    [InlineData("fwd: budget")]
    [InlineData("  Fw: budget")]
    [InlineData("FW : budget")]
    // Outlook's localised forward prefixes
    [InlineData("WG: Haushalt")]               // German
    [InlineData("TR: budget")]                 // French
    [InlineData("TR : budget")]                // French typography, space before the colon
    [InlineData("RV: presupuesto")]            // Spanish
    [InlineData("I: bilancio")]                // Italian
    [InlineData("ENC: orçamento")]             // Portuguese
    [InlineData("PD: budżet")]                 // Polish
    [InlineData("Doorst: begroting")]          // Dutch
    [InlineData("VB: budget")]                 // Swedish
    [InlineData("VL: budjetti")]               // Finnish
    // Repeated, counted, bracketed, full-width
    [InlineData("Fwd: Fwd: budget")]
    [InlineData("FW: RE: budget")]             // a forward of a reply is a forward
    [InlineData("WG: AW: Haushalt")]
    [InlineData("Fwd[2]: budget")]
    [InlineData("FW(3): budget")]
    [InlineData("[Fwd: budget]")]
    [InlineData("[EXTERNAL] FW: budget")]      // a gateway tag in front does not hide it
    [InlineData("[team-list] [ext] Fwd: budget")]
    [InlineData("Fwd：budget")]                // full-width colon
    public void A_forward_is_recognised(string subject)
    {
        Assert.True(MailSubject.IsForward(subject), subject);
    }

    [Theory]
    // Reply prefixes, in the same languages - these must keep stripping history
    [InlineData("RE: budget")]
    [InlineData("Re: budget")]
    [InlineData("AW: Haushalt")]               // German reply
    [InlineData("SV: budget")]                 // Scandinavian reply
    [InlineData("Antw: begroting")]            // Dutch reply
    [InlineData("R: bilancio")]                // Italian reply
    [InlineData("RIF: bilancio")]              // Italian reply
    [InlineData("RES: orçamento")]             // Portuguese reply
    [InlineData("ODP: budżet")]                // Polish reply
    [InlineData("VS: budjetti")]               // Finnish REPLY (Danish forward) - ambiguous, so never a forward
    // Only the outermost prefix decides
    [InlineData("RE: FW: budget")]
    [InlineData("AW: WG: Haushalt")]
    [InlineData("Re: [Fwd: budget]")]
    [InlineData("[EXTERNAL] RE: FW: budget")]
    // Words that merely start with a prefix's letters
    [InlineData("Fwd thoughts on the budget")]
    [InlineData("Tracking: parcel 4471")]
    [InlineData("Information: office closed")]
    [InlineData("PDF: the contract")]
    [InlineData("Encore: one more thing")]
    [InlineData("I need a hand")]
    [InlineData("")]
    [InlineData(null)]
    public void Anything_else_is_not_a_forward(string? subject)
    {
        Assert.False(MailSubject.IsForward(subject), subject);
    }
}
