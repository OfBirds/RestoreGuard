using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RestoreGuard.Cli;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Docker;

namespace RestoreGuard.Tests;

public class ShellTests
{
    [Theory]
    [InlineData("/srv/my data", "'/srv/my data'", "'/srv/my data'")]
    [InlineData("it's", @"'it'\''s'", @"'it'\''s'")]
    [InlineData(@"a\b", @"'a'""$(printf '\134')""'b'", @"'a'""$(printf '\134')""'b'")]
    [InlineData("", "''", "''")]
    [InlineData("onedrive:", "'onedrive:'", "onedrive:")]
    [InlineData("--", "'--'", "--")]
    [InlineData("=ls", "'=ls'", "'=ls'")] // zsh would expand it
    [InlineData("~/x", "'~/x'", "'~/x'")]
    public void QuoteAndWord(string value, string quoted, string word)
    {
        Assert.Equal(quoted, Shell.Quote(value));
        Assert.Equal(word, Shell.Word(value));
    }

    [Theory]
    [InlineData("pct exec 601 -- /usr/local/bin/k3s kubectl", "pct exec 601 -- /usr/local/bin/k3s kubectl")]
    [InlineData(" sudo  -n docker ", "sudo -n docker")]
    [InlineData("~/bin/docker", "~/bin/docker")] // rootless docker's default place: still expanded
    [InlineData("docker; reboot", "'docker;' reboot")]
    [InlineData("~/$(id)", "~/'$(id)'")]
    public void CommandKeepsItsWordsAndNothingElse(string configured, string expected) =>
        Assert.Equal(expected, Shell.Command(configured));

    [Theory]
    [InlineData("docker")]
    [InlineData("/usr/local/bin/docker")]
    [InlineData("~/bin/docker")]
    [InlineData("sudo docker")]
    [InlineData("sudo -n -u ops /usr/bin/podman")]
    [InlineData("doas nerdctl")]
    public void DockerCommand_Accepted(string value) => Assert.Null(Shell.DockerProblem(value));

    [Theory]
    [InlineData("")]
    [InlineData("/sbin/reboot")]
    [InlineData("xdocker")]
    [InlineData("docker; reboot")]
    [InlineData("docker -H tcp://elsewhere")]
    [InlineData("sudo -s docker")]
    [InlineData("a=/docker")]                  // a shell would take that for an assignment
    [InlineData("-oProxyCommand=x/docker")]    // ssh would take that for an option
    public void DockerCommand_Refused(string value) => Assert.NotNull(Shell.DockerProblem(value));

    [Theory]
    [InlineData("kubectl")]
    [InlineData("k3s kubectl")]
    [InlineData("sudo -n /usr/bin/kubectl --kubeconfig /etc/kube.yaml --context=prod@lab")]
    [InlineData("KUBECONFIG=/etc/rancher/k3s/k3s.yaml kubectl")]
    [InlineData("pct exec 601 -- /usr/local/bin/k3s kubectl")]
    [InlineData("docker exec k3d-lab-server-0 kubectl")]
    [InlineData("lxc exec node1 -- microk8s kubectl")]
    [InlineData("minikube kubectl --")]
    public void KubectlCommand_Accepted(string value) => Assert.Null(Shell.KubectlProblem(value));

    [Theory]
    [InlineData("")]
    [InlineData("kubectl delete")]
    [InlineData("kubectl && reboot")]
    [InlineData("kubectl --server=https://elsewhere")] // would send the cluster's token there
    [InlineData("kubectl --kubeconfig=-x")]
    [InlineData("pct exec 601 -- sh -c kubectl")]
    [InlineData("ssh other kubectl")]
    [InlineData("-oProxyCommand=x/kubectl")]
    public void KubectlCommand_Refused(string value) => Assert.NotNull(Shell.KubectlProblem(value));

    [Theory]
    [InlineData("nas")]
    [InlineData("root@192.168.1.10")]
    [InlineData(@"CORP\bob@srv.lan")]
    [InlineData("ssh://root@[fe80::1%eth0]:2222")]
    public void Destination_Accepted(string value) => Assert.Null(Shell.DestinationProblem(value));

