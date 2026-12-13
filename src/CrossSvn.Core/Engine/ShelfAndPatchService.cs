using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;

namespace CrossSvn.Core.Engine;

public sealed class ShelvedFileRecord
{
    public string RelativePath { get; set; } = string.Empty;
    public SvnItemStatus ItemStatus { get; set; } = SvnItemStatus.Modified;
    public bool HasFileSnapshot { get; set; }
    public string? Changelist { get; set; }
}

public sealed class ShelfManifest
{
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public string Description { get; set; } = string.Empty;
    public string WorkingCopyPath { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public List<ShelvedFileRecord> Files { get; set; } = [];

    [JsonIgnore]
    public string VersionDisplayLabel => $"版本 {Version} - {CreatedAt.LocalDateTime:yyyy/M/d H:mm:ss}";
}

/// <summary>
/// Multi-version Shelving Snapshots &amp; Unified Diff Patch Manager (FR-03-08 P2).
/// Stores lossless versioned snapshots (`v1/`, `v2/`, ...) with both Unified `.patch` and full binary/text
/// payload files so code and binary assets can be shelved/unshelved reliably across Subversion 1.14 and 1.15.
/// </summary>
public sealed class ShelfAndPatchService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SvnClientService _svn;
    private readonly string _shelvesRootDir;

    public ShelfAndPatchService(SvnClientService svn, string? customBaseDir = null)
    {
        _svn = svn;
        var baseDir = customBaseDir ?? _svn.Config.ConfigDirectory;
        _shelvesRootDir = Path.Combine(baseDir, "shelves");
        Directory.CreateDirectory(_shelvesRootDir);
    }

    /// <summary>
    /// Lists the latest version manifest of every shelf in the working copy, newest first.
    /// </summary>
    public IReadOnlyList<ShelfManifest> ListShelves(string workingCopyPath)
    {
        var wcShelfDir = GetWorkingCopyShelvesDir(workingCopyPath);
        if (!Directory.Exists(wcShelfDir)) return [];

        var list = new List<ShelfManifest>();
        foreach (var dir in Directory.EnumerateDirectories(wcShelfDir))
        {
            var versions = ReadVersionsInShelfDir(dir);
            if (versions.Count > 0)
                list.Add(versions[^1]);
        }

        return list.OrderByDescending(s => s.CreatedAt).ToList();
    }

    /// <summary>
    /// Lists all distinct shelf names for the working copy, ordered by most recently updated first.
    /// </summary>
    public IReadOnlyList<string> ListShelfNames(string workingCopyPath)
        => ListShelves(workingCopyPath).Select(s => s.Name).ToList();

    /// <summary>
    /// Lists all versions of a specific shelf name, ordered ascending by Version (版本 1, 版本 2, ...).
    /// </summary>
    public IReadOnlyList<ShelfManifest> ListShelfVersions(string workingCopyPath, string shelfName)
    {
        var shelfDir = GetShelfDir(workingCopyPath, shelfName);
        if (!Directory.Exists(shelfDir)) return [];
        return ReadVersionsInShelfDir(shelfDir);
    }

    public string GetShelfPatchPreview(string workingCopyPath, string shelfName, int? version = null)
    {
        var verDir = ResolveVersionDir(workingCopyPath, shelfName, version);
        if (verDir is null) return string.Empty;
        var patchFile = Path.Combine(verDir, "changes.patch");
        return File.Exists(patchFile) ? SvnClientService.ReadTextSmartEncoding(patchFile) : string.Empty;
    }

    public async Task<ShelfManifest> CreateShelfAsync(
        string workingCopyPath,
        string shelfName,
        string description,
        IReadOnlyList<SvnStatusEntry> selectedItems,
        bool revertWorkingCopyAfterShelve = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(shelfName))
            throw new ArgumentException("搁置名称不能为空。");
        if (selectedItems.Count == 0)
            throw new ArgumentException("请至少勾选一项变更进行搁置。");

