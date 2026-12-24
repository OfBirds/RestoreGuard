using System.Text.Json;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Dashboard;
using RestoreGuard.Providers.FileBackups;
using RestoreGuard.Providers.Pve;
using RestoreGuard.Providers.S3;
using RestoreGuard.Checks;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Cli;

/// <summary>One preflight probe: a cheap read-only command that succeeds iff the
/// host grants what the corresponding audit surface needs.</summary>
public sealed record DoctorProbe(string Host, string Section, string Command, string Requirement, string? ExpectedStdOut = null);

/// <summary>One checked requirement. Section is the config section it belongs to; Problem
/// says what is wrong, null = satisfied.</summary>
public sealed record DoctorResult(string Host, string Section, string Requirement, string? Problem)
{
    public bool Ok => Problem is null;
}

/// <summary>
/// `restoreguard doctor`: verifies every prerequisite of the configured surfaces
/// before the first audit, so setup failures surface as named requirements instead
/// of mid-run provider errors.
/// </summary>
public static class Doctor
{
    public static IReadOnlyList<DoctorProbe> BuildProbes(RestoreGuardConfig config)
    {
        var probes = new List<DoctorProbe>();

        foreach (var h in config.DockerHosts)
        {
            var docker = Shell.Command(h.DockerPath);
            probes.Add(new DoctorProbe(h.Alias, "dockerHosts",
                $"{docker} version --format '{{{{.Server.Version}}}}' > /dev/null && {docker} compose version > /dev/null",
                "SSH user can reach the Docker daemon and has the compose v2 plugin (>= 2.17 for `config --format json`)"));
        }

        foreach (var cluster in config.KubernetesClusters ?? [])
        {
            var kubectl = Shell.Command(cluster.Kubectl);
            var velero = Shell.Quote(cluster.VeleroNamespace ?? "");
            probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                $"{kubectl} get --raw=/readyz > /dev/null",
                $"Kubernetes API reachable through '{cluster.Kubectl}' on {cluster.Alias}"));
            if (cluster.VeleroNamespace is not null)
            {
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"{kubectl} auth can-i list persistentvolumeclaims --all-namespaces",
                    "RBAC allows reading Kubernetes PVCs for Velero data-protection coverage", "yes"));
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"{kubectl} auth can-i list backups.velero.io -n {velero}",
                    $"RBAC allows reading Velero backups in namespace '{cluster.VeleroNamespace}'",
                    "yes"));
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"{kubectl} auth can-i list schedules.velero.io -n {velero}",
                    $"RBAC allows reading Velero schedules in namespace '{cluster.VeleroNamespace}'",
                    "yes"));
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"{kubectl} auth can-i list podvolumebackups.velero.io -n {velero}",
                    $"RBAC allows reading Velero pod-volume backups in namespace '{cluster.VeleroNamespace}'",
                    "yes"));
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"{kubectl} auth can-i list pods --all-namespaces",
                    "RBAC allows mapping pod-volume backups to their PVCs", "yes"));
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"if {kubectl} api-resources --api-group=snapshot.storage.k8s.io --no-headers | grep -q '^volumesnapshots'; then [ \"$({kubectl} auth can-i list volumesnapshots.snapshot.storage.k8s.io --all-namespaces)\" = yes ]; fi",
                    "CSI volume-snapshot API is absent, or RBAC allows reading it when installed"));
            }
            if (cluster.CheckWorkloads)
            {
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"{kubectl} auth can-i list nodes",
                    "RBAC allows reading Kubernetes nodes", "yes"));
                probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                    $"{kubectl} auth can-i list deployments.apps --all-namespaces",
                    "RBAC allows reading Kubernetes deployments", "yes"));
                if (cluster.VeleroNamespace is null)
                    probes.Add(new DoctorProbe(cluster.Alias, "kubernetesClusters",
                        $"{kubectl} auth can-i list persistentvolumeclaims --all-namespaces",
                        "RBAC allows reading Kubernetes PVCs", "yes"));
            }
        }

        foreach (var db in config.LogicalDbBackups ?? [])
        {
            probes.Add(new DoctorProbe(db.Host, "logicalDbBackups",
                $"ls {Shell.Quote(db.Path)} > /dev/null",
                $"dump directory exists and is readable ({db.Method})"));
        }

        foreach (var n in config.PveNodes ?? [])
        {
            probes.Add(new DoctorProbe(n.Alias, "pveNodes",
                "pvesh get /version --output-format json > /dev/null",
                "pvesh available (run as root on the PVE node)"));
            foreach (var storageName in n.BackupStorages ?? [])
            {
                probes.Add(new DoctorProbe(n.Alias, "pveNodes",
                    $"{PveProvider.ContentCommand(n.Node, storageName)} --output-format json > /dev/null",
                    $"backup storage '{storageName}' content listable on node '{n.Node}'"));
            }
        }

        if (config.TrueNas is { } tn)
        {
            probes.Add(new DoctorProbe(tn.Alias, "trueNas",
                "midclt call system.ready > /dev/null",
                "midclt available (TrueNAS admin user)"));
        }

        if (config.PbsOffsite is { } off)
        {
            probes.Add(new DoctorProbe(off.Alias, "pbsOffsite",
                $"test -r {Shell.Quote(off.LogPath)} && rclone about {Shell.Word(off.RcloneRemote)} --json > /dev/null",
                "sync log readable and the rclone remote authenticates"));
        }

        foreach (var o in config.OffsiteJobs ?? [])
        {
            probes.Add(new DoctorProbe(o.Alias, "offsiteJobs", o.RcloneRemote is { Length: > 0 } r
                    ? $"test -r {Shell.Quote(o.LogPath)} && rclone about {Shell.Word(r)} --json > /dev/null"
                    : $"test -r {Shell.Quote(o.LogPath)}",
                o.RcloneRemote is { Length: > 0 }
                    ? $"sync log readable and the rclone remote authenticates ({o.Name})"
                    : $"sync log readable ({o.Name})"));
        }

        if (config.PbsMaintenance is { } pm)
        {
            probes.Add(new DoctorProbe(pm.ExecAlias, "pbsMaintenance",
                $"pct exec {pm.ContainerId} -- proxmox-backup-manager version > /dev/null",
                $"pct exec into CT{pm.ContainerId} (root on the PVE host)"));
            if (pm.HostBackups is { Count: > 0 })
            {
                // Host backups are found via the datastore's on-disk path.
                probes.Add(new DoctorProbe(pm.ExecAlias, "pbsMaintenance",
                    $"pct exec {pm.ContainerId} -- proxmox-backup-manager datastore list --output-format json > /dev/null",
                    $"datastore list readable (locating host backups in '{pm.Datastore}')"));
            }
        }

        foreach (var h in config.SmartHosts ?? [])
        {
            // Two distinct failure modes with distinct messages: tool missing vs. the
            // host having no physical disks at all (VM/container — SMART lives on the
            // hypervisor).
            probes.Add(new DoctorProbe(h, "smartHosts",
                "command -v smartctl > /dev/null 2>&1 || { echo 'smartmontools is not installed (apt install smartmontools)' >&2; exit 1; }; "
                + "[ -n \"$(smartctl --scan 2>/dev/null)\" ] || { echo 'no SMART-capable physical disks visible here - this looks like a VM/container; point SMART at the hypervisor instead' >&2; exit 1; }",
                "smartmontools installed and physical disks visible (root)"));
        }

        foreach (var s in config.FileBackups ?? [])
        {
            probes.Add(new DoctorProbe(s.Alias, "fileBackups", s.Kind switch
            {
                "restic" => $"{FileBackupProvider.Restic(s)} cat config > /dev/null",
                "borg" => $"{FileBackupProvider.Borg(s)} list --short {Shell.Quote(s.Repo!)} > /dev/null",
                "dir" => $"ls {Shell.Quote(s.Path!)} > /dev/null",
                "haos" => $"qm guest cmd {s.Vmid} ping",
                "snapper" => $"snapper --jsonout -c {Shell.Quote(s.SnapperConfig!)} list > /dev/null",
                "kopia" => "kopia repository status > /dev/null",
                _ => "false",
            }, s.Kind switch
            {
                "restic" => $"restic repo '{Shell.Redact(s.Repo!)}' opens with the password file ({s.Name})",
                "borg" => $"borg repo '{Shell.Redact(s.Repo!)}' opens with the passphrase file ({s.Name})",
                "dir" => $"archive directory readable ({s.Name})",
                "haos" => $"qemu guest agent responds in VM {s.Vmid} ({s.Name})",
                "snapper" => $"snapper config '{s.SnapperConfig}' listable ({s.Name})",
                "kopia" => $"kopia repository connected for the SSH user ({s.Name})",
                _ => $"unknown fileBackups kind '{s.Kind}' ({s.Name})",
            }));

            // The restore canary is preflighted with the SAME restore the audit runs —
            // a typo'd canaryPath should fail here, not as a RED on the first audit.
            // (zfs datasets get the same treatment below.)
            if (!string.IsNullOrWhiteSpace(s.CanaryPath) && s.Kind is "restic" or "borg")
            {
                probes.Add(new DoctorProbe(s.Alias, "fileBackups", s.Kind == "restic"
                        ? $"[ \"$({FileBackupProvider.Restic(s)} dump latest {Shell.Quote(s.CanaryPath)} | wc -c)\" -gt 0 ]"
                        : $"a=$({FileBackupProvider.Borg(s)} list --short --last 1 {Shell.Quote(s.Repo!)}) && [ -n \"$a\" ] && "
                          + $"[ \"$({FileBackupProvider.Borg(s)} extract --stdout {Shell.Quote(s.Repo!)}::\"$a\" {Shell.Quote(s.CanaryPath.TrimStart('/'))} | wc -c)\" -gt 0 ]",
                    $"canary '{s.CanaryPath}' restores from the latest snapshot ({s.Name})"));
            }
        }

        foreach (var s in config.SqliteBackupDirs ?? [])
        {
            probes.Add(new DoctorProbe(s.Alias, "sqliteBackupDirs",
                $"[ -d {Shell.Quote(s.Path)} ]",
                $"backup directory '{s.Path}' exists ({s.Name})"));
        }

        if (config.Plex is { } plex)
        {
            probes.Add(new DoctorProbe(plex.Alias, "plex",
                $"test -d {Shell.Quote(plex.DataDir)}",
                $"Plex data directory '{plex.DataDir}' exists"));
            probes.Add(new DoctorProbe(plex.Alias, "plex",
                $"test -r {Shell.Quote(plex.DatabasePath)}",
                "Plex library database (com.plexapp.plugins.library.db) readable"));
            // The default backup dir is the database's own folder — only a custom one
            // can be wrong independently.
            if (plex.BackupDir is not null)
            {
                probes.Add(new DoctorProbe(plex.Alias, "plex",
                    $"cd {Shell.Quote(plex.EffectiveBackupDir)} && test -r .",
                    $"Plex backup directory '{plex.BackupDir}' exists and is listable"));
            }
        }

        foreach (var z in config.ZfsReplications ?? [])
        {
            probes.Add(new DoctorProbe(z.SourceAlias, "zfsReplications",
                $"zfs list {Shell.Quote(z.SourceDataset)} > /dev/null",
                $"source dataset '{z.SourceDataset}' exists ({z.Name})"));
            if (z.TargetAlias is { Length: > 0 } && z.TargetDataset is { Length: > 0 })
            {
                probes.Add(new DoctorProbe(z.TargetAlias, "zfsReplications",
                    $"zfs list {Shell.Quote(z.TargetDataset)} > /dev/null",
                    $"replica dataset '{z.TargetDataset}' exists ({z.Name})"));
            }
        }

        if (config.DashboardDrift is { } dashboard)
        {
            probes.Add(new DoctorProbe(dashboard.K3sMasterAlias, "dashboardDrift",
                $"{{ {DashboardProvider.ReadServices}; }} > /dev/null",
                "Homepage ConfigMap homepage/homepage-config readable through kubectl or k3s kubectl"));
            foreach (var host in dashboard.DashboardHostAliases)
            {
                probes.Add(new DoctorProbe(host, "dashboardDrift", "docker ps > /dev/null",
                    "SSH user can list running containers"));
            }
        }

        return probes;
    }

    public static async Task<int> RunAsync(
        RestoreGuardConfig config,
        ISshProvider ssh,
        string configDir = ".",
        IObjectStorageProvider? objectStorage = null,
        bool json = false)
    {
        var probes = BuildProbes(config);
        var buckets = config.ObjectStorageBuckets ?? [];
        var nothingToAudit = probes.Count == 0 && buckets.Count == 0;
        // Report destinations are prerequisites too: a nightly audit whose report can't be
        // delivered is exit-1 every night. With nothing to audit, only destinations the
        // user configured are worth testing, not the default folder.
        var sinks = nothingToAudit && config.Reporting is null && config.ReportingFile is null
            ? []
            : ReportPublisher.BuildSinks(config, configDir);

        var count = probes.Count + sinks.Count + buckets.Count;
        if (!json && count > 0)
        {
            var hosts = probes.Select(p => p.Host).Concat(buckets.Select(b => b.Name)).Distinct().Count();
            Console.WriteLine($"RestoreGuard doctor — probing {count} requirement(s) across {hosts} host(s)…");
            Console.WriteLine();
        }

        var storage = objectStorage ?? new S3ObjectStorageProvider();
        var results = await Task.WhenAll(
        [
            .. probes.Select(p => CheckAsync(p.Host, p.Section, p.Requirement, () => RunProbeAsync(ssh, p))),
            .. sinks.Select(s => CheckAsync("(local)", "reporting", $"report destination writable: {s.Description}", async () =>
            {
                await s.VerifyAsync();
                return null;
            })),
            .. buckets.Select(b => CheckAsync(b.Name, "objectStorageBuckets",
                $"bucket metadata readable and configured immutability checks pass ({b.Name})",
                () => CheckBucketAsync(storage, b, configDir))),
        ]);

        if (json)
        {
            WriteJson(nothingToAudit ? [RestoreGuardConfig.NothingToAudit] : [], results);
            return nothingToAudit || results.Any(r => !r.Ok) ? 2 : 0;
        }

        foreach (var r in results)
        {
            Console.ForegroundColor = r.Ok ? ConsoleColor.Green : ConsoleColor.Red;
            Console.Write(r.Ok ? "[ OK ]" : "[FAIL]");
            Console.ResetColor();
            Console.WriteLine($" {r.Host,-10} {r.Section,-20} {r.Requirement}");
            if (!r.Ok)
                Console.WriteLine($"        -> {Truncate(r.Problem!)}");
        }
        if (count > 0)
            Console.WriteLine();

        var failures = results.Where(r => !r.Ok).ToList();
        if (nothingToAudit)
            Console.WriteLine(RestoreGuardConfig.NothingToAudit);
        if (failures.Count == 0)
        {
            if (nothingToAudit)
                return 2;
            Console.WriteLine("All requirements satisfied — run the audit.");
            return 0;
        }

        Console.WriteLine($"{failures.Count} requirement(s) missing — the '->' line under each [FAIL] says exactly what and where.");

        // Only lecture about SSH when a failure actually looks like SSH.
        var sshShaped = failures.Any(f =>
            f.Problem!.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || f.Problem!.Contains("resolve hostname", StringComparison.OrdinalIgnoreCase)
            || f.Problem!.Contains("Host key", StringComparison.OrdinalIgnoreCase)
            || f.Problem!.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
            || f.Problem!.Contains("timed out", StringComparison.OrdinalIgnoreCase));
        if (sshShaped)
        {
            Console.WriteLine("""
                For SSH failures:
                  - "Permission denied (publickey…)": no matching key was offered.
                    user@host destinations use your DEFAULT key; if the key for that box
                    lives elsewhere, use an ~/.ssh/config alias that pins it:
                        Host mybox
                            HostName 192.168.1.10
                            User root
                            IdentityFile ~/.ssh/my_other_key
                    (and the key's public half must be in the host's authorized_keys).
                  - Host key not yet accepted: connect once manually (ssh <dest> 'echo ok')
                    — the audit runs with BatchMode=yes and cannot answer prompts.
                """);
        }
        return 2;
    }

    /// <summary>The preflight for scripts: one document on stdout, also when the config
    /// itself is the problem. Additive changes only.</summary>
    public static void WriteJson(IReadOnlyList<string> configErrors, IReadOnlyList<DoctorResult> requirements) =>
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            ok = configErrors.Count == 0 && requirements.All(r => r.Ok),
            configErrors,
            requirements,
        }, InteractiveMode.StdoutJson));

    private static async Task<DoctorResult> CheckAsync(string host, string section, string requirement, Func<Task<string?>> findProblem)
    {
        string? problem;
        try
        {
            problem = await findProblem();
        }
        catch (Exception ex)
        {
            problem = ex.Message;
        }
        // A tool's error output can repeat the repository URL.
        return new DoctorResult(host, section, requirement, problem is null ? null : Shell.Redact(problem));
    }

    private static async Task<string?> RunProbeAsync(ISshProvider ssh, DoctorProbe probe)
    {
        var r = await ssh.RunAsync(probe.Host, probe.Command);
        if (r.ExitCode != 0)
            return r.StdErr.Trim() is { Length: > 0 } error ? error : $"the check exited with {r.ExitCode} and printed no error";
        return probe.ExpectedStdOut is null || r.StdOut.Trim() == probe.ExpectedStdOut
            ? null
            : $"expected stdout '{probe.ExpectedStdOut}', got '{r.StdOut.Trim()}'";
    }

    private static async Task<string?> CheckBucketAsync(IObjectStorageProvider storage, S3BucketConfig bucket, string configDir)
    {
        var audit = await storage.GetBucketAsync(bucket, configDir);
        var findings = new S3ImmutabilityCheck(
            [audit],
            [new S3BucketExpectation(bucket.Name, bucket.ObjectLockRequired,
                bucket.MinRetentionDays, bucket.CheckNewestObject, bucket.MaxNewestObjectAgeHours)])
            .Evaluate(new LabInventory(DateTimeOffset.UtcNow, [], [], []))
            .ToList();
        return findings.Count == 0 ? null : string.Join("; ", findings.Select(f => f.Evidence));
    }

    private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";
}
