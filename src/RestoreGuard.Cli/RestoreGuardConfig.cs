using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using RestoreGuard.Core;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.Kubernetes;
using RestoreGuard.Providers.Plex;
using RestoreGuard.Providers.Pve;
using RestoreGuard.Providers.S3;

namespace RestoreGuard.Cli;

/// <summary>
/// restoreguard.json. The descriptions here and on the section records are what
/// `restoreguard schema` prints. A parameter without a default is a required setting.
/// </summary>
public sealed record RestoreGuardConfig(
    [Description("Docker hosts. Compares each container's declared compose mounts with its live mounts, and finds containers that run an outdated compose config.")]
    IReadOnlyList<DockerHostConfig>? DockerHosts = null,
    [Description("Scheduled database dump jobs, one entry per job and method. Dump files must be named <container>_<yyyyMMdd>.sql.gz.")]
    IReadOnlyList<LogicalDbBackupConfig>? LogicalDbBackups = null,
    [Description("Proxmox VE nodes. Every VM and container needs a fresh image backup (PBS or vzdump).")]
    IReadOnlyList<PveNodeConfig>? PveNodes = null,
    [Description("Age limit in hours for each guest's newest image backup.")]
    double PbsMaxSnapshotAgeHours = 26,
    [Description("One TrueNAS SCALE box: pool health and scrubs, capacity, snapshot freshness, cloud-sync tasks.")]
    TrueNasCliConfig? TrueNas = null,
    [Description("Legacy single-job form of offsiteJobs. Use offsiteJobs instead.")]
    PbsOffsiteCliConfig? PbsOffsite = null,
    [Description("One Proxmox Backup Server that runs in a container: garbage collection, verify jobs, sync jobs, host backups.")]
    PbsMaintenanceCliConfig? PbsMaintenance = null,
    [Description("SMART health of physical disks. SSH destinations of the machines that own the disks (hypervisors, bare metal): a VM only sees virtual disks.")]
    IReadOnlyList<string>? SmartHosts = null,
    [Description("File-level backup sources. Each one must hold a fresh backup: an empty repository or folder is RED.")]
    IReadOnlyList<Providers.FileBackups.FileBackupSource>? FileBackups = null,
    [Description("Path of the list of accepted findings, relative to this file. Its shape: restoreguard schema suppressions.")]
    string? SuppressionsFile = null,
    [Description("ZFS datasets outside TrueNAS. The source must keep getting snapshots and, when a target is set, the replica must keep up.")]
    IReadOnlyList<Providers.Zfs.ZfsReplicationConfig>? ZfsReplications = null,
    [Description("Scheduled off-site sync jobs, one entry per script. The script must log '=== <yyyy-MM-dd HH:mm> <host> sync start ===' and '=== sync finished rc=N ==='.")]
    IReadOnlyList<Providers.Offsite.OffsiteJobConfig>? OffsiteJobs = null,
    [Description("Plain-copy (rsync, cp) backup folders of app data. Scanned recursively for -wal and -shm files, which prove a database was copied while open.")]
    IReadOnlyList<Providers.Sqlite.SqliteBackupDirConfig>? SqliteBackupDirs = null,
    // Report destinations live in their OWN self-contained file (default the wizard
    // writes: reporting.json) so the SAME file can be handed to another tool — e.g.
    // HCC reads it to connect to the exact same folder/bucket/DB and pull the reports
    // RestoreGuard wrote there. The inline `Reporting` section is the legacy form.
    [Description("Path of the file that says where reports are delivered, relative to this file. Its shape: restoreguard schema reporting. Omit it and reports go to a per-user folder.")]
    string? ReportingFile = null,
    [Description("Legacy inline form of reportingFile. Set one or the other, not both.")]
    ReportingConfig? Reporting = null,
    [Description("Checks that running containers with published ports are listed in the Homepage dashboard on k3s.")]
    DashboardDriftCliConfig? DashboardDrift = null,
    [Description("Kubernetes or K3s clusters: node and deployment health, and a Velero backup for every bound volume claim.")]
    IReadOnlyList<KubernetesClusterConfig>? KubernetesClusters = null,
    [Description("S3-compatible buckets that hold backups: versioning, Object Lock, and optionally the newest object's age. Read with signed GET requests from the machine that runs restoreguard.")]
    IReadOnlyList<S3BucketConfig>? ObjectStorageBuckets = null,
    [Description("One Plex Media Server: its own scheduled database backup must be fresh and not empty.")]
    PlexConfig? Plex = null)
{
    public const string NothingToAudit =
        "Nothing to audit: every section of the config is optional, but at least one has to check something "
        + "(`restoreguard schema` describes them).";

    [JsonPropertyOrder(-1)] // written first, like the parameter it replaces
    public IReadOnlyList<DockerHostConfig> DockerHosts { get; init; } = DockerHosts ?? [];

    /// <summary>The sections that would check something and are absent. pbsOffsite is the
    /// older form of offsiteJobs: either one covers off-site jobs.</summary>
    public IReadOnlyList<string> NotConfigured() =>
    [
        .. new (string Section, bool Present)[]
        {
            ("dockerHosts", DockerHosts.Count > 0),
            ("logicalDbBackups", LogicalDbBackups is { Count: > 0 }),
            ("pveNodes", PveNodes is { Count: > 0 }),
            ("trueNas", TrueNas is not null),
            ("pbsMaintenance", PbsMaintenance is not null),
            ("smartHosts", SmartHosts is { Count: > 0 }),
            ("fileBackups", FileBackups is { Count: > 0 }),
            ("zfsReplications", ZfsReplications is { Count: > 0 }),
            ("offsiteJobs", OffsiteJobs is { Count: > 0 } || PbsOffsite is not null),
            ("sqliteBackupDirs", SqliteBackupDirs is { Count: > 0 }),
            ("dashboardDrift", DashboardDrift is not null),
            ("kubernetesClusters", KubernetesClusters is { Count: > 0 }),
            ("objectStorageBuckets", ObjectStorageBuckets is { Count: > 0 }),
            ("plex", Plex is not null),
        }.Where(s => !s.Present).Select(s => s.Section),
    ];

    /// <summary>Every machine an audit with this config logs in to.</summary>
    public IReadOnlyList<string> SshDestinations() =>
    [
        .. new IEnumerable<string?>[]
        {
            DockerHosts.Select(h => h.Alias),
            (LogicalDbBackups ?? []).Select(d => d.Host),
            (PveNodes ?? []).Select(n => n.Alias),
            [TrueNas?.Alias, PbsMaintenance?.ExecAlias, PbsOffsite?.Alias, Plex?.Alias, DashboardDrift?.K3sMasterAlias],
            SmartHosts ?? [],
            (FileBackups ?? []).Select(s => s.Alias),
            (ZfsReplications ?? []).SelectMany(z => new[] { z.SourceAlias, z.TargetAlias }),
            (OffsiteJobs ?? []).Select(o => o.Alias),
            (SqliteBackupDirs ?? []).Select(s => s.Alias),
            DashboardDrift?.DashboardHostAliases ?? [],
            (KubernetesClusters ?? []).Select(c => c.Alias),
        }.SelectMany(s => s).OfType<string>().Where(s => s.Length > 0).Distinct(StringComparer.Ordinal),
    ];

    /// <summary>Reads the config and the files it points at. Returns null, with every
    /// problem in <paramref name="errors"/>, unless all of it is usable.</summary>
    public static RestoreGuardConfig? Load(string path, List<string> errors)
    {
        if (!File.Exists(path))
        {
            errors.Add($"Config not found: {path} (run bare `restoreguard` for guided setup, `restoreguard guide` to set it up by other means, or pass -c <path>).");
            return null;
        }

        if (ConfigJson.Read<RestoreGuardConfig>(path, root: "", errors) is not { } config)
            return null;
        errors.AddRange(config.Validate());
        // These two resolve against the config's directory, which Validate() does not know.
        var configDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        config.LoadReporting(configDir, errors);
        config.LoadSuppressions(configDir, errors);
        return errors.Count == 0 ? config : null;
    }

    /// <summary>Same, but throws: for callers that know the config is good.</summary>
    public static RestoreGuardConfig Load(string path)
    {
        var errors = new List<string>();
        return Load(path, errors) ?? throw new InvalidDataException(string.Join(Environment.NewLine, errors));
    }

    /// <summary>Same, but prints the problems and the fix hint.</summary>
    public static RestoreGuardConfig? LoadValidated(string path)
    {
        var errors = new List<string>();
        var config = Load(path, errors);
        if (config is null)
            PrintProblems(path, errors);
        return config;
    }

    public static void PrintProblems(string path, IReadOnlyList<string> errors)
    {
        if (!File.Exists(path))
        {
            Console.Error.WriteLine(errors[0]);
            return;
        }
        Console.Error.WriteLine($"Config {path} has problems:");
        foreach (var e in errors)
            Console.Error.WriteLine($"  - {e}");
        Console.Error.WriteLine("Fix the file by hand (`restoreguard schema` prints every setting), or run `restoreguard init` to redo guided setup.");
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

        var reporting = ConfigJson.Read<ReportingConfig>(path, root: "reporting", errors);
        reporting?.Validate(errors);
        return new ResolvedReporting(reporting, Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    /// <summary>Catches configs that would produce garbage SSH errors mid-run (empty
    /// host/path fields above all: a half-answered wizard, a hand-edit typo), and values
    /// that would make a remote command do something else than read. Every setting that
    /// reaches a command must pass one of the <see cref="Shell"/> rules here.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        void Check(string setting, string? problem)
        {
            if (problem is not null) errors.Add($"{setting} {problem}");
        }
        void CheckIfSet(string setting, string? value, Func<string?, string?> problem)
        {
            if (!string.IsNullOrWhiteSpace(value)) Check(setting, problem(value));
        }
        // These sections find an entry's backups by its name.
        void CheckNames(string section, IEnumerable<string> names)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, i) in names.Select((n, i) => (n, i)))
            {
                if (!string.IsNullOrWhiteSpace(name) && !seen.Add(name))
                    errors.Add($"{section}[{i}].name '{name}' is used twice: a dead backup could hide behind the other one.");
            }
        }

        foreach (var (h, i) in DockerHosts.Select((h, i) => (h, i)))
        {
            Check($"dockerHosts[{i}].alias", Shell.DestinationProblem(h.Alias));
            Check($"dockerHosts[{i}].dockerPath", Shell.DockerProblem(h.DockerPath));
        }

        foreach (var (db, i) in (LogicalDbBackups ?? []).Select((db, i) => (db, i)))
        {
            Check($"logicalDbBackups[{i}].host", Shell.DestinationProblem(db.Host));
            Check($"logicalDbBackups[{i}].path", Shell.ArgumentProblem(db.Path));
            // Coverage is judged against the containers found on dockerHosts, so a host
            // that is not listed there would pass without a single database being checked.
            if (db.CoversHosts.Count == 0)
                errors.Add($"logicalDbBackups[{i}].coversHosts is empty, so this job would check nothing.");
            foreach (var host in db.CoversHosts.Except(DockerHosts.Select(h => h.Alias), StringComparer.OrdinalIgnoreCase))
                errors.Add($"logicalDbBackups[{i}].coversHosts: '{host}' is not an alias in dockerHosts, so none of its databases would be checked. "
                    + "Add it there, or watch only the dump folder with fileBackups (kind dir).");
            if (db.Method is not ("pg_dumpall" or "mysqldump" or "mongodump"))
                errors.Add($"logicalDbBackups[{i}].method '{db.Method}' is unknown (pg_dumpall, mysqldump, mongodump).");
        }

        foreach (var (n, i) in (PveNodes ?? []).Select((n, i) => (n, i)))
        {
            Check($"pveNodes[{i}].alias", Shell.DestinationProblem(n.Alias));
            Check($"pveNodes[{i}].node", Shell.NameProblem(n.Node));
            foreach (var (storage, j) in (n.BackupStorages ?? []).Select((s, j) => (s, j)))
                Check($"pveNodes[{i}].backupStorages[{j}]", Shell.NameProblem(storage));
        }
        // 0 = not set: 0.1.16 and older wrote it when `r` (reporting) rewrote a config without it.
        if (PbsMaxSnapshotAgeHours < 0) errors.Add("pbsMaxSnapshotAgeHours must be positive.");

        if (TrueNas is { } trueNas)
        {
            Check("trueNas.alias", Shell.DestinationProblem(trueNas.Alias));
            foreach (var (dataset, i) in (trueNas.ExcludeDatasets ?? []).Select((d, i) => (d, i)))
                Check($"trueNas.excludeDatasets[{i}]", DatasetProblem(dataset));
            if (trueNas.MaxRunAgeHours <= 0) errors.Add("trueNas.maxRunAgeHours must be positive.");
        }

        foreach (var (h, i) in (SmartHosts ?? []).Select((h, i) => (h, i)))
            Check($"smartHosts[{i}]", Shell.DestinationProblem(h));

        CheckNames("fileBackups", (FileBackups ?? []).Select(s => s.Name));
        foreach (var (s, i) in (FileBackups ?? []).Select((s, i) => (s, i)))
        {
            if (string.IsNullOrWhiteSpace(s.Name)) errors.Add($"fileBackups[{i}].name is empty.");
            Check($"fileBackups[{i}].alias", Shell.DestinationProblem(s.Alias));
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
            CheckIfSet($"fileBackups[{i}].repo", s.Repo, Shell.RepositoryProblem);
            CheckIfSet($"fileBackups[{i}].passwordFile", s.PasswordFile, Shell.ArgumentProblem);
            CheckIfSet($"fileBackups[{i}].path", s.Path, Shell.ArgumentProblem);
            CheckIfSet($"fileBackups[{i}].snapperConfig", s.SnapperConfig, Shell.ArgumentProblem);
            CheckIfSet($"fileBackups[{i}].canaryPath", s.CanaryPath, CanaryProblem);
            if (s.Vmid <= 0) errors.Add($"fileBackups[{i}].vmid must be positive.");
            if (!string.IsNullOrWhiteSpace(s.CanaryPath) && s.Kind is not ("restic" or "borg"))
                errors.Add($"fileBackups[{i}].canaryPath is only supported for restic and borg (kind is '{s.Kind}').");
        }

        CheckNames("zfsReplications", (ZfsReplications ?? []).Select(z => z.Name));
        foreach (var (z, i) in (ZfsReplications ?? []).Select((z, i) => (z, i)))
        {
            if (string.IsNullOrWhiteSpace(z.Name)) errors.Add($"zfsReplications[{i}].name is empty.");
            Check($"zfsReplications[{i}].sourceAlias", Shell.DestinationProblem(z.SourceAlias));
            Check($"zfsReplications[{i}].sourceDataset", Shell.ArgumentProblem(z.SourceDataset));
            CheckIfSet($"zfsReplications[{i}].targetAlias", z.TargetAlias, Shell.DestinationProblem);
            CheckIfSet($"zfsReplications[{i}].targetDataset", z.TargetDataset, Shell.ArgumentProblem);
            // Target comes as a pair or not at all — half a target silently checks nothing.
            if (string.IsNullOrWhiteSpace(z.TargetAlias) != string.IsNullOrWhiteSpace(z.TargetDataset))
                errors.Add($"zfsReplications[{i}] needs BOTH targetAlias and targetDataset (or neither for snapshot-only).");
        }

        CheckNames("offsiteJobs", (OffsiteJobs ?? []).Select(o => o.Name));
        foreach (var (o, i) in (OffsiteJobs ?? []).Select((o, i) => (o, i)))
        {
            if (string.IsNullOrWhiteSpace(o.Name)) errors.Add($"offsiteJobs[{i}].name is empty.");
            Check($"offsiteJobs[{i}].alias", Shell.DestinationProblem(o.Alias));
            Check($"offsiteJobs[{i}].logPath", Shell.ArgumentProblem(o.LogPath));
            CheckIfSet($"offsiteJobs[{i}].rcloneRemote", o.RcloneRemote, Shell.RcloneRemoteProblem);
            if (o.MaxRunAgeHours <= 0) errors.Add($"offsiteJobs[{i}].maxRunAgeHours must be positive.");
        }

        foreach (var (s, i) in (SqliteBackupDirs ?? []).Select((s, i) => (s, i)))
        {
            if (string.IsNullOrWhiteSpace(s.Name)) errors.Add($"sqliteBackupDirs[{i}].name is empty.");
            Check($"sqliteBackupDirs[{i}].alias", Shell.DestinationProblem(s.Alias));
            Check($"sqliteBackupDirs[{i}].path", Shell.ArgumentProblem(s.Path));
        }

        if (PbsOffsite is { } off)
        {
            Check("pbsOffsite.alias", Shell.DestinationProblem(off.Alias));
            Check("pbsOffsite.logPath", Shell.ArgumentProblem(off.LogPath));
            Check("pbsOffsite.rcloneRemote", Shell.RcloneRemoteProblem(off.RcloneRemote));
            if (off.MaxRunAgeHours <= 0) errors.Add("pbsOffsite.maxRunAgeHours must be positive.");
        }
        if (PbsMaintenance is { } pm)
        {
            Check("pbsMaintenance.execAlias", Shell.DestinationProblem(pm.ExecAlias));
            Check("pbsMaintenance.datastore", Shell.NameProblem(pm.Datastore));
            if (pm.ContainerId <= 0) errors.Add("pbsMaintenance.containerId must be positive.");
            foreach (var (id, i) in (pm.HostBackups ?? []).Select((id, i) => (id, i)))
                Check($"pbsMaintenance.hostBackups[{i}]", Shell.NameProblem(id));
        }

        if (DashboardDrift is { } dd)
        {
            Check("dashboardDrift.k3sMasterAlias", Shell.DestinationProblem(dd.K3sMasterAlias));
            if (dd.DashboardHostAliases.Count == 0)
                errors.Add("dashboardDrift.dashboardHostAliases is empty, so no container would be checked.");
            foreach (var (h, i) in dd.DashboardHostAliases.Select((h, i) => (h, i)))
                Check($"dashboardDrift.dashboardHostAliases[{i}]", Shell.DestinationProblem(h));
        }

        var kubernetesNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cluster, i) in (KubernetesClusters ?? []).Select((c, i) => (c, i)))
        {
            if (string.IsNullOrWhiteSpace(cluster.Name)) errors.Add($"kubernetesClusters[{i}].name is empty.");
            else if (!kubernetesNames.Add(cluster.Name)) errors.Add($"kubernetesClusters[{i}].name '{cluster.Name}' is duplicated.");
            Check($"kubernetesClusters[{i}].alias", Shell.DestinationProblem(cluster.Alias));
            Check($"kubernetesClusters[{i}].kubectl", Shell.KubectlProblem(cluster.Kubectl));
            if (cluster.VeleroNamespace is { } ns)
                Check($"kubernetesClusters[{i}].veleroNamespace '{ns}'", NamespaceProblem(ns));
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
            Check("plex.alias", Shell.DestinationProblem(plex.Alias));
            Check("plex.dataDir", FullPathProblem(plex.DataDir));
            if (plex.BackupDir is not null) Check("plex.backupDir", FullPathProblem(plex.BackupDir));
            if (plex.MaxBackupAgeDays <= 0) errors.Add("plex.maxBackupAgeDays must be positive.");
        }

        return errors;
    }

    internal static string? NamespaceProblem(string? value) =>
        value is { Length: >= 1 and <= 63 } && value[0] != '-' && value[^1] != '-'
        && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
            ? null : "is not a valid Kubernetes namespace.";

    /// <summary>An exclusion is compared with the dataset names TrueNAS reports, so one
    /// written any other way would protect nothing.</summary>
    internal static string? DatasetProblem(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() == value && !value.Contains("//")
        && value[0] != '/' && value[^1] != '/' && !value.Any(char.IsControl)
            ? null : "must be a dataset as TrueNAS shows it (tank/private, not a path like /mnt/tank/private), or it would exclude nothing.";

    /// <summary>A relative path would resolve against the SSH user's home and quietly
    /// audit the wrong place.</summary>
    internal static string? FullPathProblem(string? value) =>
        Shell.ArgumentProblem(value) ?? (value![0] == '/' ? null : "must be an absolute path.");

    /// <summary>borg gets the path without its leading slash.</summary>
    internal static string? CanaryProblem(string? value) =>
        Shell.ArgumentProblem(value) ?? Shell.ArgumentProblem(value!.TrimStart('/'));

    /// <summary>The accepted findings. Adds any problem to <paramref name="errors"/>: an
    /// entry with a misspelled "expires" would silently hide its finding forever.</summary>
    public IReadOnlyList<Suppression> LoadSuppressions(string configDir, List<string> errors)
    {
        if (SuppressionsFile is null)
            return [];
        var path = Path.IsPathRooted(SuppressionsFile)
            ? SuppressionsFile
            : Path.Combine(configDir, SuppressionsFile);
        if (!File.Exists(path))
        {
            errors.Add($"suppressionsFile not found: {path} (create it with an empty list, [], or remove the setting).");
            return [];
        }
        return ConfigJson.Read<List<Suppression>>(path, root: "suppressions", errors) ?? [];
    }
}

