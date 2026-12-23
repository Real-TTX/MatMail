using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Ganss.Xss;
using MatMail.Data;
using MatMail.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using MimeKit;
using MimeKit.Text;
using MimeKit.Utils;

namespace MatMail.Messaging;

/// <summary>Everything the compose window edits.</summary>
public sealed class ComposeModel
{
    /// <summary>
    /// The name the client gave this message (32 hexadecimal digits), the same at every try: the Message-ID is made of it. When the answer to a try got
    /// lost, the next one does not send the message again, and does not leave a second draft.
    /// </summary>
    public string? Key { get; set; }

    /// <summary>The saved draft this window continues (it is replaced on every save and removed on send).</summary>
    public long? DraftId { get; set; }

    /// <summary>The address to send from (one of the user's send identities).</summary>
    public string From { get; set; } = string.Empty;
    public List<string> To { get; set; } = new();
    public List<string> Cc { get; set; } = new();
    public List<string> Bcc { get; set; } = new();
    public string Subject { get; set; } = string.Empty;
    public string Html { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? InReplyTo { get; set; }
    public string? References { get; set; }

    /// <summary>When sent, the original is marked answered.</summary>
    public long? ReplyToMessageId { get; set; }

    /// <summary>When sent, the original is marked forwarded.</summary>
    public long? ForwardOfMessageId { get; set; }

    /// <summary>Forwarding: take the original's attachments along.</summary>
    public bool IncludeOriginalAttachments { get; set; }
    public List<string> AttachmentIds { get; set; } = new();

    /// <summary>What the server staged for a draft or a forward (shown as chips; the window sends back <see cref="AttachmentIds"/>).</summary>
    public List<StagedAttachment> Attachments { get; set; } = new();
}

public sealed record ComposeResult(bool Ok, string? Error, long? DraftId = null);

/// <summary>
/// Writing mail: builds the message from what the compose window sends (HTML + plain text, attachments, inline pictures), prepares
/// replies and forwards, keeps drafts and hands finished mail to <see cref="MailSubmission"/>.
/// </summary>
public sealed partial class ComposeService
{
    /// <summary>Two tries of one message wait for each other (the first may still run while the client, without an answer, starts the second).</summary>
    private static readonly SemaphoreSlim[] Turns = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    private readonly MailAccessService _access;
    private readonly MailSubmission _submission;
    private readonly MailStore _store;
    private readonly FolderService _folders;
    private readonly AttachmentStaging _staging;
    private readonly MailBodyRenderer _renderer;
    private readonly Configuration.AppConfig _config;
    private readonly MatMailDbContext _db;
    private readonly IStringLocalizer<SharedResource> _l;

    public ComposeService(
        MailAccessService access, MailSubmission submission, MailStore store, FolderService folders, AttachmentStaging staging,
        MailBodyRenderer renderer, Configuration.AppConfig config, MatMailDbContext db, IStringLocalizer<SharedResource> l)
    {
        _access = access;
        _submission = submission;
        _store = store;
        _folders = folders;
        _staging = staging;
        _renderer = renderer;
        _config = config;
        _db = db;
        _l = l;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Sending and drafts
    // ---------------------------------------------------------------------------------------------------------------

    public async Task<ComposeResult> SendAsync(MailUser user, ComposeModel model, CancellationToken cancel = default)
    {
        SendIdentity? identity = await _access.FindSendIdentityAsync(user, model.From, cancel);
        if (identity is null)
        {
            return new ComposeResult(false, "You are not allowed to send as this address.");
        }

        // "Message sent." has to be true for everybody in the window: one that cannot be read is said, not left out.
        if (model.To.Concat(model.Cc).Concat(model.Bcc).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && ParseAddress(v) is null) is { } unreadable)
        {
            return new ComposeResult(false, string.Format(_l["“{0}” is not a valid e-mail address."].Value, unreadable));
        }

        List<MailboxAddress> to = ReadAddresses(model.To).ToList();
        List<MailboxAddress> cc = ReadAddresses(model.Cc).ToList();
        List<MailboxAddress> bcc = ReadAddresses(model.Bcc).ToList();
        if (to.Count + cc.Count + bcc.Count == 0)
        {
            return new ComposeResult(false, "Add at least one recipient.");
        }

        if (to.Count + cc.Count + bcc.Count > _config.Smtp.MaxRecipients)
        {
            return new ComposeResult(false, "Too many recipients.");
        }

        string messageId = MessageIdFor(identity, model.Key);
        return await InTurnAsync(messageId, () => SendOnceAsync(user, identity, model, messageId, to.Concat(cc).Concat(bcc).Select(a => a.Address).ToList(), cancel), cancel);
    }

