using System.Diagnostics;
using RestoreGuard.Checks;
using RestoreGuard.Core;
using RestoreGuard.Core.Model;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Dashboard;
using RestoreGuard.Providers.DbDump;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.FileBackups;
using RestoreGuard.Providers.Offsite;
using RestoreGuard.Providers.Pve;
using RestoreGuard.Providers.Smart;
using RestoreGuard.Providers.TrueNas;
using RestoreGuard.Providers.Kubernetes;
using RestoreGuard.Providers.Plex;
using RestoreGuard.Providers.S3;

namespace RestoreGuard.Cli;

/// <summary>Runs one full audit: all configured providers in parallel, checks, report.</summary>
public static class AuditRunner
{
    public static async Task<int> RunAsync(RestoreGuardConfig config, string configDir, ISshProvider ssh, bool jsonOutput)
    {
        // Any problem with the list already stopped the config from loading.
        var suppressions = config.LoadSuppressions(configDir, []);

        var docker = new DockerProvider(ssh);
        var kubernetes = new KubernetesProvider(ssh, Progress);
        var dbDump = new DbDumpProvider(ssh);
        var pve = new PveProvider(ssh);

        // Every probe registers here so the ticker below can name what is
        // still running — a silent parallel audit is indistinguishable from a
        // frozen one, and that ambiguity is itself a bug.
        var probes = new List<(string Section, string Host, Task Task, Func<bool> Ok)>();
        Task<(string Host, T? Result, string? Error)> Track<T>(
            string section, string host, Task<T> task, Func<T, string?>? partialError = null) where T : class
        {
            var wrapped = WithHost(section, host, task, partialError);
            probes.Add((section, host, wrapped, () => wrapped.Result.Error is null));
            return wrapped;
        }

        var dockerTasks = config.DockerHosts
            .Select(h => Track("dockerHosts", h.Alias, docker.GetServicesAsync(h)))
            .ToList();
        var kubernetesTasks = (config.KubernetesClusters ?? [])
            .Select(c => Track("kubernetesClusters", c.Alias, kubernetes.GetClusterAsync(c)))
            .ToList();
        var pveTasks = (config.PveNodes ?? [])
            .Select(n => Track("pveNodes", n.Alias, pve.GetNodeAsync(n)))
            .ToList();
        var dumpTasks = (config.LogicalDbBackups ?? [])
            .Select(db => Track("logicalDbBackups", db.Host, dbDump.GetArtifactsAsync(db.Host, db.Path, db.Method)))
            .ToList();
        var trueNasTask = config.TrueNas is { } tn
            ? Track("trueNas", tn.Alias, new TrueNasProvider(ssh).GetAsync(new TrueNasConfig(tn.Alias, tn.ExcludeDatasets ?? [])))
            : Task.FromResult<(string, TrueNasProvider.TrueNasInventory?, string?)>(("", null, null));
        var offsiteProvider = new PbsOffsiteProvider(ssh);
        var offsiteTask = config.PbsOffsite is { } off
            ? Track("pbsOffsite", off.Alias, offsiteProvider.GetAsync(new PbsOffsiteConfig(off.Alias, off.LogPath, off.RcloneRemote, off.TargetName)), s => s.RemoteError)
            : Task.FromResult<(string, PbsOffsiteProvider.OffsiteState?, string?)>(("", null, null));
        var offsiteJobTasks = (config.OffsiteJobs ?? [])
            .Select(o => Track("offsiteJobs", $"{o.Alias} ({o.Name})", offsiteProvider.GetJobAsync(o), s => s.RemoteError))
            .ToList();
        var maintenanceTask = config.PbsMaintenance is { } pm
            ? Track("pbsMaintenance", pm.ExecAlias, new PbsMaintenanceProvider(ssh).GetAsync(new PbsMaintenanceConfig(pm.ExecAlias, pm.ContainerId, pm.Datastore, pm.HostBackups)))
            : Task.FromResult<(string, DatastoreMaintenance?, string?)>(("", null, null));
        var smartProvider = new SmartProvider(ssh);
        var smartTasks = (config.SmartHosts ?? [])
            .Select(h => Track("smartHosts", h, smartProvider.GetAsync(h)))
            .ToList();
        var fileBackupProvider = new FileBackupProvider(ssh);
        var fileBackupTasks = (config.FileBackups ?? [])
            .Select(s => Track("fileBackups", $"{s.Alias} ({s.Name})", fileBackupProvider.GetAsync(s)))
            .ToList();
        var canaryTasks = (config.FileBackups ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.CanaryPath))
            .Select(s => Track("fileBackups", $"{s.Alias} ({s.Name}, canary)", fileBackupProvider.ProbeCanaryAsync(s)))
            .ToList();
        var zfsProvider = new Providers.Zfs.ZfsProvider(ssh);
        var zfsTasks = (config.ZfsReplications ?? [])
            .Select(z => Track("zfsReplications", $"{z.SourceAlias} ({z.Name})", zfsProvider.GetAsync(z)))
            .ToList();
        var sqliteProvider = new Providers.Sqlite.SqliteBackupProvider(ssh);
        var sqliteTasks = (config.SqliteBackupDirs ?? [])
            .Select(s => Track("sqliteBackupDirs", $"{s.Alias} ({s.Name})", sqliteProvider.GetAsync(s)))
            .ToList();
        var plexTask = config.Plex is { } plex
            ? Track("plex", plex.Alias, new PlexProvider(ssh).GetAsync(plex))
            : Task.FromResult<(string, PlexState?, string?)>(("", null, null));
        var objectStorageProvider = new S3ObjectStorageProvider();
        var objectStorageTasks = (config.ObjectStorageBuckets ?? [])
            .Select(bucket => Track("objectStorageBuckets", bucket.Name, objectStorageProvider.GetBucketAsync(bucket, configDir)))
            .ToList();

