using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RestoreGuard.Providers;

/// <summary>
/// Runs commands over the machine's own `ssh` binary so host aliases, keys and
/// per-machine quirks stay in ~/.ssh/config where they already live.
/// </summary>
/// <param name="shutdownToken">App-wide cancellation (Ctrl+C). A canceled token
/// aborts every in-flight and future command immediately, as a normal failed
/// SshResult, so callers degrade to provider errors instead of hanging.</param>
public sealed class SshProvider(CancellationToken shutdownToken = default) : ISshProvider
{
    /// <summary>Hard ceiling per remote command. Every audit command is a quick
    /// read; anything slower means a wedged remote or dead connection, and a
    /// hung ssh must never freeze an audit (or a cron job) forever.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(120);

    public async Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default)
    {
        // ssh would read a destination like -oProxyCommand=… as an option, and run it HERE.
        if (Shell.DestinationProblem(hostAlias) is { } problem)
            return new SshResult(-1, "", $"The SSH destination {problem}");

        return await RunSshAsync(["-o", "BatchMode=yes", "-o", "ConnectTimeout=10", hostAlias, command],
            CommandTimeout, reason => $"ssh to '{hostAlias}' {reason} (command: {Truncate(Shell.Redact(command))})", ct);
    }

    /// <summary>Asks ssh itself (`ssh -G` prints its settings for a destination and
    /// connects nowhere), then the name service.</summary>
    public async Task<string> ResolveAsync(string destination, CancellationToken ct = default)
    {
        if (Shell.DestinationProblem(destination) is not null)
            return destination;

        var result = await RunSshAsync(["-G", destination], TimeSpan.FromSeconds(10), reason => reason, ct);
        var settings = result.StdOut.Split('\n', StringSplitOptions.TrimEntries).Select(l => l.Split(' ', 2))
            .Where(l => l.Length == 2).ToLookup(l => l[0], l => l[1]);
        var name = settings["hostname"].FirstOrDefault() ?? destination[(destination.LastIndexOf('@') + 1)..];
        // Behind a jump host the same private address can be another machine.
        return string.Join(' ', new[] { await AddressAsync(name, ct), settings["port"].FirstOrDefault() ?? "22" }
            .Concat(settings["proxyjump"]).Concat(settings["proxycommand"]));
    }

    internal static async Task<string> AddressAsync(string name, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            var addresses = await Dns.GetHostAddressesAsync(name, limit.Token);
            return addresses.OrderBy(a => a.AddressFamily != AddressFamily.InterNetwork).First().ToString();
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException or InvalidOperationException)
        {
            return name.ToLowerInvariant(); // only the jump host may know it
        }
    }

    private async Task<SshResult> RunSshAsync(IEnumerable<string> arguments, TimeSpan timeout, Func<string, string> failure, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("ssh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Windows would decode with the console's code page and garble every ć or 日.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return new SshResult(-1, "", $"the ssh program could not be started on this machine: {ex.Message}");
        }

        // Close stdin immediately (the `ssh -n` equivalent). Without this, ssh
        // inherits the interactive console's stdin, and concurrent ssh children
        // competing for the same console input handle hang indefinitely on
        // Windows — the audit "freezes" even though every remote command would
        // finish in under a second.
        process.StandardInput.Close();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
        linked.CancelAfter(timeout);

        var stdOut = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stdErr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            var reason = ct.IsCancellationRequested || shutdownToken.IsCancellationRequested
                ? "canceled (Ctrl+C)"
                : $"timed out after {timeout.TotalSeconds:0}s";
            return new SshResult(-1, "", failure(reason));
        }

        return new SshResult(process.ExitCode, await stdOut, await stdErr);
    }

    private static string Truncate(string command) =>
        command.Length <= 80 ? command : command[..77] + "...";
}
