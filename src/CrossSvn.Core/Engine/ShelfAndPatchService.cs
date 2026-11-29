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
    public string Description { get; set; } = string.Empty;
    public string WorkingCopyPath { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public List<ShelvedFileRecord> Files { get; set; } = [];
}

/// <summary>
/// Shelving & Unified Diff Patch Manager (FR-03-08 P2).
/// Stores lossless snapshots (Unified `.patch` + full binary/text payload files) so both code and binary assets
/// can be shelved/unshelved reliably across Subversion 1.14 and 1.15.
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

    public IReadOnlyList<ShelfManifest> ListShelves(string workingCopyPath)
    {
        var wcShelfDir = GetWorkingCopyShelvesDir(workingCopyPath);
        if (!Directory.Exists(wcShelfDir)) return [];

        var list = new List<ShelfManifest>();
        foreach (var dir in Directory.EnumerateDirectories(wcShelfDir))
        {
            var manifestFile = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestFile)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<ShelfManifest>(File.ReadAllText(manifestFile, Encoding.UTF8), JsonOpts);
                if (m is not null) list.Add(m);
            }
            catch
            {
                // Ignore corrupted shelf directory
            }
        }

        return list.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public string GetShelfPatchPreview(string workingCopyPath, string shelfName)
    {
        var patchFile = Path.Combine(GetShelfDir(workingCopyPath, shelfName), "changes.patch");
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
        if (Directory.Exists(shelfDir))
            Directory.Delete(shelfDir, recursive: true);

        var payloadRoot = Path.Combine(shelfDir, "files");
        Directory.CreateDirectory(payloadRoot);

        var manifest = new ShelfManifest
        {
            Name = safeName,
            Description = description.Trim(),
            WorkingCopyPath = fullWc,
            CreatedAt = DateTimeOffset.Now
        };

        // 1. Save standard Unified Diff patch for code inspection & sharing
        var patchText = await CreateUnifiedPatchAsync(fullWc, selectedItems.Select(i => i.FullPath).ToList(), ct);
        await File.WriteAllTextAsync(Path.Combine(shelfDir, "changes.patch"), patchText, new UTF8Encoding(false), ct);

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
            Path.Combine(shelfDir, "manifest.json"),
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

    public async Task<int> UnshelveAsync(
        string workingCopyPath,
        string shelfName,
        bool keepShelfSnapshot = false,
        CancellationToken ct = default)
    {
        var fullWc = Path.GetFullPath(workingCopyPath);
        var shelfDir = GetShelfDir(fullWc, shelfName);
        var manifestPath = Path.Combine(shelfDir, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"未找到搁置快照: {shelfName}");

        var manifest = JsonSerializer.Deserialize<ShelfManifest>(
            await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct), JsonOpts)
            ?? throw new InvalidOperationException("搁置元数据损坏。");

        var payloadRoot = Path.Combine(shelfDir, "files");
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
            DeleteShelf(fullWc, shelfName);

        return restoredCount;
    }

    public void DeleteShelf(string workingCopyPath, string shelfName)
    {
        var shelfDir = GetShelfDir(workingCopyPath, shelfName);
        if (Directory.Exists(shelfDir))
            Directory.Delete(shelfDir, recursive: true);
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
