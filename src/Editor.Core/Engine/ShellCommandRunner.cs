using System.Diagnostics;
using System.Text;
using Editor.Core.Models;

namespace Editor.Core.Engine;

/// <summary>
/// :! / :[range]! / :r !cmd / :w !cmd の外部コマンドを、UI スレッドもスレッドプールも使わずに走らせる
/// （標準入出力はそれぞれ専用のスレッドで読み書きする：子の寿命のあいだプールのワーカーを塞がないため）。
/// </summary>
internal static class ShellCommandRunner
{
    public static Task<(string Output, string? Error)> RunAsync(ShellCommandRequest request, TimeSpan timeout)
    {
        var completion = new TaskCompletionSource<(string, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(Run(request, timeout)); }
            catch (Exception ex) { completion.SetResult(("", $"Shell error: {ex.Message}")); }
        })
        {
            IsBackground = true,
            Name = "Editor shell command",
        };
        thread.Start();
        return completion.Task;
    }

    private static (string Output, string? Error) Run(ShellCommandRequest request, TimeSpan timeout)
    {
        bool windows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = windows ? "cmd.exe" : "/bin/sh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // 入力も BOM 無しの UTF-8 で（既定はコンソールの符号化に従い、コンソールの無いホストでは化ける）
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        if (request.WorkingDirectory is { } wd && Directory.Exists(wd)) psi.WorkingDirectory = wd;
        psi.ArgumentList.Add(windows ? "/c" : "-c");
        psi.ArgumentList.Add(windows ? "chcp 65001 >nul & " + request.Command : request.Command);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start shell");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outThread = new Thread(() => stdout.Append(process.StandardOutput.ReadToEnd())) { IsBackground = true };
        var errThread = new Thread(() => stderr.Append(process.StandardError.ReadToEnd())) { IsBackground = true };
        outThread.Start();
        errThread.Start();
        try
        {
            // Windows では行を CRLF で渡す（Vim と同じ）。LF だけだと sort.exe などが偶数バイトの入力を
            // UTF-16 と取り違え、"b\na\n" が "??" の 1 行になる
            if (request.Input != null)
                process.StandardInput.Write(windows ? request.Input.Replace("\r\n", "\n").Replace("\n", "\r\n") : request.Input);
            process.StandardInput.Close();
        }
        catch (IOException) { /* 入力を読まずに終わったコマンド */ }

        if (!process.WaitForExit(timeout))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return ("", $"コマンドが {timeout.TotalSeconds:0} 秒で終わらなかったので止めました: {request.Command}");
        }
        outThread.Join();
        errThread.Join();
        var output = stdout.ToString();
        if (process.ExitCode != 0 && request.Mode is ShellCommandMode.Filter or ShellCommandMode.Read)
        {
            var message = stderr.ToString().Trim();
            return ("", $"shell returned {process.ExitCode}" + (message.Length > 0 ? ": " + message : ""));
        }
        if (request.Mode is ShellCommandMode.Show or ShellCommandMode.Write && stderr.Length > 0)
            output += stderr.ToString();
        return (output, null);
    }
}
