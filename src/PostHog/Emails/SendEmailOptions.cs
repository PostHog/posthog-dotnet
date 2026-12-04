namespace PostHog.Emails;

/// <summary>
/// One transactional email to send with <see cref="IPostHogEmails.SendAsync"/>. Pass a
/// <see cref="SendTemplateEmailOptions"/> to send a template made in PostHog, or a
/// <see cref="SendCodeEmailOptions"/> to send content your code rendered.
/// </summary>
public abstract class SendEmailOptions
{
    private protected SendEmailOptions()
    {
    }

    /// <summary>
    /// One recipient email address.
    /// </summary>
    public required string To { get; init; }

    /// <summary>
    /// The recipient's distinct ID in your product. The email's events go to this person.
    /// Without it, they go to a person whose distinct ID is the email address.
    /// </summary>
    public string? DistinctId { get; init; }

    /// <summary>
    /// 1 to 255 visible ASCII characters, without spaces.
    /// </summary>
    /// <remarks>
    /// A send with a key that PostHog already accepted queues nothing and returns the first send's result.
    /// The same key with other options sends nothing and fails with <c>idempotency_key_reused</c>. Without a key,
    /// the client makes a UUID that covers its own retries. Pass a key derived from what the email is for, such as
    /// <c>welcome:user_123</c>, to cover retries outside this call too, such as a job runner's.
    /// </remarks>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Overrides <see cref="PostHogOptions.EmailRequestMaxRetries"/> for this send. <c>0</c> turns retries off.
    /// </summary>
    public int? MaxRetries { get; init; }

    /// <summary>
    /// When to send the email, at most 7 days ahead, such as <c>DateTimeOffset.UtcNow.AddHours(1)</c>. A time that
    /// has passed sends the email now. Only PostHog Cloud schedules emails.
    /// </summary>
    /// <remarks>
    /// PostHog keeps the time to the millisecond, so the client rounds a finer time up to the next millisecond and
    /// sends that time on every retry. The result's <see cref="SendEmailResult.Status"/> is <c>scheduled</c> with the
    /// confirmed <see cref="SendEmailResult.ScheduledAt"/>, or <c>queued</c> when the time had passed or was at most
    /// 60 seconds ahead of this machine's clock when the send's first attempt started, whatever its retries or
    /// <see cref="IdempotencyKey"/>. A send whose retries carry it past a time just over a minute ahead fails with
    /// <c>schedule_not_confirmed</c>, so read the email with <see cref="IPostHogEmails.GetAsync"/> before you send it
    /// again.
    /// <see cref="IPostHogEmails.GetAsync"/> reads <c>scheduled</c> until the email goes out.
    /// <para>
    /// A client whose app host isn't PostHog Cloud US or EU, such as a self-hosted PostHog, a reverse proxy or a
    /// custom domain, fails with <c>scheduling_requires_cloud</c> before any request, once the client's other app host
    /// checks pass. When PostHog accepts the email without confirming the time, or answers that it goes out now while
    /// the time was more than 60 seconds ahead of this machine's clock when the send's first attempt started, the
    /// send fails with <c>schedule_not_confirmed</c> and <see cref="EmailException.MessageId"/> names the email,
    /// which may go out at another time.
    /// </para>
    /// <para>
    /// Work out a relative time once, and pass the same time when you send again with the same
    /// <see cref="IdempotencyKey"/>: another time fails with <c>idempotency_key_reused</c>. A
    /// <see cref="DateTime"/> converts as .NET converts it to a <see cref="DateTimeOffset"/>, so one whose
    /// <see cref="DateTime.Kind"/> is <see cref="DateTimeKind.Unspecified"/> reads as this machine's local time.
    /// PostHog queues a scheduled code send with its rendered content until the email goes out. To stop scheduled
    /// emails, disable their workflow in PostHog until they reach a final status; that refuses every new send of it
    /// meanwhile.
    /// </para>
    /// </remarks>
    public DateTimeOffset? ScheduledAt { get; init; }
}

/// <summary>
/// A send of an email template made transactional in PostHog, named by its ID. The template sets its own sender,
/// subject and content.
/// </summary>
public sealed class SendTemplateEmailOptions : SendEmailOptions
{
    /// <summary>
    /// The ID of an email template made transactional in PostHog.
    /// </summary>
    public required Guid TemplateId { get; init; }

    /// <summary>
    /// Values for the template's <c>{{ variables.* }}</c> placeholders.
    /// </summary>
    public IReadOnlyDictionary<string, object>? TemplateData { get; init; }
}

