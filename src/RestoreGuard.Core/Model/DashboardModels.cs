namespace RestoreGuard.Core.Model;

/// <summary>A port published from a running container to the host.</summary>
public sealed record PublishedPort
{
    public int HostPort { get; init; }
    public int ContainerPort { get; init; }
    public string Protocol { get; init; } = "tcp";
}

/// <summary>A running Docker container on a host, with its published ports.</summary>
public sealed record RunningContainer
{
    public string Name { get; init; } = "";
    public IReadOnlyList<PublishedPort> Ports { get; init; } = Array.Empty<PublishedPort>();
}

/// <summary>A Docker host that runs containers.</summary>
public sealed record DockerHost
{
    /// <summary>The host as the config has it, without the login. Often an SSH alias.</summary>
    public string IpAddress { get; init; } = "";
    /// <summary>The address it leads to: tiles have this where the config has an alias.</summary>
    public string? Address { get; init; }
    public IReadOnlyList<RunningContainer> Containers { get; init; } = Array.Empty<RunningContainer>();
}

/// <summary>A service registered in the Homepage dashboard.</summary>
public sealed record DashboardService
{
    public string Name { get; init; } = "";
    public string? Url { get; init; }
    /// <summary>What Homepage asks to see whether the service is up (siteMonitor).</summary>
    public string? MonitorUrl { get; init; }
    /// <summary>The address behind the name in Url, if that was looked up.</summary>
    public string? Address { get; init; }
}

/// <summary>The state of the Homepage dashboard's service registry (ConfigMap).</summary>
public sealed record DashboardRegistry
{
    public bool IsReachable { get; init; }
    public IReadOnlyCollection<DashboardService> Services { get; init; } = Array.Empty<DashboardService>();
}
