using System.Diagnostics;
using System.Text;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Diff;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;
using Microsoft.Data.Sqlite;

namespace CrossSvn.Core.Engine;

/// <summary>
/// High-level SVN client service implementing all P0 & core P1 operations over official `svn` CLI.
/// </summary>
public sealed class SvnClientService
{
    private readonly SvnExecutor _executor;
    private readonly ClientConfigService _config;

    public SvnExecutor Executor => _executor;
    public ClientConfigService Config => _config;
    public ClientHookService Hooks { get; }
    public ShelfAndPatchService Shelves { get; }

    public SvnClientService(ClientConfigService config, SvnExecutor? executor = null)
    {
        _config = config;
        _executor = executor ?? new SvnExecutor(config);
        Hooks = new ClientHookService(_config, _executor);
        Shelves = new ShelfAndPatchService(this);
    }

    public async Task<string> GetSvnVersionAsync(CancellationToken ct = default)
    {
        var res = await _executor.ExecuteAsync(["--version", "--quiet"], cancellationToken: ct);
        return res.IsSuccess ? res.StandardOutput.Trim() : $"不可用 ({res.StandardError})";
    }

    public async Task<SvnInfo?> GetInfoAsync(string pathOrUrl, string? revision = null, CancellationToken ct = default)
    {
        var args = new List<string> { "info", "--xml" };
        if (!string.IsNullOrWhiteSpace(revision))
        {
            args.Add("-r");
            args.Add(revision);
        }
        args.Add(AppendPegIfNeeded(pathOrUrl));

        var res = await _executor.ExecuteAsync(args, realmOrRepoUrl: pathOrUrl, cancellationToken: ct);
        return res.IsSuccess ? SvnXmlParsers.ParseInfoXml(res.StandardOutput) : null;
    }

    public async Task<IReadOnlyList<SvnStatusEntry>> GetStatusAsync(
        string workingCopyPath,
        bool includeUnversioned = true,
        bool includeIgnored = false,
        bool checkRemoteRepository = false,
        CancellationToken ct = default)
    {
        var fullWc = Path.GetFullPath(workingCopyPath);
        var args = new List<string> { "status", "--xml" };
        if (!includeUnversioned) args.Add("-q");
        if (includeIgnored) args.Add("--no-ignore");
        if (checkRemoteRepository) args.Add("-u");
        args.Add(fullWc);

        var res = await _executor.ExecuteAsync(args, workingDirectory: fullWc, cancellationToken: ct);
        if (!res.IsSuccess)
            throw new InvalidOperationException($"获取 SVN 状态失败: {res.StandardError}");

        var parsed = SvnXmlParsers.ParseStatusXml(res.StandardOutput, fullWc);
        if (!includeUnversioned || !includeIgnored)
        {
            parsed = parsed
                .Where(e => (includeUnversioned || e.ItemStatus != SvnItemStatus.Unversioned) &&
                            (includeIgnored || e.ItemStatus != SvnItemStatus.Ignored))
                .ToList();
        }
        return parsed;
    }

    /// <summary>
    /// Reads TortoiseSVN compatible folder rules (`tsvn:*`, `bugtraq:*`, `webviewer:*`) walking up to WC root (FR-03-01, FR-08-01).
    /// </summary>
    public async Task<TsvnFolderRules> GetFolderRulesAsync(string path, CancellationToken ct = default)
    {
        var targetDir = File.Exists(path) ? Path.GetDirectoryName(path) ?? path : path;
        var res = await _executor.ExecuteAsync(
            ["proplist", "--xml", "-v", "--show-inherited-props", AppendPegIfNeeded(targetDir)],
            workingDirectory: Directory.Exists(targetDir) ? targetDir : null,
            cancellationToken: ct);

        if (!res.IsSuccess) return new TsvnFolderRules();

        var props = SvnXmlParsers.ParsePropListXml(res.StandardOutput);
        int.TryParse(props.GetValueOrDefault("tsvn:logminsize"), out int logMin);
        int.TryParse(props.GetValueOrDefault("tsvn:lockmsgminsize"), out int lockMin);
        bool warnBug = string.Equals(props.GetValueOrDefault("bugtraq:warnifnoissue"), "true", StringComparison.OrdinalIgnoreCase) ||
                       props.GetValueOrDefault("bugtraq:warnifnoissue") == "yes";

        return new TsvnFolderRules
        {
            LogMinSize = logMin,
            LogTemplate = props.GetValueOrDefault("tsvn:logtemplate"),
            LockMsgMinSize = lockMin,
            BugtraqMessage = props.GetValueOrDefault("bugtraq:message"),
            BugtraqUrl = props.GetValueOrDefault("bugtraq:url"),
            BugtraqLogRegex = props.GetValueOrDefault("bugtraq:logregex"),
            BugtraqWarnIfNoIssue = warnBug,
            WebViewerRevisionUrl = props.GetValueOrDefault("webviewer:revision"),
            WebViewerPathRevisionUrl = props.GetValueOrDefault("webviewer:pathrevision")
        };
    }

    /// <summary>
    /// Checkout with Sparse Checkout support and Format 31 default vs SVN 1.15 Pristines-on-demand option (FR-02-01).
    /// </summary>
    public async Task<SvnCommandResult> CheckoutAsync(
        string repoUrl,
        string destinationPath,
        string revision = "HEAD",
        SvnDepth depth = SvnDepth.Infinity,
        bool pristinesOnDemand = false,
        IReadOnlyList<string>? sparseSelectedSubPaths = null,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationPath);
        bool isSparseSelection = sparseSelectedSubPaths is { Count: > 0 };

        var args = new List<string>
        {
            "checkout",
            repoUrl,
            destinationPath,
            "-r", string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision,
            "--depth", isSparseSelection ? "empty" : ToCliDepth(depth)
        };

        if (pristinesOnDemand)
        {
            args.Add("--store-pristine=no");
        }

        var checkoutRes = await _executor.ExecuteAsync(
            args,
            workingDirectory: destinationPath,
            realmOrRepoUrl: repoUrl,
            progress: progress,
            cancellationToken: ct);

        if (!checkoutRes.IsSuccess) return checkoutRes;

        if (isSparseSelection)
        {
            foreach (var relSub in sparseSelectedSubPaths!)
            {
                var normalizedRel = relSub.Trim('/').Replace('/', Path.DirectorySeparatorChar);
                var targetSubPath = Path.Combine(destinationPath, normalizedRel);
                var upArgs = new List<string>
                {
                    "update",
                    "--parents",
                    "--set-depth", "infinity",
                    "-r", string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision,
                    targetSubPath
                };
                var subRes = await _executor.ExecuteAsync(
                    upArgs,
                    workingDirectory: destinationPath,
                    realmOrRepoUrl: repoUrl,
                    progress: progress,
                    cancellationToken: ct);
                if (!subRes.IsSuccess) return subRes;
            }
        }

