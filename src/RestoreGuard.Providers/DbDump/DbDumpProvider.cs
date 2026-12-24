using RestoreGuard.Core.Model;
using RestoreGuard.Providers.Docker;

namespace RestoreGuard.Providers.DbDump;

/// <summary>Lists the logical-DB dump directory (Tier 3) on the backup host over SSH.</summary>
public sealed class DbDumpProvider(ISshProvider ssh)
{
    public async Task<IReadOnlyList<BackupArtifact>> GetArtifactsAsync(
        string hostAlias, string path, string sqlMethod = "pg_dumpall", CancellationToken ct = default)
    {
        var result = await ssh.RunAsync(
            hostAlias,
            $"find {Shell.Quote(path)} -maxdepth 1 -type f -printf '%f\\t%s\\t%T@\\n'",
            ct);
        if (result.ExitCode != 0)
            throw new ProviderException($"listing {path} on {hostAlias} failed: {result.StdErr.Trim()}");

        return DumpListingParser.Parse(result.StdOut, Folder(hostAlias, path), sqlMethod);
    }

    /// <summary>The folder part of every artifact's Location.</summary>
    public static string Folder(string hostAlias, string path) => $"{hostAlias}:{path}";
}
