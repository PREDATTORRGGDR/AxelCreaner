using System.Diagnostics;
using System.Text;

namespace AxelCleaner.Core.Infrastructure;

public readonly record struct ProcResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
    public string All => string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdOut + Environment.NewLine + StdErr;
}

/// <summary>Thin async wrapper around console tools (sc, schtasks, dism, powershell…).</summary>
public static class Shell
{
    public static async Task<ProcResult> RunAsync(
        string exe, string args, int timeoutMs = 120_000, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        try
        {
            using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var sb = new StringBuilder();
            var eb = new StringBuilder();

            if (!p.Start()) return new ProcResult(-1, "", "не удалось запустить " + exe);

            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);

            using var timeout = new CancellationTokenSource(timeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

            try
            {
                await p.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return new ProcResult(-2, sb.ToString(), "тайм-аут");
            }

            sb.Append(await outTask.ConfigureAwait(false));
            eb.Append(await errTask.ConfigureAwait(false));
            return new ProcResult(p.ExitCode, sb.ToString(), eb.ToString());
        }
        catch (Exception ex)
        {
            return new ProcResult(-3, "", ex.Message);
        }
    }

    /// <summary>Runs a PowerShell snippet with no profile and bypassed policy.</summary>
    public static Task<ProcResult> PowerShellAsync(string script, int timeoutMs = 180_000, CancellationToken ct = default)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return RunAsync("powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", timeoutMs, ct);
    }

    /// <summary>Opens a path/URL with the shell (Explorer, browser…).</summary>
    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось открыть «{target}»: {ex.Message}");
        }
    }
}
