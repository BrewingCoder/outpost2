namespace OutPost2.Infrastructure.Issues;

/// <summary>
/// One file to put on an issue (OP2-307). The bytes are opened on demand, and may be opened
/// more than once: a retry after a timeout has to send them again from the start.
/// </summary>
/// <param name="FileName">The name to upload it under, extension included.</param>
/// <param name="StagedAt">
/// When the file reached staging. Nothing YouTrack holds from before then can be this
/// upload, which is what keeps "is it already there?" from matching an older file that
/// happens to share a name and size.
/// </param>
public sealed record AttachmentToSend(
    string FileName,
    string ContentType,
    long SizeBytes,
    DateTimeOffset StagedAt,
    Func<CancellationToken, Task<Stream>> Open);

/// <summary>A file as YouTrack stored it: its name may not be the one it was sent under.</summary>
public sealed record StoredAttachment(string Id, string Name, long SizeBytes);

public enum AttachmentOutcome
{
    /// <summary>YouTrack accepted it on this call.</summary>
    Attached,

    /// <summary>
    /// Already there from an earlier call, matched on name and size and added after the file
    /// was staged. Not sent again.
    /// </summary>
    AlreadyThere,

    /// <summary>YouTrack refused it; it is not on the issue.</summary>
    Refused,

    /// <summary>Not sent, because something before it stopped the call.</summary>
    NotSent,

    /// <summary>
    /// The request went out and no answer came back, and checking afterwards could not settle
    /// it either. It may or may not be there.
    /// </summary>
    Unknown,
}

public sealed record AttachmentResult(
    string FileName,
    long SizeBytes,
    AttachmentOutcome Outcome,
    StoredAttachment? Stored,
    string? Reason);

/// <summary>
/// What happened to each file, plus anything that stopped the call before a file was sent.
/// </summary>
/// <param name="Refusal">Set when nothing was attempted at all: no such issue, over the size limit, and so on.</param>
/// <param name="CommentId">The comment carrying the files, when one was asked for and exists.</param>
/// <param name="CommentReused">True when that comment was found from an earlier call rather than created now.</param>
/// <param name="Link">Where the files are, built from the connection's own address: the issue, or the comment on it.</param>
/// <param name="SizeLimitBytes">YouTrack's upload limit, when this connection is allowed to read it.</param>
public sealed record AttachmentReport(
    string IssueKey,
    string? Refusal,
    string? CommentId,
    bool CommentReused,
    string? Link,
    long? SizeLimitBytes,
    IReadOnlyList<AttachmentResult> Files);