    [Theory]
    [InlineData(" ")]
    [InlineData("-oProxyCommand=x")]
    [InlineData("root@-oProxyCommand=x")]
    [InlineData("ssh://-x")]
    [InlineData("nas reboot")]
    [InlineData("nas;reboot")]
    [InlineData("$(reboot)")]
    public async Task Destination_RefusedAndNeverHandedToSsh(string value)
    {
        Assert.NotNull(Shell.DestinationProblem(value));

        var result = await new SshProvider().RunAsync(value, "echo ok");

        Assert.Equal(-1, result.ExitCode);
        Assert.StartsWith("The SSH destination ", result.StdErr);
    }

    [Theory]
    [InlineData("onedrive:")]
    [InlineData("my remote:backups/pbs 1")]
    [InlineData("/mnt/usb")]
    public void RcloneRemote_Accepted(string value) => Assert.Null(Shell.RcloneRemoteProblem(value));

    [Theory]
    [InlineData("onedrive")]                // rclone would look for a local folder
    [InlineData(":sftp,ssh=reboot:")]       // defines a backend that runs a program
    [InlineData("nas,ssh=reboot:")]
    [InlineData("-vv:")]
    public void RcloneRemote_Refused(string value) => Assert.NotNull(Shell.RcloneRemoteProblem(value));

    [Theory]
    [InlineData("/srv/restic")]
    [InlineData("rest:https://bob:pw@nas:8000/")]
    [InlineData("sftp:bob@nas:/srv/restic")]
    [InlineData("ssh://bob@nas:22/./borg")]
    [InlineData("rclone:onedrive:restic")]
    public void Repository_Accepted(string value) => Assert.Null(Shell.RepositoryProblem(value));

    [Theory]
    [InlineData("-x")]
    [InlineData("sftp:-oProxyCommand=x:/srv")]
    [InlineData("ssh://-oProxyCommand=x/srv")]
    [InlineData("bob@-x:/srv")]
    [InlineData("rclone::sftp,ssh=reboot:")]
    public void Repository_Refused(string value) => Assert.NotNull(Shell.RepositoryProblem(value));

    [Theory]
    [InlineData("-delete", "dash")]          // find -delete
    [InlineData("~/backups", "~")]
    [InlineData("/srv/a\nb", "line break")]
    [InlineData(@"D:\backups", "backslash")]
    [InlineData(" ", "empty")]
    public void Argument_Refused(string value, string because) =>
        Assert.Contains(because, Shell.ArgumentProblem(value));

    [Fact]
    public void PasswordsInUrls_AreHiddenInErrorsAndDoctorOutput()
    {
        const string repo = "rest:https://bob:s3c@ret@nas:8000/";
        const string hidden = "rest:https://bob:<password hidden, see the config>@nas:8000/";

        Assert.Equal($"'restic -r '{hidden}'' on nas failed", new ProviderException($"'restic -r '{repo}'' on nas failed").Message);
        Assert.Equal("ssh://root@nas:22/x and https://nas:8000/a@b", Shell.Redact("ssh://root@nas:22/x and https://nas:8000/a@b"));

        var config = new RestoreGuardConfig(FileBackups: [new("r", "restic", "nas", Repo: repo, PasswordFile: "/p")]);
        Assert.Empty(config.Validate());
        var probe = Assert.Single(Doctor.BuildProbes(config));
        Assert.Contains(repo, probe.Command);
        Assert.Contains(hidden, probe.Requirement);
    }
}

