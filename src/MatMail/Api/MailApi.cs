using System.Text;
using System.Threading.Channels;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.MailSync;
using MatMail.Messaging;
using MatMail.Push;
using MatMail.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using MimeKit;

namespace MatMail.Api;

/// <summary>
/// The JSON interface of the web mail client under <c>/api/mail</c>. Every call needs a signed-in user with the mail permission;
/// changes need the anti-forgery header the page provides. Access to mailboxes is always checked against
/// <see cref="MailAccessService"/>, never trusted from the request.
/// </summary>
public static class MailApi
{
    /// <summary>The header with the number of the company the page of the client shows.</summary>
    public const string CompanyHeader = "X-MatMail-Company";

    private const string WebRoot = "/api/mail";

    private static readonly string[] SafeInlineTypes = { "image/png", "image/jpeg", "image/gif", "image/webp", "image/bmp", "application/pdf", "text/plain" };

    public static void MapMailApi(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder api = app.MapGroup(WebRoot).RequireAuthorization(Permissions.MailUse).AddEndpointFilter(RequireAntiforgery);
        MapCalls(api);

        // The app around the client: a fresh anti-forgery token for what runs without the page (the outbox, the service worker),
        // and the devices that get notifications.
        api.MapGet("/csrf", Csrf);
        api.MapGet("/push/config", PushConfigOf);
        api.MapPost("/push/status", PushStatus);
        api.MapPost("/push/subscribe", PushSubscribe);
        api.MapPost("/push/unsubscribe", PushUnsubscribe);
        api.MapPost("/push/test", PushTest);
    }

    /// <summary>What the web client and the connected apps (<see cref="AppsApi"/>) both call. Who may call, and as whom, is the business of the group.</summary>
    internal static void MapCalls(RouteGroupBuilder api)
    {
        api.MapGet("/bootstrap", Bootstrap);
        api.MapGet("/counts", Counts);
        api.MapPost("/sync", SyncNow);
        api.MapGet("/mailboxes/{mailboxId:long}/info", MailboxInfo);
        api.MapGet("/messages", ListMessages);
        api.MapGet("/messages/ids", ListMessageIds);
        api.MapGet("/messages/{id:long}", GetMessage);
        api.MapGet("/messages/{id:long}/thread", GetThread);
        api.MapPost("/preview", UploadPreview);
        api.MapGet("/preview/{id}", GetPreview);
        api.MapGet("/preview/{id}/body", GetPreviewBody);
        api.MapGet("/preview/{id}/attachment/{index:int}", GetPreviewAttachment);
        api.MapGet("/preview/{id}/cid/{cid}", GetPreviewInlinePart);
        api.MapGet("/preview/{id}/raw", GetPreviewRaw);
        api.MapPost("/preview/{id}/import", ImportPreview);
        api.MapGet("/messages/{id:long}/body", GetBody);
        api.MapGet("/messages/{id:long}/print", GetPrint);
        api.MapGet("/messages/{id:long}/attachment/{index:int}", GetAttachment);
        api.MapGet("/messages/{id:long}/cid/{cid}", GetInlinePart);
        api.MapGet("/messages/{id:long}/raw", GetRaw);
        api.MapPost("/messages/flags", ChangeFlags);
        api.MapPost("/messages/move", MoveMessages);
        api.MapPost("/messages/delete", DeleteMessages);
        api.MapPost("/messages/spam", MarkSpam);

        api.MapPost("/folders", CreateFolder);
        api.MapPatch("/folders/{id:long}", RenameFolder);
        api.MapPost("/folders/{id:long}/move", MoveFolder);
        api.MapDelete("/folders/{id:long}", DeleteFolder);
        api.MapPost("/folders/{id:long}/markread", MarkFolderRead);
        api.MapPost("/folders/{id:long}/empty", EmptyFolder);

        api.MapPost("/attachments", UploadAttachment);
        api.MapDelete("/attachments/{id}", DeleteAttachment);
        api.MapGet("/compose/reply", PrepareReply);
        api.MapGet("/compose/draft/{id:long}", OpenDraft);
        api.MapPost("/drafts", SaveDraft);
        api.MapDelete("/drafts/{id:long}", DiscardDraft);
        api.MapPost("/send", Send);
        api.MapGet("/contacts", Contacts);
        api.MapGet("/events", Events);
    }

    /// <summary>Where the parts of a message are served for whoever asks: an app cannot open the addresses of the web client.</summary>
    private static string RootOf(HttpContext http) => http.Request.Path.StartsWithSegments(AppsApi.Root) ? AppsApi.MailRoot : WebRoot;

    private static IResult Csrf(HttpContext http, IAntiforgery antiforgery, CurrentUser current)
    {
        // The headers the anti-forgery service sets itself: with the same values it does not complain about overriding them.
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers.Pragma = "no-cache";
        // Whose token it is: a page that has been open for a while must not go on as somebody else who signed in in another window.
        return Results.Ok(new { token = antiforgery.GetAndStoreTokens(http).RequestToken, userId = current.UserId });
    }

    private static IResult PushConfigOf(PushService push) => Results.Ok(new PushConfigDto(push.Enabled, push.Enabled ? push.PublicKey : null));

    private static async Task<IResult> PushStatus(PushEndpointRequest request, PushService push, CurrentUser current, CancellationToken cancel)
    {
        PushSubscription? device = string.IsNullOrEmpty(request.Endpoint) || current.UserId is not long userId ? null : await push.FindAsync(userId, request.Endpoint, cancel);
        return Results.Ok(new PushStatusDto(device is not null, device?.OwnMailboxOnly ?? true));
    }

    private static async Task<IResult> PushSubscribe(PushSubscribeRequest request, PushService push, CurrentUser current, HttpContext http, CancellationToken cancel)
    {
        if (current.UserId is not long userId)
        {
            return Results.Unauthorized();
        }

        string? error = await push.SubscribeAsync(
            userId, request.Endpoint, request.Keys?.P256dh, request.Keys?.Auth, http.Request.Headers.UserAgent.ToString(), request.OwnMailboxOnly, request.Replaces, cancel);
        return error is null ? Results.NoContent() : new Failure(error);
    }

    private static async Task<IResult> PushUnsubscribe(PushEndpointRequest request, PushService push, CurrentUser current, CancellationToken cancel)
    {
        if (current.UserId is long userId && !string.IsNullOrEmpty(request.Endpoint))
        {
            await push.UnsubscribeAsync(userId, request.Endpoint, cancel);
        }

        return Results.NoContent();
    }

