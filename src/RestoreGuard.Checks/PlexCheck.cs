using RestoreGuard.Core;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Checks;

public sealed record PlexOptions(
    string Host,
    string DatabasePath,
    string BackupDir,
    TimeSpan MaxBackupAge,
    bool RequireRunning = true);

/// <summary>
/// Plex's OWN database backup must work: a VM/LXC image backup proves nothing about
/// whether Plex's scheduled "Backup database" task still produces restorable copies,
/// and the library DB (watch state, metadata, collections) is the part a re-scan
/// can't rebuild. State is injected from discovery (PbsMaintenance pattern).
/// </summary>
public sealed class PlexCheck(PlexState state, PlexOptions options) : ICheck
{
    private const string Server = "plex media server";
    private const string LibraryDb = "plex library db";

    public string RuleId => "plex";

    public IEnumerable<(string Host, string Service)> Targets(LabInventory inventory) =>
        [(options.Host, Server), (options.Host, LibraryDb)];

    public IEnumerable<Finding> Evaluate(LabInventory inventory)
    {
        if (options.RequireRunning && !state.Running)
        {
            yield return new Finding(
                "plex/not-running", Severity.Yellow, Server, options.Host,
                "No 'Plex Media Server' process is running, so no scheduled database backup can run either.",
                "Start it (systemctl start plexmediaserver, or the container). If it is down on purpose, suppress this finding or set requireRunning to false.");
        }

        if (state.DbSizeBytes is null)
        {
            yield return new Finding(
                "plex-db/missing", Severity.Red, LibraryDb, options.Host,
                $"The Plex library database is not at '{options.DatabasePath}'.",
                "Check plex.dataDir (Docker installs keep it under the mapped /config volume). If the path is right, the install lost its database — restore it from the newest backup.");
        }

        var newest = state.Backups.MaxBy(b => b.Timestamp);
        if (newest is null)
        {
            var where = state.BackupDirReadable
                ? $"No native backups (com.plexapp.plugins.library.db-YYYY-MM-DD) in '{options.BackupDir}'."
                : $"The backup directory '{options.BackupDir}' is missing or not listable for the SSH user.";
            yield return new Finding(
                "plex-backup/never-ran", Severity.Red, LibraryDb, options.Host, where,
                "Enable Settings > Scheduled Tasks > 'Backup database every three days' in Plex (and check plex.backupDir). A VM snapshot alone is a crash-consistent copy of a live SQLite database.");
        }
        else
        {
            var age = inventory.CapturedAt - newest.Timestamp;
            if (age > options.MaxBackupAge)
            {
                yield return new Finding(
                    "plex-backup/stale", Severity.Red, LibraryDb, options.Host,
                    FormattableString.Invariant($"Newest Plex database backup '{newest.Name}' is {age.TotalDays:F1} days old (limit {options.MaxBackupAge.TotalDays:0.##})."),
                    "Plex runs scheduled tasks only inside its maintenance window and while the server is up — check the window, the task setting, and Logs/Plex Media Server.log for backup errors.");
            }

            if (newest.SizeBytes == 0)
            {
                yield return new Finding(
                    "plex-backup/empty", Severity.Red, LibraryDb, options.Host,
                    $"Newest Plex database backup '{newest.Name}' is 0 bytes.",
                    "The backup task ran but wrote nothing (full disk, permissions). Fix the cause and confirm the next backup has a realistic size before trusting it.");
            }
        }

        if (state.WalSuspects.Count > 0)
        {
            yield return new Finding(
                "plex-db/hot-copy-risk", Severity.Yellow, LibraryDb, options.Host,
                $"WAL/SHM files sit next to Plex backups in '{options.BackupDir}': {string.Join(", ", state.WalSuspects.Take(5))}. "
                + "They exist only while a database is open, so a backup was copied or opened live.",
                "Make sure nothing opens or rsyncs the backup files while Plex writes them. To scan file-level copies of the Plex data dir, add them to sqliteBackupDirs.");
        }
    }
}
