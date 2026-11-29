namespace CrossSvn.Core.Models;

/// <summary>
/// 6 core shell overlay badges ordered from lowest to highest priority (FR-01-02).
/// </summary>
public enum SvnBadgeState
{
    None = 0,
    Normal = 1,
    NeedsLock = 2,
    Locked = 3,
    Added = 4,
    DeletedOrMissing = 5,
    Modified = 6,
    Conflicted = 7
}

public enum SvnItemStatus
{
    Normal,
    Modified,
    Added,
    Deleted,
    Replaced,
    Missing,
    Unversioned,
    Ignored,
    Conflicted,
    Obstructed,
    External,
    Incomplete,
    None
}

public enum SvnDepth
{
    Infinity,
    Immediates,
    Files,
    Empty
}

public enum CacheRunMode
{
    RealtimeDaemon = 0,
    CurrentDirectoryOnly = 1,
    BadgesDisabled = 2
}

public enum ConflictKind
{
    Text,
    Binary,
    Property,
    Tree
}

public enum ConflictResolutionAccept
{
    Working,
    Base,
    MineFull,
    TheirsFull,
    MineConflict,
    TheirsConflict
}

public sealed record SvnStatusEntry
{
    public required string FullPath { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public SvnItemStatus ItemStatus { get; init; } = SvnItemStatus.Normal;
    public SvnItemStatus PropsStatus { get; init; } = SvnItemStatus.None;
    public SvnItemStatus RemoteItemStatus { get; init; } = SvnItemStatus.None;
    public SvnItemStatus RemotePropsStatus { get; init; } = SvnItemStatus.None;
    public long? Revision { get; init; }
    public long? CommitRevision { get; init; }
    public string? CommitAuthor { get; init; }
    public DateTimeOffset? CommitDate { get; init; }
    public bool IsSwitched { get; init; }
    public bool IsWcLocked { get; init; }
    public bool IsCopied { get; init; }
    public bool IsTreeConflicted { get; init; }
    public bool IsLockedLocal { get; init; }
    public string? LockOwner { get; init; }
    public string? LockComment { get; init; }
    public string? RemoteLockOwner { get; init; }
    public bool NeedsLock { get; init; }
    public string? Changelist { get; init; }
    public bool IsMacOsPackage { get; init; }
    public bool IsSystemJunk { get; init; }

    public string Extension => Path.GetExtension(FullPath).ToLowerInvariant();

    public bool HasAnyConflict =>
        ItemStatus == SvnItemStatus.Conflicted ||
        PropsStatus == SvnItemStatus.Conflicted ||
        IsTreeConflicted;

    public bool HasRemoteChange =>
        RemoteItemStatus is not SvnItemStatus.None and not SvnItemStatus.Normal ||
        RemotePropsStatus is not SvnItemStatus.None and not SvnItemStatus.Normal ||
        !string.IsNullOrEmpty(RemoteLockOwner);

    public SvnBadgeState ToBadgeState()
    {
        if (HasAnyConflict) return SvnBadgeState.Conflicted;
        if (ItemStatus is SvnItemStatus.Modified or SvnItemStatus.Replaced || PropsStatus == SvnItemStatus.Modified)
            return SvnBadgeState.Modified;
        if (ItemStatus is SvnItemStatus.Deleted or SvnItemStatus.Missing)
            return SvnBadgeState.DeletedOrMissing;
        if (ItemStatus == SvnItemStatus.Added)
            return SvnBadgeState.Added;
        if (IsLockedLocal)
            return SvnBadgeState.Locked;
        if (NeedsLock && ItemStatus == SvnItemStatus.Normal)
            return SvnBadgeState.NeedsLock;
        if (ItemStatus == SvnItemStatus.Normal)
            return SvnBadgeState.Normal;
        return SvnBadgeState.None;
    }
}

public sealed record SvnInfo
{
    public required string Path { get; init; }
    public required string Url { get; init; }
    public string RelativeUrl { get; init; } = string.Empty;
    public required string RepositoryRoot { get; init; }
    public string RepositoryUuid { get; init; } = string.Empty;
    public long Revision { get; init; }
    public string NodeKind { get; init; } = "dir";
    public string Schedule { get; init; } = "normal";
    public string Depth { get; init; } = "infinity";
    public string? WorkingCopyRoot { get; init; }
    public string? LastChangedAuthor { get; init; }
    public long? LastChangedRev { get; init; }
    public DateTimeOffset? LastChangedDate { get; init; }
    public string? LockOwner { get; init; }
    public string? LockComment { get; init; }
    public string? ConflictPrevBaseFile { get; init; }
    public string? ConflictCurBaseFile { get; init; }
    public string? ConflictWorkingFile { get; init; }
    public string? ConflictRejectFile { get; init; }
    public string? ConflictOperation { get; init; }
    public string? TreeConflictDetails { get; init; }
}

public sealed record SvnChangedPath(
    string Action,
    string Path,
    string Kind,
    string? CopyFromPath = null,
    long? CopyFromRevision = null);

public sealed record SvnLogEntry(
    long Revision,
    string Author,
    DateTimeOffset Date,
    string Message,
    IReadOnlyList<SvnChangedPath> ChangedPaths);

public sealed record SvnRepoEntry
{
    public required string Name { get; init; }
    public required string FullUrl { get; init; }
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public long Revision { get; init; }
    public string Author { get; init; } = string.Empty;
    public DateTimeOffset? Date { get; init; }
    public string? LockOwner { get; init; }
    public string? LockComment { get; init; }
}

public sealed record SvnProgressEvent
{
    public required string Action { get; init; }
    public string Path { get; init; } = string.Empty;
    public required string RawLine { get; init; }
    public long CumulativeBytes { get; init; }
    public double TransferRateBytesPerSec { get; init; }
    public bool IsConflict { get; init; }
    public bool IsError { get; init; }
    public bool IsBandwidthTickOnly { get; init; }
}

public sealed record SvnConflictItem
{
    public required string FullPath { get; init; }
    public ConflictKind Kind { get; init; }
    public long LocalFileSize { get; init; }
    public DateTimeOffset? LocalModifiedTime { get; init; }
    public long? RemoteFileSize { get; init; }
    public string? BaseFile { get; init; }
    public string? MineFile { get; init; }
    public string? TheirsFile { get; init; }
    public string? RemoteAuthor { get; init; }
    public long? RemoteRevision { get; init; }
    public string? RemoteCommitMessage { get; init; }
    public string? ConflictOperation { get; init; }
    public string? TreeConflictDescription { get; init; }
    public bool IsImageAsset { get; init; }
}

public sealed record TsvnFolderRules
{
    public int LogMinSize { get; init; }
    public string? LogTemplate { get; init; }
    public int LockMsgMinSize { get; init; }
    public string? BugtraqMessage { get; init; }
    public string? BugtraqUrl { get; init; }
    public string? BugtraqLogRegex { get; init; }
    public bool BugtraqWarnIfNoIssue { get; init; }
    public string? WebViewerRevisionUrl { get; init; }
    public string? WebViewerPathRevisionUrl { get; init; }
}

public sealed record PreCommitWarning(
    string Code,
    string FilePath,
    string Message,
    bool IsBlocking,
    bool CanAutoFix);

public sealed record CommandLogRecord(
    DateTimeOffset Timestamp,
    string RedactedArguments,
    string WorkingDirectory,
    int ExitCode,
    long ElapsedMilliseconds,
    string StdErrSummary);
