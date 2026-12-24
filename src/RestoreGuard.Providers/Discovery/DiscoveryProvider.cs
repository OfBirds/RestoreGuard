using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.Pve;

namespace RestoreGuard.Providers.Discovery;

/// <summary>
/// Runs the fixed <see cref="Scripts"/> on one machine and turns what they print into
/// <see cref="HostFacts"/>. A probe that fails costs its own facts, never the others.
/// </summary>
public sealed partial class DiscoveryProvider(ISshProvider ssh)
{
    /// <param name="docker">The docker command the config has for this machine, or null.</param>
    /// <param name="kubectl">The kubectl commands the config has for it.</param>
    public async Task<HostFacts> LookAsync(string host, string machine, string? docker, IReadOnlyList<string> kubectl,
        Exclusions exclusions, CancellationToken ct = default)
    {
        var facts = new HostFacts(host, machine);
        using var sessions = new SemaphoreSlim(3); // sshd refuses when too many log in at once

        async Task Probe(string what, string command, Action<string> read, Func<string, bool>? harmless = null)
        {
            await sessions.WaitAsync(ct);
            SshResult result;
            try
            {
                result = await ssh.RunAsync(host, command, ct);
            }
            finally
            {
                sessions.Release();
            }

            lock (facts)
            {
                if (result.ExitCode != 0)
                {
                    (harmless?.Invoke(result.StdErr) == true ? facts.Notes : facts.Problems).Add($"{what}: {Reason(result)}");
                    return;
                }
                try
                {
                    read(result.StdOut);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException
                                               or FormatException or OverflowException or ArgumentException)
                {
                    facts.Problems.Add($"{what}: the answer could not be understood ({ex.Message})");
                }
            }
        }

        async Task Clusters()
        {
            if (facts.Tools.Contains("pvesh"))
                await Probe("guests", Scripts.Command(Scripts.Guests), o => ReadGuests(facts, o));
            var inside = facts.Guests.Where(g => g.K3s is not null).Select(g => $"pct exec {g.Vmid} -- {g.K3s} kubectl");
            foreach (var command in kubectl.Append(facts.Kubectl).Concat(inside).OfType<string>().Distinct()
                         .Where(c => Shell.KubectlProblem(c) is null))
            {
                await Probe($"cluster behind '{command}'", Scripts.Command(Scripts.Kubernetes(command)), o =>
                {
                    var cluster = ReadCluster(command, o);
                    if (facts.Clusters.All(c => c.Uid != cluster.Uid))
                        facts.Clusters.Add(cluster);
                });
            }
        }

        await Probe("cannot look at it", Scripts.Command(Scripts.Basics), o => ReadBasics(facts, o));
        if (facts.Problems.Count > 0)
            return facts;
        facts.Reached = true;
        facts.Hidden = [.. facts.Mounts.SelectMany(exclusions.HiddenBehind).Distinct()];

        var probes = new List<Task> { Clusters() };
        if ((docker ?? facts.Docker) is { } dockerPath && Shell.DockerProblem(dockerPath) is null)
        {
            facts.Docker = dockerPath;
            probes.Add(Probe("docker", DockerProvider.InspectCommand(dockerPath), o => facts.Containers = DockerInspectParser.ParseLines(o),
                harmless: error => docker is null && error.Contains("Cannot connect to the Docker daemon", StringComparison.Ordinal)));
        }
        if (facts.Tools.Contains("pvesh"))
            probes.Add(Probe("Proxmox", Scripts.Command(Scripts.Proxmox), o => facts.Proxmox = ReadProxmox(o)));

        if (facts.Tools.Contains("midclt"))
        {
            // The NAS holds what the owner may have put off limits, so only its settings are read.
            facts.Notes.Add("TrueNAS: only its settings were read, no folder on it was searched.");
            probes.Add(Probe("TrueNAS", Scripts.Command(Scripts.TrueNas), o => facts.TrueNas = ReadTrueNas(o, exclusions)));
        }
        else
        {
            var (local, network, skipped) = SearchRoots(facts.Mounts, exclusions);
            if (skipped > 0)
                facts.Notes.Add($"{skipped} mounted folder(s) were not searched, because something in trueNas.excludeDatasets may lie behind.");
            probes.Add(Probe("backup folders", Scripts.Command(Scripts.Folders, string.Join('\n', local), string.Join('\n', network)),
                o => ReadFolders(facts, o)));
            probes.Add(Probe("schedules, tools and disks", Scripts.Command(Scripts.Local), o => ReadLocal(facts, o)));
            // A container sees the hypervisor's datasets, which are not its own.
            if (facts.Tools.Contains("zfs") && !facts.Container)
                probes.Add(Probe("ZFS", Scripts.Command(Scripts.Zfs), o => ReadZfs(facts, o)));
        }

        await Task.WhenAll(probes);
        return facts;
    }

