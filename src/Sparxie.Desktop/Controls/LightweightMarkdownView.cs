using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace Sparxie.Desktop.Controls;

/// <summary>
/// 轻量原生 WinUI Markdown 渲染器：当 WebView2 运行时缺失或初始化失败时作为自动回退视图。
/// </summary>
public sealed partial class LightweightMarkdownView : UserControl
{
    private readonly StackPanel _root = new() { Spacing = 8, Padding = new Thickness(20, 12, 20, 24) };
    private string? _lastMarkdown;

    public LightweightMarkdownView()
    {
        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _root,
        };
        ActualThemeChanged += (_, _) =>
        {
            if (_lastMarkdown is not null)
            {
                Render(_lastMarkdown);
            }
        };
    }

    private bool IsLight => ActualTheme == ElementTheme.Light;

    public void Render(string? markdown)
    {
        _lastMarkdown = markdown;
        _root.Children.Clear();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            _root.Children.Add(new TextBlock
            {
                Text = "暂无更新日志。",
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var inCodeBlock = false;
        var codeBuffer = new List<string>();

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeBlock)
                {
                    inCodeBlock = true;
                    codeBuffer.Clear();
                }
                else
                {
                    AddCodeBlock(string.Join("\n", codeBuffer));
                    inCodeBlock = false;
                }

                continue;
            }

            if (inCodeBlock)
            {
                codeBuffer.Add(rawLine);
                continue;
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                _root.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 6, 0, 6),
                    Background = new SolidColorBrush(IsLight
                        ? Color.FromArgb(0x24, 0x00, 0x00, 0x00)
                        : Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
                });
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
                    var headingText = trimmed[(level + 1)..].Trim();
                    _root.Children.Add(new TextBlock
                    {
                        Text = headingText,
                        FontSize = level switch { 1 => 22, 2 => 18, 3 => 15, _ => 14 },
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, level <= 2 ? 10 : 6, 0, 2),
                        TextWrapping = TextWrapping.Wrap,
                    });
                    continue;
                }
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                var panel = new Grid { ColumnSpacing = 8 };
                panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var bullet = new TextBlock { Text = "•", Margin = new Thickness(6, 0, 0, 0), Opacity = 0.8 };
                var content = CreateRichTextBlock(trimmed[2..].Trim());
                Grid.SetColumn(content, 1);
                panel.Children.Add(bullet);
                panel.Children.Add(content);
                _root.Children.Add(panel);
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                var quote = new Border
                {
                    BorderBrush = new SolidColorBrush(IsLight
                        ? Color.FromArgb(0x38, 0x00, 0x00, 0x00)
                        : Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(12, 4, 0, 4),
                    Child = CreateRichTextBlock(trimmed[2..].Trim(), opacity: 0.8),
                };
                _root.Children.Add(quote);
                continue;
            }

            _root.Children.Add(CreateRichTextBlock(trimmed));
        }

        if (inCodeBlock && codeBuffer.Count > 0)
        {
            AddCodeBlock(string.Join("\n", codeBuffer));
        }
    }

    private void AddCodeBlock(string code)
    {
        _root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Background = new SolidColorBrush(IsLight
                ? Color.FromArgb(0x14, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            Child = new TextBlock
            {
                Text = code,
                FontFamily = new FontFamily("Cascadia Code, Consolas"),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
        });
    }

    private TextBlock CreateRichTextBlock(string text, double opacity = 1.0)
    {
        var tb = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
            Opacity = opacity,
            IsTextSelectionEnabled = true,
        };

        var cursor = 0;
        foreach (Match match in InlineTokenRegex().Matches(text))
        {
            if (match.Index > cursor)
            {
                tb.Inlines.Add(new Run { Text = text[cursor..match.Index] });
            }

            if (match.Groups["bold"].Success)
            {
                var bold = new Bold();
                bold.Inlines.Add(new Run { Text = match.Groups["bold"].Value });
                tb.Inlines.Add(bold);
            }
            else if (match.Groups["code"].Success)
            {
                tb.Inlines.Add(new Run
                {
                    Text = match.Groups["code"].Value,
                    FontFamily = new FontFamily("Cascadia Code, Consolas"),
                    Foreground = new SolidColorBrush(IsLight
                        ? Color.FromArgb(0xFF, 0x09, 0x69, 0xDA)
                        : Color.FromArgb(0xFF, 0xA8, 0xC7, 0xFA)),
                });
            }
            else if (match.Groups["linkText"].Success)
            {
                var label = match.Groups["linkText"].Value;
                var href = match.Groups["linkUrl"].Value;
                if ((href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                     || href.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    && Uri.TryCreate(href, UriKind.Absolute, out var uri))
                {
                    var link = new Hyperlink();
                    link.Inlines.Add(new Run { Text = label });
                    link.Click += (_, _) => _ = Launcher.LaunchUriAsync(uri);
                    tb.Inlines.Add(link);
                }
                else
                {
                    tb.Inlines.Add(new Run { Text = label });
                }
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
        {
            tb.Inlines.Add(new Run { Text = text[cursor..] });
        }

        return tb;
    }

    [GeneratedRegex(@"\*\*(?<bold>[^*]+)\*\*|`(?<code>[^`]+)`|\[(?<linkText>[^\]]+)\]\((?<linkUrl>[^)]+)\)")]
    private static partial Regex InlineTokenRegex();
}