        // Dashboard registration drift probe: fetch Homepage ConfigMap from k3s
        // master, then docker ps from each configured host.
        var dashboardProvider = new DashboardProvider(ssh);
        var dashboardTask = config.DashboardDrift is { } dd
            ? Track("dashboardDrift", dd.K3sMasterAlias,
                dashboardProvider.GetProbeAsync(
                    dd.K3sMasterAlias,
                    dd.DashboardHostAliases.Select(a => new DockerHostConfig(a)).ToList()),
                r => r.Error)
            : Task.FromResult<(string, DashboardProvider.DashboardProbeResult?, string?)>(("", null, null));

        if (probes.Count == 0)
        {
            Console.Error.WriteLine(RestoreGuardConfig.NothingToAudit);
            return 2;
        }

        var kubernetesSurfaceCount = (config.KubernetesClusters ?? []).Sum(cluster => KubernetesProvider.EnabledSurfaces(cluster).Count);
        var displayedProbeCount = probes.Count - kubernetesTasks.Count + kubernetesSurfaceCount;
        Progress($"auditing: {displayedProbeCount} probe(s) across the lab, in parallel (Ctrl+C stops and reports what finished)...");

        var discovery = Stopwatch.StartNew();
        var all = Task.WhenAll(probes.Select(p => p.Task));
        while (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10))) != all)
        {
            var pending = probes.Where(p => !p.Task.IsCompleted)
                .Select(p => $"[{p.Section}] {p.Host}").ToList();
            if (pending.Count > 0)
                Progress($"  ... still waiting ({discovery.Elapsed.TotalSeconds:0}s): {string.Join(", ", pending)}");
        }
        Progress($"discovery done in {discovery.Elapsed.TotalSeconds:0.0}s - evaluating checks...");

        var services = new List<Service>();
        var artifacts = new List<BackupArtifact>();
        var providerErrors = new List<string>();

        // A cluster-level service makes every cluster-wide Kubernetes finding a stable
        // suppression target even when its provider fails before yielding any inventory.
        services.AddRange((config.KubernetesClusters ?? []).Select(cluster =>
            new Service($"{cluster.Name} cluster", cluster.Name, ServiceKind.K8sCluster, "unknown", null, [], null)));
        services.AddRange((config.ObjectStorageBuckets ?? []).Select(bucket =>
            new Service($"{bucket.Name} bucket", bucket.Name, ServiceKind.ObjectStorageBucket, "unknown", null, [], null)));

        foreach (var (host, result, error) in dockerTasks.Select(t => t.Result))
        {
            if (result is not null) services.AddRange(result);
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        var kubernetesStates = new List<KubernetesState>();
        foreach (var (host, result, error) in kubernetesTasks.Select(t => t.Result))
        {
            if (result is not null)
            {
                services.AddRange(result.Services);
                artifacts.AddRange(result.Backups);
                kubernetesStates.Add(result.State);
            }
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        // PBS snapshots join against guests from ALL nodes (shared datastore, colliding
        // vmids), so collect every node inventory before assembling artifacts.
        var guests = new List<PveGuest>();
        var snapshots = new List<PbsSnapshot>();
        var pveStorages = new List<PveStorage>();
        foreach (var (host, node, error) in pveTasks.Select(t => t.Result))
        {
            if (node is not null)
            {
                guests.AddRange(node.Guests);
                snapshots.AddRange(node.PbsSnapshots);
                pveStorages.AddRange(node.Storages);
            }
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }
        services.AddRange(guests.Select(g => g.ToService()));
        artifacts.AddRange(PveArtifactAssembler.Join(guests, snapshots));

        foreach (var (dumpHost, dumps, dumpError) in dumpTasks.Select(t => t.Result))
        {
            if (dumps is not null) artifacts.AddRange(dumps);
            if (dumpError is not null) providerErrors.Add($"{dumpHost}: {dumpError}");
        }

        var storage = new List<StorageTarget>(PveProvider.MergeStorages(pveStorages));
        var (tnHost, tnInventory, tnError) = trueNasTask.Result;
        if (tnInventory is not null)
        {
            storage.AddRange(tnInventory.Storage);
            artifacts.AddRange(tnInventory.Artifacts);
        }
        if (tnError is not null) providerErrors.Add($"{tnHost}: {tnError}");

        var (offHost, offsite, offError) = offsiteTask.Result;
        if (offsite is not null)
        {
            if (offsite.LastSync is not null) artifacts.Add(offsite.LastSync);
            if (offsite.ActiveSync is not null) artifacts.Add(offsite.ActiveSync);
            if (offsite.Remote is not null) storage.Add(offsite.Remote);
        }
        if (offError is not null) providerErrors.Add($"{offHost}: {offError}");

        foreach (var (jobHost, jobState, jobError) in offsiteJobTasks.Select(t => t.Result))
        {
            if (jobState is not null)
            {
                if (jobState.LastSync is not null) artifacts.Add(jobState.LastSync);
                if (jobState.ActiveSync is not null) artifacts.Add(jobState.ActiveSync);
                if (jobState.Remote is not null) storage.Add(jobState.Remote);
            }
            if (jobError is not null) providerErrors.Add($"{jobHost}: {jobError}");
        }

        var (pmHost, maintenance, pmError) = maintenanceTask.Result;
        if (pmError is not null) providerErrors.Add($"{pmHost}: {pmError}");

        foreach (var (host, disks, error) in smartTasks.Select(t => t.Result))
        {
            if (disks is not null) storage.AddRange(disks);
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        foreach (var (host, fileArtifacts, error) in fileBackupTasks.Select(t => t.Result))
        {
            if (fileArtifacts is not null) artifacts.AddRange(fileArtifacts);
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        var canaries = new List<CanaryResult>();
        foreach (var (host, canary, error) in canaryTasks.Select(t => t.Result))
        {
            if (canary is not null) canaries.Add(canary);
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        var zfsStates = new List<ZfsReplicationState>();
        foreach (var (host, state, error) in zfsTasks.Select(t => t.Result))
        {
            if (state is not null) zfsStates.Add(state);
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        var sqliteScans = new List<SqliteHotCopyScan>();
        foreach (var (host, scan, error) in sqliteTasks.Select(t => t.Result))
        {
            if (scan is not null) sqliteScans.Add(scan);
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        foreach (var (host, _, error) in objectStorageTasks.Select(t => t.Result))
        {
            if (error is not null) providerErrors.Add($"{host}: {error}");
        }

        var (plexHost, plexState, plexError) = plexTask.Result;
        if (plexState is not null && config.Plex is { } plexSource)
            artifacts.AddRange(PlexProvider.ToArtifacts(plexState, plexSource));
        if (plexError is not null) providerErrors.Add($"{plexHost}: {plexError}");

        // Collect dashboard probe results
        var (dashHost, dashResult, dashError) = dashboardTask.Result;
        if (dashError is not null) providerErrors.Add($"{dashHost}: {dashError}");

        var inventory = new LabInventory(DateTimeOffset.UtcNow, services, artifacts, storage)
        {
            Dashboard = dashResult?.Dashboard ?? new DashboardRegistry(),
            Hosts = dashResult?.Hosts ?? Array.Empty<DockerHost>(),
            ClusterHost = config.DashboardDrift?.K3sMasterAlias ?? ""
        };

        List<ICheck> checks = [new MountDriftCheck(), new ConfigDriftCheck(), new StorageCapacityCheck(new StorageCapacityOptions())];
        if (config.LogicalDbBackups is { Count: > 0 } dumpJobs)
        {
            checks.Add(new DbBackupCoverageCheck([.. dumpJobs.Select(job => new DbBackupCoverageOptions(
                job.CoversHosts, TimeSpan.FromHours(job.MaxDumpAgeHours), job.Method, job.RequireProdNaming,
                Folder: DbDumpProvider.Folder(job.Host, job.Path)))]));
        }
        if (config.PveNodes is { Count: > 0 })
        {
            checks.Add(new ImageBackupCheck(new ImageBackupOptions(
                TimeSpan.FromHours(config.PbsMaxSnapshotAgeHours > 0 ? config.PbsMaxSnapshotAgeHours : 26))));
            checks.Add(new ThreeTwoOneCheck(pveStorages
                .Select(s => new StorageLocality(s.Target.Name, s.Target.Host, s.Shared))
                .ToList()));
        }
        if (config.TrueNas is { } tnc)
        {
            checks.Add(new TrueNasBackupCheck(new TrueNasBackupOptions(
                tnc.Alias,
                TimeSpan.FromHours(tnc.MaxSnapshotAgeHours),
                TimeSpan.FromHours(tnc.MaxSyncAgeHours),
                TimeSpan.FromHours(tnc.MaxRunAgeHours))));
        }
        if (config.PbsOffsite is { } offc)
        {
            checks.Add(new PbsOffsiteCheck(new PbsOffsiteOptions(
                offc.Alias, offc.TargetName, TimeSpan.FromHours(offc.MaxSyncAgeHours), TimeSpan.FromHours(offc.MaxRunAgeHours),
                offsite is null ? offError : null)));
        }
        if (config.OffsiteJobs is { Count: > 0 } jobs)
        {
            var expectations = jobs.Zip(offsiteJobTasks, (job, task) =>
            {
                var (_, state, error) = task.Result;
                return new OffsiteJobExpectation(job.Name, job.Alias,
                    TimeSpan.FromHours(job.MaxSyncAgeHours), TimeSpan.FromHours(job.MaxRunAgeHours),
                    state is null ? error : null);
            }).ToList();
            checks.Add(new OffsiteJobCheck(expectations
                .ToList()));
        }
        if (maintenance is not null && config.PbsMaintenance is { } pmc)
        {
            checks.Add(new PbsMaintenanceCheck(maintenance, new PbsMaintenanceOptions(
                pmc.Host, TimeSpan.FromDays(pmc.MaxGcAgeDays), TimeSpan.FromHours(pmc.MaxVerifyAgeHours),
                TimeSpan.FromHours(pmc.MaxSyncJobAgeHours), TimeSpan.FromHours(pmc.MaxHostBackupAgeHours))));
        }
        if (plexState is not null && config.Plex is { } plexc)
        {
            checks.Add(new PlexCheck(plexState, new PlexOptions(
                plexc.Alias, plexc.DatabasePath, plexc.EffectiveBackupDir,
                TimeSpan.FromDays(plexc.MaxBackupAgeDays), plexc.RequireRunning)));
        }
        if (config.FileBackups is { Count: > 0 } fbs)
        {
            checks.Add(new FileBackupCheck(fbs
                .Select(s => new FileBackupExpectation(s.Name, s.Alias, TimeSpan.FromHours(s.MaxAgeHours)))
                .ToList()));
        }
        if (canaries.Count > 0)
        {
            checks.Add(new RestoreCanaryCheck(canaries));
        }
        if (sqliteScans.Count > 0)
        {
            checks.Add(new SqliteHotCopyCheck(sqliteScans));
        }
        if (zfsStates.Count > 0 && config.ZfsReplications is { } zrs)
        {
            checks.Add(new ZfsReplicationCheck(zfsStates, zrs
                .Select(z => new ZfsReplicationExpectation(z.Name,
                    TimeSpan.FromHours(z.MaxSnapshotAgeHours), TimeSpan.FromHours(z.MaxReplicaAgeHours)))
                .ToList()));
        }
        if (config.DashboardDrift is { })
        {
            checks.Add(new DashboardRegistrationDriftCheck());
        }
        if (config.KubernetesClusters is { Count: > 0 } clusters)
        {
            var expectations = clusters.Zip(kubernetesTasks, (cluster, task) =>
            {
                var result = task.Result;
                return new KubernetesExpectation(cluster.Name, cluster.Alias,
                    TimeSpan.FromHours(cluster.MaxBackupAgeHours), cluster.CheckWorkloads,
                    cluster.VeleroNamespace is not null, result.Item3);
            }).ToList();
            checks.Add(new KubernetesCheck(kubernetesStates,
                expectations));
        }
        if (config.ObjectStorageBuckets is { Count: > 0 } buckets)
        {
            var providerResults = objectStorageTasks.Select(t => t.Result).ToList();
            checks.Add(new S3ImmutabilityCheck(
                objectStorageTasks.Select(t => t.Result.Item2).Where(a => a is not null).Cast<S3BucketAudit>().ToList(),
                buckets.Select(bucket => new S3BucketExpectation(
                    bucket.Name,
                    bucket.ObjectLockRequired,
                    bucket.MinRetentionDays,
                    bucket.CheckNewestObject,
                    bucket.MaxNewestObjectAgeHours,
                    providerResults.FirstOrDefault(result => result.Item1 == bucket.Name && result.Item3 is not null) is { } result
                        ? result.Item3
                        : null)
                    ).ToList()));
        }

        var report = new CheckEngine(checks).Run(inventory, suppressions, DateTimeOffset.UtcNow);
        var coverage = new Coverage(
            [.. probes.Select(p => new CoverageProbe(p.Section, p.Host, p.Ok()))], config.NotConfigured());
        var sinks = ReportPublisher.BuildSinks(config, configDir);

        if (jsonOutput)
        {
            Console.WriteLine(JsonReportWriter.Write(report, inventory, coverage, providerErrors, target: null));
        }
        else
        {
            ReportRenderer.Render(report, inventory, coverage);

            if (providerErrors.Count > 0)
            {
                Console.WriteLine();
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("Provider errors (discovery incomplete — treat this run as partial):");
                Console.ResetColor();
                foreach (var e in providerErrors)
                    Console.WriteLine($"  - {e}");
            }
        }

        // Each copy is stamped with its own target id; the hash is shared across copies.
        var sinkFailures = await ReportPublisher.PublishAsync(sinks,
            sink => JsonReportWriter.Write(report, inventory, coverage, providerErrors, target: sink.Id),
            report.GeneratedAt, Progress);

        return report.Overall == Severity.Red || providerErrors.Count > 0 || sinkFailures > 0 ? 1 : 0;
    }

    // A provider that dies must degrade to a visible error, never kill the whole audit.
    // One that answers but could not read everything reports a partialError next to its result.
    private static async Task<(string Host, T? Result, string? Error)> WithHost<T>(
        string section, string host, Task<T> task, Func<T, string?>? partialError) where T : class
    {
        var sw = Stopwatch.StartNew();
        T? result = null;
        string? error;
        try
        {
            result = await task;
            error = partialError?.Invoke(result);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        Progress(error is null
            ? $"  ok    [{section}] {host} ({sw.Elapsed.TotalSeconds:0.0}s)"
            : $"  FAIL  [{section}] {host}: {error} ({sw.Elapsed.TotalSeconds:0.0}s)");
        return (host, result, error);
    }

    /// <summary>Progress goes to stderr: visible live in a terminal and in cron
    /// logs, while stdout stays exactly the report (the --json contract).</summary>
    private static void Progress(string line) => Console.Error.WriteLine(line);
}
