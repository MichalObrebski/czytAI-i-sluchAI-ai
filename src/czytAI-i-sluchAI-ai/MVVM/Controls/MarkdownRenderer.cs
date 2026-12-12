using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace czytAI_i_sluchAI_ai.MVVM.Controls;

/// <summary>
/// Lightweight pure-C# Markdown-to-WPF renderer for chat bubbles (no XAML clr-namespace needed).
/// </summary>
public static partial class MarkdownRenderer
{
    private static readonly FontFamily CodeFont = new("Consolas");

    public static void RenderInto(Panel host, string? markdown)
    {
        ArgumentNullException.ThrowIfNull(host);
        host.Children.Clear();

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return;
        }

        string normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        string[] lines = normalized.Split('\n');
        var paragraphBuffer = new List<string>();
        bool isFirstBlock = true;

        void FlushParagraph()
        {
            if (paragraphBuffer.Count == 0)
            {
                return;
            }

            string text = string.Join("\n", paragraphBuffer);
            paragraphBuffer.Clear();

            var tb = CreateWrappedTextBlock(12.5, lineHeight: 19);
            tb.Margin = isFirstBlock ? new Thickness(0) : new Thickness(0, 6, 0, 0);
            AppendInlines(tb.Inlines, text);
            host.Children.Add(tb);
            isFirstBlock = false;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                FlushParagraph();
                var rule = new Border
                {
                    Height = 1,
                    Margin = isFirstBlock ? new Thickness(0, 2, 0, 2) : new Thickness(0, 8, 0, 4),
                    SnapsToDevicePixels = true
                };
                rule.SetResourceReference(Border.BackgroundProperty, "BorderSubtleBrush");
                host.Children.Add(rule);
                isFirstBlock = false;
                continue;
            }

            if (TryParseHeading(trimmed, out int level, out string headingText))
            {
                FlushParagraph();
                double fontSize = level switch
                {
                    1 => 14.0,
                    2 => 13.5,
                    _ => 13.0
                };
                var heading = CreateWrappedTextBlock(fontSize, lineHeight: fontSize + 5);
                heading.FontWeight = FontWeights.SemiBold;
                heading.Margin = isFirstBlock ? new Thickness(0, 0, 0, 2) : new Thickness(0, 8, 0, 2);
                AppendInlines(heading.Inlines, headingText);
                host.Children.Add(heading);
                isFirstBlock = false;
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">")
            {
                FlushParagraph();
                var quoteLines = new List<string>();
                while (i < lines.Length)
                {
                    string q = lines[i].Trim();
                    if (q.StartsWith("> ", StringComparison.Ordinal))
                    {
                        quoteLines.Add(q[2..]);
                        i++;
                    }
                    else if (q == ">")
                    {
                        quoteLines.Add(string.Empty);
                        i++;
                    }
                    else
                    {
                        i--;
                        break;
                    }
                }

                var quoteBorder = new Border
                {
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Padding = new Thickness(8, 2, 2, 2),
                    Margin = isFirstBlock ? new Thickness(0, 2, 0, 2) : new Thickness(0, 6, 0, 2)
                };
                quoteBorder.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");

                var quoteText = CreateWrappedTextBlock(12.2, lineHeight: 18);
                quoteText.FontStyle = FontStyles.Italic;
                quoteText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                AppendInlines(quoteText.Inlines, string.Join("\n", quoteLines));
                quoteBorder.Child = quoteText;

                host.Children.Add(quoteBorder);
                isFirstBlock = false;
                continue;
            }

            if (TryParseListItem(trimmed, out string marker, out string itemText))
            {
                FlushParagraph();

                var grid = new Grid
                {
                    Margin = isFirstBlock ? new Thickness(0, 2, 0, 0) : new Thickness(0, 4, 0, 0)
                };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var markerBlock = new TextBlock
                {
                    Text = marker,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    LineHeight = 19,
                    Margin = new Thickness(2, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Top
                };
                markerBlock.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                Grid.SetColumn(markerBlock, 0);

                var itemBlock = CreateWrappedTextBlock(12.5, lineHeight: 19);
                AppendInlines(itemBlock.Inlines, itemText);
                Grid.SetColumn(itemBlock, 1);

                grid.Children.Add(markerBlock);
                grid.Children.Add(itemBlock);
                host.Children.Add(grid);
                isFirstBlock = false;
                continue;
            }

            paragraphBuffer.Add(trimmed);
        }

