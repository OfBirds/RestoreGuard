using System.Text.Json;
using RestoreGuard.Core;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.Pve;
using RestoreGuard.Providers.Kubernetes;
using RestoreGuard.Providers.Plex;
using RestoreGuard.Providers.S3;

namespace RestoreGuard.Cli;

public sealed record RestoreGuardConfig(
    IReadOnlyList<DockerHostConfig> DockerHosts,
    IReadOnlyList<LogicalDbBackupConfig>? LogicalDbBackups,
    IReadOnlyList<PveNodeConfig>? PveNodes,
    double PbsMaxSnapshotAgeHours,
    TrueNasCliConfig? TrueNas,
    PbsOffsiteCliConfig? PbsOffsite,
    PbsMaintenanceCliConfig? PbsMaintenance,
    IReadOnlyList<string>? SmartHosts,
    IReadOnlyList<RestoreGuard.Providers.FileBackups.FileBackupSource>? FileBackups,
    string? SuppressionsFile,
    IReadOnlyList<RestoreGuard.Providers.Zfs.ZfsReplicationConfig>? ZfsReplications = null,
    IReadOnlyList<RestoreGuard.Providers.Offsite.OffsiteJobConfig>? OffsiteJobs = null,
    IReadOnlyList<RestoreGuard.Providers.Sqlite.SqliteBackupDirConfig>? SqliteBackupDirs = null,
    // Report destinations live in their OWN self-contained file (default the wizard
    // writes: reporting.json) so the SAME file can be handed to another tool — e.g.
    // HCC reads it to connect to the exact same folder/bucket/DB and pull the reports
    // RestoreGuard wrote there. Path relative to this config. The inline `Reporting`
    // section still works but is the legacy form; the wizard writes the file.
    string? ReportingFile = null,
    ReportingConfig? Reporting = null,
    DashboardDriftCliConfig? DashboardDrift = null,
    IReadOnlyList<KubernetesClusterConfig>? KubernetesClusters = null,
    IReadOnlyList<S3BucketConfig>? ObjectStorageBuckets = null,
    PlexConfig? Plex = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static RestoreGuardConfig Load(string path)
    {
        var config = JsonSerializer.Deserialize<RestoreGuardConfig>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidOperationException($"Config {path} deserialized to null.");
        return config with { DockerHosts = config.DockerHosts ?? [] };
    }

    /// <summary>Loads and validates; prints errors + the fix hint and returns null on problems.</summary>
    public static RestoreGuardConfig? LoadValidated(string path)
    {
        var config = Load(path);
        var errors = config.Validate().ToList();
        // Validate the separate reporting file too (it isn't reachable from the
        // parameterless Validate(), which has no directory to resolve it against).
        config.LoadReporting(Path.GetDirectoryName(Path.GetFullPath(path))!, errors);
        if (errors.Count == 0)
            return config;

        Console.Error.WriteLine($"Config {path} has problems:");
        foreach (var e in errors)
            Console.Error.WriteLine($"  - {e}");
        Console.Error.WriteLine("Fix the file by hand, or run `restoreguard init` to redo guided setup.");
        return null;
    }

    /// <summary>
    /// The report destinations, resolved from either <c>reportingFile</c> (the
    /// preferred, self-contained form — the same file HCC reads to pull reports back)
    /// or the inline <c>reporting</c> section. <see cref="ResolvedReporting.SecretsBaseDir"/>
    /// is the directory the sink's <c>*File</c> secrets resolve against — for a
    /// separate file that is the FILE's own directory, so the file is portable to HCC;
    /// for the inline form it is the config's directory. Adds any problems to
    /// <paramref name="errors"/>.
    /// </summary>
    public ResolvedReporting LoadReporting(string configDir, List<string> errors)
    {
        if (ReportingFile is null)
            return new ResolvedReporting(Reporting, configDir); // inline: Validate() already checked it

        if (Reporting is not null)
            errors.Add("Set reportingFile OR an inline reporting section, not both.");

        var path = Path.IsPathRooted(ReportingFile) ? ReportingFile : Path.Combine(configDir, ReportingFile);
        if (!File.Exists(path))
        {
            errors.Add($"reportingFile not found: {path}");
            return new ResolvedReporting(null, configDir);
        }

        ReportingConfig? reporting;
        try
        {
            reporting = JsonSerializer.Deserialize<ReportingConfig>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException ex)
        {
            errors.Add($"reportingFile {path} is not valid JSON: {ex.Message}");
            return new ResolvedReporting(null, configDir);
        }
        reporting?.Validate(errors);
        return new ResolvedReporting(reporting, Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    /// <summary>Catches configs that would produce garbage SSH errors mid-run —
    /// above all empty host/path fields (a half-answered wizard, a hand-edit typo).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        foreach (var (h, i) in DockerHosts.Select((h, i) => (h, i)))
        {
            if (string.IsNullOrWhiteSpace(h.Alias))
                errors.Add($"dockerHosts[{i}].alias is empty.");
        }

        foreach (var (db, i) in (LogicalDbBackups ?? []).Select((db, i) => (db, i)))
        {
            if (string.IsNullOrWhiteSpace(db.Host)) errors.Add($"logicalDbBackups[{i}].host is empty.");
            if (string.IsNullOrWhiteSpace(db.Path)) errors.Add($"logicalDbBackups[{i}].path is empty.");
            if (db.Method is not ("pg_dumpall" or "mysqldump" or "mongodump"))
                errors.Add($"logicalDbBackups[{i}].method '{db.Method}' is unknown (pg_dumpall, mysqldump, mongodump).");
        }

        foreach (var (n, i) in (PveNodes ?? []).Select((n, i) => (n, i)))
        {
            if (string.IsNullOrWhiteSpace(n.Alias)) errors.Add($"pveNodes[{i}].alias is empty.");
            if (string.IsNullOrWhiteSpace(n.Node)) errors.Add($"pveNodes[{i}].node is empty.");
        }

        if (TrueNas is { } tn && string.IsNullOrWhiteSpace(tn.Alias))
            errors.Add("trueNas.alias is empty.");
        if (TrueNas is { } trueNas && trueNas.MaxRunAgeHours <= 0)
            errors.Add("trueNas.maxRunAgeHours must be positive.");

        foreach (var (h, i) in (SmartHosts ?? []).Select((h, i) => (h, i)))
        {
            if (string.IsNullOrWhiteSpace(h))
                errors.Add($"smartHosts[{i}] is empty.");
        }

        foreach (var (s, i) in (FileBackups ?? []).Select((s, i) => (s, i)))
        {
            if (string.IsNullOrWhiteSpace(s.Name)) errors.Add($"fileBackups[{i}].name is empty.");
            if (string.IsNullOrWhiteSpace(s.Alias)) errors.Add($"fileBackups[{i}].alias is empty.");
            var kindError = s.Kind switch
            {
                "restic" or "borg" when string.IsNullOrWhiteSpace(s.Repo) || string.IsNullOrWhiteSpace(s.PasswordFile) =>
                    $"fileBackups[{i}] ({s.Kind}) needs repo and passwordFile.",
                "dir" when string.IsNullOrWhiteSpace(s.Path) => $"fileBackups[{i}] (dir) needs path.",
                "haos" when s.Vmid is null => $"fileBackups[{i}] (haos) needs vmid.",
                "snapper" when string.IsNullOrWhiteSpace(s.SnapperConfig) => $"fileBackups[{i}] (snapper) needs snapperConfig.",
                "restic" or "borg" or "dir" or "haos" or "snapper" or "kopia" => null,
                _ => $"fileBackups[{i}].kind '{s.Kind}' is unknown (restic, borg, kopia, dir, haos, snapper).",
            };
            if (kindError is not null) errors.Add(kindError);
            if (!string.IsNullOrWhiteSpace(s.CanaryPath) && s.Kind is not ("restic" or "borg"))
                errors.Add($"fileBackups[{i}].canaryPath is only supported for restic and borg (kind is '{s.Kind}').");
        }

        foreach (var (z, i) in (ZfsReplications ?? []).Select((z, i) => (z, i)))
        {
            if (string.IsNullOrWhiteSpace(z.Name)) errors.Add($"zfsReplications[{i}].name is empty.");
            if (string.IsNullOrWhiteSpace(z.SourceAlias)) errors.Add($"zfsReplications[{i}].sourceAlias is empty.");
            if (string.IsNullOrWhiteSpace(z.SourceDataset)) errors.Add($"zfsReplications[{i}].sourceDataset is empty.");
            // Target comes as a pair or not at all — half a target silently checks nothing.
            if (string.IsNullOrWhiteSpace(z.TargetAlias) != string.IsNullOrWhiteSpace(z.TargetDataset))
                errors.Add($"zfsReplications[{i}] needs BOTH targetAlias and targetDataset (or neither for snapshot-only).");
        }

        foreach (var (o, i) in (OffsiteJobs ?? []).Select((o, i) => (o, i)))
        {
            if (string.IsNullOrWhiteSpace(o.Name)) errors.Add($"offsiteJobs[{i}].name is empty.");
            if (string.IsNullOrWhiteSpace(o.Alias)) errors.Add($"offsiteJobs[{i}].alias is empty.");
            if (string.IsNullOrWhiteSpace(o.LogPath)) errors.Add($"offsiteJobs[{i}].logPath is empty.");
            if (o.MaxRunAgeHours <= 0) errors.Add($"offsiteJobs[{i}].maxRunAgeHours must be positive.");
        }

        foreach (var (s, i) in (SqliteBackupDirs ?? []).Select((s, i) => (s, i)))
        {
            if (string.IsNullOrWhiteSpace(s.Name)) errors.Add($"sqliteBackupDirs[{i}].name is empty.");
            if (string.IsNullOrWhiteSpace(s.Alias)) errors.Add($"sqliteBackupDirs[{i}].alias is empty.");
            if (string.IsNullOrWhiteSpace(s.Path)) errors.Add($"sqliteBackupDirs[{i}].path is empty.");
        }

        if (PbsOffsite is { } off && string.IsNullOrWhiteSpace(off.Alias))
            errors.Add("pbsOffsite.alias is empty.");
        if (PbsOffsite is { } pbsOffsite && pbsOffsite.MaxRunAgeHours <= 0)
            errors.Add("pbsOffsite.maxRunAgeHours must be positive.");
        if (PbsMaintenance is { } pm && string.IsNullOrWhiteSpace(pm.ExecAlias))
            errors.Add("pbsMaintenance.execAlias is empty.");

        if (DashboardDrift is { } dd)
        {
            if (string.IsNullOrWhiteSpace(dd.K3sMasterAlias))
                errors.Add("dashboardDrift.k3sMasterAlias is empty.");
            foreach (var (h, i) in (dd.DashboardHostAliases ?? []).Select((h, i) => (h, i)))
            {
                if (string.IsNullOrWhiteSpace(h))
                    errors.Add($"dashboardDrift.dashboardHostAliases[{i}] is empty.");
            }
        }

        var kubernetesNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cluster, i) in (KubernetesClusters ?? []).Select((c, i) => (c, i)))
        {
            if (string.IsNullOrWhiteSpace(cluster.Name)) errors.Add($"kubernetesClusters[{i}].name is empty.");
            else if (!kubernetesNames.Add(cluster.Name)) errors.Add($"kubernetesClusters[{i}].name '{cluster.Name}' is duplicated.");
            if (string.IsNullOrWhiteSpace(cluster.Alias)) errors.Add($"kubernetesClusters[{i}].alias is empty.");
            if (string.IsNullOrWhiteSpace(cluster.Kubectl)) errors.Add($"kubernetesClusters[{i}].kubectl is empty.");
            if (cluster.VeleroNamespace is { } ns && !IsKubernetesNamespace(ns))
                errors.Add($"kubernetesClusters[{i}].veleroNamespace '{ns}' is not a valid Kubernetes namespace.");
            if (cluster.VeleroNamespace is null && !cluster.CheckWorkloads)
                errors.Add($"kubernetesClusters[{i}] disables both Velero and workload checks, so it would audit nothing.");
            if (cluster.MaxBackupAgeHours <= 0) errors.Add($"kubernetesClusters[{i}].maxBackupAgeHours must be positive.");
        }

        Reporting?.Validate(errors);

        var s3Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (bucket, i) in (ObjectStorageBuckets ?? []).Select((b, i) => (b, i)))
        {
            if (string.IsNullOrWhiteSpace(bucket.Name))
                errors.Add($"objectStorageBuckets[{i}].name is empty.");
            else if (!s3Names.Add(bucket.Name))
                errors.Add($"objectStorageBuckets[{i}].name '{bucket.Name}' is duplicated.");

            if (string.IsNullOrWhiteSpace(bucket.Bucket))
                errors.Add($"objectStorageBuckets[{i}].bucket is empty.");
            else if (bucket.Bucket.Length is < 3 or > 63 ||
                     !bucket.Bucket.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') ||
                     !char.IsAsciiLetterOrDigit(bucket.Bucket[0]) || !char.IsAsciiLetterOrDigit(bucket.Bucket[^1]))
                errors.Add($"objectStorageBuckets[{i}].bucket '{bucket.Bucket}' is not a valid S3 bucket name.");

            if (!Uri.TryCreate(bucket.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("http" or "https"))
                errors.Add($"objectStorageBuckets[{i}].endpoint must be an http(s) URL.");
            else if (endpoint.UserInfo.Length > 0)
                errors.Add($"objectStorageBuckets[{i}].endpoint must not contain credentials.");
            else if (endpoint.AbsolutePath != "/" || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)
                errors.Add($"objectStorageBuckets[{i}].endpoint must be an origin URL without a path, query, or fragment.");

            if (string.IsNullOrWhiteSpace(bucket.Region))
                errors.Add($"objectStorageBuckets[{i}].region is empty.");
            if (string.IsNullOrWhiteSpace(bucket.AccessKey) && string.IsNullOrWhiteSpace(bucket.AccessKeyFile))
                errors.Add($"objectStorageBuckets[{i}] needs accessKey or accessKeyFile.");
            if (string.IsNullOrWhiteSpace(bucket.SecretKey) && string.IsNullOrWhiteSpace(bucket.SecretKeyFile))
                errors.Add($"objectStorageBuckets[{i}] needs secretKey or secretKeyFile.");
            if (!string.IsNullOrWhiteSpace(bucket.AccessKey) && !string.IsNullOrWhiteSpace(bucket.AccessKeyFile))
                errors.Add($"objectStorageBuckets[{i}].accessKey and accessKeyFile are both set — pick one.");
            if (!string.IsNullOrWhiteSpace(bucket.SecretKey) && !string.IsNullOrWhiteSpace(bucket.SecretKeyFile))
                errors.Add($"objectStorageBuckets[{i}].secretKey and secretKeyFile are both set — pick one.");
            if (!bucket.CheckObjectLock && bucket.ObjectLockRequired)
                errors.Add($"objectStorageBuckets[{i}].objectLockRequired is true while checkObjectLock is false.");
            if (!bucket.CheckObjectLock && bucket.MinRetentionDays is not null)
                errors.Add($"objectStorageBuckets[{i}].minRetentionDays requires checkObjectLock.");
            if (bucket.MinRetentionDays is { } days && days <= 0)
                errors.Add($"objectStorageBuckets[{i}].minRetentionDays must be positive.");
            if (bucket.CheckNewestObject && bucket.MaxNewestObjectAgeHours <= 0)
                errors.Add($"objectStorageBuckets[{i}].maxNewestObjectAgeHours must be positive when checkNewestObject is true.");
            if (bucket.MaxListKeys is < 1 or > 1000)
                errors.Add($"objectStorageBuckets[{i}].maxListKeys must be between 1 and 1000.");
            if (bucket.MaxListRequests is < 1 or > 100)
                errors.Add($"objectStorageBuckets[{i}].maxListRequests must be between 1 and 100.");
        }

        if (Plex is { } plex)
        {
            if (string.IsNullOrWhiteSpace(plex.Alias)) errors.Add("plex.alias is empty.");
            // Absolute paths only: a relative one would resolve against the SSH
            // user's home and quietly audit the wrong place.
            if (string.IsNullOrWhiteSpace(plex.DataDir)) errors.Add("plex.dataDir is empty.");
            else if (!plex.DataDir.StartsWith('/')) errors.Add($"plex.dataDir '{plex.DataDir}' must be an absolute path.");
            if (plex.BackupDir is { } backupDir && !backupDir.StartsWith('/'))
                errors.Add($"plex.backupDir '{backupDir}' must be an absolute path (null = Plex's default).");
            if (plex.MaxBackupAgeDays <= 0) errors.Add("plex.maxBackupAgeDays must be positive.");
        }

        return errors;
    }

    private static bool IsKubernetesNamespace(string value)
    {
        if (value.Length is < 1 or > 63 || value[0] == '-' || value[^1] == '-')
            return false;
        return value.All(c => (c is >= 'a' and <= 'z') || char.IsAsciiDigit(c) || c == '-');
    }

    public IReadOnlyList<Suppression> LoadSuppressions(string configDir)
    {
        if (SuppressionsFile is null)
            return [];
        var path = Path.IsPathRooted(SuppressionsFile)
            ? SuppressionsFile
            : Path.Combine(configDir, SuppressionsFile);
        return JsonSerializer.Deserialize<List<Suppression>>(File.ReadAllText(path), JsonOptions) ?? [];
    }
}

