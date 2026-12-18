using RestoreGuard.Providers.Docker;

namespace RestoreGuard.Tests;

public class ServiceAssemblerTests
{
    [Fact]
    public void JoinsLiveContainersWithDeclaredComposeConfig()
    {
        var containers = DockerInspectParser.Parse(Fixtures.Read("docker-inspect-lab55.json"));
        var project = ComposeConfigParser.Parse(Fixtures.Read("compose-config-exampleapp-prod.json"));
        var projects = new Dictionary<string, ComposeProjectConfig?>
        {
            ["exampleapp-prod"] = project,
            ["authgate-kc-prod"] = null, // unresolvable, like a Portainer stack
        };

        var services = ServiceAssembler.Build("lab55", containers, projects);

        var pg = Assert.Single(services, s => s.Name == "exampleapp-prod-postgres-1");
        Assert.Equal("lab55", pg.Host);
        Assert.NotNull(pg.DeclaredMounts);
        var declared = Assert.Single(pg.DeclaredMounts!);
        // Declared volume key resolved to the canonical live name — like-for-like with LiveMounts.
        Assert.Equal("exampleapp-prod_pgdata", declared.Source);
        Assert.Equal("/var/lib/postgresql/data", declared.Destination);
        var live = Assert.Single(pg.LiveMounts);
        Assert.Equal(declared.Source, live.Source);
        Assert.Equal(declared.Destination, live.Destination);
    }

    [Fact]
    public void UnresolvableProjectYieldsNullDeclared()
    {
        var containers = DockerInspectParser.Parse(Fixtures.Read("docker-inspect-lab55.json"));
        var services = ServiceAssembler.Build("lab55", containers,
            new Dictionary<string, ComposeProjectConfig?> { ["authgate-kc-prod"] = null });

        var kc = Assert.Single(services, s => s.Name == "authgate-kc-prod-postgres-1");
        Assert.Equal("authgate-kc-prod", kc.ComposeProject);
        Assert.Null(kc.DeclaredMounts);
    }

    [Fact]
    public void ProjectAbsentFromResolutionMapYieldsNullDeclared()
    {
        var containers = DockerInspectParser.Parse(Fixtures.Read("docker-inspect-lab55.json"));
        var services = ServiceAssembler.Build("lab55", containers, new Dictionary<string, ComposeProjectConfig?>());

        var exited = Assert.Single(services, s => s.Name == "appfour-postgres");
        Assert.Equal("appfour", exited.ComposeProject);
        Assert.Null(exited.DeclaredMounts);
    }
}