/// <summary>
/// The whole point of <see cref="Shell"/>, checked on the commands themselves: fill every
/// setting of the sample config, and everything a host answers, with text that would run
/// a program if it ever left its quotes.
/// </summary>
[Collection("reports-env")]
public class RemoteCommandTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rg-command-test");

    public void Dispose() => _dir.Delete(recursive: true);

    // Shows up outside the quotes if the value gets none, single ones or double ones.
    internal static string Hostile(string id) => $"<{id}> ' <{id}> \" & <{id}> ; $(<{id}>) `<{id}>` \\";

    [Fact]
    public async Task EveryValueStaysInItsQuotes_AndIsRefusedAsAnOption()
    {
        // Choices are checked against a list, and S3 needs no shell.
        static bool Skip(string path) => path.EndsWith(".kind") || path.EndsWith(".method") || path.StartsWith("objectStorageBuckets");
        var settings = StringSettings(Sample()).Where(s => !Skip(s)).ToList();

        var hostile = Sample();
        foreach (var setting in settings)
            Set(hostile, setting, Hostile(setting));
        var ssh = new HostileSsh(Hostile("pbsMaintenance.datastore"));
        var config = Config(hostile);
        await AuditRunnerTests.RunAsync(config, _dir.FullName, ssh);
        var calls = ssh.Calls.Concat(Doctor.BuildProbes(config).Select(p => (p.Host, p.Command))).ToList();

        Assert.All(calls, call => Assert.DoesNotMatch("<[^>]+>", Interpreted(call.Command)));
        Assert.Contains(calls, call => call.Command.Contains("<label>") && call.Command.Contains("compose")); // the host's own values took part
        Assert.Contains(calls, call => call.Command.Contains("<archive>"));
        Assert.Equal(calls.Select(c => c.Host).Distinct().Order(), config.SshDestinations().Order()); // `discover` looks at these
        Assert.Contains(calls, call => call.Command.Contains("<datastore path>"));

        // A new setting has to show up in one of these two lists.
        bool Reached(string setting) => calls.Any(c => c.Host.Contains($"<{setting}>") || c.Command.Contains($"<{setting}>"));
        Assert.Equal(
            [
                "logicalDbBackups[0].coversHosts[0]", "logicalDbBackups[1].coversHosts[0]",
                "zfsReplications[0].name", "zfsReplications[1].name", "sqliteBackupDirs[0].name",
                "offsiteJobs[0].name", "offsiteJobs[1].name", "pbsOffsite.targetName", "pbsMaintenance.host",
                .. Enumerable.Range(0, 6).Select(i => $"fileBackups[{i}].name"),
                "kubernetesClusters[0].name", "reportingFile", "suppressionsFile",
            ],
            settings.Where(s => !Reached(s)));

        foreach (var setting in settings.Where(Reached))
        {
            var option = Sample();
            Set(option, setting, "-x");
            Assert.Contains(Config(option).Validate(), e => e.StartsWith(setting + " ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Discover_KeepsWhatAHostAnswersInItsQuotes()
    {
        var ssh = new HostileAnswers();
        await AuditRunnerTests.CaptureAsync(() => Discover.RunAsync(new ParsedArgs("discover", "none.json", Json: true, Hosts: ["host"]), ssh));
        Assert.All(ssh.Commands, c => Assert.DoesNotMatch("<[^>]+>", Interpreted(c)));
        Assert.Contains(ssh.Commands, c => c.Contains("<mount>")); // a folder to search
        // What a host names as its docker or kubectl runs only if the config would accept it too.
        Assert.DoesNotContain(ssh.Commands, c => c.Contains("<docker>") || c.Contains("<kubectl>") || c.Contains("<k3s>"));
    }

    private sealed class HostileAnswers : ISshProvider
    {
        public List<string> Commands { get; } = [];

        public Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default)
        {
            lock (Commands)
                Commands.Add(command);
            return Task.FromResult(new SshResult(0, string.Join('\n', $"name\t{Hostile("name")}", "tool\tpvesh", $"docker\t{Hostile("docker")}",
                $"kubectl\t{Hostile("kubectl")}", $"mount\text4\t/dev/sda1\t/{Hostile("mount")}", $"guest\t101\t1\tk3s {Hostile("k3s").Replace(' ', '_')}"), ""));
        }
    }

    [Fact]
    public void Interpreted_SeesWhatAShellWouldRun()
    {
        Assert.Equal("ls  > /dev/null", Interpreted("ls 'a b' > /dev/null"));
        Assert.Equal("[ run  | wc -c -gt 0 ]", Interpreted("[ \"$(run 'x' | wc -c)\" -gt 0 ]"));
        Assert.Equal("echo x", Interpreted("echo \"'x'\"").Replace("'", "")); // no quoting inside double quotes
        Assert.Equal("echo  x", Interpreted(@"echo 'a'\''b' x"));
    }

    /// <summary>A command line without its single-quoted parts.</summary>
    internal static string Interpreted(string command)
    {
        var rest = new StringBuilder();
        var inDoubleQuotes = new Stack<bool>([false]);
        for (var i = 0; i < command.Length; i++)
        {
            switch (command[i])
            {
                case '\\':
                    i++;
                    break;
                case '\'' when !inDoubleQuotes.Peek():
                    i = command.IndexOf('\'', i + 1);
                    Assert.True(i > 0, $"Unbalanced quotes: {command}");
                    break;
                case '"' when inDoubleQuotes.Peek():
                    inDoubleQuotes.Pop();
                    break;
                case '"':
                    inDoubleQuotes.Push(true);
                    break;
                case '$' when i + 1 < command.Length && command[i + 1] == '(':
                    inDoubleQuotes.Push(false); // $( … ) starts over, also inside double quotes
                    i++;
                    break;
                case ')' when !inDoubleQuotes.Peek() && inDoubleQuotes.Count > 1:
                    inDoubleQuotes.Pop();
                    break;
                default:
                    rest.Append(command[i]);
                    break;
            }
        }
        Assert.True(inDoubleQuotes.Count == 1, $"Unbalanced quotes: {command}");
        return rest.ToString();
    }

    private static JsonObject Sample()
    {
        var sample = JsonNode.Parse(
            File.ReadAllText(Path.Combine(WizardTranscriptTests.LocateRepoRoot(), "restoreguard.sample.json")),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
        sample["plex"]!["backupDir"] = "/backups/plex"; // null in the sample
        return sample;
    }

    private RestoreGuardConfig Config(JsonObject json) =>
        json.Deserialize<RestoreGuardConfig>(new JsonSerializerOptions(JsonSerializerDefaults.Web))! with
        {
            ObjectStorageBuckets = null,
            SuppressionsFile = null,
            ReportingFile = null,
            Reporting = new ReportingConfig(new FolderSinkConfig(_dir.FullName)),
        };

    private static IEnumerable<string> StringSettings(JsonNode node) => node switch
    {
        JsonObject o => o.Where(p => p.Value is not null).SelectMany(p => StringSettings(p.Value!)),
        JsonArray a => a.SelectMany(item => StringSettings(item!)),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => [v.GetPath()[2..]], // without "$."
        _ => [],
    };

    private static void Set(JsonObject root, string setting, string value)
    {
        foreach (var node in Leaves(root))
        {
            if (node.GetPath() == "$." + setting)
            {
                node.ReplaceWith(value);
                return;
            }
        }
        throw new ArgumentException(setting);

        static IEnumerable<JsonNode> Leaves(JsonNode? node) => node switch
        {
            JsonObject o => o.SelectMany(p => Leaves(p.Value)).ToList(),
            JsonArray a => a.SelectMany(Leaves).ToList(),
            null => [],
            _ => [node],
        };
    }

    /// <summary>Answers just well enough that the follow-up commands are sent too, with
    /// names that are as hostile as the config's.</summary>
    private sealed class HostileSsh(string datastore) : ISshProvider
    {
        public List<(string Host, string Command)> Calls { get; } = [];

        public Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default)
        {
            lock (Calls)
                Calls.Add((hostAlias, command));
            object? answer =
                command.Contains("ps -aq") ? new
                {
                    Name = "/app",
                    State = new { Status = "running" },
                    Config = new
                    {
                        Image = "app",
                        Labels = new[] { "project", "service", "project.working_dir", "project.config_files", "project.environment_file" }
                            .ToDictionary(l => "com.docker.compose." + l, _ => Hostile("label")),
                    },
                }
                : command.Contains("datastore list") ? new[] { new { name = datastore, path = Hostile("datastore path") } }
                : command.Contains(" borg list ") ? new { archives = new[] { new { name = Hostile("archive") } } }
                : command.Contains(" config --format json") ? new { services = new { } }
                : null;
            return Task.FromResult(new SshResult(0, answer is null ? "[]" : JsonSerializer.Serialize(answer), ""));
        }
    }
}
