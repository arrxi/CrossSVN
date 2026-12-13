using System.Web;

namespace CrossSvn.Core.Cli;

public enum GuiCommandKind
{
    ControlCenter,
    Checkout,
    Update,
    Commit,
    Add,
    UndoAdd,
    Ignore,
    CheckModifications,
    ShowLog,
    RepoBrowser,
    Resolve,
    Cleanup,
    Revert,
    Diff,
    SelectDiffLeft,
    DiffWithLeft,
    GetLock,
    ReleaseLock,
    Properties,
    Blame,
    BranchTag,
    Switch,
    Merge,
    Shelve,
    Unshelve,
    CreatePatch,
    ApplyPatch,
    CompareRevisions,
    RevisionGraph,
    ProjectMonitor,
    RepoMaintenance,
    Settings,
    SetupWizard,
    UninstallWizard
}

public sealed record CliLaunchOptions
{
    public GuiCommandKind Command { get; init; } = GuiCommandKind.ControlCenter;
    public IReadOnlyList<string> Paths { get; init; } = [];
    public string? Url { get; init; }
    public string? Revision { get; init; }
    public string? Revision2 { get; init; }
    public int CloseOnEnd { get; init; }

    public string PrimaryPath => Paths.Count > 0 ? Paths[0] : Environment.CurrentDirectory;
}

/// <summary>
/// Parses standard `--command <cmd> --path "<p>"`, TortoiseSVN legacy `/command:commit /path:"p1*p2"`,
/// and `tsvncmd:` / `xsvncmd:` URI schemes (FR-08-04).
/// </summary>
public static class CliArgsParser
{
    public static CliLaunchOptions Parse(string[] args)
    {
        if (args.Length == 0)
            return new CliLaunchOptions();

        // Check URI protocol activation: tsvncmd:command:log?path=/Users/dev/proj&rev=100
        if (args.Length == 1 &&
            (args[0].StartsWith("tsvncmd:", StringComparison.OrdinalIgnoreCase) ||
             args[0].StartsWith("xsvncmd:", StringComparison.OrdinalIgnoreCase)))
        {
            return ParseUriCommand(args[0]);
        }

        string? cmdRaw = null;
        var paths = new List<string>();
        string? url = null;
        string? rev = null;
        string? rev2 = null;
        int closeOnEnd = 0;

        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];

            // TortoiseSVN `/key:value` format
            if (token.StartsWith('/') && token.Contains(':'))
            {
                var colonIdx = token.IndexOf(':');
                var key = token[1..colonIdx].ToLowerInvariant();
                var val = Unquote(token[(colonIdx + 1)..]);

                switch (key)
                {
                    case "command":
                        cmdRaw = val;
                        break;
                    case "path":
                        paths.AddRange(SplitMultiPaths(val));
                        break;
                    case "url":
                        url = val;
                        break;
                    case "rev":
                    case "startrev":
                        rev = val;
                        break;
                    case "endrev":
                        rev2 = val;
                        break;
                    case "closeonend":
                        int.TryParse(val, out closeOnEnd);
                        break;
                }
                continue;
            }

