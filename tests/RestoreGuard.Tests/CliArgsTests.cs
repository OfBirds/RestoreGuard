using RestoreGuard.Cli;

namespace RestoreGuard.Tests;

public class CliArgsTests
{
    [Fact]
    public void BareInvocationIsInteractive()
    {
        var parsed = CliArgs.Parse([]);
        Assert.Equal(("interactive", "restoreguard.json", false), (parsed.Command, parsed.ConfigPath, parsed.Json));
        Assert.Null(parsed.Error);
    }

    [Theory]
    [InlineData("audit")]
    [InlineData("doctor")]
    [InlineData("init")]
    [InlineData("schema")]
    public void VerbsParse(string verb)
    {
        var parsed = CliArgs.Parse([verb]);
        Assert.Equal(verb, parsed.Command);
        Assert.Null(parsed.Error);
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("version")]
    public void VersionParsesBeforeAnyConfig(string flag)
    {
        var parsed = CliArgs.Parse(["-c", "missing.json", flag]);
        Assert.Equal("version", parsed.Command);
        Assert.Null(parsed.Error);
    }

    [Theory]
    [InlineData("0.1.16+5560fe8abcdef0123456789", "RestoreGuard 0.1.16 (5560fe8)")]
    [InlineData("0.1.16-rc.1+abc", "RestoreGuard 0.1.16-rc.1 (abc)")]
    [InlineData("0.1.16", "RestoreGuard 0.1.16")]
    [InlineData("0.1.16+", "RestoreGuard 0.1.16")]
    [InlineData(null, "RestoreGuard unknown")]
    public void VersionLineShowsVersionAndShortCommit(string? informational, string expected) =>
        Assert.Equal(expected, Program.FormatVersion(informational));

    [Fact]
    public void FlagsWithoutVerbMeanAudit()
    {
        var parsed = CliArgs.Parse(["--json", "-c", "mylab.json"]);
        Assert.Equal(("audit", "mylab.json", true), (parsed.Command, parsed.ConfigPath, parsed.Json));
    }

    [Fact]
    public void VerbWithOptionsParses()
    {
        var parsed = CliArgs.Parse(["audit", "--json", "--config", "lab.json"]);
        Assert.Equal(("audit", "lab.json", true), (parsed.Command, parsed.ConfigPath, parsed.Json));
    }

    [Theory]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("-h")]
    public void HelpAliasesParse(string arg)
    {
        Assert.Equal("help", CliArgs.Parse([arg]).Command);
    }

    [Fact]
    public void SchemaTakesOneFileName()
    {
        Assert.Equal("config", CliArgs.Parse(["schema"]).Schema);
        Assert.Equal("suppressions", CliArgs.Parse(["schema", "suppressions"]).Schema);
        Assert.Contains("nope", CliArgs.Parse(["schema", "nope"]).Error);
        Assert.Contains("config", CliArgs.Parse(["schema", "reporting", "config"]).Error);
        Assert.Contains("suppressions", CliArgs.Parse(["audit", "suppressions"]).Error);
    }

    [Fact]
    public void UnknownArgumentErrors()
    {
        var parsed = CliArgs.Parse(["--halp"]);
        Assert.Equal("help", parsed.Command);
        Assert.Contains("--halp", parsed.Error);
    }

    [Fact]
    public void ConfigWithoutPathErrors()
    {
        Assert.NotNull(CliArgs.Parse(["audit", "-c"]).Error);
    }
}
