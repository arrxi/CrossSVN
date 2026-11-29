using System.Globalization;
using System.Text.RegularExpressions;
using CrossSvn.Core.Models;
using Microsoft.Data.Sqlite;

namespace CrossSvn.Core.Cache;

public sealed record LogCacheSummary(int CachedRevisionCount, long? MinRevision, long? MaxRevision)
{
    public string DisplayBanner => CachedRevisionCount == 0
        ? "本地尚未缓存历史日志（点击右侧按钮从仓库拉取）"
        : $"本地已缓存 {CachedRevisionCount} 条记录（区间: r{MinRevision} ~ r{MaxRevision}，离线秒搜）";
}

/// <summary>
/// SQLite-backed local cache for SVN history logs (FR-05-01) and incremental working copy status tree (FR-01-02/03).
/// </summary>
public sealed class SqliteCacheService : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;

    public SqliteCacheService(string? cacheDirectory = null)
    {
        var dir = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".crosssvn",
            "cache");
        Directory.CreateDirectory(dir);
        _dbPath = Path.Combine(dir, "crosssvn_cache.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS log_entries (
                repo_key TEXT NOT NULL,
                revision INTEGER NOT NULL,
                author TEXT NOT NULL,
                commit_date TEXT NOT NULL,
                message TEXT NOT NULL,
                PRIMARY KEY (repo_key, revision)
            );

            CREATE TABLE IF NOT EXISTS log_changed_paths (
                repo_key TEXT NOT NULL,
                revision INTEGER NOT NULL,
                action TEXT NOT NULL,
                path TEXT NOT NULL,
                kind TEXT NOT NULL,
                copyfrom_path TEXT,
                copyfrom_rev INTEGER
            );

            CREATE INDEX IF NOT EXISTS idx_log_paths_lookup
                ON log_changed_paths (repo_key, revision);

            CREATE TABLE IF NOT EXISTS wc_badge_cache (
                full_path TEXT PRIMARY KEY,
                wc_root TEXT NOT NULL,
                parent_dir TEXT NOT NULL,
                badge INTEGER NOT NULL,
                updated_unix INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_wc_badge_root
                ON wc_badge_cache (wc_root);
            """;
        cmd.ExecuteNonQuery();
    }

    // --- Log Cache Operations (FR-05-01) ---

    public void UpsertLogs(string repoKey, IReadOnlyList<SvnLogEntry> entries)
    {
        if (entries.Count == 0) return;

        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using var delPathsCmd = conn.CreateCommand();
        delPathsCmd.Transaction = tx;
        delPathsCmd.CommandText = "DELETE FROM log_changed_paths WHERE repo_key = $rk AND revision = $rev;";
        var pDelRk = delPathsCmd.Parameters.Add("$rk", SqliteType.Text);
        var pDelRev = delPathsCmd.Parameters.Add("$rev", SqliteType.Integer);

        using var insEntryCmd = conn.CreateCommand();
        insEntryCmd.Transaction = tx;
        insEntryCmd.CommandText = """
            INSERT INTO log_entries (repo_key, revision, author, commit_date, message)
            VALUES ($rk, $rev, $author, $dt, $msg)
            ON CONFLICT(repo_key, revision) DO UPDATE SET
                author = excluded.author,
                commit_date = excluded.commit_date,
                message = excluded.message;
            """;
        var pRk = insEntryCmd.Parameters.Add("$rk", SqliteType.Text);
        var pRev = insEntryCmd.Parameters.Add("$rev", SqliteType.Integer);
        var pAuthor = insEntryCmd.Parameters.Add("$author", SqliteType.Text);
        var pDt = insEntryCmd.Parameters.Add("$dt", SqliteType.Text);
        var pMsg = insEntryCmd.Parameters.Add("$msg", SqliteType.Text);

        using var insPathCmd = conn.CreateCommand();
        insPathCmd.Transaction = tx;
        insPathCmd.CommandText = """
            INSERT INTO log_changed_paths (repo_key, revision, action, path, kind, copyfrom_path, copyfrom_rev)
            VALUES ($rk, $rev, $act, $path, $kind, $cfPath, $cfRev);
            """;
        var ppRk = insPathCmd.Parameters.Add("$rk", SqliteType.Text);
        var ppRev = insPathCmd.Parameters.Add("$rev", SqliteType.Integer);
        var ppAct = insPathCmd.Parameters.Add("$act", SqliteType.Text);
        var ppPath = insPathCmd.Parameters.Add("$path", SqliteType.Text);
        var ppKind = insPathCmd.Parameters.Add("$kind", SqliteType.Text);
        var ppCfPath = insPathCmd.Parameters.Add("$cfPath", SqliteType.Text);
        var ppCfRev = insPathCmd.Parameters.Add("$cfRev", SqliteType.Integer);

        foreach (var e in entries)
        {
            pRk.Value = repoKey;
            pRev.Value = e.Revision;
            pAuthor.Value = e.Author;
            pDt.Value = e.Date.ToString("O", CultureInfo.InvariantCulture);
            pMsg.Value = e.Message;
            insEntryCmd.ExecuteNonQuery();

            pDelRk.Value = repoKey;
            pDelRev.Value = e.Revision;
            delPathsCmd.ExecuteNonQuery();

            foreach (var cp in e.ChangedPaths)
            {
                ppRk.Value = repoKey;
                ppRev.Value = e.Revision;
                ppAct.Value = cp.Action;
                ppPath.Value = cp.Path;
                ppKind.Value = cp.Kind;
                ppCfPath.Value = (object?)cp.CopyFromPath ?? DBNull.Value;
                ppCfRev.Value = (object?)cp.CopyFromRevision ?? DBNull.Value;
                insPathCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    public LogCacheSummary GetLogCacheSummary(string repoKey)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), MIN(revision), MAX(revision) FROM log_entries WHERE repo_key = $rk;";
        cmd.Parameters.AddWithValue("$rk", repoKey);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return new LogCacheSummary(0, null, null);

        int count = reader.GetInt32(0);
        long? minRev = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        long? maxRev = reader.IsDBNull(2) ? null : reader.GetInt64(2);
        return new LogCacheSummary(count, minRev, maxRev);
    }

    public IReadOnlyList<SvnLogEntry> QueryCachedLogs(
        string repoKey,
        string? searchQuery = null,
        string? authorFilter = null,
        bool useRegex = false,
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        int limit = 2000)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT revision, author, commit_date, message
            FROM log_entries
            WHERE repo_key = $rk
            ORDER BY revision DESC
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$rk", repoKey);
        cmd.Parameters.AddWithValue("$lim", limit);

        var rawEntries = new List<(long Rev, string Author, DateTimeOffset Date, string Msg)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var rev = reader.GetInt64(0);
                var author = reader.GetString(1);
                DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt);
                var msg = reader.GetString(3);
                rawEntries.Add((rev, author, dt, msg));
            }
        }

        if (rawEntries.Count == 0) return [];

        // Load changed paths for these revisions
        var pathMap = new Dictionary<long, List<SvnChangedPath>>();
        using (var pathCmd = conn.CreateCommand())
        {
            pathCmd.CommandText = """
                SELECT revision, action, path, kind, copyfrom_path, copyfrom_rev
                FROM log_changed_paths
                WHERE repo_key = $rk;
                """;
            pathCmd.Parameters.AddWithValue("$rk", repoKey);
            using var pr = pathCmd.ExecuteReader();
            while (pr.Read())
            {
                var rev = pr.GetInt64(0);
                if (!pathMap.TryGetValue(rev, out var list))
                {
                    list = [];
                    pathMap[rev] = list;
                }
                list.Add(new SvnChangedPath(
                    pr.GetString(1),
                    pr.GetString(2),
                    pr.GetString(3),
                    pr.IsDBNull(4) ? null : pr.GetString(4),
                    pr.IsDBNull(5) ? null : pr.GetInt64(5)));
            }
        }

        Regex? compiledRegex = null;
        if (useRegex && !string.IsNullOrWhiteSpace(searchQuery))
        {
            try { compiledRegex = new Regex(searchQuery, RegexOptions.IgnoreCase | RegexOptions.Compiled); }
            catch { compiledRegex = null; }
        }

        var filtered = new List<SvnLogEntry>();
        foreach (var item in rawEntries)
        {
            var paths = pathMap.GetValueOrDefault(item.Rev) ?? [];

            if (!string.IsNullOrWhiteSpace(authorFilter) &&
                !item.Author.Contains(authorFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (startDate.HasValue && item.Date < startDate.Value)
                continue;

            if (endDate.HasValue && item.Date > endDate.Value)
                continue;

            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                bool matches;
                if (compiledRegex is not null)
                {
                    matches = compiledRegex.IsMatch(item.Msg) ||
                              compiledRegex.IsMatch(item.Author) ||
                              paths.Any(p => compiledRegex.IsMatch(p.Path));
                }
                else
                {
                    matches = item.Msg.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                              item.Rev.ToString().Contains(searchQuery, StringComparison.Ordinal) ||
                              paths.Any(p => p.Path.Contains(searchQuery, StringComparison.OrdinalIgnoreCase));
                }
                if (!matches) continue;
            }

            filtered.Add(new SvnLogEntry(item.Rev, item.Author, item.Date, item.Msg, paths));
        }

        return filtered;
    }

    // --- Working Copy Status Badge Tree Cache (FR-01-02) ---

    /// <summary>
    /// Fast read-only scan of Subversion WC-NG <c>.svn/wc.db</c> <c>NODES</c> &amp; <c>LOCK</c> tables (~2-5ms)
    /// so every tracked clean file and subdirectory receives <see cref="SvnBadgeState.Normal"/> (or <see cref="SvnBadgeState.NeedsLock"/> /
    /// <see cref="SvnBadgeState.Added"/> / <see cref="SvnBadgeState.DeletedOrMissing"/>) without needing an expensive <c>svn status -v</c> dump.
    /// </summary>
    public static Dictionary<string, SvnBadgeState> ScanWcDbTrackedNodesFast(string wcRootPath)
    {
        var normalizedRoot = NormalizeCachePath(wcRootPath);
        var badgeMap = new Dictionary<string, SvnBadgeState>(StringComparer.OrdinalIgnoreCase)
        {
            [normalizedRoot] = SvnBadgeState.Normal
        };

        var wcDbPath = Path.Combine(normalizedRoot, ".svn", "wc.db");
        if (!File.Exists(wcDbPath))
            return badgeMap;

        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = wcDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            var rawNodes = new List<(string Rel, int OpDepth, string Presence, string Kind, bool HasNeedsLock)>(1024);
            using (var conn = new SqliteConnection(cs))
            {
                conn.Open();

                using var busyCmd = conn.CreateCommand();
                busyCmd.CommandText = "PRAGMA busy_timeout = 80;";
                busyCmd.ExecuteNonQuery();

                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT n.local_relpath, n.op_depth, n.presence, n.kind, n.properties
                    FROM NODES n
                    LEFT JOIN NODES n2
                      ON n2.wc_id = n.wc_id
                     AND n2.local_relpath = n.local_relpath
                     AND n2.op_depth > n.op_depth
                    WHERE n2.op_depth IS NULL;
                    """;

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var rel = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    int opDepth = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    var presence = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    var kind = reader.IsDBNull(3) ? "file" : reader.GetString(3);
                    bool hasNeedsLock = false;
                    if (opDepth == 0 && kind == "file" && !reader.IsDBNull(4))
                    {
                        var propsBytes = (byte[])reader.GetValue(4);
                        hasNeedsLock = ContainsAsciiToken(propsBytes, "svn:needs-lock"u8);
                    }
                    rawNodes.Add((rel, opDepth, presence, kind, hasNeedsLock));
                }
            } // Release .svn/wc.db read handle immediately (< 5ms) so svn CLI & TortoiseSVN never contend on locks!

            foreach (var (rel, opDepth, presence, kind, hasNeedsLock) in rawNodes)
            {
                var fullPath = string.IsNullOrEmpty(rel)
                    ? normalizedRoot
                    : NormalizeCachePath(Path.Combine(normalizedRoot, rel.Replace('/', Path.DirectorySeparatorChar)));

                SvnBadgeState state;
                if (presence is "normal" or "incomplete")
                {
                    if (opDepth > 0)
                    {
                        state = SvnBadgeState.Added;
                    }
                    else if (hasNeedsLock)
                    {
                        try
                        {
                            var attrs = File.GetAttributes(fullPath);
                            state = (attrs & FileAttributes.ReadOnly) != 0
                                ? SvnBadgeState.NeedsLock
                                : SvnBadgeState.Normal;
                        }
                        catch
                        {
                            state = SvnBadgeState.DeletedOrMissing;
                        }
                    }
                    else
                    {
                        // Avoid 30,000+ per-row File.Exists syscalls on initial seed; `svn status` overlays Missing/Modified asynchronously.
                        state = SvnBadgeState.Normal;
                    }
                }
                else if (presence == "base-deleted" && opDepth > 0)
                {
                    state = SvnBadgeState.DeletedOrMissing;
                }
                else
                {
                    // 'not-present' / 'excluded' / 'server-excluded' at op_depth 0 -> no longer in WC
                    continue;
                }

                MergeHigherBadge(badgeMap, fullPath, state);
                if (!string.Equals(fullPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    PropagateUpwardToRoot(
                        badgeMap,
                        fullPath,
                        normalizedRoot,
                        state > SvnBadgeState.Normal ? state : SvnBadgeState.Normal);
                }
            }
        }
        catch
        {
            // Keep at least wcRoot = Normal if wc.db is transiently locked during a heavy SVN operation.
        }

        return badgeMap;
    }

    public Dictionary<string, SvnBadgeState> UpdateWorkingCopyBadges(string wcRootPath, IReadOnlyList<SvnStatusEntry> entries)
    {
        var normalizedRoot = NormalizeCachePath(wcRootPath);
        var badgeMap = ScanWcDbTrackedNodesFast(normalizedRoot);

        foreach (var entry in entries)
        {
            var badge = entry.ToBadgeState();
            if (badge == SvnBadgeState.None) continue;

            var normPath = NormalizeCachePath(entry.FullPath);
            // Explicit entry status overrides baseline Normal/NeedsLock from wc.db
            badgeMap[normPath] = badgeMap.TryGetValue(normPath, out var existing) && existing > badge
                ? existing
                : badge;

            // Propagate highest-priority abnormal status up every ancestor folder to wcRoot (FR-01-02)
            if (badge > SvnBadgeState.Normal)
                PropagateUpwardToRoot(badgeMap, normPath, normalizedRoot, badge);
        }

        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM wc_badge_cache WHERE wc_root = $root;";
            del.Parameters.AddWithValue("$root", normalizedRoot);
            del.ExecuteNonQuery();
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO wc_badge_cache (full_path, wc_root, parent_dir, badge, updated_unix)
                VALUES ($p, $root, $parent, $badge, $ts);
                """;
            var pPath = ins.Parameters.Add("$p", SqliteType.Text);
            var pRoot = ins.Parameters.Add("$root", SqliteType.Text);
            var pParent = ins.Parameters.Add("$parent", SqliteType.Text);
            var pBadge = ins.Parameters.Add("$badge", SqliteType.Integer);
            var pTs = ins.Parameters.Add("$ts", SqliteType.Integer);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            foreach (var (path, state) in badgeMap)
            {
                pPath.Value = path;
                pRoot.Value = normalizedRoot;
                pParent.Value = Path.GetDirectoryName(path) ?? string.Empty;
                pBadge.Value = (int)state;
                pTs.Value = now;
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return badgeMap;
    }

    public Dictionary<string, SvnBadgeState> GetCachedBadges(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, SvnBadgeState>(StringComparer.OrdinalIgnoreCase);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT badge FROM wc_badge_cache WHERE full_path = $p;";
        var param = cmd.Parameters.Add("$p", SqliteType.Text);

        foreach (var raw in paths)
        {
            var norm = NormalizeCachePath(raw);
            param.Value = norm;
            var scalar = cmd.ExecuteScalar();
            if (scalar is long b)
                result[raw] = (SvnBadgeState)(int)b;
        }
        return result;
    }

    public void PruneInvalidWorkingCopyRoots()
    {
        try
        {
            using var conn = OpenConnection();
            var roots = new List<string>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT DISTINCT wc_root FROM wc_badge_cache;";
                using var reader = sel.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                        roots.Add(reader.GetString(0));
                }
            }

            var invalid = roots.Where(r => !File.Exists(Path.Combine(r, ".svn", "wc.db"))).ToList();
            if (invalid.Count == 0) return;

            using var tx = conn.BeginTransaction();
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM wc_badge_cache WHERE wc_root = $r;";
            var p = del.Parameters.Add("$r", SqliteType.Text);
            foreach (var r in invalid)
            {
                p.Value = r;
                del.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch
        {
        }
    }

    public void ClearAllCaches(string? repoOrWcFilter = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrEmpty(repoOrWcFilter))
        {
            cmd.CommandText = """
                DELETE FROM log_changed_paths;
                DELETE FROM log_entries;
                DELETE FROM wc_badge_cache;
                """;
        }
        else
        {
            cmd.CommandText = """
                DELETE FROM log_changed_paths WHERE repo_key = $k;
                DELETE FROM log_entries WHERE repo_key = $k;
                DELETE FROM wc_badge_cache WHERE wc_root = $k;
                """;
            cmd.Parameters.AddWithValue("$k", repoOrWcFilter);
        }
        cmd.ExecuteNonQuery();
    }

    private static void PropagateUpwardToRoot(
        Dictionary<string, SvnBadgeState> map,
        string itemPath,
        string normalizedRoot,
        SvnBadgeState badge)
    {
        var current = Path.GetDirectoryName(itemPath);
        while (!string.IsNullOrEmpty(current) &&
               current.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            MergeHigherBadge(map, NormalizeCachePath(current), badge);
            if (string.Equals(current, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                break;
            current = Path.GetDirectoryName(current);
        }
    }

    private static bool ContainsAsciiToken(byte[] haystack, ReadOnlySpan<byte> needle)
    {
        return haystack.AsSpan().IndexOf(needle) >= 0;
    }

    private static void MergeHigherBadge(Dictionary<string, SvnBadgeState> map, string path, SvnBadgeState candidate)
    {
        if (!map.TryGetValue(path, out var current) || candidate > current)
            map[path] = candidate;
    }

    private static string NormalizeCachePath(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}
