using System.Security.Cryptography;
using OutPost2.Core.Connections;
using OutPost2.Core.Files;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Mail;
using OutPost2.Infrastructure.Files;
using OutPost2.Web.Files.Internal;
using OutPost2.Infrastructure.Jobs;
using OutPost2.Web.Connections;

namespace OutPost2.Web.Files;

public static class FileEndpoints
{
    /// <summary>
    /// The optional digest header on <c>PUT /files/stage/{token}</c>: the body's SHA-256 as
    /// lower-case hex. The desktop extension (OP2-308) sends it under exactly this name.
    /// </summary>
    public const string ContentSha256Header = "X-Content-SHA256";

    public static void MapFileEndpoints(this WebApplication app)
    {
        // Redeeming an upload ticket, deliberately OUTSIDE the authorised group (OP2-252).
        // The ticket is the credential: whatever is calling this has no cookie and no OAuth
        // token, which is the whole point — it is an agent that was handed a one-use URL.
        //
        // Everything that makes that safe is checked in UploadTicketService.RedeemAsync,
        // which claims the ticket with a conditional UPDATE so two requests racing the same
        // token cannot both pass. What is left here is the body, and the body is the part
        // the caller controls.
        app.MapPut("/files/stage/{token}", async (
                HttpContext ctx, IUploadTicketService tickets, IStagingService staging,
                ILogger<Program> log, string token) =>
            {
                var from = ctx.ClientIp();

                var ticket = await tickets.RedeemAsync(token, from, ctx.RequestAborted);

                // One answer for unknown, spent and expired. Telling them apart would say
                // whether a guessed token had ever existed.
                if (ticket is null)
                    return Results.Problem(
                        "That upload link is not valid any more. Ask for a new one.",
                        statusCode: StatusCodes.Status403Forbidden);

                // An optional digest of the body (OP2-308), so the sender can know the server
                // holds exactly the file it meant rather than taking the PUT on trust. Looked
                // at only after the ticket is claimed, like everything else the caller sends:
                // one order for every request, and an unknown token still gets the same 403
                // whatever headers came with it. A malformed one therefore spends the ticket,
                // which costs a stage_file call and is said in the reply.
                byte[]? expectedSha256 = null;
                if (ctx.Request.Headers.TryGetValue(ContentSha256Header, out var claimedSha256))
                {
                    expectedSha256 = Sha256CheckedStream.Parse(claimedSha256.ToString());
                    if (expectedSha256 is null)
                        return Results.Problem(
                            $"{ContentSha256Header} must be the file's SHA-256 as 64 hex digits. Nothing was "
                            + "stored. The link is spent — ask for a new one.",
                            statusCode: StatusCodes.Status400BadRequest);
                }

                try
                {
                    // Capped while reading, not from Content-Length, which the sender
                    // writes. A truncating stream means a liar gets a 413 rather than a
                    // quota's worth of someone else's disk.
                    await using var capped = new CappedStream(ctx.Request.Body, ticket.MaxBytes);

                    // Checked at the end of the body, before the staging service stores
                    // anything, so a mismatch leaves nothing behind.
                    await using var hashed = expectedSha256 is null
                        ? null
                        : new Sha256CheckedStream(capped, expectedSha256);

                    // The filename agreed at mint wins, then a header, then the handle
                    // (OP2-277). The staging service adds an extension from the bytes if
                    // whichever it is has none.
                    var staged = await staging.UploadAsync(
                        ticket.UserId, ticket.Name,
                        ticket.FileName is { Length: > 0 } agreed
                            ? agreed
                            : ctx.Request.Headers["X-File-Name"].ToString() is { Length: > 0 } given
                                ? Path.GetFileName(given)
                                : ticket.Name,
                        string.IsNullOrWhiteSpace(ctx.Request.ContentType)
                            ? "application/octet-stream"
                            : ctx.Request.ContentType,
                        (Stream?)hashed ?? capped, ctx.RequestAborted);

                    await tickets.RecordAsync(ticket.TokenHash, staged.Id, ctx.RequestAborted);

                    log.LogInformation(
                        "Staged {Bytes} bytes as \"{Name}\" for {User} from an upload ticket.",
                        staged.SizeBytes, staged.Name, ticket.UserId);

                    // The name back, explicitly, because that is what the caller passes to
                    // send_mail_with_attachments and it must never have to guess it.
                    //
                    // The filename too, because it is what recipients will see and may not
                    // be what was asked for: an extension can have been added (OP2-277).
                    return Results.Ok(new
                    {
                        name = staged.Name,
                        fileName = staged.FileName,
                        contentType = staged.ContentType,
                        bytes = staged.SizeBytes,
                        // What the server holds, hashed by the server, so a sender that did
                        // not send X-Content-SHA256 can still compare afterwards (OP2-308).
                        sha256 = staged.Sha256?.ToLowerInvariant(),
                        expiresAt = staged.ExpiresAt,
                        warning = FileTypes.HasExtension(staged.FileName)
                            ? null
                            : $"\"{staged.FileName}\" has no file extension and its contents were not "
                              + "recognised, so recipients may not be able to open it. Stage it "
                              + "again with fileName including the extension.",
                    });
                }
                catch (BodyTooLargeException)
                {
                    return Results.Problem(
                        $"That is larger than the {ticket.MaxBytes} bytes this link was for. "
                        + "Ask for a new one with the right size.",
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }
                catch (ContentHashMismatchException)
                {
                    return Results.Problem(
                        $"The file that arrived does not match the SHA-256 in {ContentSha256Header}, so it "
                        + "was not kept. The link is spent — ask for a new one and send the file again.",
                        statusCode: StatusCodes.Status400BadRequest);
                }
                catch (InvalidOperationException ex)
                {
                    // The staging quota, which is the user's own limit and worth quoting.
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
                }
                catch (Exception ex)
                {
                    // Anything else — the object store refusing, most likely. Logged in full
                    // and answered in one line: this endpoint takes no sign-in, so whoever
                    // reaches it is the last party who should be handed a stack trace. The
                    // ticket is already spent, which is the right outcome; a new one costs a
                    // tool call.
                    log.LogError(ex, "An upload ticket redeemed by {User} could not be stored.",
                        ticket.UserId);

                    return Results.Problem(
                        "The file could not be stored. The link is spent — ask for a new one "
                        + "and try again; if it keeps happening the storage behind this is at fault.",
                        statusCode: StatusCodes.Status502BadGateway);
                }
            })
            // No form, so nothing for antiforgery to validate, and no cookie for it to
            // protect: the request carries its own single-use credential. Said explicitly
            // rather than relying on that inference.
            .DisableAntiforgery()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Upload);

        // Redeeming a download ticket (OP2-265): the inbound mirror of the PUT above, and
        // outside the authorised group for the same reason — the ticket is the credential.
        // What it reads is somebody's mail, so everything the ticket says is re-checked
        // against the connection as it is NOW, not as it was when the link was minted.
        app.MapGet("/files/attachment/{token}", async (
                HttpContext ctx, IDownloadTicketService tickets, IConnectionStore connections,
                IMailService mail, OutPost2.Infrastructure.Issues.IYouTrackService youtrack,
                ILogger<Program> log, string token) =>
            {
                var ticket = await tickets.RedeemAsync(
                    token, ctx.ClientIp(), ctx.RequestAborted);

                // One answer for unknown, spent and expired, as for uploads.
                if (ticket is null)
                    return Results.Problem(
                        "That download link is not valid any more. Ask for a new one.",
                        statusCode: StatusCodes.Status403Forbidden);

                // A YouTrack attachment (OP2-307): its own capability, its own fetch, and
                // always a download. Everything below is the mail path, unchanged.
                if (ticket.Source == DownloadSource.IssueAttachment)
                    return await ServeIssueAttachmentAsync(ctx, ticket, connections, youtrack, log);

                var c = await connections.GetAsync(ticket.UserId, ticket.ConnectionId, ctx.RequestAborted);
                var read = c?.Capabilities.FirstOrDefault(x => x.Name == Capabilities.MailRead);

                // Active OR Consented, which is what ConnectionResolver means by usable and
                // what every other read path requires. Demanding Consented alone made this
                // endpoint refuse every connection on this deployment — all six are Active —
                // so save_attachment minted links that could never be redeemed. The service
                // tests passed because they never cross the endpoint.
                if (c is null
                    || c.State is not (ConnectionState.Active or ConnectionState.Consented)
                    || read is null || !read.Usable
                    || ticket.MessageId is null)
                    return Results.Problem(
                        "The mailbox this link reads from is no longer connected for reading.",
                        statusCode: StatusCodes.Status403Forbidden);

                try
                {
                    var bytes = await mail.OpenAttachmentAsync(
                        c, ticket.MessageId, ticket.AttachmentId, ctx.RequestAborted);

                    if (bytes is null)
                        return Results.Problem(
                            "The mail server would not hand that attachment over — the message may "
                            + "have been moved or deleted. The link is spent; ask for a new one.",
                            statusCode: StatusCodes.Status502BadGateway);

                    // A digest the caller can check, because the reason to want the original
                    // is usually that the original is the record. The stream is already in
                    // memory (OpenAttachmentAsync buffers it), so this costs one pass.
                    var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    bytes.Position = 0;
                    ctx.Response.Headers["X-Content-SHA256"] = digest;

                    // Never served as what the sender said it was. This is the app's own
                    // origin, and an HTML attachment rendered here would run as the app.
                    ctx.Response.Headers.XContentTypeOptions = "nosniff";

                    // Not cached, anywhere. The ticket is in the URL, the endpoint takes no
                    // sign-in, and the body is somebody's mail — so a shared proxy or a
                    // browser cache keyed on that URL would serve it again to anyone who
                    // replays it, straight past the one-use UPDATE that is the entire
                    // security model here.
                    ctx.Response.Headers.CacheControl = "no-store, no-cache, max-age=0, private";
                    ctx.Response.Headers.Pragma = "no-cache";

                    log.LogInformation(
                        "Served attachment \"{Name}\" ({Bytes} bytes) for {User} from a download ticket.",
                        ticket.FileName, bytes.Length, ticket.UserId);

                    return Results.File(bytes, "application/octet-stream", ticket.FileName);
                }
                catch (MailAuthRequiredException)
                {
                    return Results.Problem(
                        "The mailbox this link reads from needs signing in again.",
                        statusCode: StatusCodes.Status403Forbidden);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Logged in full, answered in one line (OP2-259).
                    log.LogError(ex, "A download ticket redeemed by {User} could not be served.", ticket.UserId);
                    return Results.Problem(
                        "The attachment could not be fetched. The link is spent — ask for a new one.",
                        statusCode: StatusCodes.Status502BadGateway);
                }
            })
            .AllowAnonymous();

        var files = app.MapGroup("/files").RequireAuthorization();

        // Upload is deliberately a plain multipart form, not an API. The human does this
        // at a desk with a screen — which is exactly why the conversational handle can be
        // a NAME later, instead of a token nobody could paste hands-free (OP2-9).
        files.MapPost("/upload", async (HttpContext ctx, IStagingService staging) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files["file"];
            if (file is null || file.Length == 0)
                return Results.Redirect("/files?error=Choose+a+file+first.");

            var name = form["name"].ToString();

            try
            {
                await using var stream = file.OpenReadStream();
                var staged = await staging.UploadAsync(ctx.User.UserId(), name, file.FileName,
                    file.ContentType ?? "application/octet-stream", stream);

                return Results.Redirect($"/files?added={Uri.EscapeDataString(staged.Name)}");
            }
            catch (InvalidOperationException ex)
            {
                return Results.Redirect($"/files?error={Uri.EscapeDataString(ex.Message)}");
            }
        }).RequireRateLimiting(RateLimits.Upload);