        var fullWc = Path.GetFullPath(workingCopyPath);
        var safeName = SanitizeShelfId(shelfName);
        var shelfDir = GetShelfDir(fullWc, safeName);
        Directory.CreateDirectory(shelfDir);

        // Migrate legacy flat v1 layout if present so creating v2 preserves v1
        var legacyManifest = Path.Combine(shelfDir, "manifest.json");
        if (File.Exists(legacyManifest))
        {
            var v1Dir = Path.Combine(shelfDir, "v1");
            if (!Directory.Exists(v1Dir))
            {
                Directory.CreateDirectory(v1Dir);
                File.Move(legacyManifest, Path.Combine(v1Dir, "manifest.json"));
                var legacyPatch = Path.Combine(shelfDir, "changes.patch");
                if (File.Exists(legacyPatch)) File.Move(legacyPatch, Path.Combine(v1Dir, "changes.patch"));
                var legacyFiles = Path.Combine(shelfDir, "files");
                if (Directory.Exists(legacyFiles)) Directory.Move(legacyFiles, Path.Combine(v1Dir, "files"));
            }
        }

        var existingVersions = ReadVersionsInShelfDir(shelfDir);
        int nextVersion = existingVersions.Count > 0 ? existingVersions.Max(v => v.Version) + 1 : 1;
        var versionDir = Path.Combine(shelfDir, $"v{nextVersion}");
        if (Directory.Exists(versionDir))
            Directory.Delete(versionDir, recursive: true);

        var payloadRoot = Path.Combine(versionDir, "files");
        Directory.CreateDirectory(payloadRoot);

        var manifest = new ShelfManifest
        {
            Name = shelfName.Trim(),
            Version = nextVersion,
            Description = description.Trim(),
            WorkingCopyPath = fullWc,
            CreatedAt = DateTimeOffset.Now
        };

        // 1. Save standard Unified Diff patch for code inspection & sharing
        var patchText = await CreateUnifiedPatchAsync(fullWc, selectedItems.Select(i => i.FullPath).ToList(), ct);
        await File.WriteAllTextAsync(Path.Combine(versionDir, "changes.patch"), patchText, new UTF8Encoding(false), ct);

        // 2. Copy exact file payloads (handles binary `.png`/`.xlsx` as well as added/unversioned files)
        foreach (var item in selectedItems)
        {
            var rel = Path.GetRelativePath(fullWc, item.FullPath);
            bool hasSnapshot = false;
            if (File.Exists(item.FullPath) && item.ItemStatus is not SvnItemStatus.Deleted and not SvnItemStatus.Missing)
            {
                var dst = Path.Combine(payloadRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                await using var srcStream = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                await using var dstStream = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
                await srcStream.CopyToAsync(dstStream, ct);
                hasSnapshot = true;
            }

            manifest.Files.Add(new ShelvedFileRecord
            {
                RelativePath = rel,
                ItemStatus = item.ItemStatus,
                HasFileSnapshot = hasSnapshot,
                Changelist = item.Changelist
            });
        }

        await File.WriteAllTextAsync(
            Path.Combine(versionDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, JsonOpts),
            new UTF8Encoding(false),
            ct);

        // 3. Optionally revert working copy to clean state
        if (revertWorkingCopyAfterShelve)
        {
            var tracked = selectedItems.Where(i => i.ItemStatus != SvnItemStatus.Unversioned).ToList();
            if (tracked.Count > 0)
            {
                await _svn.SafeRevertAsync(tracked, backupModifiedToTrash: true, ct: ct);
                // For `Added` items, `svn revert` unschedules them into Unversioned files — move those to Trash so WC is clean
                foreach (var added in tracked.Where(i => i.ItemStatus == SvnItemStatus.Added))
                {
                    if (File.Exists(added.FullPath))
                        TrashService.BackupOrTrash(added.FullPath, keepSourceForSvnRevert: false);
                }
            }

            foreach (var unver in selectedItems.Where(i => i.ItemStatus == SvnItemStatus.Unversioned))
            {
                if (File.Exists(unver.FullPath))
                    TrashService.BackupOrTrash(unver.FullPath, keepSourceForSvnRevert: false);
            }
        }

        return manifest;
    }

