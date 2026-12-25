using RestoreGuard.Core;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Checks;

/// <summary>Options for one dump job. Method is what the job runs (pg_dumpall,
/// mysqldump, …). RequireProdNaming mirrors jobs that only dump containers named
/// 'prod' (and skip 'staging'); when false, every running DB container on the
/// covered hosts is expected to have a dump. Folder is where the job's dumps land,
/// as their Location shows it (null = any dump in the inventory).</summary>
public sealed record DbBackupCoverageOptions(
    IReadOnlyList<string> CoveredHosts,
    TimeSpan MaxDumpAge,
    string Method = "pg_dumpall",
    bool RequireProdNaming = true,
    long SuspiciouslySmallBytes = 2048,
    string? Folder = null)
{
    public bool Covers(string host) => CoveredHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    public bool Holds(BackupArtifact dump) =>
        Folder is null || dump.Location[..Math.Max(0, dump.Location.LastIndexOf('/'))] == Folder;
}

/// <summary>
/// Cross-checks live DB containers against the output of the logical-dump jobs. Beyond
/// existence/freshness/size, the dump METHOD must fit the engine: pg_dumpall against
/// a FerretDB/DocumentDB or MariaDB instance "succeeds" yet is unrestorable — the
/// exact silent failure this product exists to catch (and did catch, live).
/// </summary>
public sealed class DbBackupCoverageCheck(params IReadOnlyList<DbBackupCoverageOptions> jobs) : ICheck
{
    public string RuleId => "db-backup";

    // Two jobs for the same host and engine would report the same gap twice.
    public IEnumerable<Finding> Evaluate(LabInventory inventory) =>
        jobs.SelectMany(job => Evaluate(job, inventory)).Distinct();

    private IEnumerable<Finding> Evaluate(DbBackupCoverageOptions options, LabInventory inventory)
    {
        var dumps = inventory.Backups
            .Where(b => b.Tier == BackupTier.LogicalDb && b.Method == options.Method)
            .ToLookup(b => b.TargetService, StringComparer.Ordinal);

        var dbContainers = inventory.Services.Where(s =>
            options.Covers(s.Host) && s.State == "running" && DatabaseContainer.IsDatabase(s));

        foreach (var db in dbContainers)
        {
            // Only jobs for this host count: a container of the same name on another
            // host has dumps too, and they say nothing about this one.
            var hostJobs = jobs.Where(j => j.Covers(db.Host)).ToList();

            // Two engines on one host take two jobs, and each answers for its own engine.
            var expected = DatabaseContainer.DumpMethod(db);
            if (expected != options.Method && hostJobs.Any(j => j.Method == expected))
                continue;

            var latest = dumps[db.Name].Where(b => hostJobs.Any(j => j.Holds(b))).MaxBy(b => b.Timestamp);

            if (options.RequireProdNaming)
            {
                if (db.Name.Contains("staging", StringComparison.OrdinalIgnoreCase))
                    continue;

                // A dump says more than the name: the job may know this container by name.
                if (latest is null && !db.Name.Contains("prod", StringComparison.OrdinalIgnoreCase))
                {
                    yield return new Finding(
                        "db-backup/unmatched", Severity.Red, db.Name, db.Host,
                        $"Running DB container '{db.Name}' ({db.Image}) is neither staging nor prod by name and has no dump — the job skips such names.",
                        "Rename to the prod convention so the backup job picks it up, or suppress with a reason if it is intentionally not backed up.");
                    continue;
                }
            }

            if (latest is null)
            {
                yield return new Finding(
                    "db-backup/uncovered", Severity.Red, db.Name, db.Host,
                    $"DB container '{db.Name}' has no logical dump at all in the backup directory.",
                    "Verify the dump job discovers this container; run it manually and check for errors.");
                continue;
            }

            var age = inventory.CapturedAt - latest.Timestamp;
            if (age > options.MaxDumpAge)
            {
                yield return new Finding(
                    "db-backup/stale", Severity.Red, db.Name, db.Host,
                    $"Latest dump {latest.Location} is {age.TotalHours:F0}h old (limit {options.MaxDumpAge.TotalHours:F0}h).",
                    "The dump job stopped producing output for this DB — check its log.");
            }

            if (latest.SizeBytes == 0)
            {
                yield return new Finding(
                    "db-backup/empty", Severity.Red, db.Name, db.Host,
                    $"Latest dump {latest.Location} is 0 bytes — the classic silent empty backup.",
                    "The dump command is producing nothing. Restore-test immediately; fix the dump pipeline.");
            }
            else if (latest.SizeBytes < options.SuspiciouslySmallBytes)
            {
                yield return new Finding(
                    "db-backup/small", Severity.Yellow, db.Name, db.Host,
                    $"Latest dump {latest.Location} is only {latest.SizeBytes} bytes — plausible for a near-empty DB, but verify.",
                    "Confirm the DB is genuinely this small (new app?) — if not, the dump is truncated.");
            }

            if (expected != options.Method)
            {
                yield return new Finding(
                    "db-backup/method-mismatch", Severity.Red, db.Name, db.Host,
                    expected is null
                        ? $"'{db.Name}' runs a FerretDB/DocumentDB image ({db.Image}) but is backed up with {options.Method} — the dump 'succeeds' yet does not validly capture a DocumentDB instance."
                        : $"'{db.Name}' ({db.Image}) needs {expected}, but this job dumps with {options.Method} — the output is not a valid backup for this engine.",
                    expected is null
                        ? "Back this DB up with a method that understands DocumentDB (e.g. mongodump via FerretDB, or a filesystem-consistent snapshot)."
                        : $"Point a {expected}-based job at this container (or move it to one).");
            }
        }
    }
}