    private async Task<ComposeResult> SendOnceAsync(
        MailUser user, SendIdentity identity, ComposeModel model, string messageId, List<string> recipients, CancellationToken cancel)
    {
        // An earlier try went out and only its answer got lost: the copy in "Sent" says so.
        if (await CopiesOf(identity, messageId).AnyAsync(m => m.Folder!.Kind == FolderKind.Sent, cancel))
        {
            await AfterSendAsync(user, identity, model, messageId, cancel);
            return new ComposeResult(true, null);
        }

        MimeMessage message;
        try
        {
            message = await BuildAsync(user, identity, model, messageId, cancel);
        }
        catch (InvalidOperationException ex)
        {
            return new ComposeResult(false, ex.Message);
        }

        byte[] raw = MimeSerializer.ToBytes(message);
        if (raw.LongLength > (long)_config.Server.MaxUploadMb * 1024 * 1024)
        {
            return new ComposeResult(false, "The message is too large.");
        }

        // From here on it goes to the end even when the client hangs up: stopped half way, some would have it and some not.
        SubmissionResult result = await _submission.SubmitAsync(new SubmissionRequest
        {
            Raw = raw,
            EnvelopeFrom = identity.Alias.Address,
            Recipients = recipients,
            TenantId = user.TenantId,
            MailboxId = identity.Mailbox.Id,
            SenderUserId = user.UserId,
            SaveToSent = true,
            Source = SubmissionSource.Web,
            Peer = user.AccountName,
        }, CancellationToken.None);

        if (!result.Accepted)
        {
            // Whose mailbox is full (the text the SMTP server answers has no room for the addresses).
            if (result.Temporary && result.Rejected.Count > 0)
            {
                return new ComposeResult(false, string.Format(
                    _l["{0}: the mailbox is full and takes no new mail until something is deleted. Nothing was sent."].Value, string.Join(", ", result.Rejected)));
            }

            return new ComposeResult(false, result.Error ?? "The message could not be sent.");
        }

        await AfterSendAsync(user, identity, model, messageId, CancellationToken.None);
        return new ComposeResult(true, null);
    }

    /// <summary>Saves the message into the Drafts folder of the sending mailbox (replacing the previous version).</summary>
    public async Task<ComposeResult> SaveDraftAsync(MailUser user, ComposeModel model, CancellationToken cancel = default)
    {
        SendIdentity? identity = await _access.FindSendIdentityAsync(user, model.From, cancel);
        if (identity is null)
        {
            return new ComposeResult(false, "You are not allowed to send as this address.");
        }

        string messageId = MessageIdFor(identity, model.Key);
        return await InTurnAsync(messageId, () => SaveDraftOnceAsync(user, identity, model, messageId, cancel), cancel);
    }

    private async Task<ComposeResult> SaveDraftOnceAsync(MailUser user, SendIdentity identity, ComposeModel model, string messageId, CancellationToken cancel)
    {
        MimeMessage message;
        try
        {
            message = await BuildAsync(user, identity, model, messageId, cancel, forDraft: true);
        }
        catch (InvalidOperationException ex)
        {
            return new ComposeResult(false, ex.Message);
        }

        MailFolder? drafts = await _folders.FindByKindAsync(identity.Mailbox.Id, FolderKind.Drafts, cancel);
        if (drafts is null)
        {
            return new ComposeResult(false, "The mailbox has no Drafts folder.");
        }

        MailMessage saved = await _store.AddAsync(drafts.Id, new NewMessage(MimeSerializer.ToBytes(message)) { IsDraft = true, IsRead = true }, cancel);
        await RemoveDraftAsync(user, model.DraftId, saved.Id, cancel);
        await RemoveDraftsOfAsync(identity, messageId, saved.Id, cancel);
        return new ComposeResult(true, null, saved.Id);
    }

    /// <summary>The Message-ID of a message: made of the name the client gave it, or a new one (an earlier version of the client gives none).</summary>
    private string MessageIdFor(SendIdentity identity, string? key)
    {
        string id = MimeUtils.GenerateMessageId(MailAddresses.DomainOf(identity.Alias.Address) is { Length: > 0 } domain ? domain : _config.Server.Hostname);
        return key is not null && ClientKey().IsMatch(key) ? key + id[id.LastIndexOf('@')..] : id;
    }

