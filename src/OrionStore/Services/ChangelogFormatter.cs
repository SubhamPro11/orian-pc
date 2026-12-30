using System.Text;
using System.Text.RegularExpressions;

namespace OrionStore.Services;

public static partial class ChangelogFormatter
{
    public const int MaxLength = 8000;

    [GeneratedRegex(@"<script[\s\S]*?</script>|<style[\s\S]*?</style>|<[^>]+>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^)\s]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*|__([^_]+)__")]
    private static partial Regex BoldRegex();

    public static string FormatSafe(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
            return "No release notes provided for this version.";

        var text = rawMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        text = HtmlTagRegex().Replace(text, string.Empty);
        text = MarkdownImageRegex().Replace(text, string.Empty);
        text = MarkdownLinkRegex().Replace(text, "$1 ($2)");
        text = BoldRegex().Replace(text, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);

        var sb = new StringBuilder();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('#'))
            {
                var heading = trimmed.TrimStart('#').Trim();
                if (!string.IsNullOrEmpty(heading))
                    sb.AppendLine(heading.ToUpperInvariant());
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                sb.Append("• ").AppendLine(trimmed[2..].Trim());
                continue;
            }

            sb.AppendLine(line);
        }

        var result = sb.ToString().Trim();
        if (result.Length > MaxLength)
            result = result[..MaxLength] + "\n...";
        return string.IsNullOrWhiteSpace(result) ? "No release notes provided for this version." : result;
    }
}
