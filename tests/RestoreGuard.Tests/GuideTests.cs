using System.Text.Json;
using System.Text.RegularExpressions;
using RestoreGuard.Cli;

namespace RestoreGuard.Tests;

/// <summary>`restoreguard guide` tells its reader what to run, to write and to look for.
/// All of that has to exist in the same version.</summary>
[Collection("reports-env")] // captures the console
public class GuideTests
{
    private static readonly string Guide = Program.Guide();

    [Fact]
    public void EveryCommandInIt_Parses()
    {
        var commands = Regex.Matches(Guide, @"(?m)(?<=^    |`)restoreguard [^`\r\n]+").Select(m => m.Value.Split(' ')).ToList();
        Assert.All(commands, c => Assert.Equal((c[1], null), (CliArgs.Parse(c[1..]).Command, CliArgs.Parse(c[1..]).Error)));
        Assert.Equal(["audit", "discover", "doctor", "schema"], commands.Select(c => c[1]).Distinct().Order());
    }

    [Fact]
    public void ItsExampleConfig_Loads()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, Regex.Match(Guide, @"(?m)^    (\{.*\})\r?$").Groups[1].Value);
        Assert.Equal(["tank/private"], RestoreGuardConfig.Load(path).TrueNas!.ExcludeDatasets);
        File.Delete(path);
    }

    [Fact]
    public async Task EveryFieldItNames_IsInTheOutput()
    {
        var output = (await AuditRunnerTests.CaptureAsync(async () =>
        {
            Doctor.WriteJson([], [new DoctorResult("nas", "trueNas", "midclt works", "it does not")]);
            return await Discover.RunAsync(new ParsedArgs("discover", "none.json", Json: true, Hosts: ["docker1", "pve1", "nas"]), new SmallLab());
        })).StdOut + ConfigJson.Schema("config") + ConfigJson.Schema("suppressions") + Fixtures.Read("report-golden.v1.json");
        Assert.All(Regex.Matches(Guide, @"""\w+""").Select(m => m.Value)
            .Concat(["\"passwordFile\"", "\"suppressionsFile\"", "\"maxDumpAgeHours\"", "\"maxBackupAgeDays\""]), name => Assert.Contains(name, output));
    }

    /// <summary>Redirected output on Windows loses all other letters. In a config, that is another path.</summary>
    [Fact]
    public async Task WhatProgramsRead_IsAscii()
    {
        var (exit, json, _) = await AuditRunnerTests.CaptureAsync(() =>
        {
            Doctor.WriteJson(["ć 日"], []);
            return Discover.RunAsync(new ParsedArgs("discover", "ć 日.json", Json: true, ConfigGiven: true), new SmallLab());
        });
        Assert.Equal(2, exit);
        Assert.Contains("\\u0107 \\u65E5.json", json);
        Assert.All(json + Guide + string.Concat(ConfigJson.Schemas.Keys.Select(ConfigJson.Schema)), c => Assert.InRange(c, '\0', '\x7f'));
        Assert.Equal("ć 日", JsonDocument.Parse(json[..(json.IndexOf("\n}", StringComparison.Ordinal) + 2)]).RootElement.GetProperty("configErrors")[0].GetString());
    }
}