            // Modern `--key value` or `--key=value` format
            if (token.StartsWith("--", StringComparison.Ordinal) || token.StartsWith('-'))
            {
                string key;
                string? val = null;
                var eqIdx = token.IndexOf('=');
                if (eqIdx > 0)
                {
                    key = token[..eqIdx].TrimStart('-').ToLowerInvariant();
                    val = Unquote(token[(eqIdx + 1)..]);
                }
                else
                {
                    key = token.TrimStart('-').ToLowerInvariant();
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        val = Unquote(args[++i]);
                }

                switch (key)
                {
                    case "command":
                    case "cmd":
                    case "c":
                        cmdRaw = val;
                        break;
                    case "path":
                    case "p":
                        if (!string.IsNullOrEmpty(val))
                            paths.AddRange(SplitMultiPaths(val));
                        break;
                    case "url":
                    case "u":
                        url = val;
                        break;
                    case "rev":
                    case "r":
                        rev = val;
                        break;
                    case "rev2":
                        rev2 = val;
                        break;
                    case "close-on-end":
                    case "closeonend":
                        if (val is not null) int.TryParse(val, out closeOnEnd);
                        break;
                }
            }
            else if (cmdRaw is null)
            {
                cmdRaw = token;
            }
            else
            {
                paths.Add(Unquote(token));
            }
        }

        return new CliLaunchOptions
        {
            Command = MapCommand(cmdRaw),
            Paths = paths.Select(SanitizeAndNormalizePath).Where(p => !string.IsNullOrEmpty(p)).ToList(),
            Url = url,
            Revision = rev,
            Revision2 = rev2,
            CloseOnEnd = closeOnEnd
        };
    }

    private static string SanitizeAndNormalizePath(string raw)
    {
        var cleaned = raw.Trim().Trim('"').Trim();
        if (string.IsNullOrEmpty(cleaned)) return string.Empty;
        try
        {
            return Path.GetFullPath(cleaned);
        }
        catch
        {
            return cleaned;
        }
    }

    private static CliLaunchOptions ParseUriCommand(string rawUri)
    {
        // Format: tsvncmd:command:commit?path=C:\proj&closeonend=1
        var body = rawUri[(rawUri.IndexOf(':') + 1)..];
        string cmdPart = body;
        string queryPart = string.Empty;

        var qIdx = body.IndexOf('?');
        if (qIdx >= 0)
        {
            cmdPart = body[..qIdx];
            queryPart = body[(qIdx + 1)..];
        }

        if (cmdPart.StartsWith("command:", StringComparison.OrdinalIgnoreCase))
            cmdPart = cmdPart[8..];

        var query = HttpUtility.ParseQueryString(queryPart);
        var pathVal = query["path"];
        var paths = string.IsNullOrEmpty(pathVal)
            ? []
            : SplitMultiPaths(pathVal).Select(Path.GetFullPath).ToList();

        int.TryParse(query["closeonend"], out int closeOnEnd);

        return new CliLaunchOptions
        {
            Command = MapCommand(cmdPart),
            Paths = paths,
            Url = query["url"],
            Revision = query["rev"] ?? query["startrev"],
            Revision2 = query["endrev"],
            CloseOnEnd = closeOnEnd
        };
    }

    public static GuiCommandKind MapCommand(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "checkout" or "co" => GuiCommandKind.Checkout,
        "update" or "up" => GuiCommandKind.Update,
        "commit" or "ci" => GuiCommandKind.Commit,
        "add" => GuiCommandKind.Add,
        "undoadd" or "undo-add" or "undo_add" => GuiCommandKind.UndoAdd,
        "ignore" or "addignore" or "add-ignore" or "add_ignore" => GuiCommandKind.Ignore,
        "repostatus" or "modifications" or "checkmods" or "check_mods" or "status" => GuiCommandKind.CheckModifications,
        "log" or "showlog" or "show_log" => GuiCommandKind.ShowLog,
        "repobrowser" or "repo-browser" or "repo_browser" => GuiCommandKind.RepoBrowser,
        "resolve" or "conflicts" or "conflicteditor" => GuiCommandKind.Resolve,
        "cleanup" or "clean" => GuiCommandKind.Cleanup,
        "revert" => GuiCommandKind.Revert,
        "diff" => GuiCommandKind.Diff,
        "selectdiffleft" or "select-diff-left" or "select_diff_left" => GuiCommandKind.SelectDiffLeft,
        "diffwithleft" or "diff-with-left" or "diff_with_left" => GuiCommandKind.DiffWithLeft,
        "lock" or "getlock" or "get_lock" => GuiCommandKind.GetLock,
        "unlock" or "releaselock" or "release_lock" => GuiCommandKind.ReleaseLock,
        "properties" or "props" or "inspector" => GuiCommandKind.Properties,
        "blame" or "annotate" or "praise" => GuiCommandKind.Blame,
        "copy" or "branch" or "tag" => GuiCommandKind.BranchTag,
        "switch" or "sw" => GuiCommandKind.Switch,
        "merge" => GuiCommandKind.Merge,
        "shelve" => GuiCommandKind.Shelve,
        "unshelve" => GuiCommandKind.Unshelve,
        "createpatch" => GuiCommandKind.CreatePatch,
        "patch" or "applypatch" => GuiCommandKind.ApplyPatch,
        "comparerevisions" or "compare" => GuiCommandKind.CompareRevisions,
        "revisiongraph" or "graph" or "stats" or "statistics" => GuiCommandKind.RevisionGraph,
        "projectmonitor" or "monitor" => GuiCommandKind.ProjectMonitor,
        "relocate" or "upgrade" or "export" or "import" or "repocreate" or "maintenance" => GuiCommandKind.RepoMaintenance,
        "settings" => GuiCommandKind.Settings,
        "setup" or "setup-wizard" or "install-wizard" => GuiCommandKind.SetupWizard,
        "uninstall" or "uninstall-wizard" => GuiCommandKind.UninstallWizard,
        _ => GuiCommandKind.ControlCenter
    };

    private static IEnumerable<string> SplitMultiPaths(string raw)
        => raw.Split('*', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Unquote(string s)
        => s.Length >= 2 && s.StartsWith('"') && s.EndsWith('"') ? s[1..^1] : s;
}
