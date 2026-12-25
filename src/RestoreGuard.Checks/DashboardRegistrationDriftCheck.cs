using System;
using System.Collections.Generic;
using System.Linq;
using RestoreGuard.Core;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Checks;

/// <summary>
/// Verifies that running Docker containers with published ports are registered in the Homepage dashboard.
/// Catches the "forgot to register service" failure where containers run but aren't visible in the dashboard.
/// </summary>
public sealed class DashboardRegistrationDriftCheck : ICheck
{
    private const string Registry = "dashboard-registry";

    // Host-scoped: the same container name can be on several hosts
    private static string Key(DockerHost host, RunningContainer container) => $"{host.IpAddress}/{container.Name}";

    public string RuleId => "dashboard-registration-drift";

    public IEnumerable<(string Host, string Service)> Targets(LabInventory inventory) =>
        inventory.Hosts.SelectMany(h => h.Containers.Select(c => (h.IpAddress, Key(h, c)))).Append((inventory.ClusterHost, Registry));

    public IEnumerable<Finding> Evaluate(LabInventory inventory)
    {
        // Red: dashboard unreachable
        if (!inventory.Dashboard.IsReachable)
        {
            yield return new Finding(
                "dashboard-registration-drift/unreachable", Severity.Red, Registry, inventory.ClusterHost,
                "Homepage dashboard ConfigMap unavailable — cannot verify service registration.",
                "Check k3s connectivity and ConfigMap existence (`kubectl get cm/homepage-config -n homepage`). Suppression key: dashboard-registry");
            yield break;
        }

        var registeredServices = inventory.Dashboard.Services;

        // Yellow: unregistered containers
        foreach (var host in inventory.Hosts)
        {
            foreach (var container in host.Containers.Where(c => c.Ports.Any()))
            {
                bool isRegistered = IsRegistered(container, host, registeredServices);

                if (!isRegistered)
                {
                    yield return new Finding(
                        "dashboard-registration-drift/unregistered", Severity.Yellow, Key(host, container), host.IpAddress,
                        $"Container '{container.Name}' on {host.IpAddress} publishes ports but is not registered in the dashboard.",
                        "Add the service to services.yaml in the homepage-config ConfigMap, or suppress if intentionally unregistered.");
                }
            }
        }
    }

    private static bool IsRegistered(RunningContainer container, DockerHost host, IReadOnlyCollection<DashboardService> services)
    {
        return services.Any(service =>
            string.Equals(service.Name, container.Name, StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(service.Url, UriKind.Absolute, out var url)
                && (IsHost(url.Host) || IsHost(service.Address))
                // Without a port in the URL this is 80 or 443, so the container must have that one on the host.
                && container.Ports.Any(port => port.HostPort == url.Port));

        bool IsHost(string? name) => name is not null
            && (string.Equals(name, host.IpAddress, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, host.Address, StringComparison.OrdinalIgnoreCase));
    }
}
