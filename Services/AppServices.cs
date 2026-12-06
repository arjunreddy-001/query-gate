using System.Collections.Concurrent;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DbAccessManager.Services;

public sealed class NotificationService(
    IDbContextFactory<ApplicationDbContext> factory,
    IConfiguration config,
    SettingsService settings,
    CryptoService crypto,
    WebhookService webhooks,
    ILogger<NotificationService> logger,
    EmailTemplateService? emailTemplates = null,
    ITenantContextAccessor? tenantAccessor = null)
{
    public event Action<string, int>? UnreadChanged;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _emailCooldowns = new(StringComparer.OrdinalIgnoreCase);

    public async Task NotifyAsync(string userId, string title, string message, string? link = null, bool broadcastWebhook = true)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            db.Notifications.Add(new Notification { UserId = userId, Title = title, Message = message, Link = link });
            var email = await db.Users.Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync();
            await db.SaveChangesAsync();
            await PublishUnreadAsync(userId);
            if (!string.IsNullOrEmpty(email))
            {
                var smtp = await settings.GetSmtpConfigAsync(crypto, config);
                var workspaceName = await ResolveWorkspaceNameAsync(db, db.CurrentTenantId);
                var baseUrl = await ResolvePublicBaseUrlAsync(null);
                _ = Task.Run(() => SendFallbackBrandedEmailAsync(smtp, email, title, message, link, workspaceName, baseUrl));
            }

            // Broadcast to webhooks for significant workflow events
            if (broadcastWebhook)
            {
                var eventType = ClassifyEvent(title);
                _ = Task.Run(() => webhooks.BroadcastAsync(eventType, title, message, link));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Notification failed for {UserId}", userId);
        }
    }

    public async Task NotifyTemplatedAsync(
        string userId,
        string title,
        string message,
        string templateKey,
        IReadOnlyDictionary<string, string>? tokens = null,
        string? link = null,
        bool broadcastWebhook = true,
        bool createInAppNotification = true,
        Guid? explicitTenantId = null,
        string? cooldownKey = null,
        TimeSpan? cooldown = null)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            var targetTenantId = explicitTenantId ?? db.CurrentTenantId ?? tenantAccessor?.Current?.TenantId;
            if (createInAppNotification)
            {
                db.Notifications.Add(new Notification
                {
                    TenantId = targetTenantId ?? Guid.Empty,
                    UserId = userId,
                    Title = title,
                    Message = message,
                    Link = link
                });
            }

            var userInfo = await db.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.Email, u.DisplayName })
                .FirstOrDefaultAsync();

            if (createInAppNotification)
            {
                await db.SaveChangesAsync();
                await PublishUnreadAsync(userId);
            }

            if (!string.IsNullOrEmpty(userInfo?.Email) && ShouldSendWithCooldown(cooldownKey, cooldown))
            {
                var smtp = await ResolveSmtpForTenantAsync(targetTenantId);
                var workspaceName = await ResolveWorkspaceNameAsync(db, targetTenantId);
                var baseUrl = await ResolvePublicBaseUrlAsync(null);
                var merged = MergeTokens(tokens, workspaceName, userInfo.Email, userInfo.DisplayName, link);
                _ = Task.Run(() => SendTemplatedEmailInternalAsync(smtp, userInfo.Email, templateKey, merged, baseUrl));
            }

            if (broadcastWebhook)
            {
                var eventType = ClassifyEvent(title);
                _ = Task.Run(() => webhooks.BroadcastAsync(eventType, title, message, link));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Templated notification {TemplateKey} failed for {UserId}", templateKey, userId);
        }
    }

    public async Task NotifyRoleAsync(string role, string title, string message, string? link = null, string? exceptUserId = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var ids = await ResolveRoleRecipientIdsAsync(db, role, db.CurrentTenantId, exceptUserId);
        var isFirst = true;
        foreach (var id in ids)
        {
            await NotifyAsync(id, title, message, link, broadcastWebhook: isFirst);
            isFirst = false;
        }
        if (ids.Count == 0)
        {
            var eventType = ClassifyEvent(title);
            _ = Task.Run(() => webhooks.BroadcastAsync(eventType, title, message, link));
        }
    }

    public async Task NotifyRoleTemplatedAsync(
        string role,
        string title,
        string message,
        string templateKey,
        IReadOnlyDictionary<string, string>? tokens = null,
        string? link = null,
        string? exceptUserId = null,
        Guid? explicitTenantId = null,
        bool broadcastWebhook = true,
        string? cooldownKey = null,
        TimeSpan? cooldown = null)
    {
        try
        {
            if (!ShouldSendWithCooldown(cooldownKey, cooldown))
            {
                return;
            }

            await using var db = await factory.CreateDbContextAsync();
            var targetTenantId = explicitTenantId ?? db.CurrentTenantId ?? tenantAccessor?.Current?.TenantId;
            var ids = await ResolveRoleRecipientIdsAsync(db, role, targetTenantId, exceptUserId);
            var isFirst = true;
            foreach (var id in ids)
            {
                await NotifyTemplatedAsync(
                    id,
                    title,
                    message,
                    templateKey,
                    tokens,
                    link,
                    broadcastWebhook: broadcastWebhook && isFirst,
                    createInAppNotification: true,
                    explicitTenantId: targetTenantId);
                isFirst = false;
            }
            if (ids.Count == 0 && broadcastWebhook)
            {
                var eventType = ClassifyEvent(title);
                _ = Task.Run(() => webhooks.BroadcastAsync(eventType, title, message, link));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Role notification {TemplateKey} failed for role {Role}", templateKey, role);
        }
    }

    public async Task<OpResult> SendTemplateEmailAsync(
        string to,
        string templateKey,
        IReadOnlyDictionary<string, string>? tokens = null,
        string? appBaseUrl = null,
        bool ignoreEnabledFlag = false,
        bool usePlatformSmtp = false)
    {
        if (string.IsNullOrWhiteSpace(to)) return OpResult.Fail("Recipient email address is required.");
        var trimmedTo = to.Trim();
        if (!MailAddress.TryCreate(trimmedTo, out var toAddress))
        {
            return OpResult.Fail($"Recipient email address '{trimmedTo}' is not a valid email address.");
        }

        try
        {
            var template = await GetTemplateAsync(templateKey);
            if (!ignoreEnabledFlag && !template.IsEnabled)
            {
                return OpResult.Fail($"Email template '{template.DisplayName}' is currently disabled by Platform settings.");
            }

            var smtp = usePlatformSmtp
                ? await settings.GetPlatformSmtpConfigAsync(crypto, config)
                : await settings.GetSmtpConfigAsync(crypto, config);
            if (!smtp.IsConfigured)
            {
                return OpResult.Fail("SMTP server is not configured. Configure Workspace SMTP or Platform fallback SMTP first.");
            }

            var resolvedBaseUrl = await ResolvePublicBaseUrlAsync(appBaseUrl);
            var merged = MergeTokens(tokens, tenantAccessor?.Current?.Name, trimmedTo, null, null);
            var rendered = EmailTemplateRenderer.Render(template, merged, resolvedBaseUrl);

            if (!TryBuildTemplatedMailMessage(smtp, toAddress, rendered.Subject, rendered.HtmlBody, rendered.PlainTextBody, out var mail, out var error) || mail is null)
            {
                return OpResult.Fail(error ?? "Invalid email configuration.");
            }

            using (mail)
            using (var client = CreateSmtpClient(smtp))
            {
                await client.SendMailAsync(mail);
            }

            return OpResult.Success($"Email sent to {toAddress.Address}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Templated email send failed for {To} ({TemplateKey})", trimmedTo, templateKey);
            return OpResult.Fail($"SMTP send failed: {ex.Message}");
        }
    }

    public async Task<OpResult> SendTemplateTestEmailAsync(
        string to,
        EmailTemplate templateDraft,
        IReadOnlyDictionary<string, string>? sampleOverrides = null,
        string? appBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(to)) return OpResult.Fail("Recipient email address is required.");
        var trimmedTo = to.Trim();
        if (!MailAddress.TryCreate(trimmedTo, out var toAddress))
        {
            return OpResult.Fail($"Recipient email address '{trimmedTo}' is not a valid email address.");
        }

        try
        {
            var smtp = await settings.GetPlatformSmtpConfigAsync(crypto, config);
            if (!smtp.IsConfigured)
            {
                smtp = await settings.GetSmtpConfigAsync(crypto, config);
            }
            if (!smtp.IsConfigured)
            {
                return OpResult.Fail("SMTP server is not configured. Configure Platform SMTP (in Platform Settings) or Workspace SMTP before testing.");
            }

            var resolvedBaseUrl = await ResolvePublicBaseUrlAsync(appBaseUrl);
            var def = EmailTemplateDefaults.Find(templateDraft.TemplateKey);
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (def is not null)
            {
                foreach (var kv in def.SampleTokens) tokens[kv.Key] = kv.Value;
            }
            if (sampleOverrides is not null)
            {
                foreach (var kv in sampleOverrides) tokens[kv.Key] = kv.Value;
            }
            tokens["TimestampUtc"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'");

            var rendered = EmailTemplateRenderer.Render(templateDraft, tokens, resolvedBaseUrl);
            if (!TryBuildTemplatedMailMessage(smtp, toAddress, "[TEST] " + rendered.Subject, rendered.HtmlBody, rendered.PlainTextBody, out var mail, out var error) || mail is null)
            {
                return OpResult.Fail(error ?? "Invalid email configuration.");
            }

            using (mail)
            using (var client = CreateSmtpClient(smtp))
            {
                await client.SendMailAsync(mail);
            }

            return OpResult.Success($"Test email for '{templateDraft.DisplayName}' sent to {toAddress.Address}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Template test email failed for {To} ({TemplateKey})", trimmedTo, templateDraft.TemplateKey);
            return OpResult.Fail($"SMTP send failed: {ex.Message}");
        }
    }

    private static async Task<List<string>> ResolveRoleRecipientIdsAsync(
        ApplicationDbContext db,
        string role,
        Guid? tenantId,
        string? exceptUserId)
    {
        var ids = new List<string>();

        if (tenantId.HasValue && tenantId.Value != Guid.Empty && tenantId.Value != WellKnownTenants.Platform)
        {
            var tenantMembers = await (
                from m in db.UserTenantMemberships.IgnoreQueryFilters()
                join u in db.Users on m.UserId equals u.Id
                where m.TenantId == tenantId.Value && m.Role == role && u.IsActive && m.UserId != exceptUserId
                select m.UserId).Distinct().ToListAsync();
            ids.AddRange(tenantMembers);
        }

        if (ids.Count == 0 || role == Roles.Admin)
        {
            var roleUsers = await (
                from ur in db.UserRoles
                join r in db.Roles on ur.RoleId equals r.Id
                join u in db.Users on ur.UserId equals u.Id
                where ((ids.Count == 0 && r.Name == role) || (role == Roles.Admin && r.Name == Roles.SuperAdmin))
                      && u.IsActive && ur.UserId != exceptUserId
                select ur.UserId).Distinct().ToListAsync();
            ids.AddRange(roleUsers);
        }

        return ids.Distinct().ToList();
    }

    private bool ShouldSendWithCooldown(string? cooldownKey, TimeSpan? cooldown)
    {
        if (string.IsNullOrWhiteSpace(cooldownKey) || cooldown is null || cooldown <= TimeSpan.Zero)
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        if (_emailCooldowns.TryGetValue(cooldownKey, out var lastSent) && now - lastSent < cooldown.Value)
        {
            return false;
        }

        if (_emailCooldowns.Count > 4096)
        {
            _emailCooldowns.Clear();
        }
        _emailCooldowns[cooldownKey] = now;
        return true;
    }

    private async Task<SmtpConfig> ResolveSmtpForTenantAsync(Guid? tenantId)
    {
        if (tenantId.HasValue && tenantId.Value != Guid.Empty && tenantAccessor is not null)
        {
            var previous = tenantAccessor.Current;
            try
            {
                var tc = new TenantContext();
                tc.SetTenant(tenantId.Value, "", "");
                tenantAccessor.Current = tc;
                return await settings.GetSmtpConfigAsync(crypto, config);
            }
            finally
            {
                tenantAccessor.Current = previous;
            }
        }
        return await settings.GetSmtpConfigAsync(crypto, config);
    }

    private async Task<string> ResolveWorkspaceNameAsync(ApplicationDbContext db, Guid? tenantId)
    {
        if (tenantId == WellKnownTenants.Platform) return "Platform";
        if (tenantId.HasValue && tenantId.Value != Guid.Empty)
        {
            var name = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
                .Where(t => t.Id == tenantId.Value)
                .Select(t => t.Name)
                .FirstOrDefaultAsync();
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        if (!string.IsNullOrWhiteSpace(tenantAccessor?.Current?.Name))
        {
            return tenantAccessor.Current.Name;
        }
        return "Query Gate";
    }

    private async Task<string?> ResolvePublicBaseUrlAsync(string? explicitBaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(explicitBaseUrl)) return explicitBaseUrl.Trim().TrimEnd('/');
        var platformUrl = await settings.GetPlatformAsync("Platform:PublicBaseUrl");
        if (!string.IsNullOrWhiteSpace(platformUrl)) return platformUrl.Trim().TrimEnd('/');
        var cfgUrl = config["App:BaseUrl"];
        return string.IsNullOrWhiteSpace(cfgUrl) ? null : cfgUrl.Trim().TrimEnd('/');
    }

    private async Task<EmailTemplate> GetTemplateAsync(string templateKey)
    {
        if (emailTemplates is not null)
        {
            return await emailTemplates.GetEffectiveAsync(templateKey);
        }
        return EmailTemplateDefaults.CreateDefaultEntity(templateKey);
    }

    private static Dictionary<string, string> MergeTokens(
        IReadOnlyDictionary<string, string>? tokens,
        string? workspaceName,
        string? userEmail,
        string? displayName,
        string? link)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (tokens is not null)
        {
            foreach (var kv in tokens) map[kv.Key] = kv.Value ?? "";
        }
        if (!map.ContainsKey("WorkspaceName") && !string.IsNullOrWhiteSpace(workspaceName))
            map["WorkspaceName"] = workspaceName;
        if (!map.ContainsKey("UserEmail") && !string.IsNullOrWhiteSpace(userEmail))
            map["UserEmail"] = userEmail;
        if (!map.ContainsKey("UserDisplayName"))
            map["UserDisplayName"] = string.IsNullOrWhiteSpace(displayName) ? (userEmail?.Split('@')[0] ?? "User") : displayName;
        if (!map.ContainsKey("ActionUrl") && !string.IsNullOrWhiteSpace(link))
            map["ActionUrl"] = link;
        if (!map.ContainsKey("TimestampUtc"))
            map["TimestampUtc"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'");
        return map;
    }

    private static string ClassifyEvent(string title)
    {
        if (title.Contains("online", StringComparison.OrdinalIgnoreCase) || title.Contains("offline", StringComparison.OrdinalIgnoreCase) || title.Contains("health", StringComparison.OrdinalIgnoreCase)) return "Health";
        if (title.Contains("request", StringComparison.OrdinalIgnoreCase)) return "Requests";
        if (title.Contains("executed", StringComparison.OrdinalIgnoreCase) || title.Contains("failed", StringComparison.OrdinalIgnoreCase)) return "Executions";
        return "General";
    }

    public async Task<int> UnreadCountAsync(string userId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Notifications.CountAsync(n => n.UserId == userId && !n.IsRead);
    }

    public async Task<List<Notification>> ListAsync(string userId, int take = 100)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Notifications.AsNoTracking().Where(n => n.UserId == userId).OrderByDescending(n => n.Id).Take(take).ToListAsync();
    }

    public async Task MarkReadAsync(string userId, long? id = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Notifications.Where(n => n.UserId == userId && !n.IsRead && (id == null || n.Id == id)).ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true));
        await PublishUnreadAsync(userId);
    }

    private async Task PublishUnreadAsync(string userId)
    {
        if (UnreadChanged is null) return;
        try
        {
            var unread = await UnreadCountAsync(userId);
            UnreadChanged.Invoke(userId, unread);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to publish unread count for {UserId}", userId);
        }
    }

    private static SmtpClient CreateSmtpClient(SmtpConfig smtp)
    {
        var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.EnableSsl };
        if (!string.IsNullOrEmpty(smtp.User))
        {
            client.Credentials = new NetworkCredential(smtp.User, smtp.Password ?? "");
        }
        return client;
    }

    public static bool TryBuildMailMessage(SmtpConfig smtp, MailAddress toAddress, string subject, string body, out MailMessage? message, out string? error)
    {
        message = null;
        if (!TryResolveFromAddress(smtp, out var fromAddress, out error)) return false;

        message = new MailMessage(fromAddress!, toAddress)
        {
            Subject = subject,
            Body = body
        };
        error = null;
        return true;
    }

    public static bool TryBuildTemplatedMailMessage(
        SmtpConfig smtp,
        MailAddress toAddress,
        string subject,
        string htmlBody,
        string plainTextBody,
        out MailMessage? message,
        out string? error)
    {
        message = null;
        if (!TryResolveFromAddress(smtp, out var fromAddress, out error)) return false;

        message = new MailMessage(fromAddress!, toAddress)
        {
            Subject = subject,
            SubjectEncoding = Encoding.UTF8,
            Body = string.Empty,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = false
        };
        message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(plainTextBody, Encoding.UTF8, MediaTypeNames.Text.Plain));
        message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody, Encoding.UTF8, MediaTypeNames.Text.Html));
        error = null;
        return true;
    }

    private static bool TryResolveFromAddress(SmtpConfig smtp, out MailAddress? fromAddress, out string? error)
    {
        fromAddress = null;
        var resolvedFrom = SettingsService.ResolveSmtpFrom(smtp.From, smtp.User);
        if (!MailAddress.TryCreate(resolvedFrom, out var parsed))
        {
            error = $"Sender address (From) '{resolvedFrom}' is not a valid email address. Update it in SMTP settings.";
            return false;
        }

        var cleanDisplayName = SettingsService.SanitizeHeaderValue(smtp.FromName);
        fromAddress = cleanDisplayName is not null
            ? new MailAddress(parsed.Address, cleanDisplayName)
            : parsed;
        error = null;
        return true;
    }

    private async Task SendTemplatedEmailInternalAsync(
        SmtpConfig smtp,
        string to,
        string templateKey,
        IReadOnlyDictionary<string, string> tokens,
        string? appBaseUrl)
    {
        try
        {
            if (!smtp.IsConfigured) return;
            if (string.IsNullOrWhiteSpace(to) || !MailAddress.TryCreate(to.Trim(), out var toAddress))
            {
                logger.LogWarning("Email delivery skipped for invalid recipient '{To}'", to);
                return;
            }

            var template = await GetTemplateAsync(templateKey);
            if (!template.IsEnabled) return;

            var rendered = EmailTemplateRenderer.Render(template, tokens, appBaseUrl);
            if (!TryBuildTemplatedMailMessage(smtp, toAddress, rendered.Subject, rendered.HtmlBody, rendered.PlainTextBody, out var mail, out var error) || mail is null)
            {
                logger.LogWarning("Email delivery skipped for {To}: {Reason}", to, error);
                return;
            }
            using (mail)
            using (var client = CreateSmtpClient(smtp))
            {
                await client.SendMailAsync(mail);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Templated email delivery failed to {To} ({TemplateKey})", to, templateKey);
        }
    }

    private async Task SendFallbackBrandedEmailAsync(
        SmtpConfig smtp,
        string to,
        string subject,
        string messageBody,
        string? link,
        string workspaceName,
        string? appBaseUrl)
    {
        try
        {
            if (!smtp.IsConfigured) return;
            if (string.IsNullOrWhiteSpace(to) || !MailAddress.TryCreate(to.Trim(), out var toAddress)) return;

            var fallbackTemplate = new EmailTemplate
            {
                TemplateKey = "GenericNotification",
                Category = "General",
                DisplayName = "Notification",
                Description = "",
                SubjectTemplate = "[Query Gate] {{Subject}}",
                BadgeText = "NOTIFICATION",
                BadgeTone = "info",
                HeadlineTemplate = "{{Subject}}",
                BodyTemplate = "{{Message}}",
                CtaLabel = string.IsNullOrWhiteSpace(link) ? null : "Open in Query Gate",
                CtaUrlTemplate = "{{ActionUrl}}"
            };
            var tokens = new Dictionary<string, string>
            {
                ["WorkspaceName"] = workspaceName,
                ["Subject"] = subject,
                ["Message"] = messageBody,
                ["ActionUrl"] = link ?? ""
            };
            var rendered = EmailTemplateRenderer.Render(fallbackTemplate, tokens, appBaseUrl);
            if (!TryBuildTemplatedMailMessage(smtp, toAddress, rendered.Subject, rendered.HtmlBody, rendered.PlainTextBody, out var mail, out _) || mail is null) return;
            using (mail)
            using (var client = CreateSmtpClient(smtp))
            {
                await client.SendMailAsync(mail);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Email delivery failed to {To}", to);
        }
    }

    public async Task<OpResult> SendTestEmailAsync(string to, bool usePlatformSmtp = false, string? appBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(to)) return new OpResult(false, "Recipient email address is required.");
        var trimmedTo = to.Trim();
        if (!MailAddress.TryCreate(trimmedTo, out var toAddress))
        {
            return new OpResult(false, $"Recipient email address '{trimmedTo}' is not a valid email address.");
        }
        try
        {
            var smtp = usePlatformSmtp
                ? await settings.GetPlatformSmtpConfigAsync(crypto, config)
                : await settings.GetSmtpConfigAsync(crypto, config);
            if (!smtp.IsConfigured) return new OpResult(false, "SMTP server is not configured. Enter the host and save settings.");

            var resolvedFrom = SettingsService.ResolveSmtpFrom(smtp.From, smtp.User);
            var cleanDisplayName = SettingsService.SanitizeHeaderValue(smtp.FromName);
            var senderLabel = cleanDisplayName is not null ? $"{cleanDisplayName} <{resolvedFrom}>" : resolvedFrom;

            var template = await GetTemplateAsync(EmailTemplateKeys.TestEmail);
            var resolvedBaseUrl = await ResolvePublicBaseUrlAsync(appBaseUrl);
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["WorkspaceName"] = usePlatformSmtp ? "Platform" : (tenantAccessor?.Current?.Name ?? "Query Gate"),
                ["SmtpHost"] = $"{smtp.Host}:{smtp.Port}",
                ["EnableSsl"] = smtp.EnableSsl.ToString(),
                ["SenderLabel"] = senderLabel,
                ["ActionUrl"] = usePlatformSmtp ? "/platform/settings" : "/admin/settings",
                ["TimestampUtc"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'")
            };
            var rendered = EmailTemplateRenderer.Render(template, tokens, resolvedBaseUrl);
            if (!TryBuildTemplatedMailMessage(smtp, toAddress, rendered.Subject, rendered.HtmlBody, rendered.PlainTextBody, out var mail, out var error) || mail is null)
            {
                return new OpResult(false, error ?? "Invalid email address.");
            }
            using (mail)
            using (var client = CreateSmtpClient(smtp))
            {
                await client.SendMailAsync(mail);
            }
            return new OpResult(true, Value: $"Test email successfully sent to {toAddress.Address}.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Test email failed for {To}", trimmedTo);
            return new OpResult(false, $"SMTP send failed: {ex.Message}");
        }
    }
}