    public Task<int> UnshelveAsync(
        string workingCopyPath,
        string shelfName,
        bool keepShelfSnapshot = false,
        CancellationToken ct = default)
        => UnshelveAsync(workingCopyPath, shelfName, version: null, keepShelfSnapshot: keepShelfSnapshot, ct: ct);

    public async Task<int> UnshelveAsync(
        string workingCopyPath,
        string shelfName,
        int? version,
        bool keepShelfSnapshot = false,
        CancellationToken ct = default)
    {
        var fullWc = Path.GetFullPath(workingCopyPath);
        var verDir = ResolveVersionDir(fullWc, shelfName, version);
        if (verDir is null)
            throw new FileNotFoundException($"未找到搁置快照: {shelfName}");

        var manifestPath = Path.Combine(verDir, "manifest.json");
        var manifest = JsonSerializer.Deserialize<ShelfManifest>(
            await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct), JsonOpts)
            ?? throw new InvalidOperationException("搁置元数据损坏。");

        var payloadRoot = Path.Combine(verDir, "files");
        var toAdd = new List<string>();
        var toDelete = new List<string>();
        int restoredCount = 0;

        foreach (var rec in manifest.Files)
        {
            var targetPath = Path.Combine(fullWc, rec.RelativePath);
            if (rec.ItemStatus is SvnItemStatus.Deleted or SvnItemStatus.Missing)
            {
                toDelete.Add(targetPath);
                restoredCount++;
                continue;
            }

            var snapshotFile = Path.Combine(payloadRoot, rec.RelativePath);
            if (rec.HasFileSnapshot && File.Exists(snapshotFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                File.Copy(snapshotFile, targetPath, overwrite: true);
                if (rec.ItemStatus == SvnItemStatus.Added)
                    toAdd.Add(targetPath);
                restoredCount++;
            }
        }

        if (toAdd.Count > 0)
            await _svn.AddAsync(toAdd, fullWc, ct);
        if (toDelete.Count > 0)
            await _svn.DeleteAsync(toDelete, keepLocal: false, fullWc, ct);

        if (!keepShelfSnapshot)
            DeleteShelf(fullWc, shelfName, version);

        return restoredCount;
    }

    public void DeleteShelf(string workingCopyPath, string shelfName, int? version = null)
    {
        var shelfDir = GetShelfDir(workingCopyPath, shelfName);
        if (!Directory.Exists(shelfDir)) return;

        if (version.HasValue)
        {
            var verDir = Path.Combine(shelfDir, $"v{version.Value}");
            if (Directory.Exists(verDir))
                Directory.Delete(verDir, recursive: true);

            // Clean up legacy flat manifest if version 1 was deleted
            if (version.Value == 1 && File.Exists(Path.Combine(shelfDir, "manifest.json")))
            {
                Directory.Delete(shelfDir, recursive: true);
                return;
            }

            if (ReadVersionsInShelfDir(shelfDir).Count == 0 && Directory.Exists(shelfDir))
                Directory.Delete(shelfDir, recursive: true);
        }
        else
        {
            Directory.Delete(shelfDir, recursive: true);
        }
    }

    public async Task<string> CreateUnifiedPatchAsync(
        string workingCopyPath,
        IReadOnlyList<string>? specificPaths = null,
        CancellationToken ct = default)
    {
        var fullWc = Path.GetFullPath(workingCopyPath);
        var args = new List<string> { "diff" };
        if (specificPaths is { Count: > 0 })
        {
            foreach (var p in specificPaths)
                args.Add(p.Contains('@') ? $"{p}@" : p);
        }
        else
        {
            args.Add(fullWc);
        }

        var res = await _svn.Executor.ExecuteAsync(args, workingDirectory: fullWc, cancellationToken: ct);
        return res.StandardOutput;
    }

