using DbAccessManager.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace DbAccessManager.Services.Email;

public sealed class EmailTemplateService(
    IDbContextFactory<ApplicationDbContext> factory,
    AuditService audit,
    IMemoryCache? cache = null)
{
    private const string CacheAllKey = "email-templates:all";

    public async Task<List<EmailTemplate>> ListAllAsync(CancellationToken ct = default)
    {
        var map = await LoadAllMapAsync(ct);
        var ordered = new List<EmailTemplate>(EmailTemplateDefaults.All.Count);
        foreach (var def in EmailTemplateDefaults.All)
        {
            ordered.Add(EmailTemplateDefaults.Clone(map[def.Blueprint.TemplateKey]));
        }
        return ordered;
    }

    public async Task<EmailTemplate> GetEffectiveAsync(string templateKey, CancellationToken ct = default)
    {
        var map = await LoadAllMapAsync(ct);
        if (map.TryGetValue(templateKey, out var found))
        {
            return EmailTemplateDefaults.Clone(found);
        }
        return EmailTemplateDefaults.CreateDefaultEntity(templateKey);
    }

    public async Task<OpResult> SaveAsync(Actor actor, EmailTemplate model, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model.TemplateKey) || EmailTemplateDefaults.Find(model.TemplateKey) is null)
        {
            return OpResult.Fail("Unknown email template key.");
        }
        if (string.IsNullOrWhiteSpace(model.SubjectTemplate))
        {
            return OpResult.Fail("Email subject template is required.");
        }
        if (!model.UseCustomHtml && string.IsNullOrWhiteSpace(model.HeadlineTemplate))
        {
            return OpResult.Fail("Email headline is required in guided mode.");
        }
        if (!model.UseCustomHtml && string.IsNullOrWhiteSpace(model.BodyTemplate))
        {
            return OpResult.Fail("Email body content is required in guided mode.");
        }
        if (model.UseCustomHtml && string.IsNullOrWhiteSpace(model.CustomHtmlBody))
        {
            return OpResult.Fail("Custom HTML body is required when raw HTML mode is enabled.");
        }

        var def = EmailTemplateDefaults.Find(model.TemplateKey)!;
        await using var db = await factory.CreateDbContextAsync(ct);
        var existing = await db.EmailTemplates.FirstOrDefaultAsync(t => t.TemplateKey == model.TemplateKey, ct);
        var now = DateTimeOffset.UtcNow;

        if (existing is null)
        {
            existing = EmailTemplateDefaults.CreateDefaultEntity(model.TemplateKey);
            db.EmailTemplates.Add(existing);
        }

        existing.Category = def.Blueprint.Category;
        existing.DisplayName = def.Blueprint.DisplayName;
        existing.Description = def.Blueprint.Description;
        existing.IsEnabled = model.IsEnabled;
        existing.UseCustomHtml = model.UseCustomHtml;
        existing.SubjectTemplate = model.SubjectTemplate.Trim();
        existing.PreheaderTemplate = string.IsNullOrWhiteSpace(model.PreheaderTemplate) ? null : model.PreheaderTemplate.Trim();
        existing.BadgeText = string.IsNullOrWhiteSpace(model.BadgeText) ? null : model.BadgeText.Trim();
        existing.BadgeTone = EmailTemplateDefaults.BadgeTones.Contains(model.BadgeTone) ? model.BadgeTone : "brand";
        existing.HeadlineTemplate = model.HeadlineTemplate.Trim();
        existing.BodyTemplate = model.BodyTemplate.Replace("\r\n", "\n").Trim();
        existing.CtaLabel = string.IsNullOrWhiteSpace(model.CtaLabel) ? null : model.CtaLabel.Trim();
        existing.CtaUrlTemplate = string.IsNullOrWhiteSpace(model.CtaUrlTemplate) ? null : model.CtaUrlTemplate.Trim();
        existing.FooterNote = string.IsNullOrWhiteSpace(model.FooterNote) ? null : model.FooterNote.Trim();
        existing.CustomHtmlBody = string.IsNullOrWhiteSpace(model.CustomHtmlBody) ? null : model.CustomHtmlBody;
        existing.PlainTextTemplate = string.IsNullOrWhiteSpace(model.PlainTextTemplate) ? null : model.PlainTextTemplate;
        existing.UpdatedAt = now;
        existing.UpdatedBy = actor.UserName;

        await db.SaveChangesAsync(ct);
        InvalidateCache(model.TemplateKey);
        await audit.TryWriteAsync(
            actor with { TenantId = WellKnownTenants.Platform },
            "Platform",
            "UpdateEmailTemplate",
            "Success",
            $"{model.TemplateKey} enabled={model.IsEnabled} customHtml={model.UseCustomHtml}");

        return OpResult.Success();
    }

    public async Task<OpResult> ResetToDefaultAsync(Actor actor, string templateKey, CancellationToken ct = default)
    {
        if (EmailTemplateDefaults.Find(templateKey) is null)
        {
            return OpResult.Fail("Unknown email template key.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var existing = await db.EmailTemplates.FirstOrDefaultAsync(t => t.TemplateKey == templateKey, ct);
        if (existing is not null)
        {
            db.EmailTemplates.Remove(existing);
            await db.SaveChangesAsync(ct);
        }

        InvalidateCache(templateKey);
        await audit.TryWriteAsync(
            actor with { TenantId = WellKnownTenants.Platform },
            "Platform",
            "ResetEmailTemplate",
            "Success",
            templateKey);

        return OpResult.Success();
    }

    public RenderedEmail RenderPreview(
        EmailTemplate model,
        IReadOnlyDictionary<string, string>? overrides = null,
        string? appBaseUrl = null)
    {
        var def = EmailTemplateDefaults.Find(model.TemplateKey);
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (def is not null)
        {
            foreach (var kv in def.SampleTokens)
            {
                tokens[kv.Key] = kv.Value;
            }
        }
        if (overrides is not null)
        {
            foreach (var kv in overrides)
            {
                tokens[kv.Key] = kv.Value;
            }
        }
        return EmailTemplateRenderer.Render(model, tokens, appBaseUrl);
    }

    public void InvalidateCache(string? templateKey = null)
    {
        if (cache is null) return;
        cache.Remove(CacheAllKey);
        if (!string.IsNullOrWhiteSpace(templateKey))
        {
            cache.Remove($"email-template:{templateKey}");
        }
    }

    private async Task<Dictionary<string, EmailTemplate>> LoadAllMapAsync(CancellationToken ct)
    {
        if (cache is not null && cache.TryGetValue(CacheAllKey, out Dictionary<string, EmailTemplate>? cached) && cached is not null)
        {
            return cached;
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var stored = await db.EmailTemplates.AsNoTracking().ToListAsync(ct);
        var byKey = stored.ToDictionary(t => t.TemplateKey, StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, EmailTemplate>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in EmailTemplateDefaults.All)
        {
            if (byKey.TryGetValue(def.Blueprint.TemplateKey, out var custom))
            {
                result[def.Blueprint.TemplateKey] = custom;
            }
            else
            {
                result[def.Blueprint.TemplateKey] = EmailTemplateDefaults.Clone(def.Blueprint);
            }
        }

        cache?.Set(CacheAllKey, result, TimeSpan.FromMinutes(30));
        return result;
    }
}