    private static async Task<ComposeResult> InTurnAsync(string messageId, Func<Task<ComposeResult>> work, CancellationToken cancel)
    {
        SemaphoreSlim turn = Turns[(uint)messageId.GetHashCode() % Turns.Length];
        await turn.WaitAsync(cancel);
        try
        {
            return await work();
        }
        finally
        {
            turn.Release();
        }
    }

    public async Task DiscardDraftAsync(MailUser user, long draftId, CancellationToken cancel = default)
        => await RemoveDraftAsync(user, draftId, null, cancel);

    /// <summary>Reads a saved draft back into the compose window (its attachments are staged again).</summary>
    public async Task<ComposeModel?> OpenDraftAsync(MailUser user, long messageId, CancellationToken cancel = default)
    {
        MailMessage? draft = await _db.MailMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId && m.IsDraft, cancel);
        if (draft is null || await _access.GetAccessAsync(user, draft.MailboxId, cancel) is not MailboxAccess access || access < MailboxAccess.Edit)
        {
            return null;
        }

        byte[]? raw = await _store.GetRawAsync(messageId, cancel);
        if (raw is null)
        {
            return null;
        }

        using var stream = new MemoryStream(raw);
        MimeMessage message = await MimeMessage.LoadAsync(stream, cancel);
        var model = new ComposeModel
        {
            DraftId = messageId,
            From = message.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
            To = ShowRecipients(message.To),
            Cc = ShowRecipients(message.Cc),
            Bcc = ShowRecipients(message.Bcc),
            Subject = message.Subject ?? string.Empty,
            // A draft can come from elsewhere (a mail program, another person with access to the mailbox): into the page only as clean as a reply.
            Html = EmbedInlineImages(Sanitize(message.HtmlBody ?? TextToHtmlBody(message.TextBody), forDraft: true), message),
            InReplyTo = message.InReplyTo is null ? null : "<" + message.InReplyTo.Trim('<', '>') + ">",
            References = message.References.Count == 0 ? null : string.Join(' ', message.References.Select(r => "<" + r.Trim('<', '>') + ">")),
        };

        await StageAttachmentsAsync(user, message, model, cancel);
        return model;
    }

