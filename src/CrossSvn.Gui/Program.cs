using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Avalonia;
using CrossSvn.Core.Cli;

namespace CrossSvn.Gui;

public static class MultiSelectDiffCoalescer
{
    public static string GetSelectedLeftStateFilePath(string? customDir = null)
    {
        var dir = customDir ?? Path.Combine(Path.GetTempPath(), "CrossSVN");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "selected_diff_left.txt");
    }

    public static void SaveSelectedLeftFile(string filePath, string? customDir = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var stateFile = GetSelectedLeftStateFilePath(customDir);
            File.WriteAllText(stateFile, Path.GetFullPath(filePath), new UTF8Encoding(false));
        }
        catch { }
    }

    public static string? TryLoadSelectedLeftFile(string? customDir = null)
    {
        try
        {
            var stateFile = GetSelectedLeftStateFilePath(customDir);
            if (!File.Exists(stateFile)) return null;
            var path = File.ReadAllText(stateFile, Encoding.UTF8).Trim();
            return !string.IsNullOrEmpty(path) && File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Coalesces multiple per-file <c>CrossSVN --command diff --path "%1"</c> processes spawned simultaneously
    /// by Windows Explorer when the user selects 2 files and clicks "SVN 对比差异 (Diff)...":
    /// - Returns <c>true</c> for the Leader process (with <paramref name="options"/> updated to contain <c>[file1, file2]</c> if a 2nd file arrived, or <c>[file1]</c> if single selection).
    /// - Returns <c>false</c> for Follower processes (2nd+ selected files), which hand off their file path to the Leader and exit immediately without opening duplicate windows.
    /// </summary>
    public static bool TryCoalesceExplorerSelection(
        ref CliLaunchOptions options,
        string? customTag = null,
        int collectWindowMs = 260)
    {
        if (options.Command != GuiCommandKind.Diff ||
            options.Paths.Count != 1 ||
            !string.IsNullOrEmpty(options.Revision) ||
            !string.IsNullOrEmpty(options.Revision2))
        {
            return true;
        }

        var myPath = options.PrimaryPath;
        if (!File.Exists(myPath))
            return true;

        var tag = string.IsNullOrWhiteSpace(customTag) ? Environment.UserName : customTag;
        var mutexName = $"Local\\CrossSvn_ExplorerDiffGate_{tag}";
        var stateDir = Path.Combine(Path.GetTempPath(), "CrossSVN");
        Directory.CreateDirectory(stateDir);
        var stateFile = Path.Combine(stateDir, $"diff_rendezvous_{tag}.txt");

        NamedPipeServerStream? leaderServer = null;
        string? leaderPipeName = null;

        try
        {
            using var mutex = new Mutex(false, mutexName);
            bool locked = false;
            try
            {
                try { locked = mutex.WaitOne(500); }
                catch (AbandonedMutexException) { locked = true; }
                if (!locked) return true;

                long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
                if (File.Exists(stateFile))
                {
                    var parts = File.ReadAllText(stateFile, Encoding.UTF8).Trim().Split('|');
                    if (parts.Length >= 4 &&
                        int.TryParse(parts[0], out int leaderPid) &&
                        long.TryParse(parts[3], out long expTicks) &&
                        nowTicks < expTicks)
                    {
                        var state = parts[2];
                        if (string.Equals(state, "PAIRED", StringComparison.Ordinal))
                        {
                            // 3rd+ selected file in the same Explorer batch -> exit silently so no extra windows spawn
                            return false;
                        }

                        if (string.Equals(state, "WAITING", StringComparison.Ordinal) && IsPidAlive(leaderPid))
                        {
                            var targetPipe = parts[1];
                            try
                            {
                                using var client = new NamedPipeClientStream(".", targetPipe, PipeDirection.Out);
                                client.Connect(220);
                                var bytes = Encoding.UTF8.GetBytes(myPath + "\n");
                                client.Write(bytes, 0, bytes.Length);
                                client.Flush();

                                long pairedUntil = DateTimeOffset.UtcNow.AddMilliseconds(450).UtcTicks;
                                File.WriteAllText(stateFile, $"{leaderPid}|{targetPipe}|PAIRED|{pairedUntil}", new UTF8Encoding(false));
                                return false; // Handed off to Leader -> exit Follower immediately!
                            }
                            catch
                            {
                                // Leader timed out right before connect; fall through and become new Leader.
                            }
                        }
                    }
                }

                // Become Leader: create listening pipe BEFORE releasing mutex so Follower can connect immediately
                leaderPipeName = $"CrossSvn_DiffPair_{Guid.NewGuid():N}";
                leaderServer = new NamedPipeServerStream(
                    leaderPipeName,
                    PipeDirection.In,
                    4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                long waitUntil = DateTimeOffset.UtcNow.AddMilliseconds(collectWindowMs + 500).UtcTicks;
                File.WriteAllText(stateFile, $"{Environment.ProcessId}|{leaderPipeName}|WAITING|{waitUntil}", new UTF8Encoding(false));
            }
            finally
            {
                if (locked)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }

            // Wait briefly outside the mutex for Explorer's 2nd per-file invocation
            using var cts = new CancellationTokenSource(collectWindowMs);
            try
            {
                leaderServer.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();
                using var reader = new StreamReader(leaderServer, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                var secondPath = reader.ReadLine()?.Trim();
                if (!string.IsNullOrEmpty(secondPath) &&
                    File.Exists(secondPath) &&
                    !string.Equals(myPath, secondPath, StringComparison.OrdinalIgnoreCase))
                {
                    options = options with { Paths = [myPath, Path.GetFullPath(secondPath)] };
                }
            }
            catch (OperationCanceledException)
            {
                // Single file selected -> clear our WAITING marker and continue with [myPath] vs BASE
                CleanupOwnWaitingState(mutexName, stateFile, leaderPipeName);
            }
        }
        catch
        {
        }
        finally
        {
            try { leaderServer?.Dispose(); } catch { }
        }

        return true;
    }

    private static void CleanupOwnWaitingState(string mutexName, string stateFile, string? expectedPipe)
    {
        if (string.IsNullOrEmpty(expectedPipe)) return;
        try
        {
            using var mutex = new Mutex(false, mutexName);
            bool locked = false;
            try
            {
                try { locked = mutex.WaitOne(120); }
                catch (AbandonedMutexException) { locked = true; }
                if (!locked || !File.Exists(stateFile)) return;
                var txt = File.ReadAllText(stateFile, Encoding.UTF8);
                if (txt.Contains(expectedPipe, StringComparison.Ordinal) && txt.Contains("|WAITING|", StringComparison.Ordinal))
                    File.Delete(stateFile);
            }
            finally
            {
                if (locked) { try { mutex.ReleaseMutex(); } catch { } }
            }
        }
        catch { }
    }

    private static bool IsPidAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}

internal static class Program
{
    public static CliLaunchOptions LaunchOptions { get; private set; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        var parsed = CliArgsParser.Parse(args);

        if (parsed.Command == GuiCommandKind.SelectDiffLeft)
        {
            MultiSelectDiffCoalescer.SaveSelectedLeftFile(parsed.PrimaryPath);
            return;
        }

        if (parsed.Command == GuiCommandKind.DiffWithLeft)
        {
            var leftPath = MultiSelectDiffCoalescer.TryLoadSelectedLeftFile();
            if (!string.IsNullOrEmpty(leftPath))
            {
                parsed = parsed with
                {
                    Command = GuiCommandKind.Diff,
                    Paths = [leftPath, parsed.PrimaryPath]
                };
            }
        }
        else if (OperatingSystem.IsWindows() && !MultiSelectDiffCoalescer.TryCoalesceExplorerSelection(ref parsed))
        {
            return;
        }

        LaunchOptions = parsed;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
