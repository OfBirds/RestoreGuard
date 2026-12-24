using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RestoreGuard.Cli;
using RestoreGuard.Core;

namespace RestoreGuard.Tests;

/// <summary>The hand-editable files are read strictly: a setting nobody reads used to be
/// ignored, so a misspelled section silently never ran and the audit stayed green.</summary>
public partial class ConfigJsonTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rg-config-json");
    private string ConfigPath => Path.Combine(_dir.FullName, "restoreguard.json");

    public void Dispose() => _dir.Delete(recursive: true);

    private List<string> Problems(string json)
    {
        File.WriteAllText(ConfigPath, json);
        var errors = new List<string>();
        var config = RestoreGuardConfig.Load(ConfigPath, errors);
        Assert.Equal(errors.Count == 0, config is not null);
        return errors;
    }

    [Theory]
    [InlineData("""{ "pveNode": [] }""", "pveNode is not a known setting (did you mean pveNodes?).")]
    [InlineData("""{ "kubernetes": [] }""", "kubernetes is not a known setting (did you mean kubernetesClusters?).")]
    [InlineData("""{ "logicalDbBackup": [] }""", "logicalDbBackup is not a known setting (did you mean logicalDbBackups?).")]
    [InlineData("""{ "plex": { "alias": "p", "maxBackupAgeDay": 3 } }""", "plex.maxBackupAgeDay is not a known setting (did you mean maxBackupAgeDays?).")]
    [InlineData("""{ "dockerHosts": [{ "alias": "a", "ip": "x" }] }""", "dockerHosts[0].ip is not a known setting (known here: alias, dockerPath).")]
    [InlineData("""{ "dockerHosts": [{ "dockerPath": "docker" }] }""", "dockerHosts[0].alias is missing.")]
    [InlineData("""{ "dockerHosts": [{ "alias": null }] }""", "dockerHosts[0].alias is null.")]
    [InlineData("""{ "dockerHosts": [null] }""", "dockerHosts[0] is null.")]
    [InlineData("""{ "smartHosts": "pve" }""", "smartHosts must be a list [ … ].")]
    [InlineData("""{ "plex": ["p"] }""", "plex must be an object { … }.")]
    [InlineData("""{ "plex": { "alias": "p", "requireRunning": "yes" } }""", "plex.requireRunning must be true or false.")]
    [InlineData("""{ "pbsMaxSnapshotAgeHours": "26h" }""", "pbsMaxSnapshotAgeHours must be a number.")]
    [InlineData("""{ "smartHosts": ["a"], "SmartHosts": ["b"] }""", "smartHosts appears twice, and only the last one would be used.")]
    [InlineData("[]", "the file must be an object { … }.")]
    public void OneMistake_IsNamedWithItsPath(string json, string expected) =>
        Assert.Equal(expected, Assert.Single(Problems(json)));

    [Fact]
    public void EveryMistakeIsReportedAtOnce_AndNoValueIsEchoed()
    {
        var errors = Problems("""
            {
              "dockerHost": [{ "alias": "docker1" }],
              "objectStorageBuckets": [{ "name": "b", "endpoint": "https://s3.example.com", "bucket": "bucket", "secretkey": 12345, "accesKey": "hunter2" }],
              "zfsReplications": [{ "name": "z" }]
            }
            """);

        Assert.Equal(5, errors.Count); // typo, wrong type, typo, two missing
        Assert.DoesNotContain(errors, e => e.Contains("12345") || e.Contains("hunter2"));
    }

    [Fact]
    public void CommentsTrailingCommasSchemaAndAnyCase_AreFine()
    {
        Assert.Empty(Problems("""
            {
              "$schema": "./restoreguard.schema.json",
              // a comment
              "DockerHosts": [{ "Alias": "docker1", },],
              "plex": null,
            }
            """));
    }

    [Theory]
    [InlineData("""{ "dockerHosts": [ """)]
    [InlineData("")]
    [InlineData("not json")]
    public void MalformedJson_IsAProblemNotACrash(string json) =>
        Assert.Contains("is not valid JSON (line 1)", Assert.Single(Problems(json)));

    [Fact]
    public void MissingConfig_SaysHowToMakeOne()
    {
        var errors = new List<string>();
        Assert.Null(RestoreGuardConfig.Load(Path.Combine(_dir.FullName, "nope.json"), errors));
        Assert.StartsWith("Config not found: ", Assert.Single(errors));
    }

    [Fact]
    public void ThePointedAtFiles_AreReadStrictlyToo()
    {
        File.WriteAllText(Path.Combine(_dir.FullName, "reporting.json"), """{ "foldr": {} }""");
        File.WriteAllText(Path.Combine(_dir.FullName, "suppressions.json"), """
            [{ "host": "h", "service": "s", "ruleId": "r/x", "reason": "why", "decidedOn": "2026-13-01", "expire": "2026-12-31" }]
            """);

        Assert.Equal(
            [
                "reporting.foldr is not a known setting (did you mean folder?).",
                "suppressions[0].decidedOn must be a date (\"yyyy-MM-dd\").",
                "suppressions[0].expire is not a known setting (did you mean expires?).",
            ],
            Problems("""{ "reportingFile": "reporting.json", "suppressionsFile": "suppressions.json" }"""));
    }

    [Fact]
    public void MissingSuppressionsFile_IsNamed() =>
        Assert.StartsWith("suppressionsFile not found: ", Assert.Single(Problems("""{ "suppressionsFile": "nope.json" }""")));

    // ---------- the published examples must pass the reader they document ----------

    [Fact]
    public void SampleConfig_LoadsAndBothCopiesAreIdentical()
    {
        var root = WizardTranscriptTests.LocateRepoRoot();
        var examples = Path.Combine(root, "docs", "modules", "ROOT", "examples");
        var sample = File.ReadAllText(Path.Combine(root, "restoreguard.sample.json"));
        File.Copy(Path.Combine(examples, "reporting.sample.json"), Path.Combine(_dir.FullName, "reporting.json"));
        File.WriteAllText(Path.Combine(_dir.FullName, "suppressions.json"), "[]");

        Assert.Empty(Problems(sample));
        Assert.Equal(sample, File.ReadAllText(Path.Combine(examples, "restoreguard.sample.json")));
    }

    [Fact]
    public void EveryExampleInTheConfigReference_IsReadable()
    {
        var page = File.ReadAllText(Path.Combine(
            WizardTranscriptTests.LocateRepoRoot(), "docs", "modules", "ROOT", "pages", "configuration.adoc")).ReplaceLineEndings("\n");
        var examples = JsonBlock().Matches(page).Select(m => m.Groups[1].Value)
            .Where(e => !e.StartsWith("include::", StringComparison.Ordinal)).ToList();
        Assert.True(examples.Count > 15, $"only {examples.Count} examples found");

        foreach (var example in examples)
        {
            var errors = new List<string>();
            File.WriteAllText(ConfigPath, example.StartsWith('{') ? example : $"{{ {example} }}");
            if (example.StartsWith('{')) // the only complete file on the page
                ConfigJson.Read<ReportingConfig>(ConfigPath, "reporting", errors);
            else
                ConfigJson.Read<RestoreGuardConfig>(ConfigPath, "", errors);
            Assert.True(errors.Count == 0, $"{string.Join("; ", errors)}\n{example}");
        }
    }

    [GeneratedRegex(@"\[source,json[^\]]*\]\n----\n(.*?)\n----", RegexOptions.Singleline)]
    private static partial Regex JsonBlock();

    // ---------- schema ----------

    public static TheoryData<string> SchemaNames => [.. ConfigJson.Schemas.Keys];

    [Theory]
    [MemberData(nameof(SchemaNames))]
    public void Schema_DescribesEverySettingAndRejectsUnknownOnes(string name)
    {
        var undescribed = new List<string>();
        Walk(JsonNode.Parse(ConfigJson.Schema(name))!.AsObject(), name);
        Assert.Empty(undescribed);

        void Walk(JsonObject node, string path)
        {
            if (node["items"] is JsonObject items)
                Walk(items, path + "[]");
            if (node["properties"] is not JsonObject properties)
                return;
            Assert.False(node["additionalProperties"]!.GetValue<bool>(), path);
            foreach (var (setting, value) in properties.Where(p => p.Key != "$schema"))
            {
                if (value is not JsonObject property || property["description"] is null)
                    undescribed.Add($"{path}.{setting}");
                else
                    Walk(property, $"{path}.{setting}");
            }
        }
    }

    [Fact]
    public void Schema_CarriesDefaultsChoicesAndRequiredSettings()
    {
        var properties = JsonNode.Parse(ConfigJson.Schema("config"))!["properties"]!;

        Assert.Equal(26, properties["pbsMaxSnapshotAgeHours"]!["default"]!.GetValue<double>());
        var job = properties["logicalDbBackups"]!["items"]!;
        Assert.Equal(["host", "path", "coversHosts"], job["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(["pg_dumpall", "mysqldump", "mongodump"],
            job["properties"]!["method"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()));
        // A list item cannot be null, an optional section can.
        Assert.Equal("object", job["type"]!.GetValue<string>());
        Assert.Equal(["array", "null"], properties["logicalDbBackups"]!["type"]!.AsArray().Select(t => t!.GetValue<string>()));
    }

    [Fact]
    public void Schema_AllowsExactlyWhatTheReaderAllows()
    {
        // Every kind and dump method the schema offers passes validation, so the two lists cannot drift.
        var properties = JsonNode.Parse(ConfigJson.Schema("config"))!["properties"]!;
        string[] Choices(string section, string setting) =>
            [.. properties[section]!["items"]!["properties"]![setting]!["enum"]!.AsArray().Select(v => v!.GetValue<string>())];

        foreach (var kind in Choices("fileBackups", "kind"))
        {
            var config = new RestoreGuardConfig(FileBackups:
                [new("n", kind, "h", Repo: "/r", PasswordFile: "/p", Path: "/d", Vmid: 1, SnapperConfig: "root")]);
            Assert.Empty(config.Validate());
        }
        foreach (var method in Choices("logicalDbBackups", "method"))
        {
            var config = new RestoreGuardConfig([new("h")], [new LogicalDbBackupConfig("h", "/d", ["h"], Method: method)]);
            Assert.Empty(config.Validate());
        }
    }

    [Fact]
    public void NotConfigured_KnowsEverySectionThatChecksSomething()
    {
        // A new section has to be added to NotConfigured(), or a report would not say it is unused.
        string[] notChecks = ["$schema", "pbsMaxSnapshotAgeHours", "pbsOffsite", "suppressionsFile", "reportingFile", "reporting"];
        var sections = JsonNode.Parse(ConfigJson.Schema("config"))!["properties"]!.AsObject().Select(p => p.Key).Except(notChecks);

        Assert.Equal(sections.Order(), new RestoreGuardConfig().NotConfigured().Order());
        Assert.DoesNotContain("offsiteJobs",
            new RestoreGuardConfig(PbsOffsite: new PbsOffsiteCliConfig("h", "/log", "r:", "t")).NotConfigured());
    }

    [Fact]
    public void Suppressions_ReadBackWhatTheSchemaDescribes()
    {
        File.WriteAllText(ConfigPath, """
            [{ "host": "h", "service": "s", "ruleId": "r/x", "reason": "why", "decidedOn": "2026-06-29", "expires": null }]
            """);
        var errors = new List<string>();

        Assert.Equal(
            [new Suppression("h", "s", "r/x", "why", new DateOnly(2026, 6, 29))],
            ConfigJson.Read<List<Suppression>>(ConfigPath, "suppressions", errors));
        Assert.Empty(errors);
    }
}
