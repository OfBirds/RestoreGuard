namespace RestoreGuard.Cli;

/// <summary>Parsed command line. Command is one of: audit, doctor, discover, init, schema,
/// guide, help, version, interactive. Schema names the file whose schema to print. Hosts are the
/// SSH destinations given to discover. ConfigGiven: ConfigPath is not the default.</summary>
public sealed record ParsedArgs(string Command, string ConfigPath, bool Json, string? Error = null, string Schema = "config",
    IReadOnlyList<string>? Hosts = null, bool ConfigGiven = false);

public static class CliArgs
{
    public static ParsedArgs Parse(string[] args)
    {
        string? command = null;
        var configPath = "restoreguard.json";
        var json = false;
        string? schema = null;
        var configGiven = false;
        var hosts = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "audit" or "doctor" or "discover" or "init" or "schema" or "guide" when command is null:
                    command = args[i];
                    break;
                case var name when command == "schema" && schema is null && ConfigJson.Schemas.ContainsKey(name):
                    schema = name;
                    break;
                case "help" or "--help" or "-h":
                    return new ParsedArgs("help", configPath, json);
                case "version" or "--version":
                    return new ParsedArgs("version", configPath, json);
                case "-c" or "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    configGiven = true;
                    break;
                case "-c" or "--config":
                    return Fail("--config requires a path.");
                case "--json":
                    json = true;
                    break;
                case var host when command == "discover" && !host.StartsWith('-'):
                    hosts.Add(host);
                    break;
                default:
                    return Fail($"Unknown argument: {args[i]}");
            }
        }

        // Bare invocation → interactive (wizard or menu); flags without a verb → audit,
        // so `restoreguard --json` and `restoreguard -c lab.json` still do the obvious.
        command ??= args.Length == 0 ? "interactive" : "audit";
        return new ParsedArgs(command, configPath, json, Schema: schema ?? "config", Hosts: hosts, ConfigGiven: configGiven);

        ParsedArgs Fail(string message) => new("help", configPath, json, message);
    }
}