    /// <summary>The name → path list of the NAS's SMB shares, or null when it could not be read.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetSmbSharesAsync(string alias, CancellationToken ct = default)
    {
        var result = await ssh.RunAsync(alias, Scripts.Command(Scripts.TrueNasShares), ct);
        try
        {
            return result.ExitCode != 0 ? null : JsonDocument.Parse(result.StdOut).RootElement.EnumerateArray()
                .GroupBy(s => Text(s, "name"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Text(g.First(), "path"), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Where the search for backup folders starts. It does not cross into other
    /// mounts by itself, so each one worth searching is listed.</summary>
    private static (IReadOnlyList<string> Local, IReadOnlyList<string> Network, int Skipped) SearchRoots(
        IReadOnlyList<Mount> mounts, Exclusions exclusions)
    {
        var worth = mounts.Where(m => m.Target != "/" && !NothingOfOurs().IsMatch(m.Target) && !m.Target.Contains('\n')
            && (LocalFileSystem().IsMatch(m.Type) || Exclusions.IsNetwork(m.Type))).ToList();
        var open = worth.Where(m => !exclusions.HiddenBehind(m).Any()).ToList();
        return (
            [.. open.Where(m => !Exclusions.IsNetwork(m.Type)).Select(m => m.Target).Prepend("/").Distinct()],
            [.. open.Where(m => Exclusions.IsNetwork(m.Type)).DistinctBy(m => m.Source).Select(m => m.Target).Distinct()],
            worth.Count - open.Count);
    }

    private static void ReadBasics(HostFacts facts, string output)
    {
        foreach (var line in Lines(output))
        {
            switch (line[0])
            {
                case "name": facts.Name = line[1]; break;
                case "os": facts.Os = line[1]; break;
                case "address": facts.Address = line[1]; break;
                case "uid" when line[1] != "0":
                    facts.Notes.Add("This login is not root, so jobs, folders and tools that only root can see are missing here.");
                    break;
                case "container": facts.Container = true; break;
                case "tool": facts.Tools.Add(line[1]); break;
                case "docker": facts.Docker = line[1]; break;
                case "kubectl": facts.Kubectl = line[1]; break;
                case "plex": facts.Plex = true; break;
                case "mount": facts.Mounts.Add(new Mount(line[1], Unescape(line[2]), Unescape(line[3]))); break;
            }
        }
    }

    private static void ReadFolders(HostFacts facts, string output)
    {
        foreach (var line in Lines(output))
        {
            switch (line[0])
            {
                case "files":
                    facts.Folders.Add(new BackupFolder(line[1], line[2], line.Number(3), line.Time(4), line[6], line[5] == "1",
                        line[7].Split('/', StringSplitOptions.RemoveEmptyEntries)));
                    break;
                case "sqlite": facts.SqliteFolders.Add(new SqliteFolder(line[1], line[2])); break;
                case "restic" or "borg": facts.Repositories.Add(new Repository(line[0], line[1], line[2], line[3])); break;
                case "other": facts.OtherFolders.Add(line[1]); break;
                case "partial": facts.Notes.Add("The search for backup folders ran into its time limit, so some may be missing."); break;
                case "unsupported": facts.Notes.Add("Backup folders were not searched: the find command here is too simple (no -printf)."); break;
            }
        }
    }

    private static void ReadLocal(HostFacts facts, string output)
    {
        foreach (var line in Lines(output))
        {
            switch (line[0])
            {
                case "job": facts.Jobs.Add(new ScheduledJob(line[1], line[2], line[3], line[4])); break;
                case "database": facts.DatabaseServices.Add(line[1]); break;
                case "snapper": facts.SnapperConfigs.Add(line[1]); break;
                case "borg": facts.BorgLocations.Add(line[1]); break;
                case "kopia": facts.Kopia = true; break;
                case "rclone": facts.RcloneRemotes.Add(line[1]); break;
                case "log": facts.SyncLogs.Add(line[1]); break;
                // A container sees the hypervisor's disks.
                case "disk" when !facts.Container && PhysicalDisk().Match(line[1]) is { Success: true } disk:
                    facts.Disks.Add($"{disk.Groups["model"].Value.Trim()} {disk.Groups["size"].Value}".Trim());
                    break;
            }
        }
    }

    private static void ReadZfs(HostFacts facts, string output)
    {
        var snapshots = Lines(output).Where(l => l[0] == "snapshots").ToDictionary(l => l[1]);
        // One that holds nothing itself is only there for its children.
        facts.Datasets.AddRange(Lines(output).Where(l => l[0] == "dataset" && l.Long(2) >= 1 << 20).Select(l =>
            snapshots.TryGetValue(l[1], out var s) ? new Dataset(l[1], s.Number(2), s.Time(3)) : new Dataset(l[1], 0, null)));
    }

    private static ProxmoxFacts ReadProxmox(string output)
    {
        var lines = Lines(output).ToLookup(l => l[0]);
        var node = lines["node"].First()[1];
        var all = lines["guests"].First()[1];
        var guests = PveResourcesParser.Parse(all);
        var from = lines["from"].ToLookup(l => l[1], l => l[2].Trim());
        var pools = Items(all).ToLookup(g => Text(g, "pool"), g => Number(g, "vmid"));

        return new ProxmoxFacts(node, guests,
            [.. Items(lines["storages"].First()[1])
                .Where(s => Text(s, "content").Split(',').Contains("backup") && Number(s, "enabled", 1) == 1)
                .Select(s => new BackupStorage(Text(s, "storage"), Text(s, "type"), Number(s, "shared") == 1,
                    from[Text(s, "storage")].FirstOrDefault() ?? ""))],
            [.. Items(lines["jobs"].First()[1])
                .Where(j => Number(j, "enabled", 1) == 1 && (Text(j, "node") is "" || Text(j, "node") == node))
                .Select(j => new VzdumpJob(Text(j, "schedule"), Text(j, "storage"),
                    (Number(j, "all") == 1 ? guests.Select(g => g.Vmid).Except(Ids(Text(j, "exclude")))
                        : Text(j, "pool") is { Length: > 0 } pool ? pools[pool]
                        : Ids(Text(j, "vmid"))).ToHashSet()))]);

        static IEnumerable<int> Ids(string list) =>
            list.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => int.Parse(id, CultureInfo.InvariantCulture));
    }

    private static void ReadGuests(HostFacts facts, string output)
    {
        foreach (var line in Lines(output).Where(l => l[0] == "guest"))
        {
            var inside = line[3].Split('\u001f').Select(l => l.Split(' ')).Where(w => w.Length > 1).ToLookup(w => w[0], w => w[1..]);
            facts.Guests.Add(new GuestInside(line.Number(1), line[2] == "1",
                Addresses: [.. inside["address"].Select(a => a[0]).Where(a => !a.StartsWith("127.", StringComparison.Ordinal) && a != "::1")],
                Runs: [.. inside["runs"].Select(r => r[0])],
                K3s: inside["k3s"].FirstOrDefault()?[0] is { Length: > 0 } path ? path : null,
                HomeAssistant: inside["os"].Any(o => o[0] == "haos"),
                Datastores: [.. inside["datastore"].Select(d =>
                    new PbsDatastore(d[0], d.Length > 1 ? d[1].Split(',', StringSplitOptions.RemoveEmptyEntries) : []))]));
        }
    }

    private static ClusterFacts ReadCluster(string kubectl, string output)
    {
        var lines = Lines(output).ToLookup(l => l[0]);
        return new ClusterFacts(kubectl, Uid: lines["Namespace"].First(l => l[2] == "kube-system")[3],
            Nodes: [.. lines["Node"].Select(l => l[2])],
            Claims: [.. lines["PersistentVolumeClaim"].Where(l => l[4] == "Bound").Select(l => new VolumeClaim($"{l[1]}/{l[2]}", l[5]))],
            VeleroNamespace: lines["velero"].FirstOrDefault()?[1],
            Homepage: lines["homepage"].Any(),
            CronJobs: [.. lines["CronJob"].Select(l => new ScheduledJob($"{l[1]}/{l[2]}", l[6], "", l[7]))]);
    }

    private static TrueNasFacts ReadTrueNas(string output, Exclusions exclusions)
    {
        var lines = Lines(output).ToLookup(l => l[0]);
        IEnumerable<JsonElement> Of(string kind) => Items(lines[kind].First()[1]);
        static bool On(JsonElement task) => !task.TryGetProperty("enabled", out var on) || on.GetBoolean();
        static IReadOnlyList<string> List(JsonElement task, string name) =>
            task.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(e => e.GetString() ?? "")] : [];
        static string Name(params string[] candidates) => candidates.First(c => c.Length > 0);

        var snapshots = Of("snapshots").Where(On).ToList();
        var replicas = Of("replication").Where(On).Where(t => Text(t, "direction") == "PULL" || Text(t, "transport") == "LOCAL")
            .Select(t => Text(t, "target_dataset")).ToList();
        bool Snapshotted(string dataset) => TrueNas.TrueNasProvider.IsExcluded(dataset, replicas) // here: is it one, or in one
            || snapshots.Any(t => Text(t, "dataset") == dataset
                || t.GetProperty("recursive").GetBoolean() && dataset.StartsWith(Text(t, "dataset") + "/", StringComparison.Ordinal)
                   && !TrueNas.TrueNasProvider.IsExcluded(dataset, List(t, "exclude")));

        return new TrueNasFacts(
            [.. Of("datasets").Select(d => Text(d, "id"))
                .Where(d => !d.Contains("/.") && !d.Contains("/ix-app") && !exclusions.Hide(d))
                .Select(d => new Dataset(d, Snapshotted(d) ? 1 : 0, null))],
            [
                // The audit reports a push that is switched off. Any other task that is off does nothing.
                .. Of("cloudsync").Where(t => (On(t) || Text(t, "direction") == "PUSH") && !exclusions.Hide(Text(t, "path")))
                    .Select(t => new NasTask(Text(t, "direction") == "PUSH" ? "cloud-sync" : "cloud-pull",
                    Name(Text(t, "description"), Text(t, "path")), $"{Text(t, "direction")} {Text(t, "path")}{(On(t) ? "" : ", switched off")}")),
                .. Of("replication").Where(On).Where(t => !List(t, "source_datasets").Append(Text(t, "target_dataset")).Any(exclusions.Hide))
                    .Select(t => new NasTask("replication", Text(t, "name"),
                        $"{Text(t, "direction")} {string.Join(", ", List(t, "source_datasets"))} to {Text(t, "target_dataset")}")),
                .. Of("rsync").Where(On).Where(t => !exclusions.Hide(Text(t, "path"))).Select(t => new NasTask("rsync",
                    Name(Text(t, "desc"), Text(t, "path")), $"{Text(t, "direction")} {Text(t, "path")}")),
                .. Of("cron").Where(On).Select(t => new NasTask("cron", Name(Text(t, "description"), "a cron job without a description"), "")),
            ]);
    }

    /// <summary>One printed record. A field that is not there reads as empty.</summary>
    private sealed record Line(string[] Fields)
    {
        public string this[int i] => i < Fields.Length ? Fields[i] : "";
        public int Number(int i) => int.TryParse(this[i], CultureInfo.InvariantCulture, out var n) ? n : 0;
        public long Long(int i) => long.Parse(this[i], CultureInfo.InvariantCulture);
        public DateTimeOffset Time(int i) => DateTimeOffset.FromUnixTimeSeconds(Long(i));
    }

    private static IEnumerable<Line> Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => new Line(l.TrimEnd('\r').Split('\t')));

    private static IEnumerable<JsonElement> Items(string json) => JsonDocument.Parse(json).RootElement.EnumerateArray();

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static int Number(JsonElement item, string name, int absent = 0) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : absent;

    /// <summary>ssh's own chatter comes first, the reason last.</summary>
    private static string Reason(SshResult result) =>
        result.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() is { } reason
            ? reason.Length <= 300 ? reason : reason[..300] + "…"
            : $"exit code {result.ExitCode}";

    /// <summary>/proc/mounts writes a space as \040.</summary>
    private static string Unescape(string path) =>
        OctalEscape().Replace(path, m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex OctalEscape();

    [GeneratedRegex(@"\A(ext[234]|xfs|btrfs|zfs|f2fs|bcachefs|ntfs3?|exfat|fuseblk|fuse\.(mergerfs|shfs))\z")]
    private static partial Regex LocalFileSystem();

    /// <summary>System folders, hidden ones, and the disks of guests.</summary>
    [GeneratedRegex(@"\A/(boot|dev|etc|proc|run|snap|sys|tmp|usr|var/lib/(docker|containers|containerd|kubelet|rancher|k0s|lxc|lxcfs|lxd|incus))(/|\z)|/\.|-disk-\d+\z")]
    private static partial Regex NothingOfOurs();

    [GeneratedRegex("""TYPE="disk" TRAN="(sata|sas|nvme|usb|ata|fc|spi)" MODEL="(?!QEMU|VBOX|VMware|Virtual)(?<model>[^"]*)" SIZE="(?<size>[^"]*)""")]
    private static partial Regex PhysicalDisk();
}
