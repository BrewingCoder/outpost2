using System.Text.RegularExpressions;

namespace OutPost2.Infrastructure.Mail;

/// <summary>
/// What a subject line says about the message it heads. Shared by the Graph and Gmail
/// readers, which both have to decide the same thing the same way (OP2-303).
/// </summary>
public static partial class MailSubject
{
    /// <summary>
    /// Whether the message is itself a forward, judged on the OUTERMOST prefix only.
    /// <para>
    /// "RE: FW: x" is a reply to a forward and answers false - there the newest content is
    /// the point and the quoted thread can go. "FW: RE: x" is a forward and answers true,
    /// because its original is the whole reason it was sent.
    /// </para>
    /// <para>
    /// Outlook localises the prefix to the sender's UI language, so a forward from a German
    /// colleague arrives as "WG:", and missing it brings back the original defect: the
    /// forwarded message is treated as quoted history and deleted. Only prefixes known to
    /// mean FORWARD are listed. "VS" is deliberately absent - it is a forward in Danish and
    /// Norwegian but a REPLY in Finnish - and every reply prefix (RE, AW, SV, ANTW, R, RIF,
    /// RES, ODP...) answers false by not being here.
    /// </para>
    /// <para>
    /// Leading tags such as "[EXTERNAL]" or a list name are skipped, so the prefix behind
    /// them still decides; the old bracketed form "[Fwd: x]" counts as a forward.
    /// </para>
    /// </summary>
    public static bool IsForward(string? subject) =>
        !string.IsNullOrWhiteSpace(subject) && ForwardPrefix().IsMatch(subject);

    // FW / FWD   English (Outlook / most other clients)
    // WG         German, Weitergeleitet
    // TR         French, Transféré
    // RV         Spanish, Reenviado
    // I          Italian, Inoltrato
    // ENC        Portuguese, Encaminhado
    // PD         Polish, Prześlij dalej
    // DOORST     Dutch, Doorsturen
    // VB         Swedish, Vidarebefordrat
    // VL         Finnish, Välitetty
    //
    // Then an optional counter ("Fwd[2]:", "FW(3):"), optional spaces (French typography
    // puts one before the colon), and an ASCII or full-width colon.
    [GeneratedRegex(
        @"^\s*(?:\[[^\]:]*\]\s*)*\[?\s*(?:FWD?|WG|TR|RV|I|ENC|PD|DOORST|VB|VL)\s*(?:\[\d+\]|\(\d+\))?\s*[:\uFF1A]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForwardPrefix();
}
