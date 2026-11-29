using System.Globalization;
using System.Security;
using System.Text;
using CrossSvn.Core.Models;

namespace CrossSvn.Core.Engine;

public sealed record RevisionGraphNode(
    long Revision,
    string BranchName,
    int LaneIndex,
    int RowIndex,
    string Author,
    DateTimeOffset Date,
    string SummaryMessage,
    bool IsBranchOrTagCreation);

public sealed record RevisionGraphEdge(
    long FromRevision,
    long ToRevision,
    int FromLane,
    int FromRow,
    int ToLane,
    int ToRow,
    bool IsCrossBranchCopy);

public sealed record RevisionGraphModel(
    IReadOnlyList<string> Lanes,
    IReadOnlyList<RevisionGraphNode> Nodes,
    IReadOnlyList<RevisionGraphEdge> Edges);

public sealed record AuthorStatEntry(
    string Author,
    int CommitCount,
    double Percentage,
    int ChangedFilesCount,
    DateTimeOffset FirstCommit,
    DateTimeOffset LastCommit);

public sealed record TimeBucketStat(
    string BucketLabel,
    int CommitCount);

public sealed record RepositoryStatisticsReport(
    int TotalCommits,
    int TotalAuthors,
    long MinRevision,
    long MaxRevision,
    IReadOnlyList<AuthorStatEntry> ByAuthor,
    IReadOnlyList<TimeBucketStat> ByWeek,
    IReadOnlyList<TimeBucketStat> ByMonth);

/// <summary>
/// Revision Graph Topology Builder, SVG Vector Exporter & Commit Statistics Analyzer (FR-05-05 P2).
/// </summary>
public static class RevisionGraphEngine
{
    public static RevisionGraphModel BuildGraph(IReadOnlyList<SvnLogEntry> rawLogs)
    {
        if (rawLogs.Count == 0)
            return new RevisionGraphModel([], [], []);

        var chronological = rawLogs.OrderBy(l => l.Revision).ToList();
        var laneNames = new List<string>();
        var laneLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int GetOrCreateLane(string branch)
        {
            if (laneLookup.TryGetValue(branch, out int idx))
                return idx;
            idx = laneNames.Count;
            laneNames.Add(branch);
            laneLookup[branch] = idx;
            return idx;
        }

        var nodes = new List<RevisionGraphNode>(chronological.Count);
        var edges = new List<RevisionGraphEdge>();
        var lastNodeInLane = new Dictionary<int, RevisionGraphNode>();
        var nodeByRev = new Dictionary<long, RevisionGraphNode>();

        // Render newest at top (row 0 = newest) for intuitive log-aligned reading
        int total = chronological.Count;
        for (int i = 0; i < total; i++)
        {
            var log = chronological[i];
            int rowIndex = total - 1 - i;

            var (branch, copyFromBranch, copyFromRev, isCopyCreation) = InferBranchAndCopyOrigin(log);
            int lane = GetOrCreateLane(branch);

            var singleMsg = log.Message.Replace("\r", "").Replace("\n", " ").Trim();
            if (singleMsg.Length > 52)
                singleMsg = singleMsg[..49] + "...";

            var node = new RevisionGraphNode(
                Revision: log.Revision,
                BranchName: branch,
                LaneIndex: lane,
                RowIndex: rowIndex,
                Author: log.Author,
                Date: log.Date,
                SummaryMessage: singleMsg,
                IsBranchOrTagCreation: isCopyCreation);

            nodes.Add(node);
            nodeByRev[log.Revision] = node;

            // Connect from previous commit on same branch lane
            if (lastNodeInLane.TryGetValue(lane, out var prevSameLane))
            {
                edges.Add(new RevisionGraphEdge(
                    prevSameLane.Revision,
                    node.Revision,
                    prevSameLane.LaneIndex,
                    prevSameLane.RowIndex,
                    node.LaneIndex,
                    node.RowIndex,
                    IsCrossBranchCopy: false));
            }
            lastNodeInLane[lane] = node;

            // Connect cross-branch copy origin (`CopyFromPath` @ `CopyFromRevision`)
            if (copyFromRev.HasValue)
            {
                if (nodeByRev.TryGetValue(copyFromRev.Value, out var exactSrc))
                {
                    if (exactSrc.LaneIndex != node.LaneIndex)
                    {
                        edges.Add(new RevisionGraphEdge(
                            exactSrc.Revision,
                            node.Revision,
                            exactSrc.LaneIndex,
                            exactSrc.RowIndex,
                            node.LaneIndex,
                            node.RowIndex,
                            IsCrossBranchCopy: true));
                    }
                }
                else if (!string.IsNullOrEmpty(copyFromBranch) && laneLookup.TryGetValue(copyFromBranch, out int srcLane) && srcLane != lane)
                {
                    // Find closest earlier node in source lane
                    var nearest = nodes
                        .Where(n => n.LaneIndex == srcLane && n.Revision <= copyFromRev.Value)
                        .OrderByDescending(n => n.Revision)
                        .FirstOrDefault();
                    if (nearest is not null)
                    {
                        edges.Add(new RevisionGraphEdge(
                            nearest.Revision,
                            node.Revision,
                            nearest.LaneIndex,
                            nearest.RowIndex,
                            node.LaneIndex,
                            node.RowIndex,
                            IsCrossBranchCopy: true));
                    }
                }
            }
        }

        // Order nodes newest-first (RowIndex ascending)
        var orderedNodes = nodes.OrderBy(n => n.RowIndex).ToList();
        return new RevisionGraphModel(laneNames, orderedNodes, edges);
    }

