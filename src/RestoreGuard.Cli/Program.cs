using System.Reflection;
using System.Text;
using RestoreGuard.Cli;
using RestoreGuard.Providers;

// Windows consoles start with an old code page that lacks most letters. Redirected output
// keeps it, because the program that reads it (PowerShell, for one) expects it.
if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected)
{
    var before = Console.OutputEncoding;
    Console.OutputEncoding = Encoding.UTF8;
    AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.OutputEncoding = before;
}

var parsed = CliArgs.Parse(args);
if (parsed.Error is not null)
{
    Console.Error.WriteLine(parsed.Error);
    Console.Error.WriteLine();
    Program.PrintUsage();
    return 2;
}

// First Ctrl+C: cancel gracefully — every in-flight ssh dies, providers degrade
// to errors, and the audit still prints a partial report saying exactly which
// probes finished and which were cut off. Second Ctrl+C: terminate hard.
var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (!shutdown.IsCancellationRequested)
    {
        e.Cancel = true;
        Console.Error.WriteLine("Ctrl+C - stopping probes, reporting what finished (press again to exit hard)...");
        shutdown.Cancel();
    }
};

var ssh = new SshProvider(shutdown.Token);

if (parsed.Command == "help")
{
    Program.PrintUsage();
    return 0;
}

if (parsed.Command == "version")
{
    Console.WriteLine(Program.FormatVersion(typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion));
    return 0;
}

if (parsed.Command == "guide")
{
    Console.WriteLine(Program.Guide());
    return 0;
}

if (parsed.Command == "schema")
{
    Console.WriteLine(ConfigJson.Schema(parsed.Schema));
    return 0;
}

if (parsed.Command == "interactive")
    return await InteractiveMode.RunAsync(parsed.ConfigPath, ssh);

if (parsed.Command == "init")
    return await InteractiveMode.RunSetupAsync(parsed.ConfigPath, ssh) ? 0 : 2;

if (parsed.Command == "discover")
    return await Discover.RunAsync(parsed, ssh);

var errors = new List<string>();
var config = RestoreGuardConfig.Load(parsed.ConfigPath, errors);
if (config is null)
{
    if (parsed is { Command: "doctor", Json: true })
        Doctor.WriteJson(errors, []);
    else
        RestoreGuardConfig.PrintProblems(parsed.ConfigPath, errors);
    return 2;
}
var configDir = Path.GetDirectoryName(Path.GetFullPath(parsed.ConfigPath))!;

return parsed.Command switch
{
    "doctor" => await Doctor.RunAsync(config, ssh, configDir, json: parsed.Json),
    _ => await AuditRunner.RunAsync(config, configDir, ssh, parsed.Json),
};

public partial class Program
{
    /// <summary>"RestoreGuard 0.1.16 (5560fe8)": the version, plus the short commit the
    /// SDK appends as "+sha" when the build saw git metadata.</summary>
    internal static string FormatVersion(string? informationalVersion)
    {
        var info = string.IsNullOrWhiteSpace(informationalVersion) ? "unknown" : informationalVersion;
        var plus = info.IndexOf('+');
        if (plus < 0 || plus == info.Length - 1)
            return $"RestoreGuard {info.TrimEnd('+')}";
        var commit = info[(plus + 1)..];
        return $"RestoreGuard {info[..plus]} ({commit[..Math.Min(7, commit.Length)]})";
    }

    /// <summary>Guide.md. It is built in, so it always fits the installed version.</summary>
    internal static string Guide()
    {
        using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("Guide.md")!);
        return reader.ReadToEnd().TrimEnd();
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""
            RestoreGuard — backup-integrity & restore-drift auditor (read-only, over SSH).

            Usage:
              restoreguard                    interactive: guided setup on first run,
                                              then a small menu
              restoreguard audit [options]    run the audit
              restoreguard doctor [options]   preflight: verify every configured
                                              requirement, host by host
              restoreguard discover [hosts]   look at machines and list what the config
                                              does not cover, with entries to add
                                              (no hosts: every machine in the config)
              restoreguard init [options]     redo the guided setup (existing config
                                              is backed up to <name>.bak)
              restoreguard schema [name]      print the JSON Schema of a config file, with
                                              every setting described. name: config
                                              (default), reporting or suppressions
              restoreguard guide              print how to set this up for someone else,
                                              step by step: for an agent or a colleague
              restoreguard help               show this help
              restoreguard --version          print the version (and build commit)

            Options:
              -c, --config <path>   config file (default: ./restoreguard.json — see
                                    restoreguard.sample.json for an annotated template)
              --json                machine-readable JSON on stdout instead of the
                                    console report (audit, doctor, discover)

            Every audit also delivers its JSON report to the configured destinations
            (config "reporting" section: folder, S3-compatible storage, MongoDB — any
            combination; set up interactively with  r  in the menu). With none
            configured it goes to the per-user reports folder.

            Exit codes:
              0  no RED findings (doctor: all requirements satisfied;
                 discover: every machine could be read, gaps or not)
              1  at least one RED finding, discovery was partial (a provider failed),
                 or the report could not be delivered to a configured destination
                 (discover: something could not be read)
              2  config problem, unknown argument, or failed preflight
            """);
    }
}
