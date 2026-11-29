using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrossSvn.Core.Models;

namespace CrossSvn.Core.Engine;

public sealed record SubWcRevSnapshot
{
    public bool IsInSvn { get; init; }
    public long MaxCommitRev { get; init; }
    public long MinUpdateRev { get; init; }
    public long MaxUpdateRev { get; init; }
    public DateTimeOffset CommitDate { get; init; } = DateTimeOffset.UtcNow;
    public string Url { get; init; } = string.Empty;
    public bool HasModifications { get; init; }
    public bool IsMixedRevisions { get; init; }
    public bool NeedsLock { get; init; }
    public bool IsLocked { get; init; }
    public DateTimeOffset? LockDate { get; init; }
    public string LockOwner { get; init; } = string.Empty;
    public string LockComment { get; init; } = string.Empty;

    public string RevisionRange => MinUpdateRev == MaxUpdateRev || MinUpdateRev <= 0
        ? MaxUpdateRev.ToString(CultureInfo.InvariantCulture)
        : $"{MinUpdateRev}:{MaxUpdateRev}";
}

/// <summary>
/// TortoiseSVN SubWCRev-compatible Working Copy Macro Scanner & Template Substitutor (FR-07-05 P2).
/// Supports `.subwcrevignore` glob rules and `$WCREV$`, `$WCDATE$`, `$WCRANGE$`, `$WCURL$`,
/// `$WCMODS?T:F$`, `$WCMIXED?T:F$`, `$WCINSVN?T:F$`, `$WCISLOCKED?T:F$`, `$WCNEEDSLOCK?T:F$`.
/// </summary>
public static class SubWcRevEngine
{
    public static async Task<SubWcRevSnapshot> ScanWorkingCopyAsync(
        SvnClientService svn,
        string workingCopyPath,
        bool includeFolders = false,
        CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(workingCopyPath);
        var info = await svn.GetInfoAsync(fullPath, ct: ct);
        if (info is null)
        {
            return new SubWcRevSnapshot { IsInSvn = false };
        }

        var ignoreGlobs = LoadSubWcRevIgnorePatterns(fullPath);
        var entries = await svn.GetStatusAsync(fullPath, includeUnversioned: false, includeIgnored: false, ct: ct);

        long maxCommitRev = info.LastChangedRev ?? info.Revision;
        long minUpdRev = info.Revision > 0 ? info.Revision : long.MaxValue;
        long maxUpdRev = info.Revision;
        DateTimeOffset latestDate = info.LastChangedDate ?? DateTimeOffset.UtcNow;
        bool hasMods = false;
        bool anyNeedsLock = false;
        bool anyLocked = !string.IsNullOrEmpty(info.LockOwner);
        string lockOwner = info.LockOwner ?? string.Empty;
        string lockComment = info.LockComment ?? string.Empty;

        // Also run `svn status -v --xml` to obtain exact per-entry working revisions across clean files for accurate $WCRANGE$ / $WCMIXED$
        var verboseRes = await svn.Executor.ExecuteAsync(["status", "-v", "--xml", fullPath], workingDirectory: Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath), cancellationToken: ct);
        var verboseEntries = verboseRes.IsSuccess ? SvnXmlParsers.ParseStatusXml(verboseRes.StandardOutput, fullPath) : entries;

