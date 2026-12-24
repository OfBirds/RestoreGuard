using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Discovery;

namespace RestoreGuard.Cli;

/// <summary>One machine that was looked at. Problems are holes in its picture, notes are
/// limits that were expected.</summary>
public sealed record DiscoveredHost(
    string Host, string? Hostname, string? Os, bool Ok, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes);

/// <summary>
/// `restoreguard discover`: looks at machines, read-only and with fixed commands, and says
/// what on them could need a check that the config does not have yet. It suggests entries
/// and writes nothing: which of them matter is the owner's decision.
/// </summary>
public static partial class Discover
{
    public static async Task<int> RunAsync(ParsedArgs args, ISshProvider ssh)
    {
        var errors = new List<string>();
        // Before the first setup there is no config, and nothing is covered. One that was
        // named must exist: a typo in its path would report everything as missing.
        var config = args.ConfigGiven || File.Exists(args.ConfigPath)
            ? RestoreGuardConfig.Load(args.ConfigPath, errors)
            : new RestoreGuardConfig();
        var wanted = args.Hosts is { Count: > 0 } given ? given : config?.SshDestinations() ?? [];
        if (config is not null && wanted.Count == 0)
            errors.Add("No machine to look at. Name them by SSH destination, for example: restoreguard discover root@192.168.1.10 nas");
        if (config is null || errors.Count > 0)
        {
            if (args.Json)
                WriteJson(errors, [], [], 0);
            else
                RestoreGuardConfig.PrintProblems(args.ConfigPath, errors);
            return 2;
        }

        var machines = new Dictionary<string, string>();
        foreach (var (destination, machine) in await Task.WhenAll(config.SshDestinations().Union(wanted)
                     .Select(async d => (d, await ssh.ResolveAsync(d)))))
            machines[destination] = machine;

        // Said on stderr: with --json, stdout holds one document and nothing else.
        var targets = wanted.GroupBy(d => machines[d]).ToList();
        Console.Error.WriteLine($"Looking at {targets.Count} machine(s), read-only…");
        var provider = new DiscoveryProvider(ssh);
        var excluded = config.TrueNas?.ExcludeDatasets ?? [];
        var exclusions = new Exclusions(excluded, excluded.Count > 0 ? await provider.GetSmbSharesAsync(config.TrueNas!.Alias) : null);

        var hosts = await Task.WhenAll(targets.Select(async logins =>
        {
            var watch = Stopwatch.StartNew();
            HostFacts? facts = null;
            // The config may know one machine by several logins. Root sees the most.
            foreach (var login in logins.OrderByDescending(d => d.StartsWith("root@", StringComparison.Ordinal)))
            {
                facts = await provider.LookAsync(login, logins.Key,
                    config.DockerHosts.FirstOrDefault(d => machines[d.Alias] == logins.Key)?.DockerPath,
                    [.. (config.KubernetesClusters ?? []).Where(k => machines[k.Alias] == logins.Key).Select(k => k.Kubectl)],
                    exclusions);
                if (facts.Reached)
                    break;
            }
            Console.Error.WriteLine($"  {facts!.Host}: {(facts.Reached ? "done" : "failed")} after {watch.Elapsed.TotalSeconds:0} s");
            return facts;
        }));

        var coverage = new DiscoverCoverage(config, machines, hosts, exclusions, DateTimeOffset.UtcNow).Compare();
        var seen = hosts.Select(h => new DiscoveredHost(h.Host, h.Reached ? Safe(h.Name) : null, h.Os is { } os ? Safe(os) : null,
            h.Problems.Count == 0, [.. h.Problems.Select(Text)], [.. h.Notes.Select(Text)])).ToList();
        if (args.Json)
            WriteJson([], seen, coverage.Items, coverage.Excluded);
        else
            Render(seen, coverage);
        return seen.All(h => h.Ok) ? 0 : 1;

        string Text(string message) => exclusions.Mentioned(message) ? "A message that names something in trueNas.excludeDatasets." : Safe(message);
    }

    /// <summary>Text from another machine, safe to print and to store: without terminal
    /// control codes and without passwords in URLs.</summary>
    internal static string Safe(string text) => Shell.Redact(Unprintable().Replace(text, ""));

    [GeneratedRegex(@"[\p{Cc}\p{Cf}]")]
    private static partial Regex Unprintable();

    /// <summary>One document on stdout, also when the config is the problem. Additive changes only.</summary>
    private static void WriteJson(IReadOnlyList<string> configErrors, IReadOnlyList<DiscoveredHost> hosts, IReadOnlyList<DiscoveredItem> items, int excluded) =>
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            generatedAt = DateTimeOffset.UtcNow,
            ok = configErrors.Count == 0 && hosts.All(h => h.Ok),
            configErrors,
            hosts,
            items,
            excluded,
        }, InteractiveMode.WizardJson));

    private static void Render(IReadOnlyList<DiscoveredHost> hosts, DiscoverCoverage coverage)
    {
        Console.WriteLine($"RestoreGuard discover — {DateTimeOffset.UtcNow:u}");
        foreach (var host in hosts)
        {
            Console.WriteLine($"  {host.Host}{(host.Hostname is null ? "" : $" ({string.Join(", ", new[] { host.Hostname, host.Os }.OfType<string>())})")}");
            foreach (var problem in host.Problems)
                WriteColored(ConsoleColor.Red, $"      PROBLEM  {problem}");
            foreach (var note in host.Notes)
                Console.WriteLine($"      note     {note}");
        }

        List("NOT COVERED: an audit with this config does not look at these", "no");
        List("CAN'T TELL: match these to what is covered, or ask the owner", "unknown");

        Console.WriteLine();
        var covered = coverage.Items.Where(i => i.Covered == "yes").GroupBy(i => i.Kind).Select(g => $"{g.Count()} {g.Key}").ToList();
        Console.WriteLine($"Covered: {(covered.Count > 0 ? string.Join(", ", covered) : "nothing yet")}.");
        if (coverage.Excluded > 0)
            Console.WriteLine($"{coverage.Excluded} item(s) left out: they name something in trueNas.excludeDatasets.");
        if (coverage.Additions.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Entries for the config. Take only what the owner wants watched, then run `restoreguard doctor`:");
            Console.WriteLine(coverage.Additions.ToJsonString(InteractiveMode.WizardJson));
        }

        void List(string title, string which)
        {
            var items = coverage.Items.Where(i => i.Covered == which).ToList();
            if (items.Count == 0)
                return;
            Console.WriteLine();
            WriteColored(ConsoleColor.Yellow, title);
            foreach (var section in items.GroupBy(i => i.Section).OrderBy(s => s.Key is null))
            {
                Console.WriteLine($"  {section.Key ?? (which == "no" ? "(no check exists)" : "(no section)")}");
                // Fifty volume claims are one gap, not fifty.
                foreach (var group in section.GroupBy(i => (i.Host, i.Kind, Why: i.Detail[(i.Detail.TrimEnd('.').LastIndexOf(". ", StringComparison.Ordinal) + 1)..].Trim())))
                {
                    if (group.Count() > 3 && group.All(i => i.Suggest is null))
                        Console.WriteLine($"    {group.Key.Host}  {group.Count()} {group.Key.Kind}: {string.Join(", ", group.Select(i => i.Name))}. {group.Key.Why}");
                    else
                        foreach (var item in group)
                            Console.WriteLine($"    {item.Host}  {item.Kind}  {item.Name}: {item.Detail}");
                }
            }
        }
    }

    private static void WriteColored(ConsoleColor color, string text)
    {
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ResetColor();
    }
}