/// <summary>
/// A send of email content your code rendered, named by a key. PostHog sends it as is.
/// </summary>
/// <remarks>
/// Needs <see cref="Html"/>, <see cref="Text"/> or both. To send a React email, render it to HTML in your app first
/// and pass it as <see cref="Html"/>.
/// <para>
/// A PostHog version that doesn't take <see cref="Cc"/> or <see cref="Bcc"/> yet refuses the send with a
/// <c>validation_error</c> whose <see cref="EmailException.Field"/> names the field. A project that can't send files
/// yet gets <c>field_not_accepted</c>. A PostHog version without file uploads, or a project that can't send email
/// from code, answers <c>not_found</c> on <c>attachments</c> with PostHog's reason. None of them sends the email.
/// </para>
/// </remarks>
public sealed class SendCodeEmailOptions : SendEmailOptions
{
    /// <summary>
    /// Names the email, such as <c>password-reset</c>, so its metrics, logs and status group under it in PostHog.
    /// Letters, digits, hyphens and underscores, at most 400.
    /// </summary>
    public required string TemplateKey { get; init; }

    /// <summary>
    /// The subject line.
    /// </summary>
    public required string Subject { get; init; }

    /// <summary>
    /// The HTML body.
    /// </summary>
    public string? Html { get; init; }

    /// <summary>
    /// The plain-text body. Without it, PostHog derives it from <see cref="Html"/>.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>
    /// A verified sender, such as <c>Acme &lt;security@example.com&gt;</c>. Without it, the project's default sender.
    /// </summary>
    public string? From { get; init; }

    /// <summary>
    /// The addresses replies go to.
    /// </summary>
    public IReadOnlyList<string>? ReplyTo { get; init; }

    /// <summary>
    /// Bare addresses, such as <c>finance@example.com</c>, that get a visible copy. At most 10.
    /// </summary>
    public IReadOnlyList<string>? Cc { get; init; }

    /// <summary>
    /// Bare addresses that get a copy the other recipients never see. At most 10.
    /// </summary>
    public IReadOnlyList<string>? Bcc { get; init; }

    /// <summary>
    /// Files sent with the email: at most 10, and at most 40 MB for the whole email after Base64 encoding, which
    /// leaves about 29 MB for the files.
    /// </summary>
    /// <remarks>
    /// The client checks both limits before any request. It then asks PostHog which files it lacks, uploads each of
    /// those straight to PostHog's file storage, and sends the email only once every upload succeeded. A file this
    /// project sent before is usually still stored and isn't uploaded again. Uploads go to the storage host PostHog
    /// names, not to <see cref="PostHogOptions.AppHost"/>, never carry the secret key, and never follow a redirect:
    /// a redirect fails the send with <c>attachment_upload_failed</c>.
    /// </remarks>
    public IReadOnlyList<EmailAttachment>? Attachments { get; init; }

    /// <summary>
    /// Headers PostHog puts on the email itself, not on the HTTP request, such as
    /// <c>new Dictionary&lt;string, string&gt; { ["X-Entity-Ref-ID"] = "order-1234" }</c>. Added in 2.32.0.
    /// </summary>
    /// <remarks>
    /// At most 8 headers, each named once, ignoring case. PostHog takes <c>In-Reply-To</c>, <c>References</c>,
    /// <c>List-Unsubscribe</c>, <c>List-Unsubscribe-Post</c>, <c>List-Id</c> and any <c>X-</c> header named with at
    /// most 77 letters, digits and hyphens, except <c>X-PostHog-</c> and <c>X-SES-</c> headers. A value is 1 to 870
    /// ASCII characters without line breaks or other control characters; only an <c>X-</c> header takes non-ASCII
    /// text, at most 200 UTF-8 bytes. A header PostHog sets itself, such as <c>List-Unsubscribe</c> on a marketing
    /// email, keeps PostHog's value.
    /// <para>
    /// The client sends the headers as given and leaves an empty dictionary out of the request. PostHog checks the
    /// names and values, and refuses the send with <c>invalid_header</c> when one breaks a rule. A send from PostHog's
    /// test sender fails with <c>sandbox_fields_unsupported</c>, and a project that can't take headers yet gets
    /// <c>field_not_accepted</c>. A template made in PostHog can't take headers, so
    /// <see cref="SendTemplateEmailOptions"/> doesn't have this property.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>
    /// Tags PostHog adds to the email's events, such as
    /// <c>new Dictionary&lt;string, string&gt; { ["plan"] = "pro" }</c>. Added in 2.32.0.
    /// </summary>
    /// <remarks>
    /// PostHog adds the tags as <c>$email_tags</c> to the <c>$workflows_email_sent</c>, delivered, opened, clicked
    /// and bounced events of the email, so you can break them down by a property such as
    /// <c>properties.$email_tags.plan</c>.
    /// <para>
    /// At most 10 tags. A name is 1 to 64 letters, digits, underscores (<c>_</c>) and hyphens (<c>-</c>), and starts
    /// with a letter or digit. A value is 1 to 256 of the same characters.
    /// </para>
    /// <para>
    /// The client sends the tags as given and leaves an empty dictionary out of the request. PostHog checks the names
    /// and values, and refuses the send with <c>invalid_tag</c> when one breaks a rule. A send from PostHog's test
    /// sender fails with <c>sandbox_fields_unsupported</c>, and a project that can't take tags yet gets
    /// <c>field_not_accepted</c>. A template made in PostHog can't take tags, so
    /// <see cref="SendTemplateEmailOptions"/> doesn't have this property.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Tags { get; init; }

