using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RestoreGuard.Core.Model;
using RestoreGuard.Providers.Docker;

namespace RestoreGuard.Providers.Plex;

/// <summary>The `plex` config section: one Plex Media Server install reached over SSH.
/// BackupDir null = Plex's default, the Databases folder that holds the live library DB.</summary>
public sealed record PlexConfig(
    [Description("The machine or container that holds dataDir. " + ConfigText.SshDestination)]
    string Alias,
    [Description("Plex's data folder on that host. For Docker, the host path behind /config/Library/Application Support/Plex Media Server.")]
    string DataDir = PlexConfig.DefaultDataDir,
    [Description("Where Plex writes its database backups. Omit it for Plex's default, inside dataDir.")]
    string? BackupDir = null,
    [Description("Age limit in days for the newest database backup. Plex makes one every three days.")]
    double MaxBackupAgeDays = 3.5,
    [Description("Report a stopped server. Set it to false for a server that is stopped on purpose.")]
    bool RequireRunning = true)
{
    /// <summary>Where the official Linux package keeps its data.</summary>
    public const string DefaultDataDir = "/var/lib/plexmediaserver/Library/Application Support/Plex Media Server";

    [JsonIgnore]
    public string DatabasePath => $"{DataDir.TrimEnd('/')}/Plug-in Support/Databases/com.plexapp.plugins.library.db";

    [JsonIgnore]
    public string EffectiveBackupDir => BackupDir is null
        ? $"{DataDir.TrimEnd('/')}/Plug-in Support/Databases"
        : BackupDir.TrimEnd('/');
}

/// <summary>
/// Reads Plex's own database-backup state in ONE read-only SSH round-trip: is the
/// server process up, does the library DB exist, which native backups exist
/// (mtime + size via <c>stat</c>). Nothing is opened, copied, or written.
/// </summary>
public sealed partial class PlexProvider(ISshProvider ssh)
{
    /// <summary>What Plex's "Backup database every three days" task writes.</summary>
    [GeneratedRegex(@"^com\.plexapp\.plugins\.library\.db-\d{4}-\d{2}-\d{2}$")]
    private static partial Regex BackupName();

    /// <summary>A WAL/SHM file belonging to a dated backup (library or blobs DB) —
    /// the live database's own -wal/-shm (no date) is normal and not matched.</summary>
    [GeneratedRegex(@"\.db-\d{4}-\d{2}-\d{2}-(wal|shm)$")]
    private static partial Regex BackupWalName();

    public async Task<PlexState> GetAsync(PlexConfig config, CancellationToken ct = default)
    {
        var command = ProbeCommand(config);
        var result = await ssh.RunAsync(config.Alias, command, ct);
        if (result.ExitCode != 0)
            throw new ProviderException($"Plex probe on {config.Alias} failed (exit {result.ExitCode}): {result.StdErr.Trim()}");
        return Parse(result.StdOut);
    }

    /// <summary>The single read-only probe. The process test reads /proc/*/comm
    /// instead of `pgrep -f`: the command line of the shell running THIS script
    /// contains "Plex Media Server" (in the data path), so -f always matches itself
    /// and a stopped server would read as running. comm is truncated to 15 chars.</summary>
    public static string ProbeCommand(PlexConfig config) =>
        "if grep -qx 'Plex Media Serv' /proc/[0-9]*/comm 2>/dev/null; then echo 'process running'; else echo 'process stopped'; fi; "
        + $"if [ -f {Quote(config.DatabasePath)} ]; then stat -c 'db %Y %s' {Quote(config.DatabasePath)}; else echo 'db missing'; fi; "
        + $"if cd {Quote(config.EffectiveBackupDir)} 2>/dev/null && [ -r . ]; then "
        + "for f in com.plexapp.plugins.library*.db-*; do if [ -f \"$f\" ]; then stat -c 'file %Y %s %n' \"$f\"; fi; done; "
        + "else echo 'backupdir unreadable'; fi";

    /// <summary>Parses the probe output. A missing process/db line means the script
    /// did not run as written — that is a provider error, never an empty (green) state.</summary>
    public static PlexState Parse(string output)
    {
        bool? running = null;
        var dbSeen = false;
        DateTimeOffset? dbTime = null;
        long? dbSize = null;
        var backupDirReadable = true;
        var backups = new List<PlexBackupFile>();
        var walSuspects = new List<string>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 4);
            switch (parts)
            {
                case ["process", "running"]: running = true; break;
                case ["process", "stopped"]: running = false; break;
                case ["db", "missing"]: dbSeen = true; break;
                case ["db", var mtime, var size]:
                    (dbTime, dbSize) = (Epoch(mtime, line), Size(size, line));
                    dbSeen = true;
                    break;
                case ["backupdir", "unreadable"]: backupDirReadable = false; break;
                case ["file", var mtime, var size, var name]:
                    if (BackupName().IsMatch(name))
                        backups.Add(new PlexBackupFile(name, Epoch(mtime, line), Size(size, line)));
                    else if (BackupWalName().IsMatch(name))
                        walSuspects.Add(name);
                    break;
                // Anything else (a login banner, a motd) is not ours to interpret.
            }
        }

        if (running is null || !dbSeen)
            throw new ProviderException("Plex probe output is incomplete (no process/db line) — the probe did not run as written.");
        return new PlexState(running.Value, dbTime, dbSize, backups, walSuspects, backupDirReadable);
    }

    /// <summary>Native backups as inventory artifacts. Tier is FileBackup on purpose,
    /// NOT LogicalDb: LogicalDb artifacts feed the dump-coverage check's host matching
    /// and would cross-talk with it.</summary>
    public static IReadOnlyList<BackupArtifact> ToArtifacts(PlexState state, PlexConfig config) =>
        state.Backups.Select(b => new BackupArtifact(
            Tier: BackupTier.FileBackup,
            TargetService: "plex library db",
            Location: $"{config.EffectiveBackupDir}/{b.Name}",
            Timestamp: b.Timestamp,
            SizeBytes: b.SizeBytes,
            Method: "plex-native",
            HasOffsiteCopy: false,
            StoredOn: config.Alias)).ToList();

    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static DateTimeOffset Epoch(string value, string line) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : throw new ProviderException($"Unexpected Plex probe line: '{line}'");

    private static long Size(string value, string line) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
            ? bytes
            : throw new ProviderException($"Unexpected Plex probe line: '{line}'");
}