    public async Task<SvnCommandResult> ApplyUnifiedPatchAsync(
        string workingCopyPath,
        string patchFilePath,
        bool dryRun = false,
        int stripCount = 0,
        CancellationToken ct = default)
    {
        var fullWc = Path.GetFullPath(workingCopyPath);
        var args = new List<string> { "patch" };
        if (dryRun) args.Add("--dry-run");
        if (stripCount > 0)
        {
            args.Add("--strip");
            args.Add(stripCount.ToString());
        }
        args.Add(patchFilePath);
        args.Add(fullWc);

        return await _svn.Executor.ExecuteAsync(args, workingDirectory: fullWc, cancellationToken: ct);
    }

    private static List<ShelfManifest> ReadVersionsInShelfDir(string shelfDir)
    {
        var versions = new List<ShelfManifest>();

        // Versioned subdirectories: v1, v2, ...
        foreach (var sub in Directory.EnumerateDirectories(shelfDir, "v*"))
        {
            var mf = Path.Combine(sub, "manifest.json");
            if (!File.Exists(mf)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<ShelfManifest>(File.ReadAllText(mf, Encoding.UTF8), JsonOpts);
                if (m is not null)
                {
                    if (m.Version <= 0 && int.TryParse(Path.GetFileName(sub)[1..], out int parsedV))
                        m.Version = parsedV;
                    versions.Add(m);
                }
            }
            catch { }
        }

        // Backward-compatible legacy flat shelf directory
        var flatMf = Path.Combine(shelfDir, "manifest.json");
        if (File.Exists(flatMf))
        {
            try
            {
                var m = JsonSerializer.Deserialize<ShelfManifest>(File.ReadAllText(flatMf, Encoding.UTF8), JsonOpts);
                if (m is not null)
                {
                    if (m.Version <= 0) m.Version = 1;
                    versions.Add(m);
                }
            }
            catch { }
        }

        return versions.OrderBy(v => v.Version).ThenBy(v => v.CreatedAt).ToList();
    }

    private string? ResolveVersionDir(string workingCopyPath, string shelfName, int? version)
    {
        var shelfDir = GetShelfDir(workingCopyPath, shelfName);
        if (!Directory.Exists(shelfDir)) return null;

        if (version.HasValue)
        {
            var exact = Path.Combine(shelfDir, $"v{version.Value}");
            if (File.Exists(Path.Combine(exact, "manifest.json")))
                return exact;
            if (version.Value == 1 && File.Exists(Path.Combine(shelfDir, "manifest.json")))
                return shelfDir;
            return null;
        }

        // Latest version
        var versions = ReadVersionsInShelfDir(shelfDir);
        if (versions.Count == 0) return null;
        int latest = versions[^1].Version;
        var latestDir = Path.Combine(shelfDir, $"v{latest}");
        if (File.Exists(Path.Combine(latestDir, "manifest.json")))
            return latestDir;
        return File.Exists(Path.Combine(shelfDir, "manifest.json")) ? shelfDir : null;
    }

    private string GetWorkingCopyShelvesDir(string wcPath)
    {
        var full = Path.GetFullPath(wcPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..16];
        return Path.Combine(_shelvesRootDir, hash);
    }

    private string GetShelfDir(string wcPath, string shelfName)
        => Path.Combine(GetWorkingCopyShelvesDir(wcPath), SanitizeShelfId(shelfName));

    private static string SanitizeShelfId(string raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in raw.Trim())
        {
            sb.Append(Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch);
        }
        return sb.Length > 0 ? sb.ToString() : "unnamed_shelf";
    }
}