    public static string ExportToSvg(RevisionGraphModel graph)
    {
        const int laneWidth = 220;
        const int rowHeight = 52;
        const int headerHeight = 48;
        const int padX = 40;

        int width = Math.Max(680, padX * 2 + Math.Max(1, graph.Lanes.Count) * laneWidth + 240);
        int height = Math.Max(260, headerHeight + graph.Nodes.Count * rowHeight + 40);

        string[] palette = ["#2563EB", "#16A34A", "#9333EA", "#EA580C", "#0891B2", "#DB2777", "#CA8A04"];
        float LaneX(int lane) => padX + lane * laneWidth + 70;
        float RowY(int row) => headerHeight + row * rowHeight + 26;

        var sb = new StringBuilder();
        sb.AppendLine($"""<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}">""");
        sb.AppendLine("""  <rect width="100%" height="100%" fill="#F8FAFC"/>""");

        // Swimlane headers & guide lines
        for (int i = 0; i < graph.Lanes.Count; i++)
        {
            float x = LaneX(i);
            var color = palette[i % palette.Length];
            sb.AppendLine($"""  <line x1="{x}" y1="{headerHeight - 8}" x2="{x}" y2="{height - 20}" stroke="#E2E8F0" stroke-width="1.5" stroke-dasharray="4 4"/>""");
            sb.AppendLine($"""  <rect x="{x - 62}" y="10" width="124" height="26" rx="13" fill="{color}"/>""");
            sb.AppendLine($"""  <text x="{x}" y="27" fill="#FFFFFF" font-family="Segoe UI, sans-serif" font-size="12" font-weight="bold" text-anchor="middle">{SecurityElement.Escape(graph.Lanes[i])}</text>""");
        }

        // Edges
        foreach (var e in graph.Edges)
        {
            float x1 = LaneX(e.FromLane), y1 = RowY(e.FromRow);
            float x2 = LaneX(e.ToLane), y2 = RowY(e.ToRow);
            var stroke = e.IsCrossBranchCopy ? "#9333EA" : palette[e.ToLane % palette.Length];
            var dash = e.IsCrossBranchCopy ? """ stroke-dasharray="6 3" """ : "";
            float midY = (y1 + y2) * 0.5f;
            sb.AppendLine($"""  <path d="M {x1.ToString(CultureInfo.InvariantCulture)} {y1.ToString(CultureInfo.InvariantCulture)} C {x1.ToString(CultureInfo.InvariantCulture)} {midY.ToString(CultureInfo.InvariantCulture)}, {x2.ToString(CultureInfo.InvariantCulture)} {midY.ToString(CultureInfo.InvariantCulture)}, {x2.ToString(CultureInfo.InvariantCulture)} {y2.ToString(CultureInfo.InvariantCulture)}" fill="none" stroke="{stroke}" stroke-width="2.4"{dash}/>""");
        }

        // Nodes
        foreach (var n in graph.Nodes)
        {
            float x = LaneX(n.LaneIndex);
            float y = RowY(n.RowIndex);
            var color = palette[n.LaneIndex % palette.Length];
            int r = n.IsBranchOrTagCreation ? 9 : 7;
            sb.AppendLine($"""  <circle cx="{x}" cy="{y}" r="{r}" fill="{color}" stroke="#FFFFFF" stroke-width="2"/>""");
            sb.AppendLine($"""  <text x="{x + 15}" y="{y - 3}" fill="#0F172A" font-family="Segoe UI, sans-serif" font-size="12" font-weight="bold">r{n.Revision} ({SecurityElement.Escape(n.Author)})</text>""");
            sb.AppendLine($"""  <text x="{x + 15}" y="{y + 13}" fill="#475569" font-family="Segoe UI, sans-serif" font-size="11">{SecurityElement.Escape(n.SummaryMessage)}</text>""");
        }

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    public static RepositoryStatisticsReport ComputeStatistics(IReadOnlyList<SvnLogEntry> logs)
    {
        if (logs.Count == 0)
            return new RepositoryStatisticsReport(0, 0, 0, 0, [], [], []);

        int total = logs.Count;
        long minRev = logs.Min(l => l.Revision);
        long maxRev = logs.Max(l => l.Revision);

        var byAuthor = logs
            .GroupBy(l => string.IsNullOrWhiteSpace(l.Author) ? "(unknown)" : l.Author, StringComparer.OrdinalIgnoreCase)
            .Select(g => new AuthorStatEntry(
                Author: g.Key,
                CommitCount: g.Count(),
                Percentage: Math.Round(g.Count() * 100.0 / total, 1),
                ChangedFilesCount: g.Sum(x => x.ChangedPaths.Count),
                FirstCommit: g.Min(x => x.Date),
                LastCommit: g.Max(x => x.Date)))
            .OrderByDescending(a => a.CommitCount)
            .ToList();

        var byWeek = logs
            .Where(l => l.Date > DateTimeOffset.MinValue)
            .GroupBy(l =>
            {
                var local = l.Date.LocalDateTime;
                int yr = ISOWeek.GetYear(local);
                int wk = ISOWeek.GetWeekOfYear(local);
                return $"{yr}-W{wk:D2}";
            })
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new TimeBucketStat(g.Key, g.Count()))
            .ToList();

        var byMonth = logs
            .Where(l => l.Date > DateTimeOffset.MinValue)
            .GroupBy(l => l.Date.LocalDateTime.ToString("yyyy-MM"))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new TimeBucketStat(g.Key, g.Count()))
            .ToList();

