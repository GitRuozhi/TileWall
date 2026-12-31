using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Settings;
using TileWall.Core.Wall;
using TileWall.Resources;

namespace TileWall.Views;

/// <summary>Offline localized privacy notice viewer bundled directly into the app.</summary>
internal static partial class PrivacyNoticeDialog
{
    private const string ResourcePrefix = "TileWall.Privacy.PRIVACY.";
    private static readonly Regex HtmlBlockRegex = CreateHtmlBlockRegex();
    private static readonly Regex InlineTokenRegex = CreateInlineTokenRegex();

    internal static Task ShowAsync(ContentDialog owner, WallLanguageMode language)
    {
        var markdown = LoadMarkdown(language);
        var (title, body) = BuildContent(markdown);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = body,
            CloseButtonText = ProductStrings.Get("Common.Close"),
            DefaultButton = ContentDialogButton.Close,
        };
        AutomationProperties.SetAutomationId(dialog, "privacy-notice-dialog");
        ActionIcon.DecorateDialog(dialog);
        return ConfirmationPrompt.ShowAsync(owner, dialog);
    }

    internal static string LoadMarkdown(WallLanguageMode language)
    {
        var tag = WallLanguages.ResolveTag(language);
        var assembly = typeof(PrivacyNoticeDialog).Assembly;
        using var stream = assembly.GetManifestResourceStream($"{ResourcePrefix}{tag}.md")
            ?? assembly.GetManifestResourceStream($"{ResourcePrefix}en-US.md")
            ?? throw new InvalidOperationException("Embedded privacy notice resource is missing.");
        using var reader = new StreamReader(stream);
        return StripLeadingLanguageBar(reader.ReadToEnd());
    }

    internal static string StripLeadingLanguageBar(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var stripped = HtmlBlockRegex.Replace(raw, string.Empty, 1);
        return stripped.Trim();
    }

    private static (string Title, FrameworkElement Body) BuildContent(string markdown)
    {
        var title = ProductStrings.Get("Settings.PrivacyPolicy");
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 12, 0) };
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var headingTaken = false;
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!headingTaken && line.StartsWith("# ", StringComparison.Ordinal))
            {
                title = line[2..].Trim();
                headingTaken = true;
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = line[3..].Trim(),
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, stack.Children.Count > 0 ? 6 : 0, 0, 0),
                });
                continue;
            }
            if (line.StartsWith("  - ", StringComparison.Ordinal))
            {
                stack.Children.Add(CreateBullet(line[4..].Trim(), indent: 20, bullet: "◦"));
                continue;
            }
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                stack.Children.Add(CreateBullet(line[2..].Trim(), indent: 4, bullet: "•"));
                continue;
            }
            var paragraph = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
            AppendFormattedInlines(paragraph.Inlines, line);
            stack.Children.Add(paragraph);
        }

        var scroller = new ScrollViewer
        {
            Content = stack,
            MaxHeight = 420,
            MinWidth = 440,
            MaxWidth = 540,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
        };
        AutomationProperties.SetAutomationId(scroller, "privacy-notice-scroll");
        return (title, scroller);
    }

    private static Grid CreateBullet(string text, double indent, string bullet)
    {
        var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(indent, 0, 0, 0) };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var marker = new TextBlock { Text = bullet, LineHeight = 20, Opacity = .8 };
        var content = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        AppendFormattedInlines(content.Inlines, text);
        row.Children.Add(marker);
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        return row;
    }

    private static void AppendFormattedInlines(InlineCollection inlines, string text)
    {
        var position = 0;
        foreach (Match match in InlineTokenRegex.Matches(text))
        {
            if (match.Index > position)
                inlines.Add(new Run { Text = text[position..match.Index] });
            if (match.Groups["bold"].Success)
            {
                var bold = new Bold();
                AppendFormattedInlines(bold.Inlines, match.Groups["bold"].Value);
                inlines.Add(bold);
            }
            else if (match.Groups["code"].Success)
            {
                inlines.Add(new Run
                {
                    Text = match.Groups["code"].Value,
                    FontFamily = new FontFamily("Consolas"),
                });
            }
            else if (match.Groups["linkText"].Success)
            {
                inlines.Add(new Run { Text = match.Groups["linkText"].Value });
            }
            position = match.Index + match.Length;
        }
        if (position < text.Length)
            inlines.Add(new Run { Text = text[position..] });
    }

    [GeneratedRegex(@"^\s*<p\b[^>]*>[\s\S]*?</p>\s*", RegexOptions.IgnoreCase)]
    private static partial Regex CreateHtmlBlockRegex();

    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|\[(?<linkText>[^\]]+)\]\((?<linkUrl>[^)]+)\)")]
    private static partial Regex CreateInlineTokenRegex();
}