public sealed record OpResult(bool Ok, string? Error = null, string? Value = null)
{
    public static OpResult Success(string? value = null) => new(true, null, value);
    public static OpResult Fail(string error) => new(false, error);
}

public sealed class UserAdminService(
    IDbContextFactory<ApplicationDbContext> factory,
    IServiceScopeFactory scopes,
    AuditService audit,
    ExecutionService execution,
    IUserStatusCache? userStatusCache = null,
    PermissionService? permissions = null,
    NotificationService? notifications = null)
{
    public static string GeneratePassword(int length = 16)
    {
        const string lower = "abcdefghijkmnopqrstuvwxyz", upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", digits = "23456789", symbols = "!@#$%^&*-_=+";
        var all = lower + upper + digits + symbols;
        var chars = new List<char>
        {
            lower[Random(lower.Length)], upper[Random(upper.Length)], digits[Random(digits.Length)], symbols[Random(symbols.Length)]
        };
        while (chars.Count < Math.Max(12, length)) chars.Add(all[Random(all.Length)]);
        return new string(chars.OrderBy(_ => Random(int.MaxValue)).ToArray());
    }

    private static int Random(int max) => System.Security.Cryptography.RandomNumberGenerator.GetInt32(max);

    public async Task<List<(ApplicationUser User, string[] Roles)>> ListAsync(string? search = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var q = db.Users.AsNoTracking();
        if (db.CurrentTenantId.HasValue && db.CurrentTenantId.Value != Guid.Empty)
        {
            var memberUserIds = await db.UserTenantMemberships.Select(m => m.UserId).ToListAsync();
            q = q.Where(u => memberUserIds.Contains(u.Id));
        }

        if (!string.IsNullOrWhiteSpace(search))
            q = q.Where(u => u.Email!.Contains(search) || (u.DisplayName != null && u.DisplayName.Contains(search)));
        var users = await q.OrderBy(u => u.Email).ToListAsync();
        var roleMap = await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id select new { ur.UserId, r.Name }).ToListAsync();
        var tenantRoleMap = db.CurrentTenantId.HasValue ? await db.UserTenantMemberships.ToDictionaryAsync(m => m.UserId, m => m.Role) : new Dictionary<string, string>();
        return users.Select(u => (u, tenantRoleMap.TryGetValue(u.Id, out var tr) ? [tr] : roleMap.Where(r => r.UserId == u.Id).Select(r => r.Name!).OrderBy(n => n).ToArray())).ToList();
    }

    private static async Task<bool> CanModifyTargetAsync(UserManager<ApplicationUser> users, Actor actor, ApplicationUser target)
    {
        if (!await users.IsInRoleAsync(target, Roles.SuperAdmin)) return true;
        if (string.IsNullOrEmpty(actor.UserId)) return false;
        var actorUser = await users.FindByIdAsync(actor.UserId);
        return actorUser is not null && await users.IsInRoleAsync(actorUser, Roles.SuperAdmin);
    }

    public async Task<OpResult> CreateAsync(Actor actor, string email, string displayName, string role, DateTimeOffset? expiresAt)
    {
        if (string.Equals(role, Roles.SuperAdmin, StringComparison.OrdinalIgnoreCase))
            return OpResult.Fail("SuperAdmin role can only be managed from Platform Administration.");

        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roles.RoleExistsAsync(role)) return OpResult.Fail("Role not found.");
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync();

            var existingUser = await users.FindByEmailAsync(email);
            if (existingUser is not null)
            {
                var isMember = await db.UserTenantMemberships.AnyAsync(m => m.UserId == existingUser.Id);
                if (isMember) return OpResult.Fail("User is already a member of this workspace.");
            }

            if (db.CurrentTenantId.HasValue && db.CurrentTenantId.Value != Guid.Empty)
            {
                var tenant = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == db.CurrentTenantId.Value);
                if (tenant?.MaxUsers is int maxUsers && maxUsers > 0)
                {
                    var currentCount = await db.UserTenantMemberships.CountAsync();
                    if (currentCount >= maxUsers)
                        return OpResult.Fail($"Workspace user limit ({maxUsers}) reached. Contact a platform SuperAdmin to increase the quota.");
                }
            }

            string? password = null;
            ApplicationUser user;
            if (existingUser is not null)
            {
                user = existingUser;
            }
            else
            {
                password = GeneratePassword();
                var finalDisplayName = string.IsNullOrWhiteSpace(displayName) ? email.Split('@')[0] : displayName.Trim();
                user = new ApplicationUser
                {
                    UserName = email, Email = email, EmailConfirmed = true, DisplayName = finalDisplayName, IsActive = true,
                    MustChangePassword = true, OnboardingCompleted = false, ExpiresAt = expiresAt, CreatedBy = actor.UserName
                };
                var result = await users.CreateAsync(user, password);
                if (!result.Succeeded) return OpResult.Fail(string.Join(" ", result.Errors.Select(e => e.Description)));
                await users.AddToRoleAsync(user, role);
            }

            if (db.CurrentTenantId.HasValue && db.CurrentTenantId.Value != Guid.Empty)
            {
                db.UserTenantMemberships.Add(new UserTenantMembership
                {
                    UserId = user.Id,
                    TenantId = db.CurrentTenantId.Value,
                    Role = role
                });
                await db.SaveChangesAsync();
            }

            await transaction.CommitAsync();
            userStatusCache?.Invalidate(user.Id);
            permissions?.Invalidate(userId: user.Id);
            await audit.TryWriteAsync(actor, "UserAdmin", "CreateUser", "Success", $"{email} role={role}");

            if (existingUser is not null && notifications is not null)
            {
                await notifications.NotifyTemplatedAsync(
                    user.Id,
                    "Added to workspace",
                    $"{actor.UserName} added your account to this workspace with the {role} role.",
                    EmailTemplateKeys.WorkspaceMembershipChanged,
                    new Dictionary<string, string>
                    {
                        ["ActorEmail"] = actor.UserName,
                        ["AssignedRole"] = role,
                        ["ChangeSummary"] = "Added to workspace"
                    },
                    "/dashboard",
                    broadcastWebhook: false);
            }

            return OpResult.Success(password ?? "Existing user was added to this workspace.");
        });
    }

    public async Task<OpResult> ResetPasswordAsync(Actor actor, string userId)
    {
        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId);
        if (user is null) return OpResult.Fail("User not found.");
        if (!await CanModifyTargetAsync(users, actor, user))
            return OpResult.Fail("Only a SuperAdmin can modify a SuperAdmin account.");
        var password = GeneratePassword();
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var result = await users.ResetPasswordAsync(user, token, password);
        if (!result.Succeeded) return OpResult.Fail(string.Join(" ", result.Errors.Select(e => e.Description)));
        user.MustChangePassword = true;
        await users.UpdateAsync(user);
        await users.ResetAccessFailedCountAsync(user);
        await users.SetLockoutEndDateAsync(user, null);
        userStatusCache?.Invalidate(userId);
        await audit.TryWriteAsync(actor, "UserAdmin", "ResetPassword", "Success", user.Email);
        return OpResult.Success(password);
    }

    public async Task<OpResult> SetActiveAsync(Actor actor, string userId, bool active)
    {
        if (!active && userId == actor.UserId) return OpResult.Fail("You cannot deactivate your own account.");
        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId);
        if (user is null) return OpResult.Fail("User not found.");
        if (!await CanModifyTargetAsync(users, actor, user))
            return OpResult.Fail("Only a SuperAdmin can modify a SuperAdmin account.");
        user.IsActive = active;
        await users.UpdateAsync(user);
        if (!active)
        {
            await users.UpdateSecurityStampAsync(user);
            execution.CancelAllFor(userId);
            await using var db = await factory.CreateDbContextAsync();
            await db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow));
        }
        userStatusCache?.Invalidate(userId);
        await audit.TryWriteAsync(actor, "UserAdmin", active ? "Activate" : "Deactivate", "Success", user.Email);
        if (notifications is not null)
        {
            await notifications.NotifyTemplatedAsync(
                userId,
                active ? "Account activated" : "Account deactivated",
                active ? "Your Query Gate account was activated." : "Your Query Gate account was deactivated.",
                EmailTemplateKeys.AccountStatusChanged,
                new Dictionary<string, string>
                {
                    ["NewStatus"] = active ? "Activated" : "Deactivated",
                    ["ChangeDetails"] = active
                        ? "Your account has been reactivated and you can now sign in."
                        : "Active browser sessions and running queries were terminated.",
                    ["ActorEmail"] = actor.UserName
                },
                "/Account/Login",
                broadcastWebhook: false);
        }
        return OpResult.Success();
    }

    public async Task<OpResult> SetRoleAsync(Actor actor, string userId, string role)
    {
        if (string.Equals(role, Roles.SuperAdmin, StringComparison.OrdinalIgnoreCase))
            return OpResult.Fail("SuperAdmin role can only be managed from Platform Administration.");

        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roles.RoleExistsAsync(role)) return OpResult.Fail("Role not found.");
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var user = await users.FindByIdAsync(userId);
            if (user is null) return OpResult.Fail("User not found.");
            if (!await CanModifyTargetAsync(users, actor, user))
                return OpResult.Fail("Only a SuperAdmin can modify a SuperAdmin account.");
            if (userId == actor.UserId && !string.Equals(role, Roles.Admin, StringComparison.OrdinalIgnoreCase)) return OpResult.Fail("You cannot remove your own Admin role.");

            await using var transaction = await db.Database.BeginTransactionAsync();
            var current = await users.GetRolesAsync(user);
            var toRemove = current.Where(r => !string.Equals(r, Roles.SuperAdmin, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (toRemove.Length > 0)
            {
                var removed = await users.RemoveFromRolesAsync(user, toRemove);
                if (!removed.Succeeded) return OpResult.Fail(string.Join(" ", removed.Errors.Select(e => e.Description)));
            }
            if (!current.Contains(role, StringComparer.OrdinalIgnoreCase))
            {
                var added = await users.AddToRoleAsync(user, role);
                if (!added.Succeeded) return OpResult.Fail(string.Join(" ", added.Errors.Select(e => e.Description)));
            }
            if (db.CurrentTenantId.HasValue && db.CurrentTenantId.Value != Guid.Empty)
            {
                var membership = await db.UserTenantMemberships.FirstOrDefaultAsync(m => m.UserId == userId);
                if (membership is not null)
                {
                    membership.Role = role;
                    await db.SaveChangesAsync();
                }
            }
            var stamp = await users.UpdateSecurityStampAsync(user);
            if (!stamp.Succeeded) return OpResult.Fail(string.Join(" ", stamp.Errors.Select(e => e.Description)));
            await transaction.CommitAsync();
            userStatusCache?.Invalidate(userId);
            permissions?.Invalidate(userId: userId);
            await audit.TryWriteAsync(actor, "UserAdmin", "SetRole", "Success", $"{user.Email} -> {role}");
            if (notifications is not null)
            {
                await notifications.NotifyTemplatedAsync(
                    userId,
                    "Workspace role updated",
                    $"{actor.UserName} updated your workspace role to {role}.",
                    EmailTemplateKeys.WorkspaceMembershipChanged,
                    new Dictionary<string, string>
                    {
                        ["ActorEmail"] = actor.UserName,
                        ["AssignedRole"] = role,
                        ["ChangeSummary"] = "Workspace role updated"
                    },
                    "/dashboard",
                    broadcastWebhook: false);
            }
            return OpResult.Success();
        });
    }

    public async Task<OpResult> SetExpiryAsync(Actor actor, string userId, DateTimeOffset? expiresAt, int? timeoutOverride)
    {
        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId);
        if (user is null) return OpResult.Fail("User not found.");
        if (!await CanModifyTargetAsync(users, actor, user))
            return OpResult.Fail("Only a SuperAdmin can modify a SuperAdmin account.");
        user.ExpiresAt = expiresAt;
        user.TimeoutOverrideSeconds = timeoutOverride;
        await users.UpdateAsync(user);
        userStatusCache?.Invalidate(userId);
        await audit.TryWriteAsync(actor, "UserAdmin", "SetExpiry", "Success", $"{user.Email} expires={expiresAt:u} timeout={timeoutOverride}");
        return OpResult.Success();
    }
}

