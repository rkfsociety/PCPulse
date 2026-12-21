using System.Text.RegularExpressions;

namespace PCPulse.App.Services;

public static class ReleaseNotes
{
    private static readonly Regex Link = new(@"\[([^\]\r\n]+)\]\((https://[^\s)]+)\)", RegexOptions.CultureInvariant);

    public static string ToPlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        string text = Link.Replace(markdown, "$1");
        text = Regex.Replace(text, @"(?m)^\s{0,3}#{1,6}\s+", "");
        text = Regex.Replace(text, @"(?m)^\s*[-*+]\s+", "• ");
        text = Regex.Replace(text, @"(?m)^\s*```[^\r\n]*", "");
        return text.Replace("**", "").Replace("`", "").Trim();
    }

    public static IEnumerable<(string Label, Uri Url)> Links(string? markdown)
    {
        foreach (Match match in Link.Matches(markdown ?? ""))
            if (Uri.TryCreate(match.Groups[2].Value, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo))
                yield return (match.Groups[1].Value, uri);
    }
}
