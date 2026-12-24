namespace RestoreGuard.Providers;

/// <summary>
/// Read-only SSH fallback for anything without a clean API: reading on-host compose
/// files, mountpoint/df checks, dump-file sizes, smartctl. Strictly no writes —
/// discovery must never mutate the lab.
/// </summary>
public interface ISshProvider
{
    Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default);

    /// <summary>Which machine a destination leads to: the same text for every alias, name
    /// and login of one machine. Up to the first space it is the machine's address.</summary>
    Task<string> ResolveAsync(string destination, CancellationToken ct = default) =>
        Task.FromResult(destination[(destination.LastIndexOf('@') + 1)..]);
}

public sealed record SshResult(int ExitCode, string StdOut, string StdErr);