        FlushParagraph();
    }

    private static TextBlock CreateWrappedTextBlock(double fontSize, double lineHeight) => new()
    {
        FontSize = fontSize,
        LineHeight = lineHeight,
        TextWrapping = TextWrapping.Wrap
    };

    private static bool TryParseHeading(string line, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        int hashes = 0;
        while (hashes < line.Length && hashes < 4 && line[hashes] == '#')
        {
            hashes++;
        }

        if (hashes is >= 1 and <= 3 && hashes < line.Length && line[hashes] == ' ')
        {
            level = hashes;
            text = line[(hashes + 1)..].Trim();
            return text.Length > 0;
        }

        return false;
    }

    private static bool TryParseListItem(string line, out string marker, out string text)
    {
        if (line.StartsWith("- ", StringComparison.Ordinal)
            || line.StartsWith("* ", StringComparison.Ordinal)
            || line.StartsWith("• ", StringComparison.Ordinal))
        {
            marker = "•";
            text = line[2..].TrimStart();
            return true;
        }

        Match ordered = OrderedListRegex().Match(line);
        if (ordered.Success)
        {
            marker = ordered.Groups[1].Value + ".";
            text = ordered.Groups[2].Value.TrimStart();
            return true;
        }

        marker = string.Empty;
        text = string.Empty;
        return false;
    }

    private static void AppendInlines(InlineCollection inlines, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        int pos = 0;
        foreach (Match match in InlineTokenRegex().Matches(text))
        {
            if (match.Index < pos)
            {
                continue;
            }

            if (match.Index > pos)
            {
                inlines.Add(new Run(text[pos..match.Index]));
            }

            if (match.Groups["code"].Success)
            {
                var codeRun = new Run($" {match.Groups["code"].Value} ")
                {
                    FontFamily = CodeFont,
                    FontSize = 11.5
                };
                codeRun.SetResourceReference(TextElement.BackgroundProperty, "CardBackgroundBrush");
                inlines.Add(codeRun);
            }
            else if (match.Groups["bold"].Success)
            {
                var boldRun = new Run(match.Groups["bold"].Value)
                {
                    FontWeight = FontWeights.SemiBold
                };
                inlines.Add(boldRun);
            }
            else if (match.Groups["bold2"].Success)
            {
                var boldRun = new Run(match.Groups["bold2"].Value)
                {
                    FontWeight = FontWeights.SemiBold
                };
                inlines.Add(boldRun);
            }
            else if (match.Groups["italic"].Success)
            {
                var italicRun = new Run(match.Groups["italic"].Value)
                {
                    FontStyle = FontStyles.Italic
                };
                inlines.Add(italicRun);
            }
            else if (match.Groups["italic2"].Success)
            {
                var italicRun = new Run(match.Groups["italic2"].Value)
                {
                    FontStyle = FontStyles.Italic
                };
                inlines.Add(italicRun);
            }
            else
            {
                inlines.Add(new Run(match.Value));
            }

            pos = match.Index + match.Length;
        }

        if (pos < text.Length)
        {
            inlines.Add(new Run(text[pos..]));
        }
    }

    [GeneratedRegex(@"^(\d{1,2})\.\s+(.+)$")]
    private static partial Regex OrderedListRegex();

    // Matches inline code, **bold**, __bold__, and word-boundary *italic* / _italic_ (preserving snake_case).
    [GeneratedRegex(
        @"`(?<code>[^`\n]+)`" +
        @"|\*\*(?<bold>(?:(?!\*\*).)+?)\*\*" +
        @"|__(?<bold2>(?:(?!__).)+?)__" +
        @"|(?<!\w)\*(?<italic>[^*\n]+?)\*(?!\w)" +
        @"|(?<!\w)_(?<italic2>[^_\n]+?)_(?!\w)")]
    private static partial Regex InlineTokenRegex();
}