    /// <summary>
    /// Whether the email is sensitive: set <c>true</c> when it carries login links, reset tokens or codes. A sensitive
    /// email keeps its links unchanged unless <see cref="Tracking"/> turns clicks on, leaves its subject off
    /// engagement events, and keeps its content out of logs.
    /// </summary>
    /// <remarks>
    /// Left unset, the email takes the setting of the template made in PostHog whose key matches
    /// <see cref="TemplateKey"/>, and is sensitive when no template matches. The send includes it only when you set it.
    /// Needs PostHog's API support for <c>sensitive</c>, which is rolling out; until then PostHog refuses a send that
    /// sets it. A template made in PostHog carries its own setting, so <see cref="SendTemplateEmailOptions"/> doesn't
    /// take it.
    /// </remarks>
    public bool? Sensitive { get; init; }

    /// <summary>
    /// What PostHog tracks for the email: opens, clicks and engagement events. Left unset, PostHog counts opens and
    /// captures engagement events, and tracks clicks only when the email isn't <see cref="Sensitive"/>.
    /// </summary>
    /// <remarks>
    /// Set <see cref="EmailTracking.All"/> (or <c>true</c>) to turn on every kind, <see cref="EmailTracking.None"/>
    /// (or <c>false</c>) to turn them all off, or an <see cref="EmailTracking"/> with <see cref="EmailTracking.Opens"/>,
    /// <see cref="EmailTracking.Clicks"/> or <see cref="EmailTracking.Engagement"/> to set one kind. Left unset, the
    /// send doesn't include it. Needs PostHog's API support for <c>tracking</c>, which is rolling out; until then
    /// PostHog refuses a send that sets it. A template made in PostHog carries its own tracking setting, so
    /// <see cref="SendTemplateEmailOptions"/> doesn't take it.
    /// </remarks>
    public EmailTracking? Tracking { get; init; }

    /// <summary>
    /// Deprecated: code-sent emails are transactional only. A send that sets <see cref="Category"/> throws an
    /// <see cref="EmailException"/> with the <see cref="EmailException.Code"/> <c>invalid_form</c> and the
    /// <see cref="EmailException.Field"/> <c>category</c> before any request. Send marketing email through a PostHog
    /// workflow instead. Left <c>null</c>, the send is unchanged.
    /// </summary>
    /// <remarks>The SDK never sends a category to PostHog.</remarks>
    [Obsolete("Code-sent emails are transactional only; send marketing email through a PostHog workflow.")]
    public string? Category
    {
        get => CategoryIfSet;
        init => CategoryIfSet = value;
    }

    internal string? CategoryIfSet { get; private init; }

    /// <summary>
    /// Whether PostHog captures the email's engagement events (sent, delivered, opened, clicked, bounced) as events
    /// of the recipient. (Default: <c>true</c>)
    /// </summary>
    /// <remarks>
    /// Deprecated: set <see cref="EmailTracking.Engagement"/> on <see cref="Tracking"/> instead. It still works, but a
    /// send can't set both. The send includes it only when you set it. A
    /// project whose admin turned engagement capture off captures nothing, whatever the send asks.
    /// </remarks>
    [Obsolete("Use Tracking = new EmailTracking { Engagement = false } instead. A send can't set both.")]
    public bool CaptureEngagement
    {
        get => CaptureEngagementIfSet ?? true;
        init => CaptureEngagementIfSet = value;
    }

    internal bool? CaptureEngagementIfSet { get; private init; }
}

/// <summary>
/// A file sent with a <see cref="SendCodeEmailOptions"/> email.
/// </summary>
public sealed class EmailAttachment
{
    /// <summary>
    /// The file name the recipient sees, such as <c>invoice.pdf</c>. No path.
    /// </summary>
    public required string Filename { get; init; }

    /// <summary>
    /// The file's bytes. The client names the file by their SHA-256 and uploads them when PostHog doesn't have them
    /// yet. PostHog can't fetch a file from a path or URL, so read the file first. An empty file throws
    /// <see cref="ArgumentException"/> before any request.
    /// </summary>
    public required ReadOnlyMemory<byte> Content { get; init; }

    /// <summary>
    /// The MIME type, such as <c>application/pdf</c>. Without it, the type follows from <see cref="Filename"/>.
    /// </summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// Shows the file inline: with <c>logo</c> here, reference it in the HTML as <c>&lt;img src="cid:logo"&gt;</c>.
    /// </summary>
    public string? ContentId { get; init; }
}
