using System.Text.RegularExpressions;

namespace Hall9k.Daemon.Closeout;

/// <summary>
/// The message a semi-linear merge commit and a squashed commit carry: the pull request's title
/// and number as the subject, and its description as the body with each image reduced to a link,
/// since a commit message is plain text.
/// </summary>
public static partial class MergeCommitMessage
{
    public static string Subject(string title, int pullRequestNumber) => $"{title.Trim()} (#{pullRequestNumber})";

    /// <summary>
    /// The description with <c>![alt](url)</c> written as <c>[alt](url)</c> and an HTML
    /// <c>&lt;img&gt;</c> tag written as its <c>src</c> URL; every other character is unchanged.
    /// </summary>
    public static string Body(string? description) =>
        HtmlImage().Replace(
            MarkdownImage().Replace(description ?? string.Empty, "[$1]("),
            match => match.Groups["double"].Success
                ? match.Groups["double"].Value
                : match.Groups["single"].Success
                    ? match.Groups["single"].Value
                    : match.Groups["bare"].Value);

    [GeneratedRegex(@"!\[([^\]]*)\]\(")]
    private static partial Regex MarkdownImage();

    [GeneratedRegex(
        @"<img\b[^>]*?\ssrc\s*=\s*(?:""(?<double>[^""]*)""|'(?<single>[^']*)'|(?<bare>[^\s""'>]+))[^>]*>",
        RegexOptions.IgnoreCase)]
    private static partial Regex HtmlImage();
}