public sealed class RequestService(
    IDbContextFactory<ApplicationDbContext> factory,
    SettingsService settings,
    NotificationService notifications,
    AuditService audit,
    ExecutionService execution,
    PermissionService? permissions = null,
    MaintenanceSignal? maintenanceSignal = null)
{
    public async Task<OpResult> SubmitAccessAsync(Actor actor, Guid databaseId, string[] perms, string justification, string? ticket, int hours, bool extension, string? targetScope = null)
    {
        if (perms.Length == 0 || string.IsNullOrWhiteSpace(justification)) return OpResult.Fail("Select permissions and provide a justification.");
        if (perms.Any(p => !Perm.IsValid(p))) return OpResult.Fail("Unknown permission requested.");
        if (hours is < 1 or > 24 * 90) return OpResult.Fail("Duration must be between 1 hour and 90 days.");
        var (schema, obj) = Security.ObjectScope.Parse(targetScope);
        await using var db = await factory.CreateDbContextAsync();
        var targetDb = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == databaseId);
        if (targetDb is not null)
        {
            if (!targetDb.IsSystemDatabase && db.CurrentTenantId is Guid tid && tid != Guid.Empty && targetDb.TenantId != tid)
                return OpResult.Fail("Database not found.");
            if (!targetDb.IsActive)
                return OpResult.Fail("This database is disabled.");
            if (targetDb.IsSystemDatabase && perms.Any(p => !Perm.IsAllowedOnSystemDatabase(p)))
                return OpResult.Fail("Query Gate's internal database is strictly read-only. Only SELECT, VIEW DEFINITION, and EXPORT permissions can be requested.");
        }

        var req = new AccessRequest
        {
            RequesterId = actor.UserId, DatabaseId = databaseId, Permissions = string.Join(",", perms.Select(p => p.ToUpperInvariant()).Distinct()),
            Schema = schema, ObjectName = obj,
            Justification = justification.Trim(), Ticket = ticket?.Trim(), DurationHours = hours, IsExtension = extension
        };
        db.AccessRequests.Add(req);
        db.RequestStatusHistory.Add(new RequestStatusHistory { RequestType = "Access", RequestId = req.Id, Status = RequestStatus.Pending, ChangedBy = actor.UserName });
        await db.SaveChangesAsync();
        var scopeStr = Security.ObjectScope.Format(schema, obj);
        await audit.TryWriteAsync(actor, "Request", "SubmitAccess", "Success", $"{req.Permissions} [{scopeStr}] {hours}h", databaseId, null, req.Id);
        await notifications.NotifyRoleTemplatedAsync(
            Roles.Admin,
            "New access request",
            $"{actor.UserName} requested {req.Permissions} on {scopeStr}.",
            EmailTemplateKeys.AccessRequestSubmitted,
            new Dictionary<string, string>
            {
                ["RequesterName"] = actor.UserName,
                ["DatabaseName"] = targetDb?.Name ?? databaseId.ToString(),
                ["Environment"] = targetDb?.Environment ?? "-",
                ["Permissions"] = req.Permissions,
                ["Scope"] = scopeStr,
                ["Duration"] = $"{hours} hour(s)",
                ["Ticket"] = req.Ticket ?? "-",
                ["Justification"] = req.Justification
            },
            "/admin/approvals",
            actor.UserId,
            explicitTenantId: targetDb?.TenantId ?? actor.TenantId);
        return OpResult.Success(req.Id.ToString());
    }

    public async Task<OpResult> ReviewAccessAsync(Actor actor, Guid id, bool approve, string? comment, int? hoursOverride)
    {
        await using var db = await factory.CreateDbContextAsync();
        var req = await db.AccessRequests.FindAsync(id);
        if (req is null || req.Status != RequestStatus.Pending) return OpResult.Fail("Request is not pending.");
        if (req.RequesterId == actor.UserId && !await settings.GetBoolAsync("AllowSelfApproval")) return OpResult.Fail("You cannot review your own request.");
        if (!approve && string.IsNullOrWhiteSpace(comment)) return OpResult.Fail("A comment is required when rejecting.");
        if (approve)
        {
            var targetDb = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == req.DatabaseId);
            var codes = req.Permissions.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (targetDb?.IsSystemDatabase == true)
            {
                var isSuperAdmin = await (from ur in db.UserRoles
                                          join r in db.Roles on ur.RoleId equals r.Id
                                          where ur.UserId == actor.UserId && r.NormalizedName == "SUPERADMIN"
                                          select ur.UserId).AnyAsync();
                if (!isSuperAdmin)
                    return OpResult.Fail("Only SuperAdmins can approve access requests for Query Gate's internal database.");
                if (codes.Any(c => !Perm.IsAllowedOnSystemDatabase(c)))
                    return OpResult.Fail("Query Gate's internal database is strictly read-only. Only SELECT, VIEW DEFINITION, and EXPORT permissions can be granted.");
            }
        }
        var reviewedDb = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == req.DatabaseId);
        req.Status = approve ? RequestStatus.Approved : RequestStatus.Rejected;
        req.ReviewerId = actor.UserId;
        req.ReviewedAt = DateTimeOffset.UtcNow;
        req.Comments = comment;
        DateTimeOffset? grantEnds = null;
        if (approve)
        {
            var now = DateTimeOffset.UtcNow;
            var ends = now.AddHours(hoursOverride ?? req.DurationHours ?? 24);
            grantEnds = ends;
            foreach (var code in req.Permissions.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                db.PermissionGrants.Add(new PermissionGrant
                {
                    TenantId = req.TenantId,
                    UserId = req.RequesterId, DatabaseId = req.DatabaseId, PermissionCode = code,
                    Schema = req.Schema, ObjectName = req.ObjectName,
                    Effect = PermissionEffect.Allow,
                    StartsAt = now, EndsAt = ends, SourceRequestId = req.Id
                });
            }
        }
        db.RequestStatusHistory.Add(new RequestStatusHistory { RequestType = "Access", RequestId = id, Status = req.Status, ChangedBy = actor.UserName, Comment = comment });
        await db.SaveChangesAsync();
        if (approve) permissions?.Invalidate(userId: req.RequesterId, databaseId: req.DatabaseId);
        await audit.TryWriteAsync(actor, "Request", approve ? "ApproveAccess" : "RejectAccess", "Success", req.Permissions, req.DatabaseId, null, id);
        await notifications.NotifyTemplatedAsync(
            req.RequesterId,
            approve ? "Access approved" : "Access rejected",
            comment ?? (approve ? "Your access request was approved." : "Your access request was rejected."),
            approve ? EmailTemplateKeys.AccessRequestApproved : EmailTemplateKeys.AccessRequestRejected,
            new Dictionary<string, string>
            {
                ["DatabaseName"] = reviewedDb?.Name ?? req.DatabaseId.ToString(),
                ["Environment"] = reviewedDb?.Environment ?? "-",
                ["Permissions"] = req.Permissions,
                ["Scope"] = req.TargetScope,
                ["ExpiresAt"] = grantEnds?.ToString("yyyy-MM-dd HH:mm:ss'Z'") ?? "-",
                ["ReviewerName"] = actor.UserName,
                ["Comment"] = string.IsNullOrWhiteSpace(comment) ? (approve ? "Approved." : "Rejected.") : comment
            },
            "/access",
            explicitTenantId: req.TenantId);
        return OpResult.Success();
    }

    public async Task<OpResult> CancelAsync(Actor actor, string type, Guid id)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (type == "Access")
        {
            var r = await db.AccessRequests.FirstOrDefaultAsync(x => x.Id == id && x.RequesterId == actor.UserId && x.Status == RequestStatus.Pending);
            if (r is null) return OpResult.Fail("Request not found or not pending.");
            r.Status = RequestStatus.Cancelled;
        }
        else
        {
            var r = await db.ScriptRequests.FirstOrDefaultAsync(x => x.Id == id && x.RequesterId == actor.UserId && x.Status == RequestStatus.Pending);
            if (r is null) return OpResult.Fail("Request not found or not pending.");
            r.Status = RequestStatus.Cancelled;
        }
        db.RequestStatusHistory.Add(new RequestStatusHistory { RequestType = type, RequestId = id, Status = RequestStatus.Cancelled, ChangedBy = actor.UserName });
        await db.SaveChangesAsync();
        return OpResult.Success();
    }

    public async Task<OpResult> SubmitScriptAsync(Actor actor, Guid databaseId, string title, string script, string justification, SqlGate gate)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(script) || string.IsNullOrWhiteSpace(justification))
            return OpResult.Fail("Title, script and justification are required.");
        var analysis = gate.Analyze(script);
        if (analysis.HasHardDenial) return OpResult.Fail("Script rejected by the SQL gate: " + string.Join(" ", analysis.ParseErrors.Concat(analysis.HardDenials)));
        await using var db = await factory.CreateDbContextAsync();
        var targetDb = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == databaseId);
        if (targetDb?.IsSystemDatabase == true)
            return OpResult.Fail("Script requests are not permitted for Query Gate's internal read-only database.");

        var req = new ScriptRequest { RequesterId = actor.UserId, DatabaseId = databaseId, Title = title.Trim(), ScriptText = script, Justification = justification.Trim() };
        db.ScriptRequests.Add(req);
        db.RequestStatusHistory.Add(new RequestStatusHistory { RequestType = "Script", RequestId = req.Id, Status = RequestStatus.Pending, ChangedBy = actor.UserName });
        await db.SaveChangesAsync();
        await audit.TryWriteAsync(actor, "Request", "SubmitScript", "Success", title, databaseId, null, req.Id);
        await notifications.NotifyRoleTemplatedAsync(
            Roles.Admin,
            "New script request",
            $"{actor.UserName}: {title}",
            EmailTemplateKeys.ScriptRequestSubmitted,
            new Dictionary<string, string>
            {
                ["RequesterName"] = actor.UserName,
                ["ScriptTitle"] = req.Title,
                ["DatabaseName"] = targetDb?.Name ?? databaseId.ToString(),
                ["Environment"] = targetDb?.Environment ?? "-",
                ["Justification"] = req.Justification
            },
            "/admin/approvals",
            actor.UserId,
            explicitTenantId: targetDb?.TenantId ?? actor.TenantId);
        return OpResult.Success(req.Id.ToString());
    }

    public async Task<OpResult> ReviewScriptAsync(Actor actor, Guid id, bool approve, string? comment, string? modifiedScript, bool autoRun, SqlGate gate)
    {
        await using var db = await factory.CreateDbContextAsync();
        var req = await db.ScriptRequests.FindAsync(id);
        if (req is null || req.Status != RequestStatus.Pending) return OpResult.Fail("Request is not pending.");
        var targetDb = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == req.DatabaseId);
        if (approve && targetDb?.IsSystemDatabase == true)
            return OpResult.Fail("Script requests are not permitted for Query Gate's internal read-only database.");
        if (req.RequesterId == actor.UserId && !await settings.GetBoolAsync("AllowSelfApproval")) return OpResult.Fail("You cannot review your own request.");
        if (!approve && string.IsNullOrWhiteSpace(comment)) return OpResult.Fail("A comment is required when rejecting.");
        var modified = !string.IsNullOrWhiteSpace(modifiedScript) && modifiedScript.Trim() != req.ScriptText.Trim();
        if (approve && modified && gate.Analyze(modifiedScript!).HasHardDenial) return OpResult.Fail("The modified script is rejected by the SQL gate.");
        req.Status = approve ? RequestStatus.Approved : RequestStatus.Rejected;
        req.ReviewerId = actor.UserId;
        req.ReviewedAt = DateTimeOffset.UtcNow;
        req.Comments = comment;
        if (approve)
        {
            req.ModifiedScriptText = modified ? modifiedScript : null;
            req.AutoRun = autoRun && !modified;
        }
        db.RequestStatusHistory.Add(new RequestStatusHistory { RequestType = "Script", RequestId = id, Status = req.Status, ChangedBy = actor.UserName, Comment = comment });
        await db.SaveChangesAsync();
        if (approve && req.AutoRun)
        {
            maintenanceSignal?.TriggerAutoRun();
        }
        await audit.TryWriteAsync(actor, "Request", approve ? "ApproveScript" : "RejectScript", "Success", req.Title, req.DatabaseId, null, id);
        await notifications.NotifyTemplatedAsync(
            req.RequesterId,
            approve ? "Script approved" : "Script rejected",
            comment ?? req.Title,
            approve ? EmailTemplateKeys.ScriptRequestApproved : EmailTemplateKeys.ScriptRequestRejected,
            new Dictionary<string, string>
            {
                ["ScriptTitle"] = req.Title,
                ["DatabaseName"] = targetDb?.Name ?? req.DatabaseId.ToString(),
                ["Environment"] = targetDb?.Environment ?? "-",
                ["ExecutionMode"] = req.AutoRun ? "Auto-run scheduled" : "Manual execution",
                ["ReviewerName"] = actor.UserName,
                ["Comment"] = string.IsNullOrWhiteSpace(comment) ? (approve ? "Approved." : "Rejected.") : comment
            },
            "/scripts",
            explicitTenantId: req.TenantId);
        return OpResult.Success();
    }

    public async Task<ExecutionResult> RunApprovedScriptAsync(Actor actor, Guid id, string executor)
    {
        await using var db = await factory.CreateDbContextAsync();
        var req = await db.ScriptRequests.FirstOrDefaultAsync(r => r.Id == id);
        if (req is null || req.Status != RequestStatus.Approved)
            return new ExecutionResult { Outcome = "Denied", Error = "Script is not approved." };
        var targetDb = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == req.DatabaseId);
        if (targetDb?.IsSystemDatabase == true)
            return new ExecutionResult { Outcome = "Denied", Error = "Script execution is not permitted on Query Gate's internal read-only database." };
        // Claim the request first so it can never be executed twice.
        var claimed = await db.ScriptRequests.Where(r => r.Id == id && r.Status == RequestStatus.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, RequestStatus.Executed));
        if (claimed == 0) return new ExecutionResult { Outcome = "Denied", Error = "Script was already executed." };

        var result = await execution.ExecuteAsync(actor, new ExecutionOptions
        {
            SqlText = req.EffectiveScript, DatabaseId = req.DatabaseId, Executor = executor, LinkedRequestId = id,
            ApprovedScript = true, ConfirmUnfilteredWrites = true, TimeoutSeconds = 300
        });
        var summary = result.Ok ? $"Success. {result.RowsAffected} rows affected, {result.RowsReturned} returned." : $"{result.Outcome}: {result.Error}";
        await db.ScriptRequests.Where(r => r.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, result.Ok ? RequestStatus.Executed : RequestStatus.Failed)
            .SetProperty(r => r.ExecutedAt, DateTimeOffset.UtcNow)
            .SetProperty(r => r.ExecutedBy, executor == "System" ? "System" : actor.UserName)
            .SetProperty(r => r.ResultSummary, summary)
            .SetProperty(r => r.AuditId, result.AuditId == 0 ? (long?)null : result.AuditId));
        db.RequestStatusHistory.Add(new RequestStatusHistory { RequestType = "Script", RequestId = id, Status = result.Ok ? RequestStatus.Executed : RequestStatus.Failed, ChangedBy = executor, Comment = summary });
        await db.SaveChangesAsync();
        await notifications.NotifyTemplatedAsync(
            req.RequesterId,
            result.Ok ? "Script executed" : "Script failed",
            $"{req.Title}: {summary}",
            result.Ok ? EmailTemplateKeys.ScriptExecuted : EmailTemplateKeys.ScriptFailed,
            new Dictionary<string, string>
            {
                ["ScriptTitle"] = req.Title,
                ["DatabaseName"] = targetDb?.Name ?? req.DatabaseId.ToString(),
                ["Executor"] = executor == "System" ? "System" : actor.UserName,
                ["ResultSummary"] = summary
            },
            "/scripts",
            explicitTenantId: req.TenantId);
        return result;
    }
}