        files.MapPost("/{id:guid}/delete", async (HttpContext ctx, IStagingService staging, Guid id) =>
        {
            await staging.DeleteAsync(ctx.User.UserId(), id);
            return Results.Redirect("/files");
        });

        // Flow D: the human wants the bytes. Resolved through the user's own listing, so
        // knowing an id is not enough to reach someone else's file.
        files.MapGet("/{id:guid}/download", async (HttpContext ctx, IStagingService staging, Guid id) =>
        {
            var all = await staging.ListAsync(ctx.User.UserId());
            var f = all.FirstOrDefault(x => x.Id == id);
            if (f is null) return Results.NotFound();

            var stream = await staging.OpenAsync(f);
            return Results.Stream(stream, f.ContentType, f.FileName);
        });

        // ── job queue: the approval surface AND the progress surface (OP2-11) ──
        var jobs = app.MapGroup("/jobs").RequireAuthorization();

        jobs.MapPost("/{id:guid}/approve", async (HttpContext ctx, IJobService svc, Guid id) =>
        {
            await svc.ApproveAsync(ctx.User.UserId(), id);
            return Results.Redirect("/jobs");
        });

        jobs.MapPost("/{id:guid}/cancel", async (HttpContext ctx, IJobService svc, Guid id) =>
        {
            await svc.CancelAsync(ctx.User.UserId(), id);
            return Results.Redirect("/jobs");
        });
    }

    /// <summary>
    /// Serves a YouTrack attachment from a download ticket that has already been spent
    /// (OP2-307). The mirror of the mail path above, with three differences that are the
    /// point of it:
    /// <list type="bullet">
    /// <item>re-checked against <c>issues.read</c> on the connection as it is NOW, on a
    /// connection that is still a YouTrack one;</item>
    /// <item>fetched only from that connection's own host, by the service, never from a
    /// link YouTrack handed back;</item>
    /// <item>ALWAYS a download. An issue attachment is whatever somebody dragged onto a
    /// ticket, and an HTML or SVG file shown inline here would run script on the origin
    /// where users are signed in. So it goes out as <c>application/octet-stream</c> with
    /// <c>Content-Disposition: attachment</c>, <c>nosniff</c>, and a sandboxing CSP in case
    /// anything ever renders it regardless.</item>
    /// </list>
    /// </summary>
    internal static async Task<IResult> ServeIssueAttachmentAsync(
        HttpContext ctx, DownloadTicket ticket, IConnectionStore connections,
        OutPost2.Infrastructure.Issues.IYouTrackService youtrack, ILogger log)
    {
        var c = await connections.GetAsync(ticket.UserId, ticket.ConnectionId, ctx.RequestAborted);
        var read = c?.Capabilities.FirstOrDefault(x => x.Name == Capabilities.IssuesRead);

        if (c is null
            || c.Provider != ProviderKind.YouTrack
            || c.State is not (ConnectionState.Active or ConnectionState.Consented)
            || read is null || !read.Usable
            || ticket.IssueKey is null)
            return Results.Problem(
                "The tracker this link reads from is no longer connected for reading issues.",
                statusCode: StatusCodes.Status403Forbidden);

        try
        {
            var file = await youtrack.OpenIssueAttachmentAsync(
                c, ticket.IssueKey, ticket.AttachmentId,
                OutPost2.Infrastructure.Issues.YouTrackService.MaxAttachmentBytes, ctx.RequestAborted);

            if (file is null)
                return Results.Problem(
                    "That attachment is no longer on the issue — it may have been removed. "
                    + "The link is spent; ask for a new one.",
                    statusCode: StatusCodes.Status404NotFound);

            ctx.Response.Headers["X-Content-SHA256"] =
                Convert.ToHexString(SHA256.HashData(file.Bytes)).ToLowerInvariant();
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            ctx.Response.Headers.CacheControl = "no-store, no-cache, max-age=0, private";
            ctx.Response.Headers.Pragma = "no-cache";

            log.LogInformation(
                "Served issue attachment \"{Name}\" of {Issue} ({Bytes} bytes) for {User} from a download ticket.",
                ticket.FileName, ticket.IssueKey, file.Bytes.Length, ticket.UserId);

            // Never the type YouTrack reported: that is the uploader's claim, and it is
            // exactly what would make a browser render it. The download name makes this
            // Content-Disposition: attachment.
            return Results.File(file.Bytes, "application/octet-stream", ticket.FileName);
        }
        catch (OutPost2.Infrastructure.Issues.YouTrackAttachmentException ex)
        {
            // Our own words, naming no token and no link, so they can be passed on.
            log.LogWarning("An issue download ticket for {User} was refused: {Why}", ticket.UserId, ex.Message);
            return Results.Problem(ex.Message + " The link is spent; ask for a new one.",
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "An issue download ticket redeemed by {User} could not be served.", ticket.UserId);
            return Results.Problem(
                "The attachment could not be fetched. The link is spent — ask for a new one.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