        foreach (var e in verboseEntries)
        {
            if (IsIgnoredBySubWcRev(e.RelativePath, ignoreGlobs))
                continue;
            if (!includeFolders && Directory.Exists(e.FullPath) && !string.Equals(e.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                continue;

            if (e.ItemStatus is SvnItemStatus.Modified or SvnItemStatus.Added or SvnItemStatus.Deleted or SvnItemStatus.Replaced or SvnItemStatus.Conflicted or SvnItemStatus.Missing ||
                e.PropsStatus is SvnItemStatus.Modified or SvnItemStatus.Conflicted)
            {
                hasMods = true;
            }

            if (e.CommitRevision is > 0 && e.CommitRevision.Value > maxCommitRev)
            {
                maxCommitRev = e.CommitRevision.Value;
                if (e.CommitDate.HasValue)
                    latestDate = e.CommitDate.Value;
            }

            if (e.Revision is > 0)
            {
                if (e.Revision.Value < minUpdRev) minUpdRev = e.Revision.Value;
                if (e.Revision.Value > maxUpdRev) maxUpdRev = e.Revision.Value;
            }

            if (e.NeedsLock) anyNeedsLock = true;
            if (e.IsLockedLocal)
            {
                anyLocked = true;
                if (string.IsNullOrEmpty(lockOwner) && !string.IsNullOrEmpty(e.LockOwner))
                    lockOwner = e.LockOwner;
                if (string.IsNullOrEmpty(lockComment) && !string.IsNullOrEmpty(e.LockComment))
                    lockComment = e.LockComment;
            }
        }

        if (minUpdRev == long.MaxValue)
            minUpdRev = maxUpdRev;

        return new SubWcRevSnapshot
        {
            IsInSvn = true,
            MaxCommitRev = maxCommitRev,
            MinUpdateRev = minUpdRev,
            MaxUpdateRev = maxUpdRev,
            CommitDate = latestDate,
            Url = info.Url,
            HasModifications = hasMods,
            IsMixedRevisions = minUpdRev != maxUpdRev && minUpdRev > 0,
            NeedsLock = anyNeedsLock,
            IsLocked = anyLocked,
            LockDate = anyLocked ? DateTimeOffset.Now : null,
            LockOwner = lockOwner,
            LockComment = lockComment
        };
    }

    public static string SubstituteTemplate(string templateText, SubWcRevSnapshot snap, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.Now;
        var result = templateText;

        // Simple value macros
        result = result
            .Replace("$WCREV$", snap.MaxCommitRev.ToString(CultureInfo.InvariantCulture))
            .Replace("$WCRANGE$", snap.RevisionRange)
            .Replace("$WCURL$", snap.Url)
            .Replace("$WCDATE$", snap.CommitDate.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture))
            .Replace("$WCDATEUTC$", snap.CommitDate.ToUniversalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture))
            .Replace("$WCNOW$", now.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture))
            .Replace("$WCNOWUTC$", now.ToUniversalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture))
            .Replace("$WCLOCKDATE$", snap.LockDate?.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty)
            .Replace("$WCLOCKOWNER$", snap.LockOwner)
            .Replace("$WCLOCKCOMMENT$", snap.LockComment);

        // Custom formatted date macros: `$WCDATE=%Y-%m-%d$` / `$WCNOW=%Y%m%d$`
        result = Regex.Replace(result, @"\$(WCDATE|WCDATEUTC|WCNOW|WCNOWUTC)=([^$]+)\$", m =>
        {
            var tag = m.Groups[1].Value;
            var fmt = ConvertStrftimeToDotNet(m.Groups[2].Value);
            var dt = tag switch
            {
                "WCDATE" => snap.CommitDate.ToLocalTime(),
                "WCDATEUTC" => snap.CommitDate.ToUniversalTime(),
                "WCNOWUTC" => now.ToUniversalTime(),
                _ => now.ToLocalTime()
            };
            return dt.ToString(fmt, CultureInfo.InvariantCulture);
        });

        // Ternary conditional macros: `$WCMODS?TrueVal:FalseVal$`
        result = ReplaceTernary(result, "WCMODS", snap.HasModifications);
        result = ReplaceTernary(result, "WCMIXED", snap.IsMixedRevisions);
        result = ReplaceTernary(result, "WCINSVN", snap.IsInSvn);
        result = ReplaceTernary(result, "WCNEEDSLOCK", snap.NeedsLock);
        result = ReplaceTernary(result, "WCISLOCKED", snap.IsLocked);

        return result;
    }

    public static IReadOnlyList<Regex> LoadSubWcRevIgnorePatterns(string wcPath)
    {
        var dir = Directory.Exists(wcPath) ? wcPath : Path.GetDirectoryName(wcPath);
        if (string.IsNullOrEmpty(dir)) return [];

        var ignoreFile = Path.Combine(dir, ".subwcrevignore");
        if (!File.Exists(ignoreFile)) return [];

        var list = new List<Regex>();
        foreach (var raw in File.ReadAllLines(ignoreFile, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var regexPattern = "^" + Regex.Escape(line.Replace('\\', '/'))
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", @"[^/]*")
                .Replace(@"\?", ".") + "$";
            list.Add(new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        }
        return list;
    }

    public static bool IsIgnoredBySubWcRev(string relativePath, IReadOnlyList<Regex> patterns)
    {
        if (patterns.Count == 0) return false;
        var norm = relativePath.Replace('\\', '/').TrimStart('/');
        var fileName = Path.GetFileName(norm);
        return patterns.Any(rx => rx.IsMatch(norm) || rx.IsMatch(fileName));
    }

    private static string ReplaceTernary(string input, string macroName, bool condition)
    {
        return Regex.Replace(input, $@"\${macroName}\?([^:$]*):([^$]*)\$", m =>
            condition ? m.Groups[1].Value : m.Groups[2].Value);
    }

    private static string ConvertStrftimeToDotNet(string strftime)
    {
        return strftime
            .Replace("%Y", "yyyy")
            .Replace("%y", "yy")
            .Replace("%m", "MM")
            .Replace("%d", "dd")
            .Replace("%H", "HH")
            .Replace("%M", "mm")
            .Replace("%S", "ss");
    }
}