public sealed class WorkspaceService(IDbContextFactory<ApplicationDbContext> factory)
{
    public const int MaxSavedPerDatabase = 50;

    public async Task<List<SavedQuery>> SavedAsync(string userId, Guid databaseId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.SavedQueries.AsNoTracking().Where(q => q.UserId == userId && q.DatabaseId == databaseId).OrderBy(q => q.Name).ToListAsync();
    }

    public async Task<List<SavedQuery>> TeamSavedAsync(Guid databaseId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.SavedQueries.AsNoTracking()
            .Where(q => q.DatabaseId == databaseId && q.IsShared)
            .OrderBy(q => q.Category ?? "")
            .ThenBy(q => q.Name)
            .ToListAsync();
    }

    public async Task<OpResult> SaveAsync(string userId, Guid databaseId, string name, string sql, string? tags, string? description, string? category = null, bool isShared = false, string? userName = null)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(sql)) return OpResult.Fail("Name and SQL are required.");
        await using var db = await factory.CreateDbContextAsync();
        var existing = await db.SavedQueries.FirstOrDefaultAsync(q => q.UserId == userId && q.DatabaseId == databaseId && q.Name == name);
        if (existing is null)
        {
            if (await db.SavedQueries.CountAsync(q => q.UserId == userId && q.DatabaseId == databaseId) >= MaxSavedPerDatabase)
                return OpResult.Fail($"Limit of {MaxSavedPerDatabase} saved queries per database reached.");
            db.SavedQueries.Add(new SavedQuery
            {
                UserId = userId,
                DatabaseId = databaseId,
                Name = name.Trim(),
                SqlText = sql,
                Tags = tags,
                Description = description,
                Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
                IsShared = isShared,
                CreatedByUserName = userName
            });
        }
        else
        {
            existing.SqlText = sql;
            existing.Tags = tags;
            existing.Description = description;
            existing.Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
            existing.IsShared = isShared;
            if (!string.IsNullOrWhiteSpace(userName)) existing.CreatedByUserName = userName;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync();
        return OpResult.Success();
    }

    public async Task DeleteAsync(string userId, Guid id, bool isAdmin = false)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (isAdmin)
            await db.SavedQueries.Where(q => q.Id == id).ExecuteDeleteAsync();
        else
            await db.SavedQueries.Where(q => q.Id == id && q.UserId == userId).ExecuteDeleteAsync();
    }

    public async Task<List<QueryHistory>> HistoryAsync(string userId, Guid databaseId, int take = 50)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.QueryHistory.AsNoTracking().Where(h => h.UserId == userId && h.DatabaseId == databaseId).OrderByDescending(h => h.Id).Take(take).ToListAsync();
    }
}