        _config.AddRecentRepositoryUrl(repoUrl);
        _config.RegisterWorkingCopy(destinationPath, repoUrl);
        return checkoutRes;
    }

    /// <summary>
    /// Atomic Update / Update to Revision across one or multiple working copies (FR-02-02).
    /// </summary>
    public async Task<SvnCommandResult> UpdateAsync(
        IReadOnlyList<string> paths,
        string revision = "HEAD",
        SvnDepth? stickyDepth = null,
        bool ignoreExternals = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        string targetRev = string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision;

        // If updating multiple paths to HEAD, resolve exact HEAD revision first to prevent torn updates (FR-02-02)
        if (paths.Count > 1 && string.Equals(targetRev, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            var info = await GetInfoAsync(paths[0], "HEAD", ct);
            if (info is not null && info.Revision > 0)
                targetRev = info.Revision.ToString();
        }

        var args = new List<string> { "update", "-r", targetRev };
        if (stickyDepth.HasValue)
        {
            args.Add("--set-depth");
            args.Add(ToCliDepth(stickyDepth.Value));
        }
        if (ignoreExternals) args.Add("--ignore-externals");
        args.AddRange(paths);

        var workDir = Directory.Exists(paths[0]) ? paths[0] : Path.GetDirectoryName(paths[0]);
        var hookDir = workDir ?? Environment.CurrentDirectory;

        var preHook = await Hooks.RunHooksAsync(ClientHookStage.PreUpdate, hookDir, paths, null, ct);
        if (!preHook.Allowed)
            return new SvnCommandResult(1, string.Empty, preHook.BlockedErrorMessage ?? "Pre-Update 钩子拒绝执行。", 0);

        var res = await _executor.ExecuteAsync(args, workingDirectory: workDir, progress: progress, cancellationToken: ct);
        if (res.IsSuccess)
            await Hooks.RunHooksAsync(ClientHookStage.PostUpdate, hookDir, paths, null, ct);
        return res;
    }

    /// <summary>
    /// Stages unversioned files (normalizing UTF-8 NFC) and commits selected targets via `--targets` temp file (FR-03-01).
    /// </summary>
    public async Task<SvnCommandResult> CommitAsync(
        IReadOnlyList<SvnStatusEntry> selectedItems,
        string commitMessage,
        string workingDirectory,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        if (selectedItems.Count == 0)
            throw new ArgumentException("未选择任何待提交文件。");

        var preHook = await Hooks.RunHooksAsync(
            ClientHookStage.PreCommit,
            workingDirectory,
            selectedItems.Select(i => i.FullPath).ToList(),
            commitMessage,
            ct);
        if (!preHook.Allowed)
            return new SvnCommandResult(1, string.Empty, preHook.BlockedErrorMessage ?? "Pre-Commit 钩子拦截了提交。", 0);

        // Auto-add selected Unversioned items and delete Missing items marked for commit
        var toAdd = selectedItems.Where(i => i.ItemStatus == SvnItemStatus.Unversioned && !i.IsSystemJunk).Select(i => i.FullPath).ToList();
        if (toAdd.Count > 0)
        {
            var addRes = await AddAsync(toAdd, workingDirectory, ct);
            if (!addRes.IsSuccess) return addRes;
        }

        var toDeleteMissing = selectedItems.Where(i => i.ItemStatus == SvnItemStatus.Missing).Select(i => i.FullPath).ToList();
        if (toDeleteMissing.Count > 0)
        {
            var delRes = await DeleteAsync(toDeleteMissing, keepLocal: false, workingDirectory, ct);
            if (!delRes.IsSuccess) return delRes;
        }

        var msgFile = Path.Combine(Path.GetTempPath(), $"xsvn_msg_{Guid.NewGuid():N}.txt");

        try
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var normalizedPaths = selectedItems
                .Where(i => !i.IsSystemJunk)
                .Select(i => AppendPegIfNeeded(PathNormalizer.NormalizeToNfc(i.FullPath)))
                .ToList();

            await File.WriteAllTextAsync(msgFile, commitMessage, utf8NoBom, ct);

            var args = new List<string>
            {
                "commit",
                "-F", msgFile,
                "--encoding", "UTF-8"
            };
            args.AddRange(normalizedPaths);

            var res = await _executor.ExecuteAsync(args, workingDirectory: workingDirectory, progress: progress, cancellationToken: ct);
            if (res.IsSuccess)
            {
                _config.AddRecentCommitMessage(commitMessage);
                await Hooks.RunHooksAsync(
                    ClientHookStage.PostCommit,
                    workingDirectory,
                    selectedItems.Select(i => i.FullPath).ToList(),
                    commitMessage,
                    ct);
            }
            return res;
        }
        finally
        {
            TryDeleteTempFile(msgFile);
        }
    }

    /// <summary>
    /// Safe Revert (FR-03-02): Backs up modified files/packages to OS Trash BEFORE executing `svn revert`.
    /// For `Added` items, `svn revert` naturally unschedules addition while preserving local files on disk.
    /// </summary>
    public async Task<(SvnCommandResult Result, IReadOnlyList<string> BackedUpLocations)> SafeRevertAsync(
        IReadOnlyList<SvnStatusEntry> itemsToRevert,
        bool backupModifiedToTrash = true,
        string? customTrashDirectory = null,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        var backups = new List<string>();
        if (itemsToRevert.Count == 0)
            return (new SvnCommandResult(0, string.Empty, string.Empty, 0), backups);

        if (backupModifiedToTrash)
        {
            foreach (var item in itemsToRevert)
            {
                if (item.ItemStatus is SvnItemStatus.Modified or SvnItemStatus.Conflicted or SvnItemStatus.Replaced)
                {
                    var loc = TrashService.BackupOrTrash(item.FullPath, keepSourceForSvnRevert: true, overrideTrashDir: customTrashDirectory);
                    if (!string.IsNullOrEmpty(loc))
                        backups.Add(loc);
                }
            }
        }

        var workDir = Path.GetDirectoryName(itemsToRevert[0].FullPath) ?? Environment.CurrentDirectory;
        SvnCommandResult lastRes = new(0, string.Empty, string.Empty, 0);

        // Pass paths via native Unicode ArgumentList in chunks of 150 to avoid `--targets` ANSI codepage issues on Windows
        foreach (var chunk in itemsToRevert.Chunk(150))
        {
            bool anyDir = chunk.Any(i => Directory.Exists(i.FullPath));
            var args = new List<string> { "revert" };
            if (anyDir)
            {
                args.Add("--depth");
                args.Add("infinity");
            }
            args.AddRange(chunk.Select(i => AppendPegIfNeeded(i.FullPath)));
            lastRes = await _executor.ExecuteAsync(args, workingDirectory: workDir, progress: progress, cancellationToken: ct);
            if (!lastRes.IsSuccess) break;
        }

        return (lastRes, backups);
    }

    /// <summary>
    /// Clean up working copy (FR-02-03): break write locks, vacuum pristines, fix timestamps, and safely move unversioned/ignored items to Trash.
    /// </summary>
    public async Task<SvnCommandResult> CleanupAsync(
        string workingCopyPath,
        bool breakLocks = true,
        bool vacuumPristines = false,
        bool includeExternals = false,
        bool deleteUnversioned = false,
        bool deleteIgnored = false,
        bool moveDeletedToTrash = true,
        string? customTrashDir = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "cleanup" };
        if (includeExternals) args.Add("--include-externals");
        args.Add(workingCopyPath);

        // First pass: standard cleanup & break write locks + fix timestamps
        SvnCommandResult res = new(0, string.Empty, string.Empty, 0);
        if (breakLocks)
        {
            res = await _executor.ExecuteAsync(args, workingDirectory: workingCopyPath, cancellationToken: ct);
            if (!res.IsSuccess) return res;
        }

        if (vacuumPristines)
        {
            var vacArgs = new List<string> { "cleanup", "--vacuum-pristines" };
            if (includeExternals) vacArgs.Add("--include-externals");
            vacArgs.Add(workingCopyPath);
            res = await _executor.ExecuteAsync(vacArgs, workingDirectory: workingCopyPath, cancellationToken: ct);
            if (!res.IsSuccess) return res;
        }

        if (deleteUnversioned || deleteIgnored)
        {
            if (moveDeletedToTrash)
            {
                var statusList = await GetStatusAsync(workingCopyPath, includeUnversioned: true, includeIgnored: deleteIgnored, ct: ct);
                foreach (var entry in statusList)
                {
                    if ((deleteUnversioned && entry.ItemStatus == SvnItemStatus.Unversioned) ||
                        (deleteIgnored && entry.ItemStatus == SvnItemStatus.Ignored))
                    {
                        TrashService.BackupOrTrash(entry.FullPath, keepSourceForSvnRevert: false, overrideTrashDir: customTrashDir);
                    }
                }
            }
            else
            {
                var rmArgs = new List<string> { "cleanup" };
                if (deleteUnversioned) rmArgs.Add("--remove-unversioned");
                if (deleteIgnored) rmArgs.Add("--remove-ignored");
                if (includeExternals) rmArgs.Add("--include-externals");
                rmArgs.Add(workingCopyPath);
                res = await _executor.ExecuteAsync(rmArgs, workingDirectory: workingCopyPath, cancellationToken: ct);
            }
        }

        return res;
    }

    public async Task<SvnCommandResult> AddAsync(
        IReadOnlyList<string> paths,
        string? workingDirectory = null,
        CancellationToken ct = default,
        IProgress<SvnProgressEvent>? progress = null)
    {
        var rawAccepted = new List<string>(paths.Count);
        var normalized = new List<string>(paths.Count);
        foreach (var p in paths)
        {
            if (PathNormalizer.IsSystemJunk(p)) continue;
            var nfcPath = PathNormalizer.EnsureDiskNameNormalizedNfc(p);
            rawAccepted.Add(nfcPath);
            normalized.Add(AppendPegIfNeeded(nfcPath));
        }
        if (normalized.Count == 0)
            return new SvnCommandResult(0, string.Empty, string.Empty, 0);

        var args = new List<string> { "add", "--parents", "--force" };
        args.AddRange(normalized);
        var res = await _executor.ExecuteAsync(args, workingDirectory: workingDirectory, progress: progress, cancellationToken: ct);
        if (res.IsSuccess)
        {
            await ApplyInheritedAutoPropsAsync(rawAccepted, workingDirectory, ct);
        }
        return res;
    }

    /// <summary>
    /// Undoes scheduled `svn add` (`撤销添加`) while keeping 100% of local files and directories untouched on disk.
    /// </summary>
    public async Task<SvnCommandResult> UndoAddAsync(
        IReadOnlyList<string> paths,
        string? workingDirectory = null,
        CancellationToken ct = default,
        IProgress<SvnProgressEvent>? progress = null)
    {
        if (paths.Count == 0)
            return new SvnCommandResult(0, string.Empty, string.Empty, 0);

        var workDir = workingDirectory ?? Path.GetDirectoryName(paths[0]) ?? Environment.CurrentDirectory;
        SvnCommandResult lastRes = new(0, string.Empty, string.Empty, 0);
        foreach (var chunk in paths.Select(p => AppendPegIfNeeded(p)).Chunk(150))
        {
            var args = new List<string> { "revert", "--depth", "infinity" };
            args.AddRange(chunk);
            lastRes = await _executor.ExecuteAsync(args, workingDirectory: workDir, progress: progress, cancellationToken: ct);
            if (!lastRes.IsSuccess) break;
        }
        return lastRes;
    }

    /// <summary>
    /// Safely unschedules ONLY `Added` entries among/under <paramref name="targetPaths"/>, never reverting
    /// local edits on `Modified` or `Conflicted` files even when invoked on a parent folder or mixed selection.
    /// </summary>
    public async Task<SvnCommandResult> UndoAddOnlyAddedEntriesAsync(
        IReadOnlyList<string> targetPaths,
        string? workingDirectory = null,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        if (targetPaths.Count == 0)
            return new SvnCommandResult(0, string.Empty, string.Empty, 0);

        var addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in targetPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.GetFullPath(raw);
            var statuses = await GetStatusAsync(full, includeUnversioned: false, ct: ct);
            foreach (var st in statuses)
            {
                if (st.ItemStatus == SvnItemStatus.Added)
                    addedPaths.Add(Path.GetFullPath(st.FullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }

        if (addedPaths.Count == 0)
            return new SvnCommandResult(0, string.Empty, string.Empty, 0);

        // Keep top-most Added ancestors when `--depth infinity` will unschedule an entire newly added directory tree
        var ordered = addedPaths.OrderBy(static p => p.Length).ToList();
        var minimalRoots = new List<string>(ordered.Count);
        foreach (var candidate in ordered)
        {
            bool coveredByAddedDir = minimalRoots.Any(anc =>
                Directory.Exists(anc) &&
                candidate.StartsWith(anc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (!coveredByAddedDir)
                minimalRoots.Add(candidate);
        }

        return await UndoAddAsync(minimalRoots, workingDirectory, ct, progress);
    }

    public async Task<SvnCommandResult> DeleteAsync(
        IReadOnlyList<string> paths,
        bool keepLocal,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "delete", "--force" };
        if (keepLocal) args.Add("--keep-local");
        args.AddRange(paths.Select(p => AppendPegIfNeeded(p)));
        return await _executor.ExecuteAsync(args, workingDirectory: workingDirectory, cancellationToken: ct);
    }

    public async Task<SvnCommandResult> AddIgnorePatternAsync(
        string directoryPath,
        string pattern,
        bool recursive = false,
        bool useGlobalIgnoresProp = false,
        CancellationToken ct = default)
    {
        var propName = useGlobalIgnoresProp ? "svn:global-ignores" : "svn:ignore";
        var currentProps = await GetPropertiesAsync(directoryPath, ct);
        var existing = currentProps.GetValueOrDefault(propName) ?? string.Empty;
        var lines = existing.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!lines.Contains(pattern, StringComparer.Ordinal))
            lines.Add(pattern);

        return await SetPropertyAsync(directoryPath, propName, string.Join("\n", lines) + "\n", recursive, ct);
    }

    /// <summary>
    /// Scans all conflicted items under <paramref name="path"/> and enriches binary/text conflict metadata (FR-04-01).
    /// </summary>
    public async Task<IReadOnlyList<SvnConflictItem>> GetConflictsAsync(string path, CancellationToken ct = default)
    {
        var statuses = await GetStatusAsync(path, includeUnversioned: false, ct: ct);
        var conflicted = statuses.Where(s => s.HasAnyConflict).ToList();
        var items = new List<SvnConflictItem>(conflicted.Count);

        foreach (var st in conflicted)
        {
            var info = await GetInfoAsync(st.FullPath, ct: ct);
            var dir = Path.GetDirectoryName(st.FullPath) ?? path;

            string? ResolveSibling(string? name)
                => string.IsNullOrEmpty(name) ? null : (Path.IsPathRooted(name) ? name : Path.Combine(dir, name));

            var baseFile = ResolveSibling(info?.ConflictPrevBaseFile);
            var theirsFile = ResolveSibling(info?.ConflictCurBaseFile);
            var mineFile = ResolveSibling(info?.ConflictWorkingFile);

            ConflictKind kind = ConflictKind.Text;
            if (st.IsTreeConflicted)
                kind = ConflictKind.Tree;
            else if (st.PropsStatus == SvnItemStatus.Conflicted && st.ItemStatus != SvnItemStatus.Conflicted)
                kind = ConflictKind.Property;
            else if (string.IsNullOrEmpty(mineFile) && File.Exists(st.FullPath) && IsProbablyBinaryFile(st.FullPath))
                kind = ConflictKind.Binary;
            else if (File.Exists(st.FullPath) && IsProbablyBinaryFile(st.FullPath))
                kind = ConflictKind.Binary;

            long localSize = File.Exists(st.FullPath) ? new FileInfo(st.FullPath).Length : 0;
            DateTimeOffset? localMtime = File.Exists(st.FullPath) ? File.GetLastWriteTime(st.FullPath) : null;
            long? remoteSize = !string.IsNullOrEmpty(theirsFile) && File.Exists(theirsFile)
                ? new FileInfo(theirsFile).Length
                : null;

            string? remoteMsg = null;
            if (info?.LastChangedRev is > 0 && !string.IsNullOrEmpty(info.Url))
            {
                var logRes = await GetLogAsync(info.Url, startRev: info.LastChangedRev.Value.ToString(), endRev: info.LastChangedRev.Value.ToString(), limit: 1, ct: ct);
                remoteMsg = logRes.FirstOrDefault()?.Message;
            }

            items.Add(new SvnConflictItem
            {
                FullPath = st.FullPath,
                Kind = kind,
                LocalFileSize = localSize,
                LocalModifiedTime = localMtime,
                RemoteFileSize = remoteSize,
                BaseFile = baseFile,
                MineFile = mineFile,
                TheirsFile = theirsFile,
                RemoteAuthor = info?.LastChangedAuthor,
                RemoteRevision = info?.LastChangedRev,
                RemoteCommitMessage = remoteMsg,
                ConflictOperation = info?.ConflictOperation,
                TreeConflictDescription = info?.TreeConflictDetails,
                IsImageAsset = PathNormalizer.IsImageAsset(st.FullPath)
            });
        }

        return items;
    }

    public async Task<SvnConflictItem?> GetSingleConflictItemAsync(string filePath, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(filePath);
        var list = await GetConflictsAsync(full, ct);
        return list.FirstOrDefault(c => string.Equals(Path.GetFullPath(c.FullPath), full, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault();
    }

    /// <summary>
    /// Resolves a conflict (`working`, `base`, `mine-full`, `theirs-full`, `mine-conflict`, `theirs-conflict`) and backs up discarded local file to OS Trash (FR-04-01).
    /// </summary>
    public async Task<SvnCommandResult> ResolveConflictAsync(
        SvnConflictItem item,
        ConflictResolutionAccept accept,
        bool backupDiscardedToTrash = true,
        string? customTrashDir = null,
        CancellationToken ct = default)
    {
        if (backupDiscardedToTrash && accept is ConflictResolutionAccept.TheirsFull or ConflictResolutionAccept.Base)
        {
            var sourceToBackup = !string.IsNullOrEmpty(item.MineFile) && File.Exists(item.MineFile)
                ? item.MineFile
                : item.FullPath;
            TrashService.BackupOrTrash(sourceToBackup, keepSourceForSvnRevert: true, overrideTrashDir: customTrashDir);
        }

        var acceptArg = accept switch
        {
            ConflictResolutionAccept.Working => "working",
            ConflictResolutionAccept.Base => "base",
            ConflictResolutionAccept.MineFull => "mine-full",
            ConflictResolutionAccept.TheirsFull => "theirs-full",
            ConflictResolutionAccept.MineConflict => "mine-conflict",
            ConflictResolutionAccept.TheirsConflict => "theirs-conflict",
            _ => "working"
        };

        var workDir = Path.GetDirectoryName(item.FullPath) ?? Environment.CurrentDirectory;
        return await _executor.ExecuteAsync(
            ["resolve", "--accept", acceptArg, AppendPegIfNeeded(item.FullPath)],
            workingDirectory: workDir,
            cancellationToken: ct);
    }

    /// <summary>
    /// Fetches structured SVN logs (FR-05-01).
    /// </summary>
    public async Task<IReadOnlyList<SvnLogEntry>> GetLogAsync(
        string pathOrUrl,
        string startRev = "HEAD",
        string endRev = "1",
        int limit = 100,
        bool stopOnCopy = false,
        CancellationToken ct = default,
        string? pegRevision = null)
    {
        var args = new List<string>
        {
            "log",
            "--xml",
            "-v",
            "-r", $"{startRev}:{endRev}"
        };
        if (limit > 0)
        {
            args.Add("-l");
            args.Add(limit.ToString());
        }
        if (stopOnCopy)
            args.Add("--stop-on-copy");

        var sanitized = EnsureUrlEncodedIfRemote(pathOrUrl);
        args.Add(!string.IsNullOrEmpty(pegRevision)
            ? $"{sanitized.TrimEnd('@')}@{pegRevision}"
            : AppendPegIfNeeded(sanitized));

        var workDir = IsRemoteUrl(pathOrUrl)
            ? null
            : (Directory.Exists(pathOrUrl) ? pathOrUrl : Path.GetDirectoryName(pathOrUrl));
        var res = await _executor.ExecuteAsync(args, workingDirectory: workDir, realmOrRepoUrl: sanitized, cancellationToken: ct);
        if (!res.IsSuccess)
            throw new InvalidOperationException($"读取 SVN 日志失败: {res.StandardError}");

        return SvnXmlParsers.ParseLogXml(res.StandardOutput);
    }

    /// <summary>
    /// Reverts changes from one or more selected revisions via reverse merge `svn merge -c -REV` (FR-05-02).
    /// </summary>
    public async Task<SvnCommandResult> RevertChangesFromRevisionsAsync(
        string workingCopyPath,
        IReadOnlyList<long> revisions,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        var info = await GetInfoAsync(workingCopyPath, ct: ct);
        var sourceUrl = !string.IsNullOrEmpty(info?.Url) ? info.Url : workingCopyPath;
        var spec = string.Join(",", revisions.OrderByDescending(r => r).Select(r => $"-{r}"));
        return await _executor.ExecuteAsync(
            ["merge", "--allow-mixed-revisions", "--ignore-ancestry", "-c", spec, sourceUrl, workingCopyPath],
            workingDirectory: workingCopyPath,
            realmOrRepoUrl: sourceUrl,
            progress: progress,
            cancellationToken: ct);
    }

    /// <summary>
    /// Restores a single file in working copy to a specific historical revision (FR-05-02).
    /// </summary>
    public async Task<SvnCommandResult> RestoreFileToRevisionAsync(
        string localFilePath,
        long revision,
        bool backupCurrentToTrash = true,
        CancellationToken ct = default)
    {
        if (backupCurrentToTrash && File.Exists(localFilePath))
            TrashService.BackupOrTrash(localFilePath, keepSourceForSvnRevert: true);

        return await CatToFileAsync(localFilePath, localFilePath, revision.ToString(), ct);
    }

    /// <summary>
    /// Exports all changed/added files across discrete selected revisions preserving relative directory structure (FR-05-02).
    /// </summary>
    public async Task<int> ExportChangedFilesFromRevisionsAsync(
        string repositoryRootUrl,
        IReadOnlyList<SvnLogEntry> selectedEntries,
        string outputDirectory,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        // Take the highest revision per changed non-deleted file path
        var latestPerPath = selectedEntries
            .OrderByDescending(e => e.Revision)
            .SelectMany(e => e.ChangedPaths.Select(p => (e.Revision, PathObj: p)))
            .Where(x => x.PathObj.Action != "D" && x.PathObj.Kind != "dir")
            .GroupBy(x => x.PathObj.Path, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        int exported = 0;
        var trimmedRoot = repositoryRootUrl.TrimEnd('/');
        foreach (var item in latestPerPath)
        {
            var relPath = item.PathObj.Path.TrimStart('/');
            var encodedUrl = $"{trimmedRoot}/{string.Join("/", relPath.Split('/').Select(Uri.EscapeDataString))}";
            var destFile = Path.Combine(outputDirectory, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);

            var res = await _executor.ExecuteAsync(
                ["export", "--force", "-r", item.Revision.ToString(), AppendPegIfNeeded(encodedUrl, item.Revision.ToString()), AppendPegIfNeeded(destFile)],
                realmOrRepoUrl: repositoryRootUrl,
                cancellationToken: ct);
            if (res.IsSuccess) exported++;
        }

        return exported;
    }

    // --- Repo-Browser Operations (FR-05-03 P0) ---

    public async Task<IReadOnlyList<SvnRepoEntry>> ListRemoteAsync(
        string repoUrl,
        string revision = "HEAD",
        CancellationToken ct = default)
    {
        var rev = string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision;
        var res = await _executor.ExecuteAsync(
            ["list", "--xml", "-r", rev, AppendPegIfNeeded(repoUrl, rev)],
            realmOrRepoUrl: repoUrl,
            cancellationToken: ct);

        if (!res.IsSuccess)
            throw new InvalidOperationException($"浏览远端仓库失败: {res.StandardError}");

        return SvnXmlParsers.ParseListXml(res.StandardOutput, repoUrl);
    }

    public Task<SvnCommandResult> MakeRemoteDirAsync(string remoteDirUrl, string commitMessage, CancellationToken ct = default)
        => _executor.ExecuteAsync(["mkdir", "--parents", "-m", commitMessage, remoteDirUrl], realmOrRepoUrl: remoteDirUrl, cancellationToken: ct);

    public Task<SvnCommandResult> DeleteRemoteAsync(IReadOnlyList<string> remoteUrls, string commitMessage, CancellationToken ct = default)
    {
        var args = new List<string> { "delete", "-m", commitMessage };
        args.AddRange(remoteUrls);
        return _executor.ExecuteAsync(args, realmOrRepoUrl: remoteUrls[0], cancellationToken: ct);
    }

    public Task<SvnCommandResult> CopyOrMoveRemoteAsync(
        string sourceUrl,
        string destinationUrl,
        bool isMove,
        string commitMessage,
        string revision = "HEAD",
        CancellationToken ct = default)
    {
        var args = new List<string> { isMove ? "move" : "copy", "--parents", "-m", commitMessage };
        if (!isMove && !string.IsNullOrWhiteSpace(revision))
        {
            args.Add("-r");
            args.Add(revision);
        }
        args.Add(sourceUrl);
        args.Add(destinationUrl);
        return _executor.ExecuteAsync(args, realmOrRepoUrl: sourceUrl, cancellationToken: ct);
    }

    public Task<SvnCommandResult> ImportToRemoteAsync(
        string localPath,
        string targetRemoteUrl,
        string commitMessage,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
        => _executor.ExecuteAsync(
            ["import", "-m", commitMessage, localPath, targetRemoteUrl],
            realmOrRepoUrl: targetRemoteUrl,
            progress: progress,
            cancellationToken: ct);

    public Task<SvnCommandResult> BreakRemoteLockAsync(string remoteFileUrl, CancellationToken ct = default)
        => _executor.ExecuteAsync(["unlock", "--force", remoteFileUrl], realmOrRepoUrl: remoteFileUrl, cancellationToken: ct);

    public async Task<SvnCommandResult> CatToFileAsync(string pathOrUrl, string outputFilePath, string revision = "BASE", CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputFilePath))!);
        var res = await _executor.ExecuteAsync(
            ["cat", "-r", revision, AppendPegIfNeeded(pathOrUrl, revision)],
            realmOrRepoUrl: pathOrUrl,
            cancellationToken: ct);

        if (res.IsSuccess)
            await File.WriteAllTextAsync(outputFilePath, res.StandardOutput, new UTF8Encoding(false), ct);
        return res;
    }

    public async Task<string> GetUnifiedDiffAsync(string pathOrUrl, string? rev1 = null, string? rev2 = null, CancellationToken ct = default)
    {
        var args = new List<string> { "diff" };
        if (!string.IsNullOrEmpty(rev1) && !string.IsNullOrEmpty(rev2))
        {
            args.Add("-r");
            args.Add($"{rev1}:{rev2}");
        }
        else if (!string.IsNullOrEmpty(rev1))
        {
            args.Add("-c");
            args.Add(rev1);
        }
        args.Add(AppendPegIfNeeded(pathOrUrl));

        var workDir = IsRemoteUrl(pathOrUrl)
            ? null
            : (Directory.Exists(pathOrUrl) ? pathOrUrl : Path.GetDirectoryName(pathOrUrl));
        var res = await _executor.ExecuteAsync(args, workingDirectory: workDir, realmOrRepoUrl: pathOrUrl, cancellationToken: ct);
        return res.IsSuccess ? res.StandardOutput : res.StandardError;
    }

    /// <summary>
    /// Exports a single file at a given revision to <paramref name="outputFilePath"/> with proper URL encoding,
    /// `@pegRevision` branch-history tracing, and Excel-safe `FileShare.ReadWrite` local file copying.
    /// </summary>
    public async Task<(bool Exists, string? ErrorMessage)> ExportFileAtRevisionAsync(
        string pathOrUrl,
        string revision,
        string outputFilePath,
        string? pegRevision = null,
        CancellationToken ct = default)
    {
        if (string.Equals(revision, "EMPTY", StringComparison.OrdinalIgnoreCase))
            return (false, null);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputFilePath))!);

        if (string.Equals(revision, "WORKING", StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(pathOrUrl))
                return (false, null);
            await using var src = new FileStream(pathOrUrl, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await using var dst = new FileStream(outputFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
            await src.CopyToAsync(dst, ct);
            return (true, null);
        }

        var sanitizedTarget = EnsureUrlEncodedIfRemote(pathOrUrl);
        var effectivePeg = !string.IsNullOrWhiteSpace(pegRevision)
            ? pegRevision
            : (File.Exists(pathOrUrl) ? "BASE" : revision);

        var targetWithPeg = $"{sanitizedTarget.TrimEnd('@')}@{effectivePeg}";
        var workDir = !IsRemoteUrl(pathOrUrl) ? Path.GetDirectoryName(pathOrUrl) : null;

        var res = await _executor.ExecuteAsync(
            ["export", "--force", "-r", revision, targetWithPeg, AppendPegIfNeeded(outputFilePath)],
            workingDirectory: workDir,
            realmOrRepoUrl: sanitizedTarget,
            cancellationToken: ct);

        if (res.IsSuccess && File.Exists(outputFilePath))
            return (true, null);

        var err = res.StandardError;
        bool isNotFoundInHistory =
            err.Contains("E195012", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("E160013", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("W160013", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("E200009", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("not under version control", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("was not found in revision", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("Unable to find repository location", StringComparison.OrdinalIgnoreCase);

        return isNotFoundInHistory ? (false, null) : (false, err);
    }

    public sealed record DetailedDiffPair(
        string LeftText,
        string RightText,
        string LeftTitle,
        string RightTitle,
        TextEncodingProfile LeftProfile,
        TextEncodingProfile RightProfile,
        long LoadElapsedMs,
        bool UsedFastLocalPath,
        bool IsPropertyDiff = false,
        string? SinglePropertyName = null);

    /// <summary>
    /// Ultra-fast (&lt; 2ms) zero-process local SVN Working Copy `BASE` pristine resolver:
    /// Queries `.svn/wc.db` in read-only non-pooled mode (`Mode=ReadOnly;Pooling=false`) so `.svn/wc.db` is never locked,
    /// and resolves `{wcRoot}/.svn/pristine/{sha1[..2]}/{sha1}.svn-base` directly without spawning `svn.exe` or writing `%TEMP%`.
    /// Returns false if `svn:keywords` expansion is active or `.svn-base` is absent (e.g., SVN 1.15 pristineless WC), allowing clean CLI fallback.
    /// </summary>
    public static bool TryResolveLocalWcPristineFilePath(
        string localFilePath,
        out string? pristineFilePath,
        out bool isNewlyAddedOrUnversionedNoBase)
    {
        pristineFilePath = null;
        isNewlyAddedOrUnversionedNoBase = false;

        try
        {
            if (string.IsNullOrWhiteSpace(localFilePath) || IsRemoteUrl(localFilePath))
                return false;

            var fullPath = Path.GetFullPath(localFilePath);
            var dir = Directory.Exists(fullPath) ? new DirectoryInfo(fullPath) : new DirectoryInfo(Path.GetDirectoryName(fullPath) ?? string.Empty);
            DirectoryInfo? wcRootDir = null;
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, ".svn", "wc.db")))
                {
                    wcRootDir = dir;
                    break;
                }
                dir = dir.Parent;
            }

            if (wcRootDir is null)
                return false;

            var wcDbPath = Path.Combine(wcRootDir.FullName, ".svn", "wc.db");
            var relPath = Path.GetRelativePath(wcRootDir.FullName, fullPath).Replace('\\', '/');
            if (relPath == "." || relPath.StartsWith("..", StringComparison.Ordinal))
                return false;

            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = wcDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var conn = new SqliteConnection(connStr);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT presence, checksum, properties
                FROM NODES
                WHERE local_relpath = $rel
                ORDER BY op_depth DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$rel", relPath);

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                // Unversioned local file inside a WC -> has no BASE
                isNewlyAddedOrUnversionedNoBase = true;
                return true;
            }

            var presence = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var checksum = reader.IsDBNull(1) ? null : reader.GetString(1);
            byte[]? propsBlob = reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2);

            if (string.IsNullOrEmpty(checksum))
            {
                // Newly `svn add`ed file (op_depth > 0 with null checksum) -> has no BASE!
                if (string.Equals(presence, "normal", StringComparison.OrdinalIgnoreCase))
                {
                    isNewlyAddedOrUnversionedNoBase = true;
                    return true;
                }
                return false;
            }

            // If svn:keywords is configured on this file, fall back to `svn export` so keyword expansion matches working copy
            if (propsBlob is { Length: > 0 })
            {
                var propsAscii = Encoding.ASCII.GetString(propsBlob);
                if (propsAscii.Contains("svn:keywords", StringComparison.Ordinal))
                    return false;
            }

            const string sha1Prefix = "$sha1$";
            if (!checksum.StartsWith(sha1Prefix, StringComparison.OrdinalIgnoreCase) || checksum.Length < sha1Prefix.Length + 4)
                return false;

            var hex = checksum[sha1Prefix.Length..].Trim();
            var candidate = Path.Combine(wcRootDir.FullName, ".svn", "pristine", hex[..2], $"{hex}.svn-base");
            if (!File.Exists(candidate))
                return false;

            pristineFilePath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Attempts synchronous &lt; 5ms zero-process local WC (`BASE` vs `WORKING`) diff loading.
    /// </summary>
    public bool TryLoadLocalDiffFast(string pathOrUrl, out DetailedDiffPair? pair)
    {
        pair = null;
        if (IsRemoteUrl(pathOrUrl) || !File.Exists(pathOrUrl))
            return false;

        var sw = Stopwatch.StartNew();
        if (!TryResolveLocalWcPristineFilePath(pathOrUrl, out var pristinePath, out var isNoBase))
            return false;

        try
        {
            var fileName = Path.GetFileName(pathOrUrl);
            var (rightText, rightProfile) = DiffMergeEngine.ReadFileWithMetadata(pathOrUrl);

            string leftText;
            TextEncodingProfile leftProfile;
            string leftLabel;

            if (isNoBase || string.IsNullOrEmpty(pristinePath))
            {
                leftText = string.Empty;
                leftProfile = rightProfile;
                leftLabel = $"{fileName} (新增文件 - 无基底)";
            }
            else
            {
                (leftText, leftProfile) = DiffMergeEngine.ReadFileWithMetadata(pristinePath);
                leftLabel = $"{fileName} (BASE)";
            }

            sw.Stop();
            pair = new DetailedDiffPair(
                leftText,
                rightText,
                leftLabel,
                $"{fileName} (本地工作副本)",
                leftProfile,
                rightProfile,
                sw.ElapsedMilliseconds,
                UsedFastLocalPath: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<Dictionary<string, string>> GetPropertiesAtRevisionAsync(
        string pathOrUrl,
        string? revision = null,
        string? pegRevision = null,
        CancellationToken ct = default)
    {
        if (string.Equals(revision, "EMPTY", StringComparison.OrdinalIgnoreCase))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(revision) || string.Equals(revision, "WORKING", StringComparison.OrdinalIgnoreCase))
        {
            if (IsRemoteUrl(pathOrUrl))
                revision = "HEAD";
            else
                return await GetPropertiesAsync(pathOrUrl, ct);
        }

        var sanitizedTarget = EnsureUrlEncodedIfRemote(pathOrUrl);
        var effectivePeg = !string.IsNullOrWhiteSpace(pegRevision)
            ? pegRevision
            : (!IsRemoteUrl(pathOrUrl) ? "BASE" : revision);

        var targetWithPeg = $"{sanitizedTarget.TrimEnd('@')}@{effectivePeg}";
        var workDir = !IsRemoteUrl(pathOrUrl)
            ? (Directory.Exists(pathOrUrl) ? pathOrUrl : Path.GetDirectoryName(pathOrUrl))
            : null;

        var res = await _executor.ExecuteAsync(
            ["proplist", "--xml", "-v", "-r", revision!, targetWithPeg],
            workingDirectory: workDir,
            realmOrRepoUrl: sanitizedTarget,
            cancellationToken: ct);

        return res.IsSuccess
            ? SvnXmlParsers.ParsePropListXml(res.StandardOutput)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizePropertyValueForDiff(string? val)
    {
        if (string.IsNullOrEmpty(val)) return string.Empty;
        return val.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');
    }

    /// <summary>
    /// Builds a TortoiseMerge-style SVN property diff pair (e.g. `E:\wc\folder - svn:mergeinfo : 工作基础版本` vs `工作副本`)
    /// for directories or property-modified nodes.
    /// </summary>
    public async Task<DetailedDiffPair> LoadPropertyDiffDetailedAsync(
        string pathOrUrl,
        string? leftRev = null,
        string? rightRev = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        bool isLocalWcCompare = !IsRemoteUrl(pathOrUrl) &&
                                (string.IsNullOrEmpty(leftRev) || string.Equals(leftRev, "BASE", StringComparison.OrdinalIgnoreCase)) &&
                                (string.IsNullOrEmpty(rightRev) || string.Equals(rightRev, "WORKING", StringComparison.OrdinalIgnoreCase));

        string r1 = isLocalWcCompare ? "BASE" : (leftRev ?? "PREV");
        string r2 = isLocalWcCompare ? "WORKING" : (rightRev ?? "HEAD");
        string? peg = string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase)
            ? "BASE"
            : (string.Equals(r2, "EMPTY", StringComparison.OrdinalIgnoreCase) ? r1 : r2);

        var tLeft = GetPropertiesAtRevisionAsync(pathOrUrl, r1, peg, ct);
        var tRight = GetPropertiesAtRevisionAsync(pathOrUrl, r2, peg, ct);
        await Task.WhenAll(tLeft, tRight);

        var leftProps = await tLeft;
        var rightProps = await tRight;

        var allKeys = leftProps.Keys.Union(rightProps.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(k => string.Equals(k, "svn:mergeinfo", StringComparison.OrdinalIgnoreCase))
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var changedKeys = allKeys
            .Where(k =>
            {
                var lv = NormalizePropertyValueForDiff(leftProps.GetValueOrDefault(k));
                var rv = NormalizePropertyValueForDiff(rightProps.GetValueOrDefault(k));
                return !string.Equals(lv, rv, StringComparison.Ordinal);
            })
            .ToList();

        string displayTarget = IsRemoteUrl(pathOrUrl)
            ? Uri.UnescapeDataString(pathOrUrl)
            : Path.GetFullPath(pathOrUrl);
        if (displayTarget.Length > 3)
            displayTarget = displayTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        displayTarget = CompactMiddlePath(displayTarget, maxChars: 42);

        string leftVerLabel = isLocalWcCompare
            ? "工作基础版本"
            : (string.Equals(r1, "BASE", StringComparison.OrdinalIgnoreCase) ? "工作基础版本" : $"版本 r{r1}");
        string rightVerLabel = isLocalWcCompare || string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase)
            ? "工作副本"
            : $"版本 r{r2}";

        string leftText;
        string rightText;
        string propTitlePart;
        string? singlePropName = null;

        if (changedKeys.Count == 1)
        {
            singlePropName = changedKeys[0];
            propTitlePart = singlePropName;
            leftText = NormalizePropertyValueForDiff(leftProps.GetValueOrDefault(singlePropName));
            rightText = NormalizePropertyValueForDiff(rightProps.GetValueOrDefault(singlePropName));
        }
        else if (changedKeys.Count > 1)
        {
            propTitlePart = "SVN 属性";
            leftText = FormatMultiPropertySnapshot(changedKeys, leftProps);
            rightText = FormatMultiPropertySnapshot(changedKeys, rightProps);
        }
        else if (allKeys.Contains("svn:mergeinfo", StringComparer.OrdinalIgnoreCase))
        {
            singlePropName = "svn:mergeinfo";
            propTitlePart = "svn:mergeinfo";
            leftText = NormalizePropertyValueForDiff(leftProps.GetValueOrDefault("svn:mergeinfo"));
            rightText = NormalizePropertyValueForDiff(rightProps.GetValueOrDefault("svn:mergeinfo"));
        }
        else if (allKeys.Count == 1)
        {
            singlePropName = allKeys[0];
            propTitlePart = singlePropName;
            leftText = NormalizePropertyValueForDiff(leftProps.GetValueOrDefault(singlePropName));
            rightText = NormalizePropertyValueForDiff(rightProps.GetValueOrDefault(singlePropName));
        }
        else if (allKeys.Count > 1)
        {
            propTitlePart = "SVN 属性";
            leftText = FormatMultiPropertySnapshot(allKeys, leftProps);
            rightText = FormatMultiPropertySnapshot(allKeys, rightProps);
        }
        else
        {
            singlePropName = "svn:mergeinfo";
            propTitlePart = "svn:mergeinfo";
            leftText = string.Empty;
            rightText = string.Empty;
        }

        sw.Stop();
        return new DetailedDiffPair(
            leftText,
            rightText,
            $"{displayTarget} - {propTitlePart} : {leftVerLabel}",
            $"{displayTarget} - {propTitlePart} : {rightVerLabel}",
            TextEncodingProfile.DefaultUtf8Lf,
            TextEncodingProfile.DefaultUtf8Lf,
            sw.ElapsedMilliseconds,
            UsedFastLocalPath: false,
            IsPropertyDiff: true,
            SinglePropertyName: singlePropName);
    }

    private static string CompactMiddlePath(string path, int maxChars)
    {
        if (string.IsNullOrEmpty(path) || path.Length <= maxChars)
            return path;

        var leaf = Path.GetFileName(path);
        if (string.IsNullOrEmpty(leaf))
            return path;

        int prefixBudget = Math.Max(8, maxChars - leaf.Length - 5);
        if (prefixBudget >= path.Length - leaf.Length)
            return path;

        char sep = path.Contains('\\') ? '\\' : '/';
        return $"{path[..prefixBudget]}...{sep}{leaf}";
    }

    private static string FormatMultiPropertySnapshot(IEnumerable<string> keys, Dictionary<string, string> props)
    {
        var blocks = new List<string>();
        foreach (var k in keys)
        {
            if (props.TryGetValue(k, out var val))
                blocks.Add($"[{k}]\n{NormalizePropertyValueForDiff(val)}");
        }
        return string.Join("\n\n", blocks);
    }

    /// <summary>
    /// Loads full diff pair with lossless encoding/EOL profiles, using the &lt; 5ms `.svn/wc.db` pristine fast path for local WC diffs,
    /// TortoiseMerge-style SVN property diff (`svn:mergeinfo` / `svn:*`) for directories &amp; property-only changes,
    /// and parallel `Task.WhenAll` exports for historical/remote revision comparisons.
    /// </summary>
    public async Task<DetailedDiffPair> LoadDiffPairDetailedAsync(
        string pathOrUrl,
        string? leftRev = null,
        string? rightRev = null,
        CancellationToken ct = default)
    {
        bool isLocalBaseVsWorking = !IsRemoteUrl(pathOrUrl) &&
                                    (string.IsNullOrEmpty(leftRev) || string.Equals(leftRev, "BASE", StringComparison.OrdinalIgnoreCase)) &&
                                    (string.IsNullOrEmpty(rightRev) || string.Equals(rightRev, "WORKING", StringComparison.OrdinalIgnoreCase));

        // 1. Local directory -> always diff folder SVN properties (e.g. `svn:mergeinfo` after merge!)
        if (!IsRemoteUrl(pathOrUrl) && Directory.Exists(pathOrUrl))
        {
            return await LoadPropertyDiffDetailedAsync(pathOrUrl, leftRev, rightRev, ct);
        }

        // 2. Remote directory -> detect via `svn info` when URL has no file extension (or ends with '/') so we never `svn export` a folder!
        if (IsRemoteUrl(pathOrUrl))
        {
            var cleanUrl = Uri.UnescapeDataString(pathOrUrl).TrimEnd('/');
            int atIdx = cleanUrl.IndexOf('@');
            if (atIdx > cleanUrl.LastIndexOf('/')) cleanUrl = cleanUrl[..atIdx];
            if (pathOrUrl.EndsWith('/') || string.IsNullOrEmpty(Path.GetExtension(cleanUrl)))
            {
                var probeRev = string.Equals(rightRev, "EMPTY", StringComparison.OrdinalIgnoreCase) ? leftRev : (rightRev ?? "HEAD");
                var info = await GetInfoAsync(pathOrUrl, probeRev, ct);
                if (info is not null && string.Equals(info.NodeKind, "dir", StringComparison.OrdinalIgnoreCase))
                {
                    return await LoadPropertyDiffDetailedAsync(pathOrUrl, leftRev, rightRev, ct);
                }
            }
        }

        // 3. Fast < 5ms local WC file diff (`BASE` vs `WORKING`)
        if (isLocalBaseVsWorking && TryLoadLocalDiffFast(pathOrUrl, out var fastPair) && fastPair is not null)
        {
            if (string.Equals(fastPair.LeftText, fastPair.RightText, StringComparison.Ordinal))
            {
                var propCandidate = await LoadPropertyDiffDetailedAsync(pathOrUrl, "BASE", "WORKING", ct);
                if (!string.Equals(propCandidate.LeftText, propCandidate.RightText, StringComparison.Ordinal))
                    return propCandidate;
            }
            return fastPair;
        }

        var sw = Stopwatch.StartNew();
        var tmpLeft = Path.Combine(Path.GetTempPath(), $"xsvn_txtL_{Guid.NewGuid():N}.tmp");
        var tmpRight = Path.Combine(Path.GetTempPath(), $"xsvn_txtR_{Guid.NewGuid():N}.tmp");
        try
        {
            var fileName = Path.GetFileName(Uri.UnescapeDataString(pathOrUrl));
            if (isLocalBaseVsWorking)
            {
                var leftTask = ExportFileAtRevisionAsync(pathOrUrl, "BASE", tmpLeft, "BASE", ct);
                var rightTask = File.Exists(pathOrUrl)
                    ? Task.FromResult((Ok: true, Error: (string?)null))
                    : ExportFileAtRevisionAsync(pathOrUrl, "WORKING", tmpRight, null, ct);

                await Task.WhenAll(leftTask, rightTask);
                var (leftOk, leftErr) = await leftTask;
                var (rightOk, _) = await rightTask;

                var (leftText, leftProf) = leftOk
                    ? DiffMergeEngine.ReadFileWithMetadata(tmpLeft)
                    : (string.Empty, TextEncodingProfile.DefaultUtf8Lf);
                var rightSourcePath = File.Exists(pathOrUrl) ? pathOrUrl : tmpRight;
                var (rightText, rightProf) = rightOk
                    ? DiffMergeEngine.ReadFileWithMetadata(rightSourcePath)
                    : (string.Empty, TextEncodingProfile.DefaultUtf8Lf);

                if (leftOk && rightOk && string.Equals(leftText, rightText, StringComparison.Ordinal))
                {
                    var propCandidate = await LoadPropertyDiffDetailedAsync(pathOrUrl, "BASE", "WORKING", ct);
                    if (!string.Equals(propCandidate.LeftText, propCandidate.RightText, StringComparison.Ordinal))
                        return propCandidate;
                }

                var leftLabel = leftOk
                    ? $"{fileName} (BASE)"
                    : (string.IsNullOrEmpty(leftErr) ? $"{fileName} (新增文件 - 无基底)" : $"BASE 读取失败: {leftErr}");
                sw.Stop();
                return new DetailedDiffPair(
                    leftText, rightText,
                    leftLabel, $"{fileName} (本地工作副本)",
                    leftOk ? leftProf : rightProf, rightProf,
                    sw.ElapsedMilliseconds,
                    UsedFastLocalPath: false);
            }

            var r1 = leftRev ?? "PREV";
            var r2 = rightRev ?? "HEAD";
            var peg = string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase)
                ? "BASE"
                : (string.Equals(r2, "EMPTY", StringComparison.OrdinalIgnoreCase) ? r1 : r2);

            var tLeft = ExportFileAtRevisionAsync(pathOrUrl, r1, tmpLeft, peg, ct);
            var tRight = (string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) && File.Exists(pathOrUrl))
                ? Task.FromResult((Ok: true, Error: (string?)null))
                : ExportFileAtRevisionAsync(pathOrUrl, r2, tmpRight, peg, ct);

            await Task.WhenAll(tLeft, tRight);
            var (ok1, err1) = await tLeft;
            var (ok2, err2) = await tRight;

            // If export created directories because remote path had a dot in folder name (e.g. `v1.0/`), clean up & switch to property diff
            if (Directory.Exists(tmpLeft) || Directory.Exists(tmpRight))
            {
                try { if (Directory.Exists(tmpLeft)) Directory.Delete(tmpLeft, recursive: true); } catch { }
                try { if (Directory.Exists(tmpRight)) Directory.Delete(tmpRight, recursive: true); } catch { }
                return await LoadPropertyDiffDetailedAsync(pathOrUrl, r1, r2, ct);
            }

            var (t1, prof1) = ok1 ? DiffMergeEngine.ReadFileWithMetadata(tmpLeft) : (string.Empty, TextEncodingProfile.DefaultUtf8Lf);
            var r2Path = (string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) && File.Exists(pathOrUrl)) ? pathOrUrl : tmpRight;
            var (t2, prof2) = ok2 ? DiffMergeEngine.ReadFileWithMetadata(r2Path) : (string.Empty, TextEncodingProfile.DefaultUtf8Lf);

            if (ok1 && ok2 && string.Equals(t1, t2, StringComparison.Ordinal))
            {
                var propCandidate = await LoadPropertyDiffDetailedAsync(pathOrUrl, r1, r2, ct);
                if (!string.Equals(propCandidate.LeftText, propCandidate.RightText, StringComparison.Ordinal))
                    return propCandidate;
            }

            var lbl1 = ok1 ? $"{fileName} (r{r1})" : (string.IsNullOrEmpty(err1) ? $"{fileName} (此版本前尚不存在)" : $"r{r1} 失败: {err1}");
            var lbl2 = ok2 ? $"{fileName} (r{r2})" : (string.IsNullOrEmpty(err2) ? $"{fileName} (已删除)" : $"r{r2} 失败: {err2}");
            sw.Stop();
            return new DetailedDiffPair(t1, t2, lbl1, lbl2, prof1, prof2, sw.ElapsedMilliseconds, UsedFastLocalPath: false);
        }
        finally
        {
            TryDeleteTempFile(tmpLeft);
            TryDeleteTempFile(tmpRight);
        }
    }

    /// <summary>
    /// Prepares (LeftText, RightText, LeftLabel, RightLabel) for opening the built-in Side-by-Side Diff viewer.
    /// </summary>
    public async Task<(string LeftText, string RightText, string LeftTitle, string RightTitle)> LoadDiffPairAsync(
        string pathOrUrl,
        string? leftRev = null,
        string? rightRev = null,
        CancellationToken ct = default)
    {
        var detailed = await LoadDiffPairDetailedAsync(pathOrUrl, leftRev, rightRev, ct);
        return (detailed.LeftText, detailed.RightText, detailed.LeftTitle, detailed.RightTitle);
    }

    public static string ReadTextSmartEncoding(string filePath)
    {
        var (text, _) = DiffMergeEngine.ReadFileWithMetadata(filePath);
        return text;
    }

    private static bool IsRemoteUrl(string pathOrUrl)
        => pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
           pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
           pathOrUrl.StartsWith("svn://", StringComparison.OrdinalIgnoreCase) ||
           pathOrUrl.StartsWith("svn+ssh://", StringComparison.OrdinalIgnoreCase) ||
           pathOrUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

    private static string EnsureUrlEncodedIfRemote(string pathOrUrl)
    {
        if (!IsRemoteUrl(pathOrUrl)) return pathOrUrl;
        if (!Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri)) return pathOrUrl;
        if (string.Equals(uri.Scheme, "file", StringComparison.OrdinalIgnoreCase))
            return uri.AbsoluteUri;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(seg => Uri.EscapeDataString(Uri.UnescapeDataString(seg)));
        var basePart = $"{uri.Scheme}://{uri.Authority}";
        return $"{basePart}/{string.Join("/", segments)}";
    }

    public async Task<Dictionary<string, string>> GetPropertiesAsync(string pathOrUrl, CancellationToken ct = default)
    {
        var res = await _executor.ExecuteAsync(["proplist", "--xml", "-v", AppendPegIfNeeded(pathOrUrl)], realmOrRepoUrl: pathOrUrl, cancellationToken: ct);
        return res.IsSuccess ? SvnXmlParsers.ParsePropListXml(res.StandardOutput) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<SvnCommandResult> SetPropertyAsync(string path, string propName, string propValue, bool recursive = false, CancellationToken ct = default)
    {
        var valFile = Path.Combine(Path.GetTempPath(), $"xsvn_prop_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(valFile, propValue, new UTF8Encoding(false), ct);
            var args = new List<string> { "propset", propName, "-F", valFile };
            if (recursive) args.Add("-R");
            args.Add(AppendPegIfNeeded(path));
            return await _executor.ExecuteAsync(args, cancellationToken: ct);
        }
        finally
        {
            TryDeleteTempFile(valFile);
        }
    }

    public Task<SvnCommandResult> DeletePropertyAsync(string path, string propName, bool recursive = false, CancellationToken ct = default)
    {
        var args = new List<string> { "propdel", propName };
        if (recursive) args.Add("-R");
        args.Add(AppendPegIfNeeded(path));
        return _executor.ExecuteAsync(args, cancellationToken: ct);
    }

    // --- Module 1: Binary Exclusive Lock Workflow & tsvn:autoprops (FR-06-01, FR-06-02) ---

    public async Task<SvnCommandResult> LockFilesAsync(
        IReadOnlyList<string> filePaths,
        string lockComment,
        bool stealLock = false,
        CancellationToken ct = default)
    {
        if (filePaths.Count == 0)
            return new SvnCommandResult(0, string.Empty, string.Empty, 0);

        var msgFile = Path.Combine(Path.GetTempPath(), $"xsvn_lock_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(msgFile, lockComment, new UTF8Encoding(false), ct);
            var args = new List<string> { "lock", "-F", msgFile, "--encoding", "UTF-8" };
            if (stealLock) args.Add("--force");
            args.AddRange(filePaths.Select(p => AppendPegIfNeeded(p)));

            var workDir = Path.GetDirectoryName(filePaths[0]);
            var hookDir = workDir ?? Environment.CurrentDirectory;
            var preHook = await Hooks.RunHooksAsync(ClientHookStage.PreLock, hookDir, filePaths, lockComment, ct);
            if (!preHook.Allowed)
                return new SvnCommandResult(1, string.Empty, preHook.BlockedErrorMessage ?? "Pre-Lock 钩子拒绝加锁。", 0);

            var res = await _executor.ExecuteAsync(args, workingDirectory: workDir, cancellationToken: ct);
            if (res.IsSuccess)
                await Hooks.RunHooksAsync(ClientHookStage.PostLock, hookDir, filePaths, lockComment, ct);
            return res;
        }
        finally
        {
            TryDeleteTempFile(msgFile);
        }
    }

    public async Task<SvnCommandResult> UnlockFilesAsync(
        IReadOnlyList<string> filePaths,
        bool breakLock = false,
        CancellationToken ct = default)
    {
        if (filePaths.Count == 0)
            return new SvnCommandResult(0, string.Empty, string.Empty, 0);

        var args = new List<string> { "unlock" };
        if (breakLock) args.Add("--force");
        args.AddRange(filePaths.Select(p => AppendPegIfNeeded(p)));

        var workDir = Path.GetDirectoryName(filePaths[0]);
        return await _executor.ExecuteAsync(args, workingDirectory: workDir, cancellationToken: ct);
    }

    private async Task ApplyInheritedAutoPropsAsync(IReadOnlyList<string> addedFiles, string? workingDir, CancellationToken ct)
    {
        var probeDir = workingDir ?? (addedFiles.Count > 0 ? Path.GetDirectoryName(addedFiles[0]) : null);
        if (string.IsNullOrEmpty(probeDir)) return;

        var res = await _executor.ExecuteAsync(
            ["proplist", "--xml", "-v", "--show-inherited-props", AppendPegIfNeeded(probeDir)],
            workingDirectory: probeDir,
            cancellationToken: ct);
        if (!res.IsSuccess) return;

        var props = SvnXmlParsers.ParsePropListXml(res.StandardOutput);
        var rawRules = (props.GetValueOrDefault("tsvn:autoprops") ?? "") + "\n" + (props.GetValueOrDefault("svn:auto-props") ?? "");
        if (string.IsNullOrWhiteSpace(rawRules)) return;

        var rules = new List<(string ExtSuffix, Dictionary<string, string> KvPairs)>();
        foreach (var line in rawRules.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var pattern = line[..eq].Trim(); // e.g. *.png
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
                pattern = pattern[1..]; // .png

            var propDefs = line[(eq + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries);
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pd in propDefs)
            {
                var pEq = pd.IndexOf('=');
                if (pEq > 0)
                    dict[pd[..pEq].Trim()] = pd[(pEq + 1)..].Trim();
                else
                    dict[pd.Trim()] = "*";
            }
            if (dict.Count > 0)
                rules.Add((pattern, dict));
        }

        foreach (var file in addedFiles.Where(File.Exists))
        {
            var ext = Path.GetExtension(file);
            foreach (var (extSuffix, kvPairs) in rules)
            {
                if (string.Equals(ext, extSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var (k, v) in kvPairs)
                        await SetPropertyAsync(file, k, v, recursive: false, ct);
                }
            }
        }
    }

    // --- Module 2: Blame Line-by-Line Annotation (FR-07-04) ---

    public Task<IReadOnlyList<BlameLineEntry>> GetBlameAsync(
        string pathOrUrl,
        string revision = "HEAD",
        CancellationToken ct = default)
        => GetBlameAsync(
            pathOrUrl,
            new BlameOptions(StartRevision: "1", EndRevision: string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision.Trim()),
            progress: null,
            ct: ct);

    public async Task<IReadOnlyList<BlameLineEntry>> GetBlameAsync(
        string pathOrUrl,
        BlameOptions options,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        var startRev = string.IsNullOrWhiteSpace(options.StartRevision) ? "1" : options.StartRevision.Trim();
        var endRev = string.IsNullOrWhiteSpace(options.EndRevision) ? "HEAD" : options.EndRevision.Trim();
        var revRange = $"{startRev}:{endRev}";
        var target = AppendPegIfNeeded(pathOrUrl, endRev);

        progress?.Report((10, $"正在执行追溯 (版本 {startRev} 至 {endRev})..."));

        var blameArgs = new List<string> { "blame", "--xml", "-r", revRange };
        if (options.IncludeMergeHistory)
            blameArgs.Add("-g");

        var xOpts = new List<string>();
        if (options.IgnoreEolStyle)
            xOpts.Add("--ignore-eol-style");
        if (options.WhitespaceMode == BlameWhitespaceMode.IgnoreSpaceChange)
            xOpts.Add("-b");
        else if (options.WhitespaceMode == BlameWhitespaceMode.IgnoreAllSpace)
            xOpts.Add("-w");

        if (xOpts.Count > 0)
        {
            blameArgs.Add("-x");
            blameArgs.Add(string.Join(" ", xOpts));
        }

        blameArgs.Add(target);

        var blameTask = _executor.ExecuteAsync(blameArgs, realmOrRepoUrl: pathOrUrl, cancellationToken: ct);
        var catTask = _executor.ExecuteAsync(["cat", "-r", endRev, target], realmOrRepoUrl: pathOrUrl, cancellationToken: ct);
        var logTask = GetLogAsync(pathOrUrl, startRev: endRev, endRev: startRev, limit: 500, ct: ct);

        var blameRes = await blameTask;
        if (!blameRes.IsSuccess)
            throw new InvalidOperationException($"执行 SVN Blame 失败: {blameRes.StandardError}");

        progress?.Report((75, "正在获取文件内容与提交日志..."));
        var catRes = await catTask;
        IReadOnlyList<SvnLogEntry> logs = [];
        try
        {
            logs = await logTask;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Log messages are optional metadata for tooltips; never block blame result if log fails
        }

        progress?.Report((92, "正在解析追溯结果..."));
        var msgMap = new Dictionary<long, string>();
        foreach (var l in logs)
            msgMap[l.Revision] = l.Message;

        var entries = SvnXmlParsers.ParseBlameXml(blameRes.StandardOutput, catRes.StandardOutput, msgMap);
        progress?.Report((100, $"追溯完成，共 {entries.Count} 行。"));
        return entries;
    }

    // --- Module 3: Branch / Tag, Switch, 3-Mode Merge Wizard & Repair Move/Copy (FR-04-02~04, FR-03-05) ---

    public async Task<SvnCommandResult> CreateBranchOrTagAsync(
        string sourcePathOrUrl,
        string targetBranchUrl,
        string commitMessage,
        string? sourceRevision = null,
        bool pinExternals = false,
        string? switchLocalWcPathAfterCreate = null,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        var msgFile = Path.Combine(Path.GetTempPath(), $"xsvn_br_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(msgFile, commitMessage, new UTF8Encoding(false), ct);
            var args = new List<string> { "copy", "--parents", "-F", msgFile, "--encoding", "UTF-8" };
            if (pinExternals)
                args.Add("--pin-externals");
            if (!string.IsNullOrWhiteSpace(sourceRevision))
            {
                args.Add("-r");
                args.Add(sourceRevision);
            }
            args.Add(AppendPegIfNeeded(sourcePathOrUrl, sourceRevision));
            args.Add(targetBranchUrl);

            var res = await _executor.ExecuteAsync(args, realmOrRepoUrl: targetBranchUrl, progress: progress, cancellationToken: ct);
            if (res.IsSuccess && !string.IsNullOrEmpty(switchLocalWcPathAfterCreate) && Directory.Exists(switchLocalWcPathAfterCreate))
            {
                return await SwitchAsync(switchLocalWcPathAfterCreate, targetBranchUrl, "HEAD", progress: progress, ct: ct);
            }
            return res;
        }
        finally
        {
            TryDeleteTempFile(msgFile);
        }
    }

    public Task<SvnCommandResult> SwitchAsync(
        string workingCopyPath,
        string targetUrl,
        string revision = "HEAD",
        bool ignoreAncestry = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "switch", "-r", string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision };
        if (ignoreAncestry) args.Add("--ignore-ancestry");
        args.Add(AppendPegIfNeeded(targetUrl, revision));
        args.Add(AppendPegIfNeeded(workingCopyPath));

        return _executor.ExecuteAsync(args, workingDirectory: workingCopyPath, realmOrRepoUrl: targetUrl, progress: progress, cancellationToken: ct);
    }

    /// <summary>
    /// Compact lookup structure for merged revisions supporting both discrete revisions and arbitrarily large ranges (e.g. `1-336000`) in O(1) memory.
    /// </summary>
    public sealed class MergedRevisionLookup
    {
        private readonly HashSet<long> _singles = [];
        private readonly List<(long Start, long End)> _ranges = [];

        public bool IsEmpty => _singles.Count == 0 && _ranges.Count == 0;

        /// <summary>
        /// Youngest Common Ancestor (YCA) revision between merge source and target working copy/branch
        /// (parsed from `svn mergeinfo SOURCE TARGET`). Any revision &lt;= YCA predates the branch divergence point!
        /// </summary>
        public long? YoungestCommonAncestorRev { get; set; }

        public void AddSingle(long rev)
        {
            if (rev > 0) _singles.Add(rev);
        }

        public void AddRange(long start, long end)
        {
            long lo = Math.Min(start, end);
            long hi = Math.Max(start, end);
            if (hi <= 0) return;
            if (lo == hi)
                _singles.Add(lo);
            else
                _ranges.Add((Math.Max(1, lo), hi));
        }

        public bool Contains(long rev)
        {
            if (_singles.Contains(rev)) return true;
            foreach (var (s, e) in _ranges)
            {
                if (rev >= s && rev <= e)
                    return true;
            }
            return false;
        }

        public HashSet<long> ToExpandedHashSet(long maxExpandSpan = 200_000)
        {
            var set = new HashSet<long>(_singles);
            foreach (var (s, e) in _ranges)
            {
                if (e - s <= maxExpandSpan)
                {
                    for (long r = s; r <= e; r++)
                        set.Add(r);
                }
            }
            return set;
        }
    }

    /// <summary>
    /// Builds a comprehensive merged-revision lookup from <paramref name="sourceBranchUrl"/> into <paramref name="targetWorkingCopyPath"/>:
    /// 1) Queries `svn mergeinfo --show-revs merged` against BOTH local WC (uncommitted merges) AND remote `targetUrl@HEAD` (immune to mixed-revision stale WC subdirectories).
    /// 2) Parses explicit &amp; inherited `svn:mergeinfo` properties (`--show-inherited-props` on local WC + remote `targetUrl@HEAD` + local `-R` subtrees),
    ///    matching exact or ancestor branch paths so merges recorded on branch/trunk root are still detected even when merging subdirectories.
    /// </summary>
    public async Task<MergedRevisionLookup> GetMergedRevisionLookupAsync(
        string sourceBranchUrl,
        string targetWorkingCopyPath,
        CancellationToken ct = default)
    {
        var lookup = new MergedRevisionLookup();
        var cleanSourceInput = EnsureUrlEncodedIfRemote(sourceBranchUrl.Trim().TrimEnd('/'));

        var srcInfoTask = GetInfoAsync(cleanSourceInput, ct: ct);
        var tgtInfoTask = GetInfoAsync(targetWorkingCopyPath, ct: ct);
        await Task.WhenAll(srcInfoTask, tgtInfoTask);

        var srcInfo = srcInfoTask.Result;
        var tgtInfo = tgtInfoTask.Result;

        var effectiveSourceUrl = !string.IsNullOrEmpty(srcInfo?.Url) ? srcInfo.Url.TrimEnd('/') : cleanSourceInput;
        var sourceRelPath = ExtractNormalizedRepoRelPath(srcInfo);
        var targetRemoteUrl = tgtInfo?.Url?.TrimEnd('/');

        var tasks = new List<Task<SvnCommandResult>>
        {
            // 1. Local WC mergeinfo (catches uncommitted local merges)
            _executor.ExecuteAsync(
                ["mergeinfo", "--show-revs", "merged", $"{effectiveSourceUrl}@HEAD", AppendPegIfNeeded(targetWorkingCopyPath)],
                workingDirectory: Directory.Exists(targetWorkingCopyPath) ? targetWorkingCopyPath : Path.GetDirectoryName(targetWorkingCopyPath),
                realmOrRepoUrl: effectiveSourceUrl,
                cancellationToken: ct),

            // 2. Local WC explicit + inherited svn:mergeinfo properties
            _executor.ExecuteAsync(
                ["propget", "svn:mergeinfo", "--xml", "--show-inherited-props", AppendPegIfNeeded(targetWorkingCopyPath)],
                workingDirectory: Directory.Exists(targetWorkingCopyPath) ? targetWorkingCopyPath : Path.GetDirectoryName(targetWorkingCopyPath),
                cancellationToken: ct)
        };

        Task<SvnCommandResult>? remoteMergeInfoCmdTask = null;
        Task<SvnCommandResult>? remotePropGetCmdTask = null;

        var workDir = Directory.Exists(targetWorkingCopyPath)
            ? targetWorkingCopyPath
            : Path.GetDirectoryName(targetWorkingCopyPath);
        var diagramTarget = !string.IsNullOrEmpty(targetRemoteUrl)
            ? $"{targetRemoteUrl}@HEAD"
            : AppendPegIfNeeded(targetWorkingCopyPath);

        // 5. Query `svn mergeinfo SOURCE TARGET` ancestry diagram to extract exact Youngest Common Ancestor (YCA)
        //    so `--stop-on-copy` when merging Trunk -> Branch stops strictly at the branch split revision (e.g. r73085)!
        var ycaDiagramTask = _executor.ExecuteAsync(
            ["mergeinfo", $"{effectiveSourceUrl}@HEAD", diagramTarget],
            workingDirectory: workDir,
            realmOrRepoUrl: effectiveSourceUrl,
            cancellationToken: ct);
        tasks.Add(ycaDiagramTask);

        if (!string.IsNullOrEmpty(targetRemoteUrl))
        {
            // 3. Remote target@HEAD mergeinfo (bypasses stale BASE revision in mixed-revision WC subdirectories!)
            remoteMergeInfoCmdTask = _executor.ExecuteAsync(
                ["mergeinfo", "--show-revs", "merged", $"{effectiveSourceUrl}@HEAD", $"{targetRemoteUrl}@HEAD"],
                realmOrRepoUrl: effectiveSourceUrl,
                cancellationToken: ct);
            tasks.Add(remoteMergeInfoCmdTask);

            // 4. Remote target@HEAD explicit + inherited svn:mergeinfo properties (catches root-level merges across mismatched subpaths!)
            remotePropGetCmdTask = _executor.ExecuteAsync(
                ["propget", "svn:mergeinfo", "--xml", "--show-inherited-props", $"{targetRemoteUrl}@HEAD"],
                realmOrRepoUrl: targetRemoteUrl,
                cancellationToken: ct);
            tasks.Add(remotePropGetCmdTask);
        }

        await Task.WhenAll(tasks);

        lookup.YoungestCommonAncestorRev = ParseYoungestCommonAncestorFromDiagram(ycaDiagramTask.Result.StandardOutput);

        // Fallback if leaf subfolder was separately `svn mkdir`'d inside a copied branch (`E195016`): walk up parent URLs to locate branch YCA
        if (!lookup.YoungestCommonAncestorRev.HasValue &&
            !string.IsNullOrEmpty(targetRemoteUrl) &&
            !string.IsNullOrEmpty(srcInfo?.RepositoryRoot))
        {
            var repoRoot = srcInfo.RepositoryRoot.TrimEnd('/');
            var curSrc = effectiveSourceUrl;
            var curTgt = targetRemoteUrl;
            for (int depthStep = 0; depthStep < 3; depthStep++)
            {
                int ls = curSrc.LastIndexOf('/');
                int lt = curTgt.LastIndexOf('/');
                if (ls <= repoRoot.Length || lt <= repoRoot.Length) break;
                curSrc = curSrc[..ls];
                curTgt = curTgt[..lt];
                if (string.Equals(curSrc, curTgt, StringComparison.OrdinalIgnoreCase)) break;

                var parentDiag = await _executor.ExecuteAsync(
                    ["mergeinfo", $"{curSrc}@HEAD", $"{curTgt}@HEAD"],
                    realmOrRepoUrl: curSrc,
                    cancellationToken: ct);
                var parentYca = ParseYoungestCommonAncestorFromDiagram(parentDiag.StandardOutput);
                if (parentYca.HasValue)
                {
                    lookup.YoungestCommonAncestorRev = parentYca;
                    break;
                }
            }
        }

        ParseShowRevsOutputInto(tasks[0].Result, lookup);
        if (remoteMergeInfoCmdTask is not null)
            ParseShowRevsOutputInto(remoteMergeInfoCmdTask.Result, lookup);

        if (!string.IsNullOrEmpty(sourceRelPath))
        {
            ParseMergeInfoPropertyXmlInto(tasks[1].Result, sourceRelPath, lookup);
            if (remotePropGetCmdTask is not null)
                ParseMergeInfoPropertyXmlInto(remotePropGetCmdTask.Result, sourceRelPath, lookup);
        }

        return lookup;
    }

    public async Task<HashSet<long>> GetMergedRevisionSetAsync(
        string sourceBranchUrl,
        string targetWorkingCopyPath,
        CancellationToken ct = default)
    {
        var lookup = await GetMergedRevisionLookupAsync(sourceBranchUrl, targetWorkingCopyPath, ct);
        return lookup.ToExpandedHashSet();
    }

    private static void ParseShowRevsOutputInto(SvnCommandResult res, MergedRevisionLookup lookup)
    {
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.StandardOutput)) return;
        foreach (var line in res.StandardOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim().TrimStart('r');
            if (long.TryParse(trimmed, out long rev))
                lookup.AddSingle(rev);
        }
    }

    private static void ParseMergeInfoPropertyXmlInto(SvnCommandResult res, string sourceRelPath, MergedRevisionLookup lookup)
    {
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.StandardOutput)) return;
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(res.StandardOutput);
            foreach (var propEl in doc.Descendants().Where(e => e.Name.LocalName is "property" or "inherited_property"))
            {
                ParseRawMergeInfoTextInto(propEl.Value, sourceRelPath, lookup);
            }
        }
        catch
        {
            // Ignore malformed XML
        }
    }

    public static void ParseRawMergeInfoTextInto(string? rawMergeInfo, string sourceRelPath, MergedRevisionLookup lookup)
    {
        if (string.IsNullOrWhiteSpace(rawMergeInfo) || string.IsNullOrWhiteSpace(sourceRelPath)) return;
        var normSource = NormalizeRepoRelPath(sourceRelPath);

        foreach (var rawLine in rawMergeInfo.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            int colonIdx = line.LastIndexOf(':');
            if (colonIdx <= 0 || colonIdx >= line.Length - 1) continue;

            var rawPath = Uri.UnescapeDataString(line[..colonIdx].Trim());
            var normMergePath = NormalizeRepoRelPath(rawPath);

            // Match if mergeinfo entry is for exact same path OR an ancestor branch/root directory covering sourceRelPath
            bool matches = string.Equals(normMergePath, normSource, StringComparison.OrdinalIgnoreCase) ||
                           IsRepoAncestorPath(normMergePath, normSource);
            if (!matches) continue;

            var revListPart = line[(colonIdx + 1)..];
            foreach (var token in revListPart.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var clean = token.TrimEnd('*').TrimStart('r');
                int dash = clean.IndexOf('-');
                if (dash > 0 &&
                    long.TryParse(clean[..dash], out long s) &&
                    long.TryParse(clean[(dash + 1)..], out long e))
                {
                    lookup.AddRange(s, e);
                }
                else if (long.TryParse(clean, out long single))
                {
                    lookup.AddSingle(single);
                }
            }
        }
    }

    private static string ExtractNormalizedRepoRelPath(SvnInfo? info)
    {
        if (info is null) return string.Empty;
        if (!string.IsNullOrWhiteSpace(info.RelativeUrl))
        {
            var rel = info.RelativeUrl.Trim();
            if (rel.StartsWith('^')) rel = rel[1..];
            return NormalizeRepoRelPath(Uri.UnescapeDataString(rel));
        }
        if (!string.IsNullOrWhiteSpace(info.Url) &&
            !string.IsNullOrWhiteSpace(info.RepositoryRoot) &&
            info.Url.StartsWith(info.RepositoryRoot, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = Uri.UnescapeDataString(info.Url[info.RepositoryRoot.Length..]);
            return NormalizeRepoRelPath(suffix);
        }
        return string.Empty;
    }

    private static string NormalizeRepoRelPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var p = path.Trim().Replace('\\', '/');
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1) p = p.TrimEnd('/');
        return p;
    }

    private static bool IsRepoAncestorPath(string ancestor, string child)
    {
        if (ancestor == "/") return child.Length > 1 && child.StartsWith('/');
        return child.Length > ancestor.Length &&
               child.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase) &&
               child[ancestor.Length] == '/';
    }

    /// <summary>
    /// Locale-independent parser for `svn mergeinfo SOURCE TARGET` ASCII ancestry diagram:
    /// Extracts the first revision number on the numeric row directly above the `|    |` pipe connector row,
    /// which is always the Youngest Common Ancestor (YCA) revision regardless of UI language or SVN 1.8–1.15 version.
    /// </summary>
    public static long? ParseYoungestCommonAncestorFromDiagram(string? diagramOutput)
    {
        if (string.IsNullOrWhiteSpace(diagramOutput)) return null;
        var lines = diagramOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < lines.Length; i++)
        {
            var cur = lines[i];
            var next = lines[i + 1];
            if (!next.Contains('|')) continue;

            bool onlyPipesAndSpaces = true;
            foreach (char ch in next)
            {
                if (ch != '|' && ch != ' ')
                {
                    onlyPipesAndSpaces = false;
                    break;
                }
            }
            if (!onlyPipesAndSpaces) continue;

            var match = System.Text.RegularExpressions.Regex.Match(cur, @"^\s*(\d+)\b");
            if (match.Success && long.TryParse(match.Groups[1].Value, out long yca) && yca > 0)
                return yca;
        }
        return null;
    }

    /// <summary>
    /// Queries `svn mergeinfo` + inherited `svn:mergeinfo` + Youngest Common Ancestor (YCA) alongside `svn log`
    /// so Cherry-pick wizard distinguishes already-merged vs unmerged commits AND stops strictly at the branch divergence point
    /// in BOTH directions (`Branch -> Trunk` AND `Trunk -> Branch`) when <paramref name="stopOnCopy"/> is true.
    /// </summary>
    public async Task<IReadOnlyList<MergeCandidateRevision>> GetMergeCandidatesAsync(
        string sourceBranchUrl,
        string targetWorkingCopyPath,
        int limit = 100,
        CancellationToken ct = default,
        string startRev = "HEAD",
        string endRev = "1",
        bool stopOnCopy = true,
        MergedRevisionLookup? cachedMergedLookup = null)
    {
        var cleanSrc = sourceBranchUrl.Trim().TrimEnd('/');
        string? peg = IsRemoteUrl(cleanSrc) ? "HEAD" : null;
        var lookup = cachedMergedLookup ?? await GetMergedRevisionLookupAsync(cleanSrc, targetWorkingCopyPath, ct);

        long? minPostBranchRev = lookup.YoungestCommonAncestorRev is > 0
            ? lookup.YoungestCommonAncestorRev.Value + 1
            : null;

        string effectiveEndRev = endRev;
        if (stopOnCopy && minPostBranchRev.HasValue)
        {
            if (long.TryParse(startRev, out long numericStart) && numericStart < minPostBranchRev.Value)
                return [];

            effectiveEndRev = long.TryParse(endRev, out long numericEnd)
                ? Math.Max(numericEnd, minPostBranchRev.Value).ToString()
                : minPostBranchRev.Value.ToString();
        }

        var pageLogs = await GetLogAsync(
            cleanSrc,
            startRev: startRev,
            endRev: effectiveEndRev,
            limit: limit,
            stopOnCopy: stopOnCopy,
            ct: ct,
            pegRevision: peg);

        return pageLogs
            .Where(l => !stopOnCopy || !minPostBranchRev.HasValue || l.Revision >= minPostBranchRev.Value)
            .Select(l =>
            {
                bool isPreBranch = lookup.YoungestCommonAncestorRev.HasValue && l.Revision <= lookup.YoungestCommonAncestorRev.Value;
                return new MergeCandidateRevision(l, lookup.Contains(l.Revision), IsPreBranchBaseline: isPreBranch);
            })
            .ToList();
    }

    public static string FormatCompactRevisionRanges(IEnumerable<long> revisions)
    {
        var sorted = revisions.Distinct().OrderBy(r => r).ToList();
        if (sorted.Count == 0) return string.Empty;

        var parts = new List<string>();
        long rangeStart = sorted[0];
        long prev = sorted[0];

        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] == prev + 1)
            {
                prev = sorted[i];
            }
            else
            {
                parts.Add(rangeStart == prev ? $"{rangeStart}" : $"{rangeStart}-{prev}");
                rangeStart = prev = sorted[i];
            }
        }
        parts.Add(rangeStart == prev ? $"{rangeStart}" : $"{rangeStart}-{prev}");
        return string.Join(",", parts);
    }

    public Task<SvnCommandResult> MergeCherryPickAsync(
        string sourceBranchUrl,
        string targetWorkingCopyPath,
        IReadOnlyList<long> revisions,
        bool dryRun = false,
        bool recordOnly = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default,
        SvnDepth? depth = null,
        bool ignoreAncestry = false)
    {
        var compactSpec = FormatCompactRevisionRanges(revisions);
        return MergeRevisionSpecAsync(sourceBranchUrl, targetWorkingCopyPath, compactSpec, dryRun, recordOnly, depth, ignoreAncestry, progress, ct);
    }

    /// <summary>
    /// Executes range/cherry-pick merge using TortoiseSVN-style revision range specification
    /// (e.g. `4-7,9,11,15-HEAD`). Empty spec delegates to complete sync merge.
    /// </summary>
    public Task<SvnCommandResult> MergeRevisionSpecAsync(
        string sourceBranchUrl,
        string targetWorkingCopyPath,
        string revisionRangeSpec,
        bool dryRun = false,
        bool recordOnly = false,
        SvnDepth? depth = null,
        bool ignoreAncestry = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(revisionRangeSpec))
            return MergeCompleteSyncAsync(sourceBranchUrl, targetWorkingCopyPath, dryRun, recordOnly, progress, ct, depth, ignoreAncestry);

        var args = new List<string> { "merge" };
        foreach (var token in revisionRangeSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Strip optional @peg suffix if user pasted e.g. 15-HEAD@peg
            var atIdx = token.IndexOf('@');
            var clean = (atIdx > 0 ? token[..atIdx] : token).Trim().TrimStart('r');
            if (string.IsNullOrEmpty(clean)) continue;

            var dashIdx = clean.IndexOf('-');
            if (dashIdx > 0)
            {
                var left = clean[..dashIdx].Trim().TrimStart('r');
                var right = clean[(dashIdx + 1)..].Trim().TrimStart('r');
                if (long.TryParse(left, out long startRev) && startRev > 0)
                {
                    // TortoiseSVN "4-7" or "15-HEAD" is inclusive of revision 4 / 15, which translates to SVN `-r (start-1):end`
                    args.Add("-r");
                    args.Add($"{startRev - 1}:{right}");
                }
                else
                {
                    args.Add("-c");
                    args.Add(clean);
                }
            }
            else
            {
                args.Add("-c");
                args.Add(clean);
            }
        }

        if (dryRun) args.Add("--dry-run");
        if (recordOnly) args.Add("--record-only");
        if (ignoreAncestry) args.Add("--ignore-ancestry");
        if (depth.HasValue)
        {
            args.Add("--depth");
            args.Add(ToCliDepth(depth.Value));
        }
        args.Add(AppendPegIfNeeded(sourceBranchUrl));
        args.Add(AppendPegIfNeeded(targetWorkingCopyPath));

        return _executor.ExecuteAsync(args, workingDirectory: targetWorkingCopyPath, realmOrRepoUrl: sourceBranchUrl, progress: progress, cancellationToken: ct);
    }

    public Task<SvnCommandResult> MergeTwoTreesAsync(
        string fromUrl,
        string fromRev,
        string toUrl,
        string toRev,
        string targetWorkingCopyPath,
        bool dryRun = false,
        bool recordOnly = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default,
        SvnDepth? depth = null,
        bool ignoreAncestry = false)
    {
        var args = new List<string> { "merge" };
        if (dryRun) args.Add("--dry-run");
        if (recordOnly) args.Add("--record-only");
        if (ignoreAncestry) args.Add("--ignore-ancestry");
        if (depth.HasValue)
        {
            args.Add("--depth");
            args.Add(ToCliDepth(depth.Value));
        }
        var rFrom = string.IsNullOrWhiteSpace(fromRev) ? "HEAD" : fromRev.Trim().TrimStart('r');
        var rTo = string.IsNullOrWhiteSpace(toRev) ? "HEAD" : toRev.Trim().TrimStart('r');
        args.Add($"{fromUrl.TrimEnd('@')}@{rFrom}");
        args.Add($"{toUrl.TrimEnd('@')}@{rTo}");
        args.Add(AppendPegIfNeeded(targetWorkingCopyPath));

        return _executor.ExecuteAsync(args, workingDirectory: targetWorkingCopyPath, realmOrRepoUrl: fromUrl, progress: progress, cancellationToken: ct);
    }

    public Task<SvnCommandResult> MergeCompleteSyncAsync(
        string sourceBranchUrl,
        string targetWorkingCopyPath,
        bool dryRun = false,
        bool recordOnly = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default,
        SvnDepth? depth = null,
        bool ignoreAncestry = false)
    {
        var args = new List<string> { "merge" };
        if (dryRun) args.Add("--dry-run");
        if (recordOnly) args.Add("--record-only");
        if (ignoreAncestry) args.Add("--ignore-ancestry");
        if (depth.HasValue)
        {
            args.Add("--depth");
            args.Add(ToCliDepth(depth.Value));
        }
        args.Add(AppendPegIfNeeded(sourceBranchUrl));
        args.Add(AppendPegIfNeeded(targetWorkingCopyPath));

        return _executor.ExecuteAsync(args, workingDirectory: targetWorkingCopyPath, realmOrRepoUrl: sourceBranchUrl, progress: progress, cancellationToken: ct);
    }

    /// <summary>
    /// Repairs broken SVN rename/copy history when user moved/copied a file directly in OS file manager or IDE (FR-03-05).
    /// Preserves 100% of any new edits made in <paramref name="unversionedNewPath"/>!
    /// </summary>
    public async Task<SvnCommandResult> RepairMoveOrCopyAsync(
        string missingOrTrackedOldPath,
        string unversionedNewPath,
        bool isCopy = false,
        CancellationToken ct = default)
    {
        var normalizedNew = PathNormalizer.EnsureDiskNameNormalizedNfc(unversionedNewPath);
        var tempHold = Path.Combine(Path.GetTempPath(), $"xsvn_repair_{Guid.NewGuid():N}");

        // Stash the user's edited new file safely
        File.Move(normalizedNew, tempHold);
        try
        {
            var workDir = Path.GetDirectoryName(missingOrTrackedOldPath) ?? Environment.CurrentDirectory;
            if (!isCopy && !File.Exists(missingOrTrackedOldPath))
            {
                // Restore missing old file from WC pristine so `svn move` succeeds cleanly
                var revOld = await _executor.ExecuteAsync(["revert", AppendPegIfNeeded(missingOrTrackedOldPath)], workingDirectory: workDir, cancellationToken: ct);
                if (!revOld.IsSuccess)
                {
                    File.Move(tempHold, normalizedNew, overwrite: true);
                    return revOld;
                }
            }

            var opRes = await _executor.ExecuteAsync(
                [isCopy ? "copy" : "move", "--parents", AppendPegIfNeeded(missingOrTrackedOldPath), AppendPegIfNeeded(normalizedNew)],
                workingDirectory: workDir,
                cancellationToken: ct);

            // Overlay the user's actual edited file content back onto the newly tracked destination!
            File.Copy(tempHold, normalizedNew, overwrite: true);
            return opRes;
        }
        finally
        {
            TryDeleteTempFile(tempHold);
        }
    }

    public Task<SvnCommandResult> MoveOrCopyInWorkingCopyAsync(
        IReadOnlyList<string> sourcePaths,
        string destinationDirOrFile,
        bool isMove,
        CancellationToken ct = default)
    {
        var args = new List<string> { isMove ? "move" : "copy", "--parents" };
        args.AddRange(sourcePaths.Select(p => AppendPegIfNeeded(p)));
        args.Add(AppendPegIfNeeded(destinationDirOrFile));
        var workDir = Path.GetDirectoryName(destinationDirOrFile) ?? destinationDirOrFile;
        return _executor.ExecuteAsync(args, workingDirectory: workDir, cancellationToken: ct);
    }

    // --- Module 4 (P1/P2 Complete Suite): Changelists, Compare Revisions, Relocate/Upgrade/Unversion/FSFS, Revprop Edit ---

    public Task<SvnCommandResult> SetChangelistAsync(
        IReadOnlyList<string> filePaths,
        string? changelistName,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        if (filePaths.Count == 0)
            return Task.FromResult(new SvnCommandResult(0, string.Empty, string.Empty, 0));

        var args = new List<string> { "changelist" };
        if (string.IsNullOrWhiteSpace(changelistName))
            args.Add("--remove");
        else
            args.Add(changelistName.Trim());

        args.AddRange(filePaths.Select(p => AppendPegIfNeeded(p)));
        var workDir = workingDirectory ?? Path.GetDirectoryName(filePaths[0]);
        return _executor.ExecuteAsync(args, workingDirectory: workDir, cancellationToken: ct);
    }

    public async Task<IReadOnlyList<SvnDiffSummaryItem>> CompareRevisionsSummarizeAsync(
        string target1PathOrUrl,
        string rev1,
        string? target2PathOrUrl = null,
        string rev2 = "HEAD",
        CancellationToken ct = default)
    {
        var args = new List<string> { "diff", "--summarize", "--xml" };
        if (string.IsNullOrWhiteSpace(target2PathOrUrl) || string.Equals(target1PathOrUrl, target2PathOrUrl, StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-r");
            args.Add($"{rev1}:{rev2}");
            args.Add(AppendPegIfNeeded(EnsureUrlEncodedIfRemote(target1PathOrUrl), rev2));
        }
        else
        {
            args.Add($"{EnsureUrlEncodedIfRemote(target1PathOrUrl)}@{rev1}");
            args.Add($"{EnsureUrlEncodedIfRemote(target2PathOrUrl)}@{rev2}");
        }

        var workDir = !IsRemoteUrl(target1PathOrUrl) && Directory.Exists(target1PathOrUrl)
            ? target1PathOrUrl
            : null;
        var res = await _executor.ExecuteAsync(args, workingDirectory: workDir, realmOrRepoUrl: target1PathOrUrl, cancellationToken: ct);
        if (!res.IsSuccess)
            throw new InvalidOperationException($"版本差异对比失败: {res.StandardError}");

        return SvnXmlParsers.ParseDiffSummarizeXml(res.StandardOutput);
    }

    public async Task<int> ExportDiffSummaryPackageAsync(
        string baseTargetPathOrUrl,
        string targetRevision,
        IReadOnlyList<SvnDiffSummaryItem> summaryItems,
        string outputDirectory,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var info = await GetInfoAsync(baseTargetPathOrUrl, targetRevision, ct);
        var rootPrefix = (info?.Url ?? baseTargetPathOrUrl).TrimEnd('/');

        int exported = 0;
        var deletedManifest = new List<string>();

        foreach (var item in summaryItems)
        {
            if (string.Equals(item.Kind, "dir", StringComparison.OrdinalIgnoreCase))
                continue;

            string relPath;
            if (IsRemoteUrl(item.PathOrUrl))
            {
                var unescapedItem = Uri.UnescapeDataString(item.PathOrUrl);
                var unescapedRoot = Uri.UnescapeDataString(rootPrefix);
                relPath = unescapedItem.StartsWith(unescapedRoot, StringComparison.OrdinalIgnoreCase)
                    ? unescapedItem[unescapedRoot.Length..].TrimStart('/')
                    : Path.GetFileName(unescapedItem);
            }
            else
            {
                relPath = Directory.Exists(baseTargetPathOrUrl)
                    ? Path.GetRelativePath(baseTargetPathOrUrl, item.PathOrUrl)
                    : Path.GetFileName(item.PathOrUrl);
            }

            if (string.Equals(item.ItemStatus, "deleted", StringComparison.OrdinalIgnoreCase))
            {
                deletedManifest.Add(relPath.Replace('\\', '/'));
                continue;
            }

            var dstFile = Path.Combine(outputDirectory, relPath.Replace('/', Path.DirectorySeparatorChar));
            var (ok, _) = await ExportFileAtRevisionAsync(item.PathOrUrl, targetRevision, dstFile, targetRevision, ct);
            if (ok) exported++;
        }

        if (deletedManifest.Count > 0)
        {
            await File.WriteAllLinesAsync(
                Path.Combine(outputDirectory, "deleted_files.txt"),
                deletedManifest,
                new UTF8Encoding(false),
                ct);
        }

        return exported;
    }

    public Task<SvnCommandResult> RelocateAsync(
        string workingCopyPath,
        string fromUrlPrefix,
        string toUrlPrefix,
        bool ignoreExternals = false,
        CancellationToken ct = default)
    {
        var args = new List<string> { "relocate" };
        if (ignoreExternals) args.Add("--ignore-externals");
        args.Add(fromUrlPrefix.Trim());
        args.Add(toUrlPrefix.Trim());
        args.Add(Path.GetFullPath(workingCopyPath));
        return _executor.ExecuteAsync(args, workingDirectory: workingCopyPath, realmOrRepoUrl: toUrlPrefix, cancellationToken: ct);
    }

    public Task<SvnCommandResult> UpgradeWorkingCopyAsync(string workingCopyPath, CancellationToken ct = default)
        => _executor.ExecuteAsync(["upgrade", Path.GetFullPath(workingCopyPath)], workingDirectory: workingCopyPath, cancellationToken: ct);

    public int UnversionWorkingCopy(string workingCopyPath, bool backupDotSvnToTrash = true)
    {
        var fullWc = Path.GetFullPath(workingCopyPath);
        if (!Directory.Exists(fullWc)) return 0;

        var dotSvnDirs = Directory.EnumerateDirectories(fullWc, ".svn", SearchOption.AllDirectories)
            .Append(Path.Combine(fullWc, ".svn"))
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        int removed = 0;
        foreach (var svnDir in dotSvnDirs)
        {
            // Clear read-only attributes inside `.svn/pristine` before deletion/move
            foreach (var f in Directory.EnumerateFiles(svnDir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }

            if (backupDotSvnToTrash)
                TrashService.BackupOrTrash(svnDir, keepSourceForSvnRevert: false);
            else
                Directory.Delete(svnDir, recursive: true);

            removed++;
        }

        return removed;
    }

    public async Task<(bool Success, string RepoFileUri, string Message)> CreateLocalFsfsRepositoryAsync(
        string targetRepoDirectory,
        bool createStandardTrunkBranchesTags = true,
        CancellationToken ct = default)
    {
        var fullDir = Path.GetFullPath(targetRepoDirectory);
        Directory.CreateDirectory(fullDir);

        var psi = new System.Diagnostics.ProcessStartInfo("svnadmin")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("create");
        psi.ArgumentList.Add("--fs-type");
        psi.ArgumentList.Add("fsfs");
        psi.ArgumentList.Add(fullDir);
        ShellEnvHelper.EnsureEnvironmentHydrated();

        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc is null)
            return (false, string.Empty, "无法启动 svnadmin 命令。");

        var err = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
            return (false, string.Empty, $"svnadmin create 失败: {err}");

        var fileUri = new Uri(fullDir.EndsWith(Path.DirectorySeparatorChar) ? fullDir : fullDir + Path.DirectorySeparatorChar).AbsoluteUri.TrimEnd('/');
        if (createStandardTrunkBranchesTags)
        {
            var mkRes = await _executor.ExecuteAsync(
                ["mkdir", "--parents", "-m", "Initialize standard trunk/branches/tags layout",
                 $"{fileUri}/trunk", $"{fileUri}/branches", $"{fileUri}/tags"],
                cancellationToken: ct);
            if (!mkRes.IsSuccess)
                return (true, fileUri, $"仓库已创建 ({fileUri})，但初始化目录失败: {mkRes.StandardError}");
        }

        _config.AddRecentRepositoryUrl(fileUri);
        return (true, fileUri, $"本地 FSFS 仓库已成功创建！\nURL: {fileUri}");
    }

    public async Task<SvnCommandResult> ExportCleanTreeAsync(
        string sourcePathOrUrl,
        string destinationDirectory,
        string revision = "HEAD",
        bool includeUnversioned = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var rev = string.IsNullOrWhiteSpace(revision) ? "HEAD" : revision;
        var args = new List<string>
        {
            "export",
            "--force",
            "-r", rev,
            AppendPegIfNeeded(EnsureUrlEncodedIfRemote(sourcePathOrUrl), IsRemoteUrl(sourcePathOrUrl) ? rev : null),
            AppendPegIfNeeded(Path.GetFullPath(destinationDirectory))
        };

        var res = await _executor.ExecuteAsync(args, realmOrRepoUrl: sourcePathOrUrl, progress: progress, cancellationToken: ct);
        if (res.IsSuccess && includeUnversioned && !IsRemoteUrl(sourcePathOrUrl) && Directory.Exists(sourcePathOrUrl))
        {
            var statuses = await GetStatusAsync(sourcePathOrUrl, includeUnversioned: true, includeIgnored: false, ct: ct);
            foreach (var u in statuses.Where(s => s.ItemStatus == SvnItemStatus.Unversioned && File.Exists(s.FullPath)))
            {
                var dst = Path.Combine(destinationDirectory, u.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(u.FullPath, dst, overwrite: true);
            }
        }

        return res;
    }

    public async Task<SvnCommandResult> InPlaceImportAsync(
        string localDirectory,
        string targetRemoteUrl,
        string commitMessage,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken ct = default)
    {
        var fullLocal = Path.GetFullPath(localDirectory);
        await MakeRemoteDirAsync(targetRemoteUrl, commitMessage, ct);

        var coRes = await _executor.ExecuteAsync(
            ["checkout", "--force", targetRemoteUrl, fullLocal],
            workingDirectory: fullLocal,
            realmOrRepoUrl: targetRemoteUrl,
            progress: progress,
            cancellationToken: ct);
        if (!coRes.IsSuccess) return coRes;

        var topItems = Directory.EnumerateFileSystemEntries(fullLocal)
            .Where(p => !string.Equals(Path.GetFileName(p), ".svn", StringComparison.OrdinalIgnoreCase) && !PathNormalizer.IsSystemJunk(p))
            .ToList();

        if (topItems.Count > 0)
        {
            var addRes = await AddAsync(topItems, fullLocal, ct);
            if (!addRes.IsSuccess) return addRes;
        }

        var msgFile = Path.Combine(Path.GetTempPath(), $"xsvn_inimp_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(msgFile, commitMessage, new UTF8Encoding(false), ct);
            var ciRes = await _executor.ExecuteAsync(
                ["commit", "-F", msgFile, "--encoding", "UTF-8", fullLocal],
                workingDirectory: fullLocal,
                realmOrRepoUrl: targetRemoteUrl,
                progress: progress,
                cancellationToken: ct);
            if (ciRes.IsSuccess)
                _config.RegisterWorkingCopy(fullLocal, targetRemoteUrl);
            return ciRes;
        }
        finally
        {
            TryDeleteTempFile(msgFile);
        }
    }

    public async Task<SvnCommandResult> EditRevisionPropertyAsync(
        string pathOrUrl,
        long revision,
        string propName,
        string newValue,
        CancellationToken ct = default)
    {
        var valFile = Path.Combine(Path.GetTempPath(), $"xsvn_revprop_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(valFile, newValue, new UTF8Encoding(false), ct);
            return await _executor.ExecuteAsync(
                ["propset", "--revprop", "-r", revision.ToString(), propName, "-F", valFile, AppendPegIfNeeded(pathOrUrl)],
                realmOrRepoUrl: pathOrUrl,
                cancellationToken: ct);
        }
        finally
        {
            TryDeleteTempFile(valFile);
        }
    }

    private static string ToCliDepth(SvnDepth depth) => depth switch
    {
        SvnDepth.Infinity => "infinity",
        SvnDepth.Immediates => "immediates",
        SvnDepth.Files => "files",
        SvnDepth.Empty => "empty",
        _ => "infinity"
    };

    /// <summary>
    /// Escapes filenames containing `@` (e.g. `icon@2x.png` on macOS/iOS!) by appending a trailing `@` or `@pegRev`.
    /// </summary>
    private static string AppendPegIfNeeded(string pathOrUrl, string? pegRev = null)
    {
        bool hasAtInTarget;
        if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "svn" or "svn+ssh" or "file")
        {
            hasAtInTarget = uri.AbsolutePath.Contains('@') || uri.AbsolutePath.Contains("%40", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            hasAtInTarget = pathOrUrl.Contains('@');
        }

        if (!hasAtInTarget) return pathOrUrl;
        if (!string.IsNullOrEmpty(pegRev))
            return $"{pathOrUrl}@{pegRev}";
        return pathOrUrl.EndsWith('@') ? pathOrUrl : $"{pathOrUrl}@";
    }

    private static bool IsProbablyBinaryFile(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            var buf = new byte[Math.Min(4096, (int)fs.Length)];
            int read = fs.Read(buf, 0, buf.Length);
            for (int i = 0; i < read; i++)
            {
                if (buf[i] == 0) return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteTempFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