public sealed record LogicalDbBackupConfig(
    [Description("Where the dump files land. " + ConfigText.SshDestination)]
    string Host,
    [Description("Folder that holds the dump files.")]
    string Path,
    [Description("dockerHosts aliases whose database containers this job must dump.")]
    IReadOnlyList<string> CoversHosts,
    [Description("Age limit in hours for each database's newest dump. 26 suits a nightly job.")]
    double MaxDumpAgeHours = 26,
    [Description("The tool the job runs. A container whose engine needs another tool is RED: such a dump looks fine and cannot be restored.")]
    [AllowedValues("pg_dumpall", "mysqldump", "mongodump")]
    string Method = "pg_dumpall",
    [Description("true: the job dumps only containers with 'prod' in their name, 'staging' is skipped, and any other database container is RED. false: every running database container needs a dump.")]
    bool RequireProdNaming = true);

public sealed record TrueNasCliConfig(
    [Description(ConfigText.SshDestination + " Needs an admin user that can run midclt.")]
    string Alias,
    [Description("Datasets the owner does not want audited, as TrueNAS shows them (tank/private, not /mnt/tank/private). They are dropped, with their children, before anything looks at them.")]
    IReadOnlyList<string>? ExcludeDatasets = null,
    [Description("Age limit in hours for each dataset's newest automatic snapshot.")]
    double MaxSnapshotAgeHours = 26,
    [Description("Age limit in hours for the last finished run of each cloud-sync task.")]
    double MaxSyncAgeHours = 26,
    [Description("How many hours a cloud-sync task may keep running before it counts as stuck.")]
    double MaxRunAgeHours = 6);

