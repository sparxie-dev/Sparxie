using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Sparxie.Infrastructure.Update;

/// <summary>
/// 零依赖本地 Markdown 转 HTML 转换器（带深浅色自适应样式），供 WebView2 直接离线渲染更新日志。
/// </summary>
public static partial class MarkdownToHtmlConverter
{
    public static string ConvertToHtmlDocument(string markdown, bool darkTheme = true)
    {
        var bodyHtml = ConvertBody(markdown ?? string.Empty);
        var colorScheme = darkTheme ? "dark" : "light";
        var textColor = darkTheme ? "#E6EDF3" : "#1F2328";
        var mutedColor = darkTheme ? "#8B949E" : "#656D76";
        var borderColor = darkTheme ? "rgba(255,255,255,0.12)" : "rgba(31,35,40,0.15)";
        var codeBg = darkTheme ? "rgba(255,255,255,0.08)" : "rgba(175,184,193,0.2)";
        var linkColor = darkTheme ? "#7FA3F2" : "#0969DA";

        return $$"""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8" />
              <meta name="color-scheme" content="{{colorScheme}}" />
              <base target="_blank" />
              <style>
                :root { color-scheme: {{colorScheme}}; }
                * { box-sizing: border-box; }
                body {
                  margin: 16px 24px 28px 24px;
                  background: transparent;
                  color: {{textColor}};
                  font-family: "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", sans-serif;
                  font-size: 14px;
                  line-height: 1.65;
                  word-wrap: break-word;
                  overflow-x: hidden;
                }
                h1, h2, h3, h4 {
                  margin-top: 20px;
                  margin-bottom: 10px;
                  font-weight: 600;
                  line-height: 1.3;
                }
                h1 { font-size: 22px; padding-bottom: 6px; border-bottom: 1px solid {{borderColor}}; }
                h2 { font-size: 18px; padding-bottom: 4px; border-bottom: 1px solid {{borderColor}}; }
                h3 { font-size: 15px; }
                p { margin: 8px 0; }
                ul, ol { margin: 8px 0; padding-left: 22px; }
                li { margin: 4px 0; }
                a { color: {{linkColor}}; text-decoration: none; }
                a:hover { text-decoration: underline; }
                code {
                  font-family: "Cascadia Code", Consolas, monospace;
                  font-size: 12.5px;
                  padding: 2px 6px;
                  border-radius: 6px;
                  background: {{codeBg}};
                }
                pre {
                  margin: 10px 0;
                  padding: 12px 14px;
                  border-radius: 10px;
                  background: {{codeBg}};
                  overflow-x: auto;
                }
                pre code { padding: 0; background: transparent; }
                blockquote {
                  margin: 10px 0;
                  padding: 4px 14px;
                  border-left: 3px solid {{borderColor}};
                  color: {{mutedColor}};
                }
                hr {
                  border: 0;
                  border-top: 1px solid {{borderColor}};
                  margin: 18px 0;
                }
                ::-webkit-scrollbar { width: 6px; }
                ::-webkit-scrollbar-thumb { background: rgba(160,160,160,0.4); border-radius: 999px; }
              </style>
            </head>
            <body>
              <article>{{bodyHtml}}</article>
            </body>
            </html>
            """;
    }

    public static string ConvertBody(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder();
        var inCodeBlock = false;
        var inUl = false;
        var inOl = false;

        void CloseLists()
        {
            if (inUl) { sb.AppendLine("</ul>"); inUl = false; }
            if (inOl) { sb.AppendLine("</ol>"); inOl = false; }
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                CloseLists();
                if (!inCodeBlock)
                {
                    sb.Append("<pre><code>");
                    inCodeBlock = true;
                }
                else
                {
                    sb.AppendLine("</code></pre>");
                    inCodeBlock = false;
                }

                continue;
            }

            if (inCodeBlock)
            {
                sb.AppendLine(WebUtility.HtmlEncode(rawLine));
                continue;
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                CloseLists();
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                CloseLists();
                sb.AppendLine("<hr />");
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                var level = 0;
                while (level < trimmed.Length && level < 4 && trimmed[level] == '#')
                {
                    level++;
                }

                if (level > 0 && level < trimmed.Length && trimmed[level] == ' ')
                {
                    CloseLists();
                    sb.Append($"<h{level}>").Append(FormatInline(trimmed[(level + 1)..].Trim())).AppendLine($"</h{level}>");
                    continue;
                }
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                CloseLists();
                sb.Append("<blockquote>").Append(FormatInline(trimmed[2..].Trim())).AppendLine("</blockquote>");
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (inOl) { sb.AppendLine("</ol>"); inOl = false; }
                if (!inUl) { sb.AppendLine("<ul>"); inUl = true; }
                sb.Append("<li>").Append(FormatInline(trimmed[2..].Trim())).AppendLine("</li>");
                continue;
            }

            var olMatch = OrderedListRegex().Match(trimmed);
            if (olMatch.Success)
            {
                if (inUl) { sb.AppendLine("</ul>"); inUl = false; }
                if (!inOl) { sb.AppendLine("<ol>"); inOl = true; }
                sb.Append("<li>").Append(FormatInline(olMatch.Groups[1].Value.Trim())).AppendLine("</li>");
                continue;
            }

            CloseLists();
            sb.Append("<p>").Append(FormatInline(trimmed)).AppendLine("</p>");
        }

        CloseLists();
        if (inCodeBlock)
        {
            sb.AppendLine("</code></pre>");
        }

        return sb.ToString();
    }

    private static string FormatInline(string text)
    {
        var encoded = WebUtility.HtmlEncode(text);

        // 行内代码
        encoded = InlineCodeRegex().Replace(encoded, "<code>$1</code>");
        // 链接（仅允许 http / https，防止 javascript: 协议注入）
        encoded = LinkRegex().Replace(encoded, match =>
        {
            var label = match.Groups[1].Value;
            var href = match.Groups[2].Value;
            if (!href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !href.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return label;
            }

            return $"<a href=\"{href}\">{label}</a>";
        });
        // 加粗
        encoded = BoldRegex().Replace(encoded, "<strong>$1</strong>");
        // 斜体
        encoded = ItalicRegex().Replace(encoded, "<em>$1</em>");

        return encoded;
    }

    [GeneratedRegex(@"^\d+\.\s+(.+)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)]+)\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"(?<!\*)\*([^*]+)\*(?!\*)")]
    private static partial Regex ItalicRegex();
}
