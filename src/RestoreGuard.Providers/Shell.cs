using System.Text.RegularExpressions;

namespace RestoreGuard.Providers;

/// <summary>
/// Puts values into command lines for other machines. The audit often runs as root there,
/// so a value from the config, from a prompt or from another host must never be able to add
/// a command or an option. <see cref="Quote"/>, <see cref="Word"/> and <see cref="Command"/>
/// keep it literal; the *Problem rules refuse what is dangerous even as a literal
/// (<c>find -delete</c>). A rule returns the end of a sentence that starts with the
/// setting's name, or null when the value is fine.
/// </summary>
public static partial class Shell
{
    /// <summary>One literal word. A backslash is left to printf: fish gives it a meaning
    /// inside single quotes too, and the ssh that comes with Git for Windows turns two of
    /// them into one, so none of the usual ways to write it arrives everywhere.</summary>
    public static string Quote(string value) => "'" + QuoteOrBackslash().Replace(value,
        m => m.Value == "'" ? @"'\''" : @"'""$(printf '\134')""'") + "'";

    /// <summary>One literal word, without quotes when it needs none.</summary>
    public static string Word(string value) => PlainWord().IsMatch(value) ? value : Quote(value);

    /// <summary>A configured command that may have several words (<c>sudo docker</c>). A
    /// leading ~/ still means the SSH user's home.</summary>
    public static string Command(string command) => string.Join(' ', Words(command)
        .Select(w => w.StartsWith("~/", StringComparison.Ordinal) ? "~/" + Word(w[2..]) : Word(w)));

    /// <summary>Hides passwords in URLs (<c>rest:https://user:secret@host</c>) in anything
    /// that is shown or stored.</summary>
    public static string Redact(string text) => UrlPassword().Replace(text, "$1<password hidden, see the config>@");

    /// <summary>For a path, dataset or other name that a command gets as an argument.</summary>
    public static string? ArgumentProblem(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "is empty."
        : value.Any(char.IsControl) ? "has a line break or another control character in it."
        : value.Contains('\\') ? "has a backslash in it. Paths on the other machine use /."
        : value[0] == '-' ? "must not start with a dash: the command would read it as an option."
        : value[0] == '~' ? "must be written out in full: ~ is not expanded here."
        : null;

    /// <summary>For the name of a Proxmox node, storage or datastore, or a PBS backup id.</summary>
    public static string? NameProblem(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "is empty."
        : PlainName().IsMatch(value) ? null
        : "must be a plain name: letters, digits, dots, dashes and underscores.";

    public static string? DestinationProblem(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "is empty."
        : SshDestination().IsMatch(value) ? null
        : "must be an alias from ~/.ssh/config or user@host: no spaces, quotes or shell characters, and no dash in front.";

    public static string? DockerProblem(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "is empty."
        : DockerCommand().IsMatch(string.Join(' ', Words(value))) ? null
        : "must be docker, podman or nerdctl. A full path and sudo in front are fine, other options are not.";

    public static string? KubectlProblem(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "is empty."
        : KubectlCommand().IsMatch(string.Join(' ', Words(value))) ? null
        : "must be kubectl or k3s kubectl. Allowed around it: a full path, sudo, an exec into a container "
          + "(pct exec <id> --, docker exec <name>, lxc exec <name> --), --kubeconfig and --context.";

    /// <summary>rclone also accepts a whole backend definition here, and some of those start
    /// programs (<c>:sftp,ssh=…:</c>).</summary>
    public static string? RcloneRemoteProblem(string? value) =>
        ArgumentProblem(value) ?? (RcloneRemote().IsMatch(value!) ? null
        : "must be a remote's name from rclone config with its colon (for example 'onedrive:'), or a full path.");

    /// <summary>A restic or borg repository. Both hand an ssh host on to ssh, and restic an
    /// rclone remote to rclone.</summary>
    public static string? RepositoryProblem(string? value) =>
        ArgumentProblem(value)
        ?? (value!.StartsWith("rclone:", StringComparison.Ordinal) && RcloneRemoteProblem(value[7..]) is not null
            ? "must name the remote as in rclone config, for example 'rclone:onedrive:backups'."
            : DashedSshHost().IsMatch(value) ? "has an ssh user or host that starts with a dash."
            : null);

    private static string[] Words(string command) =>
        command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private const string Name = "[A-Za-z0-9_][A-Za-z0-9._-]*";
    private const string Inert = "[A-Za-z0-9_@%+=:,./-]"; // means nothing to any shell
    private const string Value = "(?!-)" + Inert + "+";
    // The optional folder in front of a program. No '=': that would make it an assignment.
    private const string Folder = "(?:(?!-)(?:~(?=/))?[A-Za-z0-9_@%+:,./-]*/)?";
    private const string Sudo = "(?:" + Folder + "(?:sudo|doas)(?: -n| -u " + Name + ")* )?";

    [GeneratedRegex(@"['\\]")]
    private static partial Regex QuoteOrBackslash();

    // zsh expands =name to that program's path.
    [GeneratedRegex(@"\A(?!=)" + Inert + @"+\z")]
    private static partial Regex PlainWord();

    [GeneratedRegex(@"\A" + Name + @"\z")]
    private static partial Regex PlainName();

    // The characters OpenSSH itself refuses in a host: ssh_config can put it in a local
    // command line (ProxyCommand %h). The lookahead covers user@-x and ssh://-x.
    [GeneratedRegex(@"\A(?!-|.*(?:@|//)-)[^\s\p{C}'""`$;&<>|(){},]+\z")]
    private static partial Regex SshDestination();

    [GeneratedRegex(@"\A" + Sudo + Folder + @"(?:docker|podman|nerdctl)\z")]
    private static partial Regex DockerCommand();

    [GeneratedRegex(@"\A(?:KUBECONFIG=" + Value + " )?" + Sudo
        + "(?:" + Folder + "(?:pct exec [0-9]+|(?:docker|podman|nerdctl|lxc|incus) exec " + Name + ")(?: --)? )*"
        + Folder + @"(?:kubectl|oc|microk8s\.kubectl|(?:k3s|k0s|microk8s|minikube) kubectl)"
        + "(?: --(?:kubeconfig|context)[= ]" + Value + @")*(?: --)?\z")]
    private static partial Regex KubectlCommand();

    // The characters rclone allows in a remote's name; a ',' would start inline options.
    [GeneratedRegex(@"\A(?:/|[\w.+@][\w .+@-]*:)")]
    private static partial Regex RcloneRemote();

    [GeneratedRegex(@"\A(?:sftp:(?://)?|ssh://)?(?:-|[^/]*@-)")]
    private static partial Regex DashedSshHost();

    [GeneratedRegex(@"(://[^\s/:@]*:)[^\s/]+@")]
    private static partial Regex UrlPassword();
}