public sealed record PbsOffsiteCliConfig(
    [Description("The machine that runs the sync. " + ConfigText.SshDestination)]
    string Alias,
    [Description("Log file of the sync script, with the same markers as offsiteJobs.")]
    string LogPath,
    [Description("rclone remote the datastore is copied to, for example 'onedrive:'.")]
    string RcloneRemote,
    [Description("Name for this datastore in the report.")]
    string TargetName,
    [Description("Age limit in hours for the last finished sync.")]
    double MaxSyncAgeHours = 26,
    [Description("How many hours a sync may keep running before it counts as stuck.")]
    double MaxRunAgeHours = 6);

public sealed record PbsMaintenanceCliConfig(
    [Description("The Proxmox VE host that runs the PBS container (needs root, for pct exec). " + ConfigText.SshDestination)]
    string ExecAlias,
    [Description("Numeric id of the PBS container on that host.")]
    int ContainerId,
    [Description("Datastore name inside PBS.")]
    string Datastore,
    [Description("Name for this server in the report, usually the Proxmox node name.")]
    string Host,
    [Description("Age limit in days for the last garbage collection.")]
    double MaxGcAgeDays = 7,
    [Description("Age limit in hours for the last finished verification, which must also have passed.")]
    double MaxVerifyAgeHours = 50,
    [Description("Age limit in hours for the last PBS-to-PBS sync. Sync jobs are found automatically.")]
    double MaxSyncJobAgeHours = 26,
    [Description("Backup ids (usually hostnames) of machines that back up straight to this datastore with proxmox-backup-client.")]
    IReadOnlyList<string>? HostBackups = null,
    [Description("Age limit in hours for each of those host backups.")]
    double MaxHostBackupAgeHours = 26);

public sealed record DashboardDriftCliConfig(
    [Description("The k3s node to read the Homepage config from. " + ConfigText.SshDestination)]
    string K3sMasterAlias,
    [Description("Docker hosts to scan for containers with published ports. SSH destinations.")]
    IReadOnlyList<string> DashboardHostAliases);