    /// <summary>A notification to one device of the person, to see that it works.</summary>
    private static async Task<IResult> PushTest(
        PushEndpointRequest request, PushService push, CurrentUser current, IPushSender sender, IStringLocalizer<SharedResource> l, CancellationToken cancel)
    {
        PushSubscription? device = string.IsNullOrEmpty(request.Endpoint) || current.UserId is not long userId ? null : await push.FindAsync(userId, request.Endpoint, cancel);
        if (device is null)
        {
            return new Failure("This device is not registered for notifications.");
        }

        byte[] message = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { title = l["Notifications are on"].Value, body = l["New mail will show up here."].Value, url = "/Mail", tag = "test" });
        PushOutcome outcome = await sender.SendAsync(device, message, new PushOptions(TtlSeconds: 60, Urgency: "high"), cancel);
        await push.RecordOutcomeAsync(device.Id, outcome, cancel);
        return outcome == PushOutcome.Delivered ? Results.NoContent() : new Failure("The notification could not be sent. Turn notifications off and on again.");
    }

    private static async ValueTask<object?> RequireAntiforgery(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            try
            {
                await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                return new Failure("The page is out of date. Reload it and try again.", outdated: true);
            }
        }

        return await next(context);
    }

    /// <summary>
    /// A session has one company open for all its windows. A page that still shows another one must neither read nor write in this one: what it sends
    /// carries the number of its company (the event stream in the address, it can send no headers). Without a number everything is about the open company.
    /// A step of the pipeline (Program.cs) and no filter: it comes before what the open company demands (a second factor, the permission for mail), which
    /// would answer 403 for a page that does not mean this company at all, and before the log of what a platform administrator does in it.
    /// </summary>
    public static async Task RequireOpenCompanyAsync(HttpContext http, RequestDelegate next)
    {
        string? wanted = http.Request.Path.StartsWithSegments("/api/mail") ? http.Request.Headers[CompanyHeader].FirstOrDefault() ?? http.Request.Query["company"].FirstOrDefault() : null;
        var current = http.RequestServices.GetRequiredService<CurrentUser>();
        if (string.IsNullOrEmpty(wanted) || current.TenantId is not long open || (long.TryParse(wanted, out long number) && number == open))
        {
            await next(http);
            return;
        }

        var l = http.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();
        string name = current.TenantName ?? string.Empty;
        await Results.Json(
            new CompanyChangedDto(l["You are in {0} now.", name].Value, new CompanyNameDto(open, name), number > 0 ? number : null), statusCode: StatusCodes.Status409Conflict)
            .ExecuteAsync(http);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Start-up data
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> Bootstrap(
        MailAccessService access, MailStore store, FolderService folders, MailboxUsageService usage, MailboxService boxService, SignatureService signatures, CurrentUser current, AppConfig config, UserService users, IStringLocalizer<SharedResource> l, BrandingService branding, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        IReadOnlyList<AccessibleMailbox> boxes = await access.GetMailboxesAsync(user, cancel);
        Dictionary<long, MailboxUsage> usageByMailbox = await usage.GetAsync(boxes.Select(b => b.Mailbox.Id), cancel);
        Dictionary<long, string> addresses = await boxService.GetMainAddressesAsync(boxes.Select(b => b.Mailbox.Id).ToArray(), cancel);
        var mailboxes = new List<MailboxDto>();
        foreach (AccessibleMailbox box in boxes)
        {
            IReadOnlyList<FolderInfo> infos = await folders.ListAsync(box.Mailbox.Id, cancel);
            Dictionary<long, (int Total, int Unread)> counts = await store.GetCountsAsync(infos.Select(i => i.Id), cancel);
            MailboxUsage used = usageByMailbox[box.Mailbox.Id];
            mailboxes.Add(new MailboxDto(
                box.Mailbox.Id,
                box.Mailbox.Type == MailboxType.Unassigned ? l["Unassigned"].Value : box.Mailbox.Name,
                box.Mailbox.Type.ToString(),
                box.IsOwn,
                box.Access.ToString(),
                box.Access >= MailboxAccess.Edit,
                box.Access >= MailboxAccess.Send,
                box.Access >= MailboxAccess.Manage,
                infos.Select(i => new FolderDto(i.Id, i.Folder.Name, i.Path, i.Kind.ToString(), i.Path.Count(c => c == FolderService.Separator), counts[i.Id].Unread, counts[i.Id].Total, i.Folder.ParentId)).ToList(),
                used.LocalBytes,
                used.RemoteBytes,
                used.Messages,
                box.Mailbox.QuotaBytes,
                box.Mailbox.Type == MailboxType.Unassigned ? null : addresses.GetValueOrDefault(box.Mailbox.Id)));
        }

        IReadOnlyList<SendIdentity> identities = await access.GetSendIdentitiesAsync(user, cancel);
        var identityDtos = identities.Select(i => new IdentityDto(
            i.Alias.Address, i.IsOwn ? i.Alias.Address : $"{i.Mailbox.Name} <{i.Alias.Address}>", i.Mailbox.Id, i.Alias.IsPrimary, i.IsOwn)).ToList();

        User? self = await users.FindAsync(user.UserId, cancel);
        string tenantName = current.TenantName ?? string.Empty;
        string? website = (await branding.GetAsync(user.TenantId, cancel)).Website;
        var signatureDtos = new List<SignatureDto>();
        var seen = new HashSet<long>();
        foreach (SendIdentity identity in identities)
        {
            foreach (Signature signature in await signatures.GetSelectableAsync(user.TenantId, identity.Mailbox.Id, user.UserId, cancel))
            {
                if (seen.Add(signature.Id))
                {
                    SignatureContext context = SignatureContext.For(self, user.DisplayName, identity.Alias.Address, tenantName, website);
                    signatureDtos.Add(new SignatureDto(signature.Id, signature.Name, SignatureService.Render(signature.Html, context, html: true), signature.IsDefault, signature.Scope.ToString(), signature.MailboxId));
                }
            }
        }

        CompanyChoice? elsewhere = boxes.Any(b => b.IsOwn) ? null : current.Companies.FirstOrDefault(c => c.Id != user.TenantId && c.Address is not null);
        return Results.Ok(new BootstrapDto(
            new UserDto(
                user.UserId, user.DisplayName, user.AccountName, current.CanAdminister, current.HomeTenantId, current.HomeTenantName,
                current.Companies.Select(c => c.Id).ToList(), current.Can(Permissions.MailboxesManage)),
            mailboxes,
            identityDtos,
            signatureDtos,
            new SettingsDto(50, config.Server.MaxUploadMb, config.Server.Hostname),
            new CompanyDto(user.TenantId, tenantName, user.TenantId == current.HomeTenantId),
            elsewhere is null ? null : new CompanyNameDto(elsewhere.Id, elsewhere.Name)));
    }

    /// <summary>The info dialog of a mailbox: for anybody who may read it (the addresses are the ones they could send as or already see).</summary>
    internal static async Task<IResult> MailboxInfo(
        long mailboxId, MailAccessService access, MailboxUsageService usage, MailboxService mailboxes, IStringLocalizer<SharedResource> l, CancellationToken cancel)
    {
        (MailUser? user, IResult? error) = await RequireMailboxAsync(access, mailboxId, MailboxAccess.Read, cancel);
        if (user is null)
        {
            return error!;
        }

        AccessibleMailbox? box = (await access.GetMailboxesAsync(user, cancel)).FirstOrDefault(b => b.Mailbox.Id == mailboxId);
        if (box is null)
        {
            return Results.NotFound();
        }

        List<string> addresses = await mailboxes.GetAddressesAsync(mailboxId, cancel);
        string? owner = box.Mailbox.Type == MailboxType.Personal && box.Mailbox.OwnerUserId is long ownerId
            ? await mailboxes.GetOwnerNameAsync(ownerId, cancel)
            : null;
        MailboxUsage used = await usage.GetAsync(mailboxId, cancel);
        IReadOnlyList<FolderUsage> folders = await usage.GetFoldersAsync(mailboxId, cancel);

        return Results.Ok(new MailboxInfoDto(
            mailboxId,
            box.Mailbox.Type == MailboxType.Unassigned ? l["Unassigned"].Value : box.Mailbox.Name,
            box.Mailbox.Type.ToString(),
            box.IsOwn,
            box.Access.ToString(),
            owner,
            addresses,
            used.Messages,
            used.LocalBytes,
            used.RemoteBytes,
            box.Mailbox.QuotaBytes,
            folders.Where(f => f.Messages > 0).OrderByDescending(f => f.Bytes).ThenBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new FolderUsageDto(f.Path.Split(FolderService.Separator).Last(), f.Path, f.Kind.ToString(), f.Messages, f.Bytes)).ToList()));
    }

    private static async Task<IResult> Counts(long mailboxId, MailAccessService access, MailStore store, FolderService folders, CancellationToken cancel)
    {
        (MailUser? user, IResult? error) = await RequireMailboxAsync(access, mailboxId, MailboxAccess.Read, cancel);
        if (user is null)
        {
            return error!;
        }

        IReadOnlyList<FolderInfo> infos = await folders.ListAsync(mailboxId, cancel);
        Dictionary<long, (int Total, int Unread)> counts = await store.GetCountsAsync(infos.Select(i => i.Id), cancel);
        return Results.Ok(counts.ToDictionary(c => c.Key, c => new CountsDto(c.Value.Unread, c.Value.Total)));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Lists and messages
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ListMessages(
        long mailboxId, long? folderId, string? q, int? page, int? pageSize, bool? conversations, MailAccessService access, MailListService lists, CancellationToken cancel)
    {
        (MailUser? user, IResult? error) = await RequireMailboxAsync(access, mailboxId, MailboxAccess.Read, cancel);
        if (user is null)
        {
            return error!;
        }

        MessageListPage list = await lists.ListAsync(mailboxId, folderId, q, page, pageSize, conversations, cancel);
        if (list.Conversations is { } conversationPage)
        {
            return Results.Ok(new MessageListDto(conversationPage.Total, conversationPage.Page, list.Size, conversationPage.Rows.Select(r => new MessageListItemDto(
                r.Id, r.FolderId, r.Uid, r.Subject, r.FromName, r.FromAddress, r.ToSummary, r.Preview, r.ReceivedDate,
                r.IsRead, r.IsStarred, r.HasAttachments, false, r.IsAnswered, r.IsForwarded, r.FolderKind.ToString())
            {
                Ids = r.Ids,
                UnreadCount = r.UnreadCount,
                Participants = r.Participants,
            }).ToList()));
        }

        List<MessageListItemDto> items = list.Messages.Select(m => new MessageListItemDto(
            m.Id, m.FolderId, m.Uid, m.Subject, m.FromName, m.FromAddress, m.ToSummary, m.Preview, m.ReceivedDate,
            m.IsRead, m.IsStarred, m.HasAttachments, m.IsDraft, m.IsAnswered, m.IsForwarded, m.FolderKind.ToString())).ToList();
        return Results.Ok(new MessageListDto(list.Total, list.Page, list.Size, items));
    }

    /// <summary>The most messages that "select everything that matches" takes along; the newest come first.</summary>
    public const int MaxBulk = MailListService.MaxBulk;

    /// <summary>
    /// Every message the list of this request would show over all its pages (the newest <see cref="MaxBulk"/> at most), for "select all that
    /// match": the client then changes them in chunks through the usual calls, which check the rights again.
    /// </summary>
    private static async Task<IResult> ListMessageIds(
        long mailboxId, long? folderId, string? q, MailAccessService access, MailListService lists, CancellationToken cancel)
    {
        (MailUser? user, IResult? error) = await RequireMailboxAsync(access, mailboxId, MailboxAccess.Read, cancel);
        if (user is null)
        {
            return error!;
        }

        MatchingMessageIds ids = await lists.ListIdsAsync(mailboxId, folderId, q, cancel);
        return Results.Ok(new MessageIdsDto(ids.Total, ids.Ids, ids.FolderIds, ids.Capped));
    }

    private static async Task<IResult> GetMessage(
        long id, MailAccessService access, MailStore store, FolderService folders, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (MailUser? user, MailMessage? message, MailboxAccess accessLevel, IResult? error) = await RequireMessageAsync(access, store, id, MailboxAccess.Read, cancel);
        if (message is null)
        {
            return error!;
        }

        MimeMessage? mime = await LoadMimeAsync(store, id, cancel);
        if (mime is null)
        {
            return Results.NotFound();
        }

        string folderKind = (await folders.GetKindAsync(message.FolderId, cancel)).ToString();
        return Results.Ok(DetailOf(
            mime, renderer, $"{RootOf(http)}/messages/{id}", id, message.FolderId, message.MailboxId, folderKind, message.ReceivedDate, message.IsRead, message.IsStarred, message.IsDraft,
            accessLevel >= MailboxAccess.Edit, accessLevel >= MailboxAccess.Send, message.EnvelopeRecipients, message.SizeBytes));
    }

    /// <summary>A message as the reader shows it; <paramref name="urlBase"/> is where its text, attachments and pictures are served from.</summary>
    private static MessageDetailDto DetailOf(
        MimeMessage mime, MailBodyRenderer renderer, string urlBase, long id, long folderId, long mailboxId, string folderKind, DateTime date, bool isRead, bool isStarred, bool isDraft,
        bool canEdit, bool canSend, string? envelopeRecipients, long size)
    {
        RenderedBody body = renderer.Render(mime, urlBase, allowRemoteImages: false);
        List<AttachmentDto> attachments = renderer.GetAttachments(mime)
            .Select(a => new AttachmentDto(a.Index, a.FileName, a.ContentType, a.Size, $"{urlBase}/attachment/{a.Index}"))
            .ToList();

        return new MessageDetailDto(
            id, folderId, mailboxId, folderKind, mime.Subject ?? string.Empty,
            ToDto(mime.From.Mailboxes).FirstOrDefault(),
            ToDto(mime.To.Mailboxes), ToDto(mime.Cc.Mailboxes), ToDto(mime.Bcc.Mailboxes), ToDto(mime.ReplyTo.Mailboxes),
            date, isRead, isStarred, isDraft, canEdit, canSend, body.HasRemoteContent,
            $"{urlBase}/body", attachments, envelopeRecipients, mime.Headers[HeaderId.ListUnsubscribe], size);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // A message file that is opened for reading: an .eml or an Outlook .msg that was dropped into the client. It is kept for a day with
    // the other uploads of the user (AttachmentStaging) and is in no mailbox until the user saves it into a folder.
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> UploadPreview(
        HttpContext http, MailAccessService access, AttachmentStaging staging, MailBodyRenderer renderer, AppConfig config, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        long max = (long)config.Server.MaxUploadMb * 1024 * 1024;
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = max;
        }

        byte[] content;
        try
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, cancel);
            content = buffer.ToArray();
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            return new Failure("The file is too large.");
        }

        if (content.LongLength > max)
        {
            return new Failure("The file is too large.");
        }

        MessageFile file;
        try
        {
            file = MessageFiles.Read(content);
        }
        catch (InvalidDataException ex)
        {
            return new Failure(ex.Message);
        }

        string given = Uri.UnescapeDataString(http.Request.Headers["X-File-Name"].ToString());
        string name = Path.GetFileNameWithoutExtension(Path.GetFileName(given)) is { Length: > 0 } stem ? stem + ".eml" : "message.eml";
        StagedAttachment staged = await staging.SaveAsync(user.UserId, name, "message/rfc822", new MemoryStream(file.Raw), max, cancel);
        return Results.Ok(new PreviewDto(staged.Id, name, PreviewDetail(file.Mime, renderer, RootOf(http), staged.Id, file.Raw.LongLength)));
    }

    private static MessageDetailDto PreviewDetail(MimeMessage mime, MailBodyRenderer renderer, string root, string id, long size)
        => DetailOf(
            mime, renderer, $"{root}/preview/{id}", 0, 0, 0, "Preview", mime.Date == DateTimeOffset.MinValue ? DateTime.UtcNow : mime.Date.UtcDateTime,
            isRead: true, isStarred: false, isDraft: false, canEdit: false, canSend: false, envelopeRecipients: null, size);

    /// <summary>The message of a preview, parsed again from the file that was kept; null when the file is gone or is not the user's.</summary>
    private static async Task<(MimeMessage? Mime, byte[]? Raw)> LoadPreviewAsync(MailAccessService access, AttachmentStaging staging, string id, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return (null, null);
        }

        await using Stream? stream = staging.OpenRead(user.UserId, id);
        if (stream is null)
        {
            return (null, null);
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancel);
        byte[] raw = buffer.ToArray();
        return (MimeMessage.Load(new MemoryStream(raw)), raw);
    }

    private static async Task<IResult> GetPreview(string id, MailAccessService access, AttachmentStaging staging, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (MimeMessage? mime, byte[]? raw) = await LoadPreviewAsync(access, staging, id, cancel);
        return mime is null ? Results.NotFound() : Results.Ok(new PreviewDto(id, staging.Find(access.GetCurrentUser()!.UserId, id)?.FileName ?? "message.eml", PreviewDetail(mime, renderer, RootOf(http), id, raw!.LongLength)));
    }

    private static async Task<IResult> GetPreviewBody(string id, bool? images, bool? embed, MailAccessService access, AttachmentStaging staging, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (MimeMessage? mime, _) = await LoadPreviewAsync(access, staging, id, cancel);
        if (mime is null)
        {
            return Results.NotFound();
        }

        bool allowImages = images == true;
        return SendBody(http, renderer, mime, $"{RootOf(http)}/preview/{id}", allowImages, embed == true);
    }

    private static async Task<IResult> GetPreviewAttachment(
        string id, int index, bool? inline, MailAccessService access, AttachmentStaging staging, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (MimeMessage? mime, _) = await LoadPreviewAsync(access, staging, id, cancel);
        MimeEntity? entity = mime is null ? null : renderer.FindAttachment(mime, index);
        return entity is null ? Results.NotFound() : await SendEntityAsync(http, entity, MailBodyRenderer.FileNameOf(entity, index + 1), inline == true, cancel);
    }

    private static async Task<IResult> GetPreviewInlinePart(
        string id, string cid, MailAccessService access, AttachmentStaging staging, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (MimeMessage? mime, _) = await LoadPreviewAsync(access, staging, id, cancel);
        MimePart? part = mime is null ? null : renderer.FindByContentId(mime, cid);
        return part is null ? Results.NotFound() : await SendEntityAsync(http, part, MailBodyRenderer.FileNameOf(part, 1), inline: true, cancel);
    }

    private static async Task<IResult> GetPreviewRaw(string id, MailAccessService access, AttachmentStaging staging, CancellationToken cancel)
    {
        (MimeMessage? mime, byte[]? raw) = await LoadPreviewAsync(access, staging, id, cancel);
        return mime is null ? Results.NotFound() : Results.File(raw!, "message/rfc822", EmlName(mime.Subject, id));
    }

    /// <summary>Puts the message of a file into a folder (needs the right to change it): from then on it is a message like any other.</summary>
    private static async Task<IResult> ImportPreview(
        string id, ImportPreviewRequest request, MailAccessService access, AttachmentStaging staging, MailStore store, MailboxQuotaService quota, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        MailFolder? folder = await access.GetFolderAsync(user, request.FolderId, MailboxAccess.Edit, cancel);
        if (folder is null)
        {
            return Results.NotFound();
        }

        if (await quota.IsFullAsync(folder.MailboxId, cancel))
        {
            return new Failure(MailboxFullText);
        }

        (MimeMessage? mime, byte[]? raw) = await LoadPreviewAsync(access, staging, id, cancel);
        if (mime is null)
        {
            return Results.NotFound();
        }

        // It keeps the date it was written (so that it sorts where it belongs) and arrives read: whoever saves it has read it.
        DateTime? written = mime.Date == DateTimeOffset.MinValue ? null : mime.Date.UtcDateTime;
        MailMessage added = await store.AddAsync(folder.Id, new NewMessage(raw!) { ReceivedDate = written, IsRead = true }, cancel);
        return Results.Ok(new ImportResult(added.Id, folder.Id, await CountsOfAsync(store, [folder.Id], cancel)));
    }

    /// <summary>A name for the .eml of a message: its subject, without what a file name cannot have.</summary>
    private static string EmlName(string? subject, string fallback)
    {
        string name = string.Concat((subject ?? string.Empty).Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? ' ' : c)).Trim();
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\s+", " ");
        return (name.Length == 0 ? "message-" + fallback : name.Length > 80 ? name[..80].TrimEnd() : name) + ".eml";
    }

    /// <summary>The messages of the conversation that a message belongs to, oldest first (see <see cref="MailConversations.ThreadAsync"/>).</summary>
    private static async Task<IResult> GetThread(long id, MailAccessService access, MailStore store, MailListService lists, CancellationToken cancel)
    {
        (_, MailMessage? message, _, IResult? error) = await RequireMessageAsync(access, store, id, MailboxAccess.Read, cancel);
        if (message is null)
        {
            return error!;
        }

        IReadOnlyList<ThreadMessage> thread = await lists.GetThreadAsync(message, cancel);
        return Results.Ok(thread.Select(t => new ThreadMessageDto(
            t.Id, t.FolderId, t.FolderKind.ToString(), t.Subject, t.FromName, t.FromAddress, t.ToSummary, t.Preview, t.ReceivedDate, t.IsRead, t.IsStarred, t.HasAttachments)).ToList());
    }

    /// <summary>The message text as a self-contained HTML document for a sandboxed iframe (no scripts, restricted resources).</summary>
    private static async Task<IResult> GetBody(
        long id, bool? images, bool? embed, MailAccessService access, MailStore store, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (_, MailMessage? message, _, IResult? error) = await RequireMessageAsync(access, store, id, MailboxAccess.Read, cancel);
        if (message is null)
        {
            return error!;
        }

        MimeMessage? mime = await LoadMimeAsync(store, id, cancel);
        if (mime is null)
        {
            return Results.NotFound();
        }

        bool allowImages = images == true;
        return SendBody(http, renderer, mime, $"{RootOf(http)}/messages/{id}", allowImages, embed == true);
    }

    /// <param name="embed">
    /// The document stands on its own, for an app that keeps it: the pictures of the message are in it, and so are the rules of what it may load (the header
    /// that says them to a browser is gone once the document is a file).
    /// </param>
    private static IResult SendBody(HttpContext http, MailBodyRenderer renderer, MimeMessage mime, string urlBase, bool allowImages, bool embed)
    {
        RenderedBody body = renderer.Render(mime, urlBase, allowImages);
        string imageSources = allowImages ? "img-src 'self' data: https: http:" : "img-src 'self' data:";
        string policy = $"default-src 'none'; {imageSources}; style-src 'unsafe-inline'; font-src {(allowImages ? "data: https:" : "data:")}; base-uri 'none'; form-action 'none'";
        http.Response.Headers.ContentSecurityPolicy = policy;
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.CacheControl = "private, max-age=0, must-revalidate";

        string document = embed ? MailBodyRenderer.BuildDocument(renderer.EmbedPictures(body, mime, urlBase), policy) : MailBodyRenderer.BuildDocument(body);
        return Results.Content(document, "text/html; charset=utf-8");
    }

    /// <summary>
    /// The message as a page of its own for printing: header and body in one document, so that the browser can break it into pages
    /// (a frame inside the page cannot be, and browsers on phones cannot print a frame at all). It carries one script, found by its
    /// nonce, that opens the print dialog; the body is the same sanitised HTML as in the reader and cannot run anything.
    /// </summary>
    private static async Task<IResult> GetPrint(
        long id, bool? images, MailAccessService access, MailStore store, MailBodyRenderer renderer, Fmt fmt, IStringLocalizer<SharedResource> l,
        HttpContext http, CancellationToken cancel)
    {
        (_, MailMessage? message, _, IResult? error) = await RequireMessageAsync(access, store, id, MailboxAccess.Read, cancel);
        if (message is null)
        {
            return error!;
        }

        MimeMessage? mime = await LoadMimeAsync(store, id, cancel);
        if (mime is null)
        {
            return Results.NotFound();
        }

        bool allowImages = images == true;
        RenderedBody body = renderer.Render(mime, $"{RootOf(http)}/messages/{id}", allowImages);
        static string People(IEnumerable<MailboxAddress> addresses)
            => string.Join(", ", addresses.Select(a => string.IsNullOrWhiteSpace(a.Name) ? a.Address : $"{a.Name} <{a.Address}>"));

        var rows = new List<PrintRow>
        {
            new(l["From"], People(mime.From.Mailboxes)),
            new(l["To"], People(mime.To.Mailboxes)),
            new(l["Cc"], People(mime.Cc.Mailboxes)),
            new(l["Date"], fmt.DateTimeText(message.ReceivedDate)),
            new(l["Attachments"], string.Join(", ", renderer.GetAttachments(mime).Select(a => $"{a.FileName} ({Fmt.Size(a.Size)})"))),
        };

        string nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        string imageSources = allowImages ? "img-src 'self' data: https: http:" : "img-src 'self' data:";
        http.Response.Headers.ContentSecurityPolicy = $"default-src 'none'; {imageSources}; style-src 'unsafe-inline'; script-src 'nonce-{nonce}'; font-src data:; base-uri 'none'; form-action 'none'";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.CacheControl = "private, no-store";

        string subject = string.IsNullOrWhiteSpace(mime.Subject) ? l["(no subject)"].Value : mime.Subject;
        string document = MailBodyRenderer.BuildPrintDocument(
            body, subject, rows, l["Print"].Value, l["Close"].Value, System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, nonce);
        return Results.Content(document, "text/html; charset=utf-8");
    }

    private static async Task<IResult> GetAttachment(
        long id, int index, bool? inline, MailAccessService access, MailStore store, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (_, MailMessage? message, _, IResult? error) = await RequireMessageAsync(access, store, id, MailboxAccess.Read, cancel);
        if (message is null)
        {
            return error!;
        }

        MimeMessage? mime = await LoadMimeAsync(store, id, cancel);
        MimeEntity? entity = mime is null ? null : renderer.FindAttachment(mime, index);
        if (entity is null)
        {
            return Results.NotFound();
        }

        return await SendEntityAsync(http, entity, MailBodyRenderer.FileNameOf(entity, index + 1), inline == true, cancel);
    }

    private static async Task<IResult> GetInlinePart(
        long id, string cid, MailAccessService access, MailStore store, MailBodyRenderer renderer, HttpContext http, CancellationToken cancel)
    {
        (_, MailMessage? message, _, IResult? error) = await RequireMessageAsync(access, store, id, MailboxAccess.Read, cancel);
        if (message is null)
        {
            return error!;
        }

        MimeMessage? mime = await LoadMimeAsync(store, id, cancel);
        MimePart? part = mime is null ? null : renderer.FindByContentId(mime, cid);
        return part is null ? Results.NotFound() : await SendEntityAsync(http, part, MailBodyRenderer.FileNameOf(part, 1), inline: true, cancel);
    }

    private static async Task<IResult> GetRaw(long id, MailAccessService access, MailStore store, CancellationToken cancel)
    {
        (_, MailMessage? message, _, IResult? error) = await RequireMessageAsync(access, store, id, MailboxAccess.Read, cancel);
        if (message is null)
        {
            return error!;
        }

        byte[]? raw = await store.GetRawAsync(id, cancel);
        return raw is null ? Results.NotFound() : Results.File(raw, "message/rfc822", EmlName(message.Subject, id.ToString()));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Changes
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ChangeFlags(FlagsRequest request, MailAccessService access, MailStore store, CancellationToken cancel)
    {
        (MailUser? user, List<MailMessage> messages, IResult? error) = await AllowedMessagesAsync(access, store, request.Ids, MailboxAccess.Edit, cancel);
        if (user is null)
        {
            return error!;
        }

        int changed = await store.ChangeFlagsAsync(messages.Select(m => m.Id), new FlagChange { IsRead = request.IsRead, IsStarred = request.IsStarred }, cancel);
        return Results.Ok(new ChangeResult(changed, await CountsOfAsync(store, messages.Select(m => m.FolderId), cancel)));
    }

    internal static async Task<IResult> MoveMessages(MoveRequest request, MailAccessService access, MailStore store, MailboxQuotaService quota, CancellationToken cancel)
    {
        (MailUser? user, List<MailMessage> messages, IResult? error) = await AllowedMessagesAsync(access, store, request.Ids, MailboxAccess.Edit, cancel);
        if (user is null)
        {
            return error!;
        }

        MailFolder? target = await access.GetFolderAsync(user, request.FolderId, MailboxAccess.Edit, cancel);
        if (target is null)
        {
            return Results.NotFound();
        }

        // Moving between mailboxes needs the same rights on both sides; the tenant filter keeps it inside the tenant. Into a mailbox that is full
        // (moving inside a mailbox changes nothing there) nothing can be moved.
        if (messages.Any(m => m.MailboxId != target.MailboxId) && await quota.IsFullAsync(target.MailboxId, cancel))
        {
            return new Failure(MailboxFullText);
        }

        IReadOnlyList<MailMessage> moved = await store.MoveAsync(messages.Select(m => m.Id), target.Id, cancel);
        return Results.Ok(new ChangeResult(moved.Count, await CountsOfAsync(store, messages.Select(m => m.FolderId).Append(target.Id), cancel)));
    }

    private static async Task<IResult> DeleteMessages(DeleteRequest request, MailAccessService access, MailStore store, FolderService folders, CancellationToken cancel)
    {
        (MailUser? user, List<MailMessage> messages, IResult? error) = await AllowedMessagesAsync(access, store, request.Ids, MailboxAccess.Edit, cancel);
        if (user is null)
        {
            return error!;
        }

        long[] folderIds = messages.Select(m => m.FolderId).Distinct().ToArray();
        int affected = await store.DeleteAsync(messages.Select(m => m.Id), request.Permanent, cancel);
        long[] trashIds = await folders.GetTrashIdsAsync(messages.Select(m => m.MailboxId), cancel);
        return Results.Ok(new ChangeResult(affected, await CountsOfAsync(store, folderIds.Concat(trashIds), cancel)));
    }

    private static async Task<IResult> MarkSpam(SpamRequest request, MailAccessService access, MailStore store, FolderService folders, CancellationToken cancel)
    {
        (MailUser? user, List<MailMessage> messages, IResult? error) = await AllowedMessagesAsync(access, store, request.Ids, MailboxAccess.Edit, cancel);
        if (user is null)
        {
            return error!;
        }

        int moved = 0;
        var touched = new List<long>();
        foreach (IGrouping<long, MailMessage> mailbox in messages.GroupBy(m => m.MailboxId))
        {
            MailFolder? target = await folders.FindByKindAsync(mailbox.Key, request.NotSpam ? FolderKind.Inbox : FolderKind.Junk, cancel);
            if (target is null)
            {
                continue;
            }

            moved += (await store.MoveAsync(mailbox.Select(m => m.Id), target.Id, cancel)).Count;
            touched.Add(target.Id);
        }

        return Results.Ok(new ChangeResult(moved, await CountsOfAsync(store, messages.Select(m => m.FolderId).Concat(touched), cancel)));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Folders
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> CreateFolder(CreateFolderRequest request, MailAccessService access, FolderService folders, CancellationToken cancel)
    {
        (MailUser? user, IResult? error) = await RequireMailboxAsync(access, request.MailboxId, MailboxAccess.Manage, cancel);
        if (user is null)
        {
            return error!;
        }

        (MailFolder? folder, string? failure) = await folders.CreateUnderAsync(request.MailboxId, request.ParentId, request.Path, cancel);
        return folder is null ? new Failure(failure) : Results.Ok(new { id = folder.Id });
    }

    /// <summary>Moves a folder below another folder of the same mailbox, or to the top level.</summary>
    private static async Task<IResult> MoveFolder(long id, MoveFolderRequest request, MailAccessService access, FolderService folders, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        MailFolder? folder = user is null ? null : await access.GetFolderAsync(user, id, MailboxAccess.Manage, cancel);
        if (folder is null)
        {
            return Results.NotFound();
        }

        // The target must be a folder of the same mailbox; a foreign id gets no more than "not found".
        if (request.ParentId is long parentId)
        {
            MailFolder? parent = await access.GetFolderAsync(user!, parentId, MailboxAccess.Manage, cancel);
            if (parent is null || parent.MailboxId != folder.MailboxId)
            {
                return Results.NotFound();
            }
        }

        string? failure = await folders.MoveAsync(id, request.ParentId, cancel);
        return failure is null ? Results.Ok() : new Failure(failure);
    }

    /// <summary>
    /// "Fetch mail now" for everybody: fetches the connected accounts that feed the mailboxes of the user and reports what came in.
    /// Waits a good while for the result; what takes longer goes on in the background.
    /// </summary>
    private static async Task<IResult> SyncNow(MailAccessService access, UserSyncService sync, CurrentUser current, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!sync.IsEnabled)
        {
            return new Failure("Fetching is switched off on this server.");
        }

        UserSyncResult result = await sync.SyncAsync(user, TimeSpan.FromSeconds(25), current.Can(Permissions.AccountsManage), cancel);
        return Results.Ok(new SyncResultDto(result.Accounts, result.Synced, result.Downloaded, result.Failed, result.AlreadyRunning, result.StillRunning, result.Problems.FirstOrDefault()));
    }

    private static async Task<IResult> RenameFolder(long id, RenameFolderRequest request, MailAccessService access, FolderService folders, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        MailFolder? folder = user is null ? null : await access.GetFolderAsync(user, id, MailboxAccess.Manage, cancel);
        if (folder is null)
        {
            return Results.NotFound();
        }

        string? failure = await folders.RenameAsync(id, request.Path, cancel);
        return failure is null ? Results.Ok() : new Failure(failure);
    }

    private static async Task<IResult> DeleteFolder(long id, MailAccessService access, FolderService folders, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        MailFolder? folder = user is null ? null : await access.GetFolderAsync(user, id, MailboxAccess.Manage, cancel);
        if (folder is null)
        {
            return Results.NotFound();
        }

        string? failure = await folders.DeleteAsync(id, cancel);
        return failure is null ? Results.Ok() : new Failure(failure);
    }

    private static async Task<IResult> MarkFolderRead(long id, MailAccessService access, MailStore store, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        MailFolder? folder = user is null ? null : await access.GetFolderAsync(user, id, MailboxAccess.Edit, cancel);
        if (folder is null)
        {
            return Results.NotFound();
        }

        int changed = await store.MarkFolderReadAsync(id, cancel);
        return Results.Ok(new ChangeResult(changed, await CountsOfAsync(store, new[] { id }, cancel)));
    }

    private static async Task<IResult> EmptyFolder(long id, MailAccessService access, MailStore store, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        MailFolder? folder = user is null ? null : await access.GetFolderAsync(user, id, MailboxAccess.Edit, cancel);
        if (folder is null)
        {
            return Results.NotFound();
        }

        if (folder.Kind is not (FolderKind.Trash or FolderKind.Junk))
        {
            return new Failure("Only the trash and the spam folder can be emptied.");
        }

        int removed = await store.EmptyFolderAsync(id, cancel);
        return Results.Ok(new ChangeResult(removed, await CountsOfAsync(store, new[] { id }, cancel)));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Writing
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> UploadAttachment(HttpContext http, MailAccessService access, AttachmentStaging staging, AppConfig config, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        IFormCollection form = await http.Request.ReadFormAsync(cancel);
        IFormFile? file = form.Files.FirstOrDefault();
        if (file is null)
        {
            return new Failure("No file.");
        }

        try
        {
            await using Stream stream = file.OpenReadStream();
            StagedAttachment staged = await staging.SaveAsync(user.UserId, file.FileName, file.ContentType, stream, (long)config.Server.MaxUploadMb * 1024 * 1024, cancel);
            return Results.Ok(staged);
        }
        catch (InvalidOperationException ex)
        {
            return new Failure(ex.Message);
        }
    }

    private static IResult DeleteAttachment(string id, MailAccessService access, AttachmentStaging staging)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        staging.Delete(user.UserId, id);
        return Results.Ok();
    }

    private static async Task<IResult> PrepareReply(long messageId, string? mode, MailAccessService access, ComposeService compose, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        ComposeModel? model = user is null ? null : await compose.PrepareReplyAsync(user, messageId, mode ?? "reply", cancel);
        return model is null ? Results.NotFound() : Results.Ok(model);
    }

    private static async Task<IResult> OpenDraft(long id, MailAccessService access, ComposeService compose, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        ComposeModel? model = user is null ? null : await compose.OpenDraftAsync(user, id, cancel);
        return model is null ? Results.NotFound() : Results.Ok(model);
    }

    private static async Task<IResult> SaveDraft(ComposeModel model, MailAccessService access, ComposeService compose, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        ComposeResult result = await compose.SaveDraftAsync(user, model, cancel);
        return result.Ok ? Results.Ok(new { ok = true, draftId = result.DraftId }) : new Failure(result.Error);
    }

    private static async Task<IResult> DiscardDraft(long id, MailAccessService access, ComposeService compose, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        await compose.DiscardDraftAsync(user, id, cancel);
        return Results.Ok();
    }

    private static async Task<IResult> Send(ComposeModel model, MailAccessService access, ComposeService compose, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        ComposeResult result = await compose.SendAsync(user, model, cancel);
        return result.Ok ? Results.Ok(new { ok = true }) : new Failure(result.Error);
    }

    private static async Task<IResult> Contacts(string? q, MailAccessService access, ContactService contacts, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        return user is null ? Results.Unauthorized() : Results.Ok(await contacts.SuggestAsync(user, q, 8, cancel));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Live updates (server-sent events)
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task Events(HttpContext http, MailAccessService access, MailEventHub hub, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        HashSet<long> mailboxIds = (await access.GetMailboxesAsync(user, cancel)).Select(m => m.Mailbox.Id).ToHashSet();
        var channel = Channel.CreateBounded<MailEvent>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest });
        using IDisposable subscription = hub.Subscribe(e =>
        {
            if (mailboxIds.Contains(e.MailboxId))
            {
                channel.Writer.TryWrite(e);
            }
        });

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        await http.Response.WriteAsync("retry: 5000\n\n", cancel);
        await http.Response.Body.FlushAsync(cancel);

        // The connection ends after a while; the browser reconnects by itself, which also refreshes the mailbox list of the user.
        DateTime until = DateTime.UtcNow.AddMinutes(10);
        try
        {
            while (!cancel.IsCancellationRequested && DateTime.UtcNow < until)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                wait.CancelAfter(TimeSpan.FromSeconds(25));
                try
                {
                    MailEvent evt = await channel.Reader.ReadAsync(wait.Token);
                    string json = System.Text.Json.JsonSerializer.Serialize(
                        new { kind = evt.Kind.ToString(), mailboxId = evt.MailboxId, folderId = evt.FolderId, messageId = evt.MessageId },
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                    await http.Response.WriteAsync($"event: mail\ndata: {json}\n\n", cancel);
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    await http.Response.WriteAsync(": ping\n\n", cancel);
                }

                await http.Response.Body.FlushAsync(cancel);
            }
        }
        catch (OperationCanceledException)
        {
            // The browser went away.
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<(MailUser? User, IResult? Error)> RequireMailboxAsync(MailAccessService access, long mailboxId, MailboxAccess minimum, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return (null, Results.Unauthorized());
        }

        MailboxAccess? level = await access.GetAccessAsync(user, mailboxId, cancel);
        return level >= minimum ? (user, null) : (null, Results.NotFound());
    }

    private static async Task<(MailUser? User, MailMessage? Message, MailboxAccess Access, IResult? Error)> RequireMessageAsync(
        MailAccessService access, MailStore store, long id, MailboxAccess minimum, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return (null, null, default, Results.Unauthorized());
        }

        MailMessage? message = await store.FindAsync(id, cancel);
        MailboxAccess? level = message is null ? null : await access.GetAccessAsync(user, message.MailboxId, cancel);
        return message is null || level is null || level < minimum
            ? (null, null, default, Results.NotFound())
            : (user, message, level.Value, null);
    }

    /// <summary>The messages of the request the user may change (others are silently left out).</summary>
    private static async Task<(MailUser? User, List<MailMessage> Messages, IResult? Error)> AllowedMessagesAsync(
        MailAccessService access, MailStore store, long[] ids, MailboxAccess minimum, CancellationToken cancel)
    {
        MailUser? user = access.GetCurrentUser();
        if (user is null)
        {
            return (null, new List<MailMessage>(), Results.Unauthorized());
        }

        long[] wanted = ids.Distinct().Take(1000).ToArray();
        List<MailMessage> messages = await store.FindManyAsync(wanted, cancel);
        var allowed = new List<MailMessage>();
        foreach (IGrouping<long, MailMessage> mailbox in messages.GroupBy(m => m.MailboxId))
        {
            if (await access.GetAccessAsync(user, mailbox.Key, cancel) >= minimum)
            {
                allowed.AddRange(mailbox);
            }
        }

        return allowed.Count == 0 ? (null, allowed, Results.NotFound()) : (user, allowed, null);
    }

    private static async Task<Dictionary<long, CountsDto>> CountsOfAsync(MailStore store, IEnumerable<long> folderIds, CancellationToken cancel)
    {
        Dictionary<long, (int Total, int Unread)> counts = await store.GetCountsAsync(folderIds.Distinct(), cancel);
        return counts.ToDictionary(c => c.Key, c => new CountsDto(c.Value.Unread, c.Value.Total));
    }

    private static async Task<MimeMessage?> LoadMimeAsync(MailStore store, long id, CancellationToken cancel)
    {
        byte[]? raw = await store.GetRawAsync(id, cancel);
        if (raw is null)
        {
            return null;
        }

        using var stream = new MemoryStream(raw, writable: false);
        return await MimeMessage.LoadAsync(ParserOptions.Default, stream, cancel);
    }

    private static List<AddressDto> ToDto(IEnumerable<MailboxAddress> addresses)
        => addresses.Select(a => new AddressDto(a.Name ?? string.Empty, a.Address)).ToList();

    /// <summary>Serves an attachment safely: only harmless types may open inside the browser, everything else downloads.</summary>
    private static async Task<IResult> SendEntityAsync(HttpContext http, MimeEntity entity, string fileName, bool inline, CancellationToken cancel)
    {
        using var stream = new MemoryStream();
        switch (entity)
        {
            case MimePart { Content: not null } part:
                await part.Content.DecodeToAsync(stream, cancel);
                break;
            case MessagePart { Message: not null } messagePart:
                await messagePart.Message.WriteToAsync(stream, cancel);
                break;
        }

        string type = entity is MessagePart ? "message/rfc822" : entity.ContentType.MimeType.ToLowerInvariant();
        bool safe = inline && SafeInlineTypes.Contains(type);
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
        http.Response.Headers.CacheControl = "private, max-age=3600";

        var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(safe ? "inline" : "attachment");
        disposition.SetHttpFileName(fileName);
        http.Response.Headers.ContentDisposition = disposition.ToString();
        return Results.File(stream.ToArray(), safe ? type : "application/octet-stream");
    }

    /// <summary>
    /// A 400 whose message is shown to the user. The services return English texts; they are the translation keys, so the text
    /// goes out in the language of the request.
    /// </summary>
    /// <summary>What a person is told who puts mail into a mailbox that has reached its storage limit (translated by <see cref="Failure"/>).</summary>
    private const string MailboxFullText = "This mailbox is full: it takes no new mail until something is deleted.";

    private sealed class Failure(string? message, bool outdated = false) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            var localizer = http.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();
            string text = string.IsNullOrEmpty(message) ? string.Empty : localizer[message].Value;
            return (outdated ? Results.BadRequest(new { error = text, outdated }) : Results.BadRequest(new { error = text, message = text })).ExecuteAsync(http);
        }
    }
}