public sealed record LogicalDbBackupConfig(
    string Host,
    string Path,
    IReadOnlyList<string> CoversHosts,
    double MaxDumpAgeHours = 26,
    string Method = "pg_dumpall",
    bool RequireProdNaming = true);

public sealed record TrueNasCliConfig(
    string Alias,
    IReadOnlyList<string> ExcludeDatasets,
    double MaxSnapshotAgeHours = 26,
    double MaxSyncAgeHours = 26,
    double MaxRunAgeHours = 6);

public sealed record PbsOffsiteCliConfig(
    string Alias,
    string LogPath,
    string RcloneRemote,
    string TargetName,
    double MaxSyncAgeHours = 26,
    double MaxRunAgeHours = 6);

public sealed record PbsMaintenanceCliConfig(
    string ExecAlias,
    int ContainerId,
    string Datastore,
    string Host,
    double MaxGcAgeDays = 7,
    double MaxVerifyAgeHours = 50,
    double MaxSyncJobAgeHours = 26,
    // proxmox-backup-client backup ids (usually hostnames) expected under host/
    // in the datastore — bare-metal hosts backed up straight to PBS.
    IReadOnlyList<string>? HostBackups = null,
    double MaxHostBackupAgeHours = 26);

public sealed record DashboardDriftCliConfig(
    string K3sMasterAlias,
    IReadOnlyList<string> DashboardHostAliases);
