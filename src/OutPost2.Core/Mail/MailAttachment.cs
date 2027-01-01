namespace OutPost2.Core.Mail;

public sealed record MailAttachment
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string ContentType { get; init; }
    public required long SizeBytes { get; init; }

    /// <summary>
    /// A reference attachment: a OneDrive/SharePoint link with no bytes behind it.
    /// Downloading it the normal way returns nothing useful, so it must be reported as a
    /// link rather than failing mysteriously.
    /// </summary>
    public bool IsLink { get; init; }

    /// <summary>An embedded message or calendar item rather than a file.</summary>
    public bool IsEmbeddedItem { get; init; }

    /// <summary>
    /// Shown inside the HTML body — an image the body points at with <c>cid:</c> — rather
    /// than attached alongside it (OP2-297). These were left out of every listing, so a
    /// message whose only picture was pasted into the body looked as if it had none at all,
    /// and the bytes could not be reached.
    /// </summary>
    public bool IsInline { get; init; }

    /// <summary>
    /// The <c>Content-ID</c> the body refers to it by, without the angle brackets, when the
    /// provider told us. Matches <c>cid:</c> references in the HTML.
    /// </summary>
    public string? ContentId { get; init; }

    public string HumanSize => SizeBytes switch
    {
        < 1024 => $"{SizeBytes} B",
        < 1024 * 1024 => $"{SizeBytes / 1024.0:0.#} KB",
        _ => $"{SizeBytes / (1024.0 * 1024):0.#} MB",
    };
}
