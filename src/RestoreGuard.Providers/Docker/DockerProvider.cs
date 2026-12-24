using System.ComponentModel;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Providers.Docker;

/// <summary>One Docker host to discover, with the docker binary path quirk per host.</summary>
public sealed record DockerHostConfig(
    [Description(ConfigText.SshDestination + " Needs access to the Docker daemon.")]
    string Alias,
    [Description("The docker, podman or nerdctl command on that host. Use the full path when it is not in the SSH user's PATH, and put sudo in front when that user needs it.")]
    string DockerPath = "docker");

/// <summary>
/// Read-only Docker discovery over SSH: inspect every container, then resolve each
/// compose project's declared config via `docker compose config` on the host (which
/// re-resolves env exactly as deploy time did). A project that can't be resolved
/// (e.g. Portainer keeps its dirs inside its own container) yields services with
/// DeclaredMounts = null — visible to checks, never a crash.
/// </summary>
public sealed class DockerProvider(ISshProvider ssh) : IDockerProvider
{
    public async Task<IReadOnlyList<Service>> GetServicesAsync(DockerHostConfig host, CancellationToken ct = default)
    {
        var inspect = await ssh.RunAsync(host.Alias, InspectCommand(host.DockerPath), ct);
        if (inspect.ExitCode != 0)
            throw new ProviderException($"docker inspect on {host.Alias} failed: {Truncate(inspect.StdErr)}");

        var containers = DockerInspectParser.ParseLines(inspect.StdOut);

        var projects = new Dictionary<string, ComposeProjectConfig?>(StringComparer.Ordinal);
        foreach (var c in containers)
        {
            if (c.ComposeProject is null || projects.ContainsKey(c.ComposeProject))
                continue;
            projects[c.ComposeProject] = await TryResolveProjectAsync(host, c, ct);
        }

        return ServiceAssembler.Build(host.Alias, containers, projects);
    }

    /// <summary>Prints every container as one line of JSON, with only the fields that are
    /// used: the whole inspect output also carries each container's environment, passwords
    /// included. When ps fails the command must fail too, or a host whose daemon is down
    /// would look like one without containers.</summary>
    public static string InspectCommand(string dockerPath)
    {
        var docker = Shell.Command(dockerPath);
        return $"ids=$({docker} ps -aq) || exit 1; [ -z \"$ids\" ] || {docker} inspect --format '{InspectFormat}' $ids";
    }

    private const string InspectFormat = """
        {"Name":{{json .Name}},"State":{"Status":{{json .State.Status}}},"Config":{"Image":{{json .Config.Image}},"Labels":{{json .Config.Labels}}},"Mounts":{{json .Mounts}}}
        """;

    private async Task<ComposeProjectConfig?> TryResolveProjectAsync(
        DockerHostConfig host, InspectedContainer c, CancellationToken ct)
    {
        if (c.ComposeWorkingDir is null || c.ComposeConfigFiles is null)
            return null;

        var files = string.Join(" ", c.ComposeConfigFiles.Split(',').Select(f => $"-f {Shell.Quote(f)}"));
        var envFile = c.ComposeEnvironmentFile is null ? "" : $"--env-file {Shell.Quote(c.ComposeEnvironmentFile)} ";
        // -p is required: without it compose derives the project name from the directory
        // (e.g. Portainer's "495"), which breaks canonical volume-name resolution.
        var compose = $"cd {Shell.Quote(c.ComposeWorkingDir)} && {Shell.Command(host.DockerPath)} compose -p {Shell.Quote(c.ComposeProject!)} {envFile}{files}";

        var result = await ssh.RunAsync(host.Alias, $"{compose} config --format json", ct);
        if (result.ExitCode != 0)
            return null;

        ComposeProjectConfig config;
        try
        {
            config = ComposeConfigParser.Parse(result.StdOut);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        // Current per-service config hashes, compared against each container's
        // creation-time config-hash label to detect stale (edited-but-not-applied)
        // compose files. Hash failure degrades to "no hash", never kills resolution.
        var hashes = await ssh.RunAsync(host.Alias, $"{compose} config --hash '*'", ct);
        return hashes.ExitCode == 0
            ? config with { ServiceHashes = ComposeConfigParser.ParseHashes(hashes.StdOut) }
            : config;
    }

    private static string Truncate(string s) => s.Length <= 300 ? s.Trim() : s[..300].Trim() + "…";
}

public class ProviderException : Exception
{
    // Messages quote the failed command and end up in stored reports.
    public ProviderException(string message) : base(Shell.Redact(message)) { }
    public ProviderException(string message, Exception innerException) : base(Shell.Redact(message), innerException) { }
}