    /// <summary>The attachments of a message as if they had just been uploaded, so that the window can also take some of them off.</summary>
    private async Task StageAttachmentsAsync(MailUser user, MimeMessage message, ComposeModel model, CancellationToken cancel)
    {
        foreach (AttachmentInfo info in _renderer.GetAttachments(message))
        {
            using var content = new MemoryStream();
            switch (_renderer.FindAttachment(message, info.Index))
            {
                case MimePart { Content: not null } part:
                    await part.Content.DecodeToAsync(content, cancel);
                    break;
                case MessagePart { Message: not null } attached:
                    await attached.Message.WriteToAsync(content, cancel);
                    break;
                default:
                    continue;
            }

            content.Position = 0;
            StagedAttachment staged = await _staging.SaveAsync(user.UserId, info.FileName, info.ContentType, content, long.MaxValue, cancel);
            model.AttachmentIds.Add(staged.Id);
            model.Attachments.Add(staged);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Reply / forward
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The compose window content for "reply", "replyall" or "forward" of a message.</summary>
    public async Task<ComposeModel?> PrepareReplyAsync(MailUser user, long messageId, string mode, CancellationToken cancel = default)
    {
        MailMessage? original = await _db.MailMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, cancel);
        if (original is null || await _access.GetAccessAsync(user, original.MailboxId, cancel) is null)
        {
            return null;
        }

        byte[]? raw = await _store.GetRawAsync(messageId, cancel);
        if (raw is null)
        {
            return null;
        }

        using var stream = new MemoryStream(raw);
        MimeMessage message = await MimeMessage.LoadAsync(stream, cancel);

        IReadOnlyList<SendIdentity> identities = await _access.GetSendIdentitiesAsync(user, cancel);
        HashSet<string> mine = identities.Select(i => i.Alias.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        mine.UnionWith(await OwnAddressesAsync(user, cancel));

        var addressed = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Select(m => m.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        SendIdentity[] ofMailbox = identities.Where(i => i.Mailbox.Id == original.MailboxId).ToArray();
        // A shared mailbox answers for itself, whoever else the message names: the others who work in it look there for the answer.
        SendIdentity? from = ofMailbox.FirstOrDefault(i => addressed.Contains(i.Alias.Address))
                             ?? ofMailbox.FirstOrDefault(i => !i.IsOwn)
                             ?? identities.FirstOrDefault(i => addressed.Contains(i.Alias.Address))
                             ?? ofMailbox.FirstOrDefault()
                             ?? identities.FirstOrDefault();

        bool forward = mode.Equals("forward", StringComparison.OrdinalIgnoreCase);
        bool replyAll = mode.Equals("replyall", StringComparison.OrdinalIgnoreCase);
        var model = new ComposeModel
        {
            From = from?.Alias.Address ?? string.Empty,
            Subject = (forward ? "Fwd: " : "Re: ") + MessageParser.StripReplyPrefixes(message.Subject),
            InReplyTo = forward ? null : message.MessageId is null ? null : "<" + message.MessageId.Trim('<', '>') + ">",
            ReplyToMessageId = forward ? null : messageId,
            ForwardOfMessageId = forward ? messageId : null,
        };

        if (!forward)
        {
            IEnumerable<MailboxAddress> replyTo = message.ReplyTo.Mailboxes.Any() ? message.ReplyTo.Mailboxes : message.From.Mailboxes;
            model.To = replyTo.Select(Format).ToList();
            if (replyAll)
            {
                model.Cc = message.To.Mailboxes.Concat(message.Cc.Mailboxes)
                    .Where(m => !mine.Contains(m.Address) && !replyTo.Any(r => string.Equals(r.Address, m.Address, StringComparison.OrdinalIgnoreCase)))
                    .Select(Format).ToList();
            }

            model.References = string.Join(' ', message.References.Select(r => "<" + r.Trim('<', '>') + ">")
                .Concat(message.MessageId is null ? Array.Empty<string>() : new[] { "<" + message.MessageId.Trim('<', '>') + ">" }));
        }

        model.Html = forward ? ForwardedHtml(message) : QuotedHtml(message);
        if (forward)
        {
            model.IncludeOriginalAttachments = false;
            await StageAttachmentsAsync(user, message, model, cancel);
        }

        return model;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Building
    // ---------------------------------------------------------------------------------------------------------------

    private async Task<MimeMessage> BuildAsync(MailUser user, SendIdentity identity, ComposeModel model, string messageId, CancellationToken cancel, bool forDraft = false)
    {
        var message = new MimeMessage();
        string fromName = identity.IsOwn ? user.DisplayName : identity.Mailbox.Name;
        message.From.Add(new MailboxAddress(fromName, identity.Alias.Address));

        if (!identity.IsOwn)
        {
            // Sending as a shared mailbox or on behalf of somebody: the real sender stays visible, like "on behalf of".
            IReadOnlyList<SendIdentity> all = await _access.GetSendIdentitiesAsync(user, cancel);
            SendIdentity? own = all.FirstOrDefault(i => i.IsOwn);
            if (own is not null)
            {
                message.Sender = new MailboxAddress(user.DisplayName, own.Alias.Address);
            }
        }

        message.To.AddRange(KeepRecipients(model.To));
        message.Cc.AddRange(KeepRecipients(model.Cc));
        message.Bcc.AddRange(KeepRecipients(model.Bcc));
        message.Subject = model.Subject?.Trim() ?? string.Empty;
        message.Date = DateTimeOffset.Now;
        message.MessageId = messageId;
        message.Headers.Add("X-Mailer", "MatMail");
        if (!string.IsNullOrWhiteSpace(model.InReplyTo))
        {
            message.InReplyTo = model.InReplyTo.Trim('<', '>', ' ');
        }

        if (!string.IsNullOrWhiteSpace(model.References))
        {
            foreach (string reference in model.References.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                message.References.Add(reference.Trim('<', '>'));
            }
        }

        var builder = new BodyBuilder();
        string html = Sanitize(model.Html ?? string.Empty, forDraft);
        html = ExtractInlineImages(html, builder);
        builder.HtmlBody = WrapHtml(html);
        builder.TextBody = string.IsNullOrWhiteSpace(model.Text) ? HtmlText.ToPlainText(html).Trim() : model.Text;

        foreach (string id in model.AttachmentIds.Distinct())
        {
            StagedAttachment? staged = _staging.Find(user.UserId, id);
            Stream? content = staged is null ? null : _staging.OpenRead(user.UserId, id);
            if (staged is null || content is null)
            {
                throw new InvalidOperationException("An attachment is no longer available. Please add it again.");
            }

            using (content)
            {
                builder.Attachments.Add(staged.FileName, content, ContentType.Parse(staged.ContentType));
            }
        }

        if (model.IncludeOriginalAttachments && model.ForwardOfMessageId is long forwardOf && !forDraft)
        {
            await AddOriginalAttachmentsAsync(user, builder, forwardOf, cancel);
        }

        message.Body = builder.ToMessageBody();
        return message;
    }

    private async Task AddOriginalAttachmentsAsync(MailUser user, BodyBuilder builder, long messageId, CancellationToken cancel)
    {
        MailMessage? original = await _db.MailMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, cancel);
        if (original is null || await _access.GetAccessAsync(user, original.MailboxId, cancel) is null)
        {
            return;
        }

        byte[]? raw = await _store.GetRawAsync(messageId, cancel);
        if (raw is null)
        {
            return;
        }

        using var stream = new MemoryStream(raw);
        MimeMessage source = await MimeMessage.LoadAsync(stream, cancel);
        int number = 1;
        foreach (MimeEntity entity in _renderer.GetAttachments(source).Select(a => _renderer.FindAttachment(source, a.Index)).OfType<MimeEntity>())
        {
            if (entity is MimePart { Content: not null } part)
            {
                using var copy = new MemoryStream();
                part.Content.DecodeTo(copy);
                copy.Position = 0;
                builder.Attachments.Add(MailBodyRenderer.FileNameOf(part, number++), copy.ToArray(), part.ContentType);
            }
            else if (entity is MessagePart { Message: not null } messagePart)
            {
                using var copy = new MemoryStream();
                messagePart.Message.WriteTo(copy);
                builder.Attachments.Add(MailBodyRenderer.FileNameOf(messagePart, number++), copy.ToArray(), ContentType.Parse("message/rfc822"));
            }
        }
    }

    /// <summary>After sending: remove the draft, mark the original answered/forwarded, forget the uploads.</summary>
    private async Task AfterSendAsync(MailUser user, SendIdentity identity, ComposeModel model, string messageId, CancellationToken cancel)
    {
        await RemoveDraftAsync(user, model.DraftId, null, cancel);
        await RemoveDraftsOfAsync(identity, messageId, null, cancel);
        foreach (string id in model.AttachmentIds)
        {
            _staging.Delete(user.UserId, id);
        }

        if (model.ReplyToMessageId is long answered && await CanChangeAsync(user, answered, cancel))
        {
            await _store.ChangeFlagsAsync(new[] { answered }, new FlagChange { IsAnswered = true, IsRead = true }, cancel);
        }

        if (model.ForwardOfMessageId is long forwarded && await CanChangeAsync(user, forwarded, cancel))
        {
            await _store.ChangeFlagsAsync(new[] { forwarded }, new FlagChange { IsForwarded = true }, cancel);
        }
    }

    private async Task<bool> CanChangeAsync(MailUser user, long messageId, CancellationToken cancel)
    {
        long? mailboxId = await _db.MailMessages.AsNoTracking().Where(m => m.Id == messageId).Select(m => (long?)m.MailboxId).FirstOrDefaultAsync(cancel);
        return mailboxId is long id && await _access.GetAccessAsync(user, id, cancel) >= MailboxAccess.Edit;
    }

    private async Task RemoveDraftAsync(MailUser user, long? draftId, long? except, CancellationToken cancel)
    {
        if (draftId is not long id || id == except)
        {
            return;
        }

        MailMessage? draft = await _db.MailMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.IsDraft, cancel);
        if (draft is not null && await _access.GetAccessAsync(user, draft.MailboxId, cancel) >= MailboxAccess.Edit)
        {
            await _store.DeleteAsync(new[] { id }, permanent: true, cancel);
        }
    }

    /// <summary>Drafts of this very message the client knows nothing of, because the answer to saving them got lost.</summary>
    private async Task RemoveDraftsOfAsync(SendIdentity identity, string messageId, long? except, CancellationToken cancel)
    {
        long[] drafts = await CopiesOf(identity, messageId).Where(m => m.IsDraft && m.Id != except).Select(m => m.Id).ToArrayAsync(cancel);
        if (drafts.Length > 0)
        {
            await _store.DeleteAsync(drafts, permanent: true, cancel);
        }
    }

    private IQueryable<MailMessage> CopiesOf(SendIdentity identity, string messageId)
    {
        string header = "<" + messageId + ">";   // as the parser stores it
        return _db.MailMessages.AsNoTracking().Where(m => m.MailboxId == identity.Mailbox.Id && m.MessageIdHeader == header);
    }

    private async Task<IEnumerable<string>> OwnAddressesAsync(MailUser user, CancellationToken cancel)
        => await _db.MailboxAliases.AsNoTracking().Where(a => a.Mailbox!.OwnerUserId == user.UserId).Select(a => a.Address).ToListAsync(cancel);

    // ---------------------------------------------------------------------------------------------------------------
    // Quoting
    // ---------------------------------------------------------------------------------------------------------------

    private string QuotedHtml(MimeMessage original)
    {
        string header = WebUtility.HtmlEncode(string.Format(
            _l["On {0}, {1} wrote:"].Value, original.Date.LocalDateTime.ToString("f", CultureInfo.CurrentCulture), Describe(original.From.Mailboxes.FirstOrDefault())));
        return "<p><br></p><div class=\"mm-quote-header\">" + header + "</div><blockquote class=\"mm-quote\">" + OriginalBodyForQuote(original) + "</blockquote>";
    }

    private string ForwardedHtml(MimeMessage original)
    {
        string Row(string label, string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty : $"<div><b>{WebUtility.HtmlEncode(label)}:</b> {WebUtility.HtmlEncode(value)}</div>";
        string header =
            "<div class=\"mm-forward-header\">" + WebUtility.HtmlEncode(_l["---------- Forwarded message ----------"].Value)
            + Row(_l["From"].Value, string.Join(", ", original.From.Mailboxes.Select(Describe)))
            + Row(_l["Date"].Value, original.Date.LocalDateTime.ToString("f", CultureInfo.CurrentCulture))
            + Row(_l["Subject"].Value, original.Subject)
            + Row(_l["To"].Value, string.Join(", ", original.To.Mailboxes.Select(Describe)))
            + "</div>";
        return "<p><br></p>" + header + "<div>" + EmbedInlineImages(OriginalBodyForQuote(original, withPictures: true), original) + "</div>";
    }

    /// <param name="withPictures">Those the message brings along. One from the internet never: showing it here would tell its sender that somebody reads.</param>
    private string OriginalBodyForQuote(MimeMessage original, bool withPictures = false)
    {
        string html = original.HtmlBody ?? TextToHtmlBody(original.TextBody);
        // The quoted message comes from anybody and goes into the page of the editor: see EditorHtml.
        HtmlSanitizer sanitizer = EditorHtml.CreateSanitizer("mailto", "cid");
        sanitizer.AllowedTags.Remove("style");
        sanitizer.AllowedAttributes.Remove("background");
        sanitizer.DisallowCssPropertyValue = LoadingStyle();
        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is AngleSharp.Html.Dom.IHtmlImageElement image && !(withPictures && PictureAt(original, image.GetAttribute("src")) is not null))
            {
                image.Remove();
            }
        };
        return sanitizer.Sanitize(html);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static string TextToHtmlBody(string? text)
    {
        var converter = new TextToHtml { Header = string.Empty, Footer = string.Empty, OutputHtmlFragment = true };
        return "<div style=\"white-space:pre-wrap\">" + converter.Convert(text ?? string.Empty) + "</div>";
    }

    private static string Sanitize(string html, bool forDraft)
    {
        string[] schemes = ["data", "cid", "mailto", "tel"];
        return forDraft ? EditorHtml.CleanDraft(html, schemes) : EditorHtml.Clean(html, schemes);
    }

    private static string WrapHtml(string body)
        => "<html><body style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px\">" + body + "</body></html>";

    /// <summary>Pictures pasted into the editor arrive as data: URLs; they become inline parts the receiving clients can show.</summary>
    private static string ExtractInlineImages(string html, BodyBuilder builder)
    {
        return DataImage().Replace(html, match =>
        {
            string type = match.Groups[1].Value;
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(Regex.Replace(match.Groups[2].Value, @"\s+", string.Empty));
            }
            catch (FormatException)
            {
                return match.Value;
            }

            string extension = type.Split('/')[1].Split('+')[0];
            MimeEntity resource = builder.LinkedResources.Add($"image-{builder.LinkedResources.Count + 1}.{extension}", bytes, ContentType.Parse(type));
            resource.ContentId = MimeUtils.GenerateMessageId();
            return $"src=\"cid:{resource.ContentId}\"";
        });
    }

    /// <summary>The way back, for a draft or a forward: the pictures the message brings along stand in the text again.</summary>
    private string EmbedInlineImages(string html, MimeMessage message)
        => PictureReference().Replace(html, match =>
        {
            if (PictureAt(message, WebUtility.HtmlDecode(match.Groups[1].Value)) is not { Content: not null } picture)
            {
                return match.Value;
            }

            using var bytes = new MemoryStream();
            picture.Content.DecodeTo(bytes);
            return $"src=\"data:{picture.ContentType.MimeType};base64,{Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length)}\"";
        });

    /// <summary>The picture of the message a "cid:" address names, or null.</summary>
    private MimePart? PictureAt(MimeMessage message, string? address)
        => address?.StartsWith("cid:", StringComparison.OrdinalIgnoreCase) == true && _renderer.FindByContentId(message, address[4..]) is { } part
            && part.ContentType.IsMimeType("image", "*") ? part : null;

    /// <summary>The addresses that can be read; <see cref="SendAsync"/> has refused the others.</summary>
    private static IEnumerable<MailboxAddress> ReadAddresses(IEnumerable<string> values) => values.Select(ParseAddress).OfType<MailboxAddress>();

    /// <summary>
    /// The recipients of a message as it is stored. A draft can have one that cannot be read, and it must not be gone when somebody goes on writing: it is kept
    /// as a group without members, a name that stands for no address in any mail program.
    /// </summary>
    private static IEnumerable<InternetAddress> KeepRecipients(IEnumerable<string> values)
        => values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => ParseAddress(v) ?? (InternetAddress)new GroupAddress(v.Trim()));

