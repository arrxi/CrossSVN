using System.Text;
using System.Text.RegularExpressions;

namespace CrossSvn.Core.Models;

/// <summary>
/// Represents a single structured row of `svn:externals` (FR-06-02).
/// Supports modern `[-r REV] URL[@PEG] LocalSubDir` and legacy `LocalSubDir [-r REV] URL` syntax.
/// </summary>
public sealed class SvnExternalItem
{
    public string LocalSubPath { get; set; } = string.Empty;
    public string RemoteUrl { get; set; } = string.Empty;
    public string PinnedRevision { get; set; } = string.Empty;
    public string PegRevision { get; set; } = string.Empty;

    public string FormatLine()
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(PinnedRevision))
            sb.Append($"-r {PinnedRevision.Trim()} ");

        var url = RemoteUrl.Trim();
        if (!string.IsNullOrWhiteSpace(PegRevision))
            url = $"{url}@{PegRevision.Trim()}";

        sb.Append(url);
        sb.Append(' ');
        sb.Append(LocalSubPath.Trim().Contains(' ') ? $"\"{LocalSubPath.Trim()}\"" : LocalSubPath.Trim());
        return sb.ToString();
    }

    public static List<SvnExternalItem> ParseAll(string? rawExternalsValue)
    {
        var list = new List<SvnExternalItem>();
        if (string.IsNullOrWhiteSpace(rawExternalsValue)) return list;

        foreach (var rawLine in rawExternalsValue.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var tokens = TokenizeLine(line);
            if (tokens.Count < 2) continue;

            string rev = string.Empty;
            string urlToken;
            string localDir;

            if (tokens[0] == "-r" && tokens.Count >= 4)
            {
                rev = tokens[1];
                urlToken = tokens[2];
                localDir = tokens[3];
            }
            else if (tokens[0].StartsWith("-r", StringComparison.Ordinal) && tokens.Count >= 3)
            {
                rev = tokens[0][2..];
                urlToken = tokens[1];
                localDir = tokens[2];
            }
            else if (IsUrlLike(tokens[0]))
            {
                urlToken = tokens[0];
                localDir = tokens[1];
            }
            else
            {
                // Legacy format: LocalDir [-r REV] URL
                localDir = tokens[0];
                if (tokens[1] == "-r" && tokens.Count >= 4)
                {
                    rev = tokens[2];
                    urlToken = tokens[3];
                }
                else
                {
                    urlToken = tokens[^1];
                }
            }

            string peg = string.Empty;
            var atIdx = urlToken.LastIndexOf('@');
            if (atIdx > urlToken.IndexOf("://", StringComparison.Ordinal) + 3)
            {
                var afterAt = urlToken[(atIdx + 1)..];
                if (!afterAt.Contains('/'))
                {
                    peg = afterAt;
                    urlToken = urlToken[..atIdx];
                }
            }

            list.Add(new SvnExternalItem
            {
                LocalSubPath = localDir.Trim('"'),
                RemoteUrl = urlToken,
                PinnedRevision = rev,
                PegRevision = peg
            });
        }

        return list;
    }

    public static string SerializeAll(IEnumerable<SvnExternalItem> items)
    {
        var valid = items
            .Where(i => !string.IsNullOrWhiteSpace(i.LocalSubPath) && !string.IsNullOrWhiteSpace(i.RemoteUrl))
            .Select(i => i.FormatLine());
        return string.Join("\n", valid);
    }

    private static bool IsUrlLike(string s)
        => s.Contains("://", StringComparison.Ordinal) || s.StartsWith('^') || s.StartsWith('/');

    private static List<string> TokenizeLine(string line)
    {
        var matches = Regex.Matches(line, """[^\s"]+|"([^"]*)" """);
        return matches.Select(m => m.Value.Trim('"')).Where(s => s.Length > 0).ToList();
    }
}

public enum BlameWhitespaceMode
{
    Compare,
    IgnoreSpaceChange,
    IgnoreAllSpace
}

public sealed record BlameOptions(
    string StartRevision = "1",
    string EndRevision = "HEAD",
    bool IgnoreEolStyle = true,
    BlameWhitespaceMode WhitespaceMode = BlameWhitespaceMode.Compare,
    bool IncludeMergeHistory = false,
    bool OpenInTextEditor = false);

public sealed record BlameLineEntry(
    int LineNumber,
    long? Revision,
    string Author,
    DateTimeOffset? Date,
    string CommitMessage,
    string Content);

public enum MergeWizardMode
{
    CherryPickRevisions,
    TwoTreesDiff,
    CompleteBranchSync
}

public sealed record MergeCandidateRevision(
    SvnLogEntry LogEntry,
    bool IsAlreadyMerged,
    bool IsPreBranchBaseline = false);

public sealed record SvnDiffSummaryItem(
    string PathOrUrl,
    string ItemStatus,
    bool PropsModified,
    string Kind);

public sealed class WatchedRepoTarget
{
    public string Name { get; set; } = string.Empty;
    public string UrlOrPath { get; set; } = string.Empty;
    public long LastKnownRevision { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public bool Enabled { get; set; } = true;
}
