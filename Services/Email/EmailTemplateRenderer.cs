using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DbAccessManager.Data;

namespace DbAccessManager.Services.Email;

public sealed record RenderedEmail(string Subject, string HtmlBody, string PlainTextBody);

public static partial class EmailTemplateRenderer
{
    [GeneratedRegex(@"\{\{([A-Za-z0-9_]+)\}\}")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"\*\*([^\*\n]+)\*\*")]
    private static partial Regex BoldPattern();

    public static RenderedEmail Render(
        EmailTemplate template,
        IReadOnlyDictionary<string, string>? tokens = null,
        string? appBaseUrl = null)
    {
        var map = BuildTokenMap(tokens, appBaseUrl);
        var subject = ReplaceTokensRaw(template.SubjectTemplate, map).Replace("\r", "").Replace("\n", " ").Trim();

        string html;
        if (template.UseCustomHtml && !string.IsNullOrWhiteSpace(template.CustomHtmlBody))
        {
            html = ReplaceTokensHtmlEncoded(template.CustomHtmlBody, map);
        }
        else
        {
            html = RenderGuidedHtml(template, map);
        }

        var plain = !string.IsNullOrWhiteSpace(template.PlainTextTemplate)
            ? ReplaceTokensRaw(template.PlainTextTemplate, map)
            : RenderGuidedPlainText(template, map);

        return new RenderedEmail(subject, html, plain);
    }

    public static string RenderGuidedHtml(EmailTemplate template, IReadOnlyDictionary<string, string> tokens, string? appBaseUrl = null)
    {
        var map = appBaseUrl is null && tokens.ContainsKey("TimestampUtc")
            ? tokens
            : BuildTokenMap(tokens, appBaseUrl);
        return RenderGuidedHtml(template, map);
    }

    private static Dictionary<string, string> BuildTokenMap(IReadOnlyDictionary<string, string>? tokens, string? appBaseUrl)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (tokens is not null)
        {
            foreach (var kv in tokens)
            {
                map[kv.Key] = kv.Value ?? "";
            }
        }

        var cleanBase = string.IsNullOrWhiteSpace(appBaseUrl) ? "" : appBaseUrl.Trim().TrimEnd('/');
        if (!map.TryGetValue("AppUrl", out var existingAppUrl) || string.IsNullOrWhiteSpace(existingAppUrl))
        {
            map["AppUrl"] = cleanBase;
        }
        if (!map.ContainsKey("WorkspaceName") || string.IsNullOrWhiteSpace(map["WorkspaceName"]))
        {
            map["WorkspaceName"] = "Query Gate";
        }
        if (!map.ContainsKey("TimestampUtc") || string.IsNullOrWhiteSpace(map["TimestampUtc"]))
        {
            map["TimestampUtc"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'");
        }

        if (map.TryGetValue("ActionUrl", out var actionUrl) && !string.IsNullOrWhiteSpace(actionUrl))
        {
            map["ActionUrl"] = ResolveUrl(actionUrl, cleanBase);
        }
        else if (!string.IsNullOrWhiteSpace(cleanBase))
        {
            map["ActionUrl"] = cleanBase;
        }
        else
        {
            map["ActionUrl"] = "";
        }

        return map;
    }

    private static string ResolveUrl(string rawUrl, string baseUrl)
    {
        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        if (trimmed.StartsWith('/') && !string.IsNullOrWhiteSpace(baseUrl))
        {
            return baseUrl + trimmed;
        }
        return "";
    }

    private static string ReplaceTokensRaw(string? input, IReadOnlyDictionary<string, string> map)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return TokenPattern().Replace(input, m =>
        {
            var key = m.Groups[1].Value;
            return map.TryGetValue(key, out var val) ? val : "";
        });
    }

    private static string ReplaceTokensHtmlEncoded(string? input, IReadOnlyDictionary<string, string> map)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return TokenPattern().Replace(input, m =>
        {
            var key = m.Groups[1].Value;
            return map.TryGetValue(key, out var val) ? WebUtility.HtmlEncode(val) : "";
        });
    }

    private static string EncodeProseWithTokens(string text, IReadOnlyDictionary<string, string> map)
    {
        var encodedTemplate = WebUtility.HtmlEncode(text);
        var withTokens = ReplaceTokensHtmlEncoded(encodedTemplate, map);
        var withBold = BoldPattern().Replace(withTokens, "<strong style=\"color:#151a33;font-weight:600;\">$1</strong>");
        return withBold.Replace("\n", "<br/>");
    }

    private static string RenderGuidedHtml(EmailTemplate template, IReadOnlyDictionary<string, string> map)
    {
        var workspace = WebUtility.HtmlEncode(map.GetValueOrDefault("WorkspaceName", "Query Gate"));
        var preheader = WebUtility.HtmlEncode(ReplaceTokensRaw(template.PreheaderTemplate, map));
        var headline = WebUtility.HtmlEncode(ReplaceTokensRaw(template.HeadlineTemplate, map));
        var badgeText = WebUtility.HtmlEncode(ReplaceTokensRaw(template.BadgeText, map));
        var (badgeBg, badgeFg, badgeBorder) = GetBadgePalette(template.BadgeTone);
        var ctaLabel = WebUtility.HtmlEncode(ReplaceTokensRaw(template.CtaLabel, map));
        var rawCtaUrl = ResolveUrl(ReplaceTokensRaw(template.CtaUrlTemplate, map), map.GetValueOrDefault("AppUrl", ""));
        var safeCtaUrl = (rawCtaUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                          rawCtaUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ? WebUtility.HtmlEncode(rawCtaUrl)
            : "";
        var footerNote = WebUtility.HtmlEncode(ReplaceTokensRaw(template.FooterNote, map));
        var bodyHtml = RenderBodyBlocksHtml(template.BodyTemplate ?? "", map);

        var sb = new StringBuilder();
        sb.Append("""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width,initial-scale=1.0"/>
<title>
""");
        sb.Append(WebUtility.HtmlEncode(ReplaceTokensRaw(template.SubjectTemplate, map)));
        sb.Append("""
</title>
</head>
<body style="margin:0;padding:0;background-color:#f5f6fb;color:#151a33;font-family:'Segoe UI',-apple-system,BlinkMacSystemFont,Roboto,'Helvetica Neue',Arial,sans-serif;-webkit-font-smoothing:antialiased;">
""");

        if (!string.IsNullOrEmpty(preheader))
        {
            sb.Append($"<div style=\"display:none;max-height:0;overflow:hidden;opacity:0;mso-hide:all;\">{preheader}</div>");
        }

        sb.Append("""
<table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="background-color:#f5f6fb;padding:28px 16px;">
  <tr>
    <td align="center">
      <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="600" style="max-width:600px;width:100%;background-color:#ffffff;border:1px solid #e3e6f1;border-radius:14px;overflow:hidden;box-shadow:0 8px 24px -12px rgba(20,26,70,0.16);">
        <tr>
          <td style="height:4px;background-color:#5b5bf0;background-image:linear-gradient(135deg,#5b5bf0 0%,#18b6e8 100%);font-size:0;line-height:0;">&nbsp;</td>
        </tr>
        <tr>
          <td style="background-color:#0f1330;padding:18px 28px;">
            <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%">
              <tr>
                <td valign="middle">
                  <table role="presentation" cellpadding="0" cellspacing="0" border="0">
                    <tr>
                      <td valign="middle" style="width:30px;height:30px;border-radius:8px;background-color:#5b5bf0;background-image:linear-gradient(135deg,#6f6ff7 0%,#18b6e8 100%);text-align:center;font-weight:700;font-size:13px;color:#ffffff;letter-spacing:0.03em;">QG</td>
                      <td valign="middle" style="padding-left:10px;">
                        <div style="font-size:15px;font-weight:700;color:#ffffff;letter-spacing:-0.01em;line-height:1.2;">Query Gate</div>
                        <div style="font-size:11px;color:#aeb4de;line-height:1.2;">Database Access Governance</div>
                      </td>
                    </tr>
                  </table>
                </td>
                <td valign="middle" align="right">
                  <span style="display:inline-block;padding:4px 10px;border-radius:999px;background-color:#171c45;border:1px solid #323a6b;color:#e8ebff;font-size:11px;font-weight:600;">
""");
        sb.Append(workspace);
        sb.Append("""
</span>
                </td>
              </tr>
            </table>
          </td>
        </tr>
        <tr>
          <td style="padding:28px 28px 24px 28px;">
""");

        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            sb.Append($"""
            <div style="margin-bottom:12px;">
              <span style="display:inline-block;padding:4px 10px;border-radius:999px;background-color:{badgeBg};border:1px solid {badgeBorder};color:{badgeFg};font-size:11px;font-weight:700;letter-spacing:0.05em;text-transform:uppercase;">{badgeText}</span>
            </div>
""");
        }

        sb.Append($"""
            <h1 style="margin:0 0 16px 0;font-size:21px;line-height:1.3;font-weight:700;color:#151a33;letter-spacing:-0.01em;">{headline}</h1>
            {bodyHtml}
""");

        if (!string.IsNullOrWhiteSpace(ctaLabel) && !string.IsNullOrWhiteSpace(safeCtaUrl))
        {
            sb.Append($"""
            <table role="presentation" cellpadding="0" cellspacing="0" border="0" style="margin-top:22px;margin-bottom:6px;">
              <tr>
                <td align="left" style="border-radius:9px;background-color:#5b5bf0;background-image:linear-gradient(135deg,#5b5bf0 0%,#0878a0 100%);">
                  <a href="{safeCtaUrl}" target="_blank" rel="noopener" style="display:inline-block;padding:11px 20px;font-size:13px;font-weight:600;color:#ffffff;text-decoration:none;border-radius:9px;">{ctaLabel}</a>
                </td>
              </tr>
            </table>
""");
        }

        sb.Append("""
          </td>
        </tr>
        <tr>
          <td style="background-color:#f8f9fd;border-top:1px solid #e3e6f1;padding:16px 28px;">
""");
        if (!string.IsNullOrWhiteSpace(footerNote))
        {
            sb.Append($"<p style=\"margin:0 0 6px 0;font-size:12px;line-height:1.5;color:#5a6285;\">{footerNote}</p>");
        }
        sb.Append("""
            <p style="margin:0;font-size:11px;line-height:1.4;color:#5c6484;">Sent automatically by Query Gate. Do not share credentials or sensitive audit data outside authorized channels.</p>
          </td>
        </tr>
      </table>
    </td>
  </tr>
</table>
</body>
</html>
""");
        return sb.ToString();
    }

    private static string RenderBodyBlocksHtml(string bodyTemplate, IReadOnlyDictionary<string, string> map)
    {
        var normalized = bodyTemplate.Replace("\r\n", "\n").Trim();
        if (string.IsNullOrEmpty(normalized)) return "";

        var lines = normalized.Split('\n');
        var sb = new StringBuilder();
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var text = string.Join("\n", paragraph).Trim();
            paragraph.Clear();
            if (text.Length == 0) return;
            sb.Append($"<p style=\"margin:0 0 14px 0;font-size:14px;line-height:1.6;color:#151a33;\">{EncodeProseWithTokens(text, map)}</p>");
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();

            if (string.Equals(trimmed, "[details]", StringComparison.OrdinalIgnoreCase))
            {
                FlushParagraph();
                var rows = new List<(string Label, string Value)>();
                i++;
                while (i < lines.Length && !string.Equals(lines[i].Trim(), "[/details]", StringComparison.OrdinalIgnoreCase))
                {
                    var rowLine = lines[i].Trim();
                    var colon = rowLine.IndexOf(':');
                    if (colon > 0)
                    {
                        var label = rowLine[..colon].Trim();
                        var val = rowLine[(colon + 1)..].Trim();
                        var resolvedVal = ReplaceTokensRaw(val, map);
                        if (!string.IsNullOrWhiteSpace(resolvedVal))
                        {
                            rows.Add((label, resolvedVal));
                        }
                    }
                    i++;
                }

                if (rows.Count > 0)
                {
                    sb.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" width=\"100%\" style=\"margin:14px 0 18px 0;background-color:#f8f9fd;border:1px solid #e3e6f1;border-radius:10px;border-collapse:separate;\">");
                    for (var r = 0; r < rows.Count; r++)
                    {
                        var borderBottom = r < rows.Count - 1 ? "border-bottom:1px solid #e3e6f1;" : "";
                        sb.Append($"""
<tr>
  <td valign="top" style="padding:9px 14px;{borderBottom}width:36%;font-size:12px;font-weight:600;color:#5a6285;">{WebUtility.HtmlEncode(rows[r].Label)}</td>
  <td valign="top" style="padding:9px 14px;{borderBottom}font-size:13px;color:#151a33;word-break:break-word;">{WebUtility.HtmlEncode(rows[r].Value)}</td>
</tr>
""");
                    }
                    sb.Append("</table>");
                }
                continue;
            }

            if (string.Equals(trimmed, "[secret]", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("[secret]", StringComparison.OrdinalIgnoreCase))
            {
                FlushParagraph();
                var secretContent = ExtractBlock(lines, ref i, "[secret]", "[/secret]");
                var resolved = WebUtility.HtmlEncode(ReplaceTokensRaw(secretContent, map));
                sb.Append($"""
<div style="margin:14px 0 18px 0;padding:14px 16px;background-color:#eef0f8;border:1px dashed #5b5bf0;border-radius:10px;font-family:'Cascadia Code','JetBrains Mono',Consolas,Menlo,monospace;font-size:16px;font-weight:700;letter-spacing:0.04em;color:#151a33;text-align:center;word-break:break-all;">{resolved}</div>
""");
                continue;
            }

            if (string.Equals(trimmed, "[code]", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("[code]", StringComparison.OrdinalIgnoreCase))
            {
                FlushParagraph();
                var codeContent = ExtractBlock(lines, ref i, "[code]", "[/code]");
                var resolved = WebUtility.HtmlEncode(ReplaceTokensRaw(codeContent, map));
                sb.Append($"""
<pre style="margin:10px 0 16px 0;padding:12px 14px;background-color:#f8f9fd;border:1px solid #e3e6f1;border-left:3px solid #5b5bf0;border-radius:8px;font-family:'Cascadia Code','JetBrains Mono',Consolas,Menlo,monospace;font-size:12px;line-height:1.5;color:#151a33;white-space:pre-wrap;word-break:break-word;">{resolved}</pre>
""");
                continue;
            }

            if (string.IsNullOrEmpty(trimmed))
            {
                FlushParagraph();
            }
            else
            {
                paragraph.Add(trimmed);
            }
        }

        FlushParagraph();
        return sb.ToString();
    }

    private static string ExtractBlock(string[] lines, ref int index, string openTag, string closeTag)
    {
        var current = lines[index].Trim();
        if (current.StartsWith(openTag, StringComparison.OrdinalIgnoreCase) &&
            current.EndsWith(closeTag, StringComparison.OrdinalIgnoreCase) &&
            current.Length >= openTag.Length + closeTag.Length)
        {
            return current[openTag.Length..^closeTag.Length].Trim();
        }

        var collected = new List<string>();
        var remainder = current[openTag.Length..].Trim();
        if (!string.IsNullOrEmpty(remainder)) collected.Add(remainder);

        index++;
        while (index < lines.Length)
        {
            var line = lines[index];
            var trim = line.Trim();
            if (trim.EndsWith(closeTag, StringComparison.OrdinalIgnoreCase))
            {
                var beforeClose = trim[..^closeTag.Length].Trim();
                if (!string.IsNullOrEmpty(beforeClose)) collected.Add(beforeClose);
                break;
            }
            collected.Add(line);
            index++;
        }

        return string.Join("\n", collected).Trim();
    }

    private static string RenderGuidedPlainText(EmailTemplate template, IReadOnlyDictionary<string, string> map)
    {
        var sb = new StringBuilder();
        var workspace = map.GetValueOrDefault("WorkspaceName", "Query Gate");
        var headline = ReplaceTokensRaw(template.HeadlineTemplate, map);
        sb.AppendLine($"Query Gate ({workspace})");
        sb.AppendLine(new string('=', Math.Min(60, Math.Max(12, headline.Length))));
        sb.AppendLine(headline);
        sb.AppendLine();

        var body = ReplaceTokensRaw(template.BodyTemplate, map)
            .Replace("\r\n", "\n")
            .Replace("[details]", "")
            .Replace("[/details]", "")
            .Replace("[secret]", "")
            .Replace("[/secret]", "")
            .Replace("[code]", "")
            .Replace("[/code]", "")
            .Replace("**", "");

        foreach (var line in body.Split('\n'))
        {
            sb.AppendLine(line.TrimEnd());
        }

        var ctaUrl = ResolveUrl(ReplaceTokensRaw(template.CtaUrlTemplate, map), map.GetValueOrDefault("AppUrl", ""));
        if (!string.IsNullOrWhiteSpace(ctaUrl))
        {
            var ctaLabel = ReplaceTokensRaw(template.CtaLabel, map);
            sb.AppendLine();
            sb.AppendLine($"{(string.IsNullOrWhiteSpace(ctaLabel) ? "Open" : ctaLabel)}: {ctaUrl}");
        }

        var footer = ReplaceTokensRaw(template.FooterNote, map);
        if (!string.IsNullOrWhiteSpace(footer))
        {
            sb.AppendLine();
            sb.AppendLine($"-- {footer}");
        }

        return sb.ToString().Trim();
    }

    private static (string Bg, string Fg, string Border) GetBadgePalette(string? tone) => (tone ?? "").ToLowerInvariant() switch
    {
        "ok" => ("#dcf7ec", "#0b744b", "#a7ebd0"),
        "warn" => ("#fff1d3", "#995800", "#f6d58e"),
        "bad" => ("#fde4e8", "#b42336", "#f7bac4"),
        "info" => ("#dff3fc", "#086485", "#a9def4"),
        _ => ("#ececff", "#3a3ac7", "#c9c9fb")
    };
}
