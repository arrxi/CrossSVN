using System.Text;
using System.Text.Json;
using CrossSvn.Core.Engine;

namespace CrossSvn.Core.Platform;

public sealed record SemanticClipboardState(
    IReadOnlyList<string> SourcePaths,
    DateTimeOffset MarkedAt);

/// <summary>
/// Cross-platform SVN Semantic Clipboard replacing Windows-only Right-Drag Menu on macOS & Linux (PRD Section 3 & FR-01-05).
/// </summary>
public sealed class SemanticClipboardService
{
    private readonly string _clipboardFile;

    public SemanticClipboardService(string? configDir = null)
    {
        var dir = configDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".crosssvn");
        Directory.CreateDirectory(dir);
        _clipboardFile = Path.Combine(dir, "semantic_clipboard.json");
    }

    public void MarkSources(IReadOnlyList<string> paths)
    {
        var state = new SemanticClipboardState(paths.Select(Path.GetFullPath).ToList(), DateTimeOffset.Now);
        File.WriteAllText(_clipboardFile, JsonSerializer.Serialize(state), Encoding.UTF8);
    }

    public SemanticClipboardState? GetMarkedSources()
    {
        if (!File.Exists(_clipboardFile)) return null;
        try
        {
            return JsonSerializer.Deserialize<SemanticClipboardState>(File.ReadAllText(_clipboardFile, Encoding.UTF8));
        }
        catch
        {
            return null;
        }
    }

    public void Clear()
    {
        try { if (File.Exists(_clipboardFile)) File.Delete(_clipboardFile); } catch { }
    }

    public async Task<SvnCommandResult> PasteIntoAsync(
        SvnClientService svn,
        string targetDirectory,
        bool isMove,
        string? renameSingleTo = null,
        CancellationToken ct = default)
    {
        var state = GetMarkedSources();
        if (state is null || state.SourcePaths.Count == 0)
            throw new InvalidOperationException("SVN 语义剪贴板为空，请先在源路径执行「标记为移动/复制源」。");

        string dest = !string.IsNullOrWhiteSpace(renameSingleTo) && state.SourcePaths.Count == 1
            ? Path.Combine(targetDirectory, renameSingleTo.Trim())
            : targetDirectory;

        var res = await svn.MoveOrCopyInWorkingCopyAsync(state.SourcePaths, dest, isMove, ct);
        if (res.IsSuccess && isMove)
            Clear();
        return res;
    }
}
