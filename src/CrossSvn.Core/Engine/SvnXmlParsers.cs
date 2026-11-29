using System.Globalization;
using System.Xml.Linq;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;

namespace CrossSvn.Core.Engine;

/// <summary>
/// Parses structured `--xml` outputs from official Subversion CLI commands.
/// </summary>
public static class SvnXmlParsers
{
    public static IReadOnlyList<SvnStatusEntry> ParseStatusXml(string xml, string rootBasePath)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];

        var doc = XDocument.Parse(xml);
        var results = new List<SvnStatusEntry>();
        var changelistEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cl in doc.Descendants("changelist"))
        {
            var clName = cl.Attribute("name")?.Value ?? string.Empty;
            foreach (var entryEl in cl.Elements("entry"))
            {
                var p = entryEl.Attribute("path")?.Value;
                if (!string.IsNullOrEmpty(p))
                    changelistEntries[p] = clName;
            }
        }

        foreach (var entry in doc.Descendants("entry"))
        {
            var rawPath = entry.Attribute("path")?.Value;
            if (string.IsNullOrEmpty(rawPath)) continue;

            var fullPath = Path.GetFullPath(Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(rootBasePath, rawPath));
            var wcStatus = entry.Element("wc-status");
            var reposStatus = entry.Element("repos-status");

            var itemStatus = MapStatus(wcStatus?.Attribute("item")?.Value);
            var propsStatus = MapStatus(wcStatus?.Attribute("props")?.Value);
            var remoteItemStatus = MapStatus(reposStatus?.Attribute("item")?.Value);
            var remotePropsStatus = MapStatus(reposStatus?.Attribute("props")?.Value);

            long? rev = TryParseLong(wcStatus?.Attribute("revision")?.Value);
            var commitEl = wcStatus?.Element("commit");
            long? commitRev = TryParseLong(commitEl?.Attribute("revision")?.Value);
            var commitAuthor = commitEl?.Element("author")?.Value;
            var commitDate = TryParseDate(commitEl?.Element("date")?.Value);

            var localLockEl = wcStatus?.Element("lock");
            var remoteLockEl = reposStatus?.Element("lock");

            var relPath = Path.GetRelativePath(rootBasePath, fullPath);
            if (relPath == ".") relPath = Path.GetFileName(fullPath);

            bool isReadOnlyOnDisk = false;
            try
            {
                if (File.Exists(fullPath))
                    isReadOnlyOnDisk = (File.GetAttributes(fullPath) & FileAttributes.ReadOnly) != 0;
            }
            catch
            {
                // Ignore transient attribute error.
            }

            results.Add(new SvnStatusEntry
            {
                FullPath = fullPath,
                RelativePath = relPath,
                ItemStatus = itemStatus,
                PropsStatus = propsStatus,
                RemoteItemStatus = remoteItemStatus,
                RemotePropsStatus = remotePropsStatus,
                Revision = rev,
                CommitRevision = commitRev,
                CommitAuthor = commitAuthor,
                CommitDate = commitDate,
                IsSwitched = wcStatus?.Attribute("switched")?.Value == "true",
                IsWcLocked = wcStatus?.Attribute("wc-locked")?.Value == "true",
                IsCopied = wcStatus?.Attribute("copied")?.Value == "true",
                IsTreeConflicted = wcStatus?.Attribute("tree-conflicted")?.Value == "true",
                IsLockedLocal = localLockEl is not null,
                LockOwner = localLockEl?.Element("owner")?.Value,
                LockComment = localLockEl?.Element("comment")?.Value,
                RemoteLockOwner = remoteLockEl?.Element("owner")?.Value,
                NeedsLock = isReadOnlyOnDisk && itemStatus == SvnItemStatus.Normal && localLockEl is null,
                Changelist = changelistEntries.GetValueOrDefault(rawPath),
                IsMacOsPackage = PathNormalizer.IsMacOsPackage(fullPath),
                IsSystemJunk = PathNormalizer.IsSystemJunk(fullPath)
            });
        }

        return results;
    }

    public static SvnInfo? ParseInfoXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;

        var doc = XDocument.Parse(xml);
        var entry = doc.Descendants("entry").FirstOrDefault();
        if (entry is null) return null;

        var repo = entry.Element("repository");
        var wcInfo = entry.Element("wc-info");
        var commit = entry.Element("commit");
        var lockEl = entry.Element("lock");
        var conflict = entry.Element("conflict");
        var treeConflict = entry.Element("tree-conflict");

        string? treeDesc = null;
        if (treeConflict is not null)
        {
            var victim = treeConflict.Attribute("victim")?.Value;
            var reason = treeConflict.Attribute("reason")?.Value;
            var action = treeConflict.Attribute("action")?.Value;
            treeDesc = $"树冲突: 本地状态 [{reason}] 与远端操作 [{action}] 冲突 ({victim})";
        }

        return new SvnInfo
        {
            Path = entry.Attribute("path")?.Value ?? string.Empty,
            NodeKind = entry.Attribute("kind")?.Value ?? "dir",
            Revision = TryParseLong(entry.Attribute("revision")?.Value) ?? 0,
            Url = entry.Element("url")?.Value ?? string.Empty,
            RelativeUrl = entry.Element("relative-url")?.Value ?? string.Empty,
            RepositoryRoot = repo?.Element("root")?.Value ?? string.Empty,
            RepositoryUuid = repo?.Element("uuid")?.Value ?? string.Empty,
            WorkingCopyRoot = wcInfo?.Element("wcroot-abspath")?.Value,
            Schedule = wcInfo?.Element("schedule")?.Value ?? "normal",
            Depth = wcInfo?.Element("depth")?.Value ?? "infinity",
            LastChangedRev = TryParseLong(commit?.Attribute("revision")?.Value),
            LastChangedAuthor = commit?.Element("author")?.Value,
            LastChangedDate = TryParseDate(commit?.Element("date")?.Value),
            LockOwner = lockEl?.Element("owner")?.Value,
            LockComment = lockEl?.Element("comment")?.Value,
            ConflictPrevBaseFile = conflict?.Element("prev-base-file")?.Value,
            ConflictCurBaseFile = conflict?.Element("cur-base-file")?.Value,
            ConflictWorkingFile = conflict?.Element("prev-wc-file")?.Value ?? conflict?.Element("working-file")?.Value,
            ConflictRejectFile = conflict?.Element("prop-file")?.Value,
            ConflictOperation = conflict?.Attribute("operation")?.Value,
            TreeConflictDetails = treeDesc
        };
    }

    public static IReadOnlyList<SvnLogEntry> ParseLogXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];

        var doc = XDocument.Parse(xml);
        var logs = new List<SvnLogEntry>();

        foreach (var entry in doc.Descendants("logentry"))
        {
            var rev = TryParseLong(entry.Attribute("revision")?.Value) ?? 0;
            var author = entry.Element("author")?.Value ?? "(no author)";
            var date = TryParseDate(entry.Element("date")?.Value) ?? DateTimeOffset.MinValue;
            var msg = entry.Element("msg")?.Value ?? string.Empty;

            var paths = new List<SvnChangedPath>();
            var pathsEl = entry.Element("paths");
            if (pathsEl is not null)
            {
                foreach (var p in pathsEl.Elements("path"))
                {
                    paths.Add(new SvnChangedPath(
                        Action: p.Attribute("action")?.Value ?? "M",
                        Path: p.Value,
                        Kind: p.Attribute("kind")?.Value ?? "file",
                        CopyFromPath: p.Attribute("copyfrom-path")?.Value,
                        CopyFromRevision: TryParseLong(p.Attribute("copyfrom-rev")?.Value)));
                }
            }

            logs.Add(new SvnLogEntry(rev, author, date, msg, paths));
        }

        return logs;
    }

    public static IReadOnlyList<SvnRepoEntry> ParseListXml(string xml, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];

        var doc = XDocument.Parse(xml);
        var entries = new List<SvnRepoEntry>();
        var normalizedBase = baseUrl.TrimEnd('/');

        foreach (var listEl in doc.Descendants("list"))
        {
            var listPath = listEl.Attribute("path")?.Value?.TrimEnd('/') ?? normalizedBase;
            foreach (var entry in listEl.Elements("entry"))
            {
                var name = entry.Element("name")?.Value;
                if (string.IsNullOrEmpty(name)) continue;

                var kind = entry.Attribute("kind")?.Value ?? "file";
                var size = TryParseLong(entry.Element("size")?.Value) ?? 0;
                var commit = entry.Element("commit");
                var lockEl = entry.Element("lock");

                // Build properly escaped URL segment
                var encodedSegments = string.Join("/",
                    name.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

                entries.Add(new SvnRepoEntry
                {
                    Name = name,
                    FullUrl = $"{listPath}/{encodedSegments}",
                    IsDirectory = string.Equals(kind, "dir", StringComparison.OrdinalIgnoreCase),
                    Size = size,
                    Revision = TryParseLong(commit?.Attribute("revision")?.Value) ?? 0,
                    Author = commit?.Element("author")?.Value ?? string.Empty,
                    Date = TryParseDate(commit?.Element("date")?.Value),
                    LockOwner = lockEl?.Element("owner")?.Value,
                    LockComment = lockEl?.Element("comment")?.Value
                });
            }
        }

        return entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static Dictionary<string, string> ParsePropListXml(string xml)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(xml)) return dict;

        var doc = XDocument.Parse(xml);
        foreach (var prop in doc.Descendants().Where(e => e.Name.LocalName is "property" or "inherited_property"))
        {
            var name = prop.Attribute("name")?.Value;
            if (!string.IsNullOrEmpty(name))
                dict[name] = prop.Value;
        }
        return dict;
    }

    public static IReadOnlyList<BlameLineEntry> ParseBlameXml(
        string blameXml,
        string fileContent,
        IReadOnlyDictionary<long, string>? commitMsgLookup = null)
    {
        if (string.IsNullOrWhiteSpace(blameXml)) return [];

        var codeLines = fileContent.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var doc = XDocument.Parse(blameXml);
        var results = new List<BlameLineEntry>();

        foreach (var entry in doc.Descendants("entry"))
        {
            int lineNo = (int)(TryParseLong(entry.Attribute("line-number")?.Value) ?? (results.Count + 1));
            var commit = entry.Element("commit");
            long? rev = TryParseLong(commit?.Attribute("revision")?.Value);
            var author = commit?.Element("author")?.Value ?? "-";
            var date = TryParseDate(commit?.Element("date")?.Value);
            var code = lineNo >= 1 && lineNo <= codeLines.Length ? codeLines[lineNo - 1] : string.Empty;
            var msg = rev.HasValue && commitMsgLookup is not null && commitMsgLookup.TryGetValue(rev.Value, out var m)
                ? m
                : string.Empty;

            results.Add(new BlameLineEntry(lineNo, rev, author, date, msg, code));
        }

        return results;
    }

    public static IReadOnlyList<SvnDiffSummaryItem> ParseDiffSummarizeXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];

        var doc = XDocument.Parse(xml);
        var items = new List<SvnDiffSummaryItem>();
        foreach (var p in doc.Descendants("path"))
        {
            var itemAttr = p.Attribute("item")?.Value ?? "none";
            var propsAttr = p.Attribute("props")?.Value ?? "none";
            var kindAttr = p.Attribute("kind")?.Value ?? "file";
            var val = p.Value.Trim();
            if (string.IsNullOrEmpty(val)) continue;
            if (itemAttr == "none" && propsAttr == "none") continue;

            items.Add(new SvnDiffSummaryItem(
                PathOrUrl: val,
                ItemStatus: itemAttr,
                PropsModified: propsAttr != "none",
                Kind: kindAttr));
        }

        return items;
    }

    private static SvnItemStatus MapStatus(string? value) => value?.ToLowerInvariant() switch
    {
        "normal" => SvnItemStatus.Normal,
        "modified" => SvnItemStatus.Modified,
        "added" => SvnItemStatus.Added,
        "deleted" => SvnItemStatus.Deleted,
        "replaced" => SvnItemStatus.Replaced,
        "missing" => SvnItemStatus.Missing,
        "unversioned" => SvnItemStatus.Unversioned,
        "ignored" => SvnItemStatus.Ignored,
        "conflicted" => SvnItemStatus.Conflicted,
        "obstructed" => SvnItemStatus.Obstructed,
        "external" => SvnItemStatus.External,
        "incomplete" => SvnItemStatus.Incomplete,
        _ => SvnItemStatus.None
    };

    private static long? TryParseLong(string? text)
        => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : null;

    private static DateTimeOffset? TryParseDate(string? text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;
}