        return new RepositoryStatisticsReport(
            TotalCommits: total,
            TotalAuthors: byAuthor.Count,
            MinRevision: minRev,
            MaxRevision: maxRev,
            ByAuthor: byAuthor,
            ByWeek: byWeek,
            ByMonth: byMonth);
    }

    public static string ExtractBranchLabel(string repoRelPath)
    {
        if (string.IsNullOrWhiteSpace(repoRelPath))
            return "root";

        var segs = repoRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segs.Length; i++)
        {
            if (string.Equals(segs[i], "trunk", StringComparison.OrdinalIgnoreCase))
                return "trunk";
            if (string.Equals(segs[i], "branches", StringComparison.OrdinalIgnoreCase) && i + 1 < segs.Length)
                return $"branches/{segs[i + 1]}";
            if (string.Equals(segs[i], "tags", StringComparison.OrdinalIgnoreCase) && i + 1 < segs.Length)
                return $"tags/{segs[i + 1]}";
        }

        return segs.Length > 0 ? segs[0] : "root";
    }

    private static (string Branch, string? CopyFromBranch, long? CopyFromRev, bool IsCreation) InferBranchAndCopyOrigin(SvnLogEntry log)
    {
        if (log.ChangedPaths.Count == 0)
            return ("trunk", null, null, false);

        var copyEntry = log.ChangedPaths.FirstOrDefault(p => !string.IsNullOrEmpty(p.CopyFromPath) && p.CopyFromRevision.HasValue);
        if (copyEntry is not null)
        {
            var dstBranch = ExtractBranchLabel(copyEntry.Path);
            var srcBranch = ExtractBranchLabel(copyEntry.CopyFromPath!);
            bool isCreation = copyEntry.Action == "A" && !string.Equals(dstBranch, srcBranch, StringComparison.OrdinalIgnoreCase);
            return (dstBranch, srcBranch, copyEntry.CopyFromRevision, isCreation);
        }

        var primaryBranch = log.ChangedPaths
            .Select(p => ExtractBranchLabel(p.Path))
            .GroupBy(b => b, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .First().Key;

        return (primaryBranch, null, null, false);
    }
}