    private static List<string> ShowRecipients(InternetAddressList addresses) => addresses.SelectMany<InternetAddress, string>(address => address switch
    {
        MailboxAddress mailbox => [Format(mailbox)],
        GroupAddress { Members.Count: 0, Name: "undisclosed-recipients" } => [],   // how some mail programs write "nobody"
        GroupAddress { Members.Count: 0, Name: { Length: > 0 } unread } => [unread],
        GroupAddress group => group.Members.Mailboxes.Select(Format),
        _ => [],
    }).ToList();

    /// <summary>
    /// The one mailbox a value of the window stands for: an address, or a name in front of one in angle brackets (written by <see cref="Format"/>, or by
    /// mail-compose.js in the same way). Never a list: a sender can call himself "boss@example.com, Bob", and the answer would go to both.
    /// </summary>
    private static MailboxAddress? ParseAddress(string value)
    {
        string text = value.Trim();
        int open = text.EndsWith('>') ? text.LastIndexOf('<') : -1;
        string name = open < 0 ? string.Empty : text[..open].Trim();
        string address = open < 0 ? text : text[(open + 1)..^1].Trim();
        if (address.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            address = address[7..];
        }

        if (name.Length > 1 && name.StartsWith('"') && name.EndsWith('"'))
        {
            name = EscapedCharacter().Replace(name[1..^1], "$1");
        }

        bool isAddress = MailAddresses.IsValid(address) && !MailAddresses.IsCatchAll(address) && address.IndexOfAny(['<', '>']) < 0;
        return isAddress ? new MailboxAddress(name, address) : null;
    }

    private static string Format(MailboxAddress address)
    {
        string name = address.Name?.Trim() ?? string.Empty;
        if (name.IndexOfAny(['"', '\\', '<', '>', '(', ')', '[', ']', ':', ';', '@', ',']) >= 0)
        {
            name = "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        return name.Length == 0 ? address.Address : $"{name} <{address.Address}>";
    }

    private static string Describe(MailboxAddress? address)
        => address is null ? string.Empty : string.IsNullOrWhiteSpace(address.Name) ? address.Address : $"{address.Name} <{address.Address}>";

    [GeneratedRegex(@"src=""data:(image/[a-zA-Z0-9.+-]+);base64,([A-Za-z0-9+/=\s]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex DataImage();

    [GeneratedRegex(@"src=""(cid:[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PictureReference();

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex EscapedCharacter();

    /// <summary>What a style may not say in a quoted message: the browser would load it.</summary>
    [GeneratedRegex(@"[<>]|url\s*\(|image-set\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex LoadingStyle();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex ClientKey();
}
