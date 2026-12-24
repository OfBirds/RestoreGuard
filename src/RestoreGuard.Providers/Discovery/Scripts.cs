namespace RestoreGuard.Providers.Discovery;

/// <summary>
/// The fixed read-only scripts behind `restoreguard discover`. Each prints one record per
/// line: a kind and its fields, separated by tabs. They ship names, paths, sizes, dates,
/// counts and single settings (a repository's id, a storage's server), never the contents
/// of a backup, a credential, an environment value or a raw cron line.
/// Every '>' in them is a redirect to /dev/null (a test holds them to that), so awk
/// compares with '<'.
/// </summary>
public static class Scripts
{
    /// <summary>The command line that runs a script, whatever the login shell is.</summary>
    public static string Command(string script, params IEnumerable<string> args) =>
        string.Join(' ', ["sh", "-c", Shell.Quote(script.ReplaceLineEndings("\n")), "discover", .. args.Select(Shell.Quote)]);

    /// <summary>Who this machine is and which tools the SSH user can run there.</summary>
    public const string Basics = """
        t=$(printf '\t')
        has() { command -v "$1" >/dev/null 2>&1; }
        echo "name$t$(uname -n)"
        sed -n 's/^PRETTY_NAME="*\([^"]*\)"*$/\1/p' /etc/os-release 2>/dev/null | sed "s/^/os$t/"
        echo "address$t$(echo "$SSH_CONNECTION" | cut -d ' ' -f 3)"
        echo "uid$t$(id -u)"
        if systemd-detect-virt -cq || [ -f /.dockerenv ] || tr '\0' '\n' </proc/1/environ | grep -q '^container='; then echo container; fi 2>/dev/null
        for x in pvesh midclt zfs smartctl proxmox-backup-manager; do has $x && echo "tool$t$x"; done
        for x in docker /usr/local/bin/docker ~/bin/docker podman nerdctl; do has $x && echo "docker$t$x" && break; done
        if [ -f /etc/rancher/k3s/k3s.yaml ]; then
          if has k3s; then echo "kubectl${t}k3s kubectl"; else echo "kubectl$t/usr/local/bin/k3s kubectl"; fi
        elif [ -f /var/lib/k0s/pki/admin.conf ]; then echo "kubectl${t}k0s kubectl"
        elif has microk8s; then echo "kubectl${t}microk8s kubectl"
        elif has kubectl && kubectl config current-context >/dev/null 2>&1; then echo "kubectl${t}kubectl"
        elif has kubectl && [ -r /etc/kubernetes/admin.conf ]; then echo "kubectl${t}kubectl --kubeconfig=/etc/kubernetes/admin.conf"
        fi
        [ -d '/var/lib/plexmediaserver/Library/Application Support/Plex Media Server' ] && echo plex
        awk '{ print "mount\t" $3 "\t" $1 "\t" $2 }' /proc/mounts 2>/dev/null
        true
        """;

    /// <summary>Folders named like a backup, and what lies in them. $1 = local folders to
    /// start from, $2 = the ones on network mounts, one per line. Never crosses into
    /// another mount, so nothing is looked at that the caller did not name.</summary>
    public const string Folders = """
        t=$(printf '\t')
        find / -maxdepth 0 -printf '' 2>/dev/null || { echo unsupported; exit 0; }
        prune=
        for p in /proc /sys /dev /run /tmp /usr /etc /boot /snap /var/cache /var/log /var/tmp /var/lib/docker /var/lib/containers \
          /var/lib/containerd /var/lib/kubelet /var/lib/rancher /var/lib/k0s /var/lib/lxc /var/lib/lxcfs /var/lib/lxd /var/lib/incus \
          /var/lib/dpkg /var/lib/systemd /var/lib/apport /var/lib/snapd; do prune="$prune -path $p -o"; done
        end=$(($(date +%s) + 60)); export prune end
        named() { [ -z "$2" ] || printf '%s\n' "$2" | tr '\n' '\0' | xargs -0 -n 1 sh -c '
          [ $(date +%s) -lt $end ] || { echo "/!partial"; exit; }
          timeout 10 find "$1" -xdev -maxdepth $0 "(" $prune -name "*-disk-[0-9]*" -o -name node_modules -o -name ".?*" -o -name "*[[:cntrl:]]*" ")" -prune \
            -o -type d "(" -iname "*backup*" -o -iname "*dump*" -o -iname "*restic*" -o -iname "*borg*" ")" -print -prune 2>/dev/null
          [ $? = 124 ] && echo "/!partial"' "$1"; }
        { named 4 "$1"; named 2 "$2"; } | sort -u | while IFS= read -r d; do
          if [ "$d" = '/!partial' ] || [ $end -lt $(date +%s) ]; then echo partial; continue; fi
          echo "in$t$d"
          timeout 5 find "$d" -xdev -mindepth 1 -maxdepth 2 "(" -name '.*' -o -name '*[[:cntrl:]]*' ")" -prune -o -type f -printf '%T@\t%F\t%h\t%f\n' 2>/dev/null
          [ $? = 124 ] && echo partial
        done | awk '
          BEGIN { FS = "\t" }
          $1 == "partial" { if (!partial++) print; next }
          $1 == "in" { top = $2; tops[top] = 1; next }
          $4 == "config" { print "config\t" $3 "\t" $2; next }
          tolower($4) ~ /[.](db|db3|sqlite|sqlite3)$/ { copies[top]++; type[top] = $2; next }
          tolower($4) ~ /[.](sql|dump|dmp|archive|tar|tgz|tbz|tbz2|txz|tzst|zip|7z|bak|vma|img|qcow2)([.](gz|zst|bz2|xz|lz4|lzo|gpg|age|enc))*$/ {
            tops[top] = 0; d = $3
            if (d != top && match(d, /[/][^/]*20[0-9][0-9][-_.]?[01][0-9][-_.]?[0-3][0-9][^/]*$/)) { d = substr(d, 1, RSTART - 1); dated[d] = 1 }
            files[d]++; type[d] = $2
            if (time[d] < $1) { time[d] = $1; newest[d] = $4 }
            if ($4 ~ /_20[0-9][0-9][0-9][0-9][0-9][0-9][.]sql[.]gz$/) {
              db = substr($4, 1, length($4) - 16)
              if (!((d, db) in seen)) { seen[d, db] = 1; dbs[d] = dbs[d] (dbs[d] ? "/" : "") db }
            }
          }
          END {
            for (d in files) printf "files\t%s\t%s\t%d\t%d\t%d\t%s\t%s\n", d, type[d], files[d], time[d], dated[d], newest[d], dbs[d]
            for (d in copies) { tops[d] = 0; printf "sqlite\t%s\t%s\t%d\n", d, type[d], copies[d] }
            for (d in tops) if (tops[d]) print "other\t" d
          }' | while IFS="$t" read -r kind d rest; do
          if [ "$kind" != config ]; then printf '%s\t%s\t%s\n' "$kind" "$d" "$rest"
          elif [ -d "$d/keys" ] && [ -d "$d/snapshots" ]; then printf 'restic\t%s\t%s\t%s\n' "$d" "$rest" "$(ls "$d/keys" 2>/dev/null | head -n 1 | cut -c 1-16)"
          elif grep -qs '^[[]repository[]]' "$d/config"; then printf 'borg\t%s\t%s\t%s\n' "$d" "$rest" "$(sed -n 's/^id = \(................\).*/\1/p' "$d/config")"
          fi
        done
        """;

    /// <summary>What is scheduled, which backup tools are set up, and the disks.</summary>
    public const string Local = """
        t=$(printf '\t')
        words='restic|borg|kopia|rclone|rsync|vzdump|proxmox-backup-client|pg_dump|mysqldump|mariadb-dump|mongodump|sanoid|syncoid|zfs send|snapper|duplicati|duplicity|rsnapshot|backup|dump|snapshot'
        own='dpkg|e2scrub|daily-update|snapper-(boot|cleanup)|/(samba|passwd|aptitude|popularity-contest)$'
        for f in /etc/crontab /etc/cron.d/* /var/spool/cron/crontabs/* /var/spool/cron/*; do
          [ -f "$f" ] && [ -r "$f" ] && awk -v f="$f" -v words="$words" '
            /^[ \t]*(#|$)/ || /^[ \t]*[A-Za-z_]+[ \t]*=/ { next }
            tolower($0) ~ words {
              n = $1 ~ /^@/ ? 1 : 5; when = $1; for (i = 2; i <= n; i++) when = when " " $i
              found = ""; k = split(words, w, "|"); for (i = 1; i <= k; i++) if (index(tolower($0), w[i])) found = found (found ? ", " : "") w[i]
              paths = ""; for (i = n + 1; i <= NF; i++) if ($i ~ /^[/][A-Za-z0-9._/-]+$/) paths = paths " " $i
              print f "\t" when "\t" found "\t" paths
            }' "$f"
        done | while IFS="$t" read -r f when found paths; do
          run=; for p in $paths; do [ -f "$p" ] && [ -x "$p" ] && run="$run $p"; done
          printf 'job\t%s\t%s\t%s\t%s\n' "$f" "$when" "$found" "${run# }"
        done
        for d in hourly daily weekly monthly; do for f in /etc/cron.$d/*; do
          [ -x "$f" ] && ! echo "$f" | grep -qE "$own" && grep -qsE "$words" "$f" && printf 'job\t%s\t%s\t\t%s\n' "$f" $d "$f"
        done; done
        pairs=$(systemctl list-timers --all --no-legend --no-pager 2>/dev/null | awk '{ for (i = 1; i < NF; i++) if ($i ~ /[.]timer$/) print $(i + 1), $i }')
        [ -n "$pairs" ] && systemctl show -p Id -p ExecStart $(echo "$pairs" | cut -d ' ' -f 1) 2>/dev/null | awk -v pairs="$pairs" -v words="$words" -v own="$own" '
          BEGIN { n = split(pairs, l, "\n"); for (i = 1; i <= n; i++) { split(l[i], a, " "); timer[a[1]] = a[2] } }
          function flush() { if (id && (timer[id] " " run) ~ words && timer[id] !~ own) printf "job\t%s\ttimer\t\t%s\n", timer[id], run; id = ""; run = "" }
          /^$/ { flush() }
          /^Id=/ { id = substr($0, 4) }
          /^ExecStart=/ && run == "" { if (match($0, /path=[^ ;]+/)) run = substr($0, RSTART + 5, RLENGTH - 5) }
          END { flush() }'
        for x in postgresql mysql mariadb mongod; do systemctl is-active --quiet $x 2>/dev/null && echo "database$t$x"; done
        for f in /etc/snapper/configs/*; do [ -f "$f" ] && echo "snapper$t${f##*/}"; done
        for f in ~/.config/borg/security/*/location; do [ -f "$f" ] && echo "borg$t$(cat "$f")"; done
        [ -f ~/.config/kopia/repository.config ] && echo kopia
        timeout 10 rclone listremotes --ask-password=false </dev/null 2>/dev/null | sed "s/^/rclone$t/"
        timeout 10 grep -lsE '^=== .*sync start ===' /var/log/*.log /var/log/*/*.log | sed "s/^/log$t/"
        lsblk -dnP -o NAME,TYPE,TRAN,MODEL,SIZE 2>/dev/null | sed "s/^/disk$t/"
        true
        """;

    /// <summary>ZFS datasets with the data they hold themselves, and their snapshots summed up.</summary>
    public const string Zfs = """
        t=$(printf '\t')
        out=$(zfs list -H -p -o name,usedds,type,mountpoint -t filesystem,volume) || exit 1
        printf '%s\n' "$out" | sed "s/^/dataset$t/"
        zfs list -H -p -t snapshot -o name,creation | awk '
          BEGIN { FS = "\t" }
          { split($1, a, "@"); count[a[1]]++; if (newest[a[1]] < $2) newest[a[1]] = $2 }
          END { for (d in count) printf "snapshots\t%s\t%d\t%d\n", d, count[d], newest[d] }'
        """;

    /// <summary>A Proxmox node's guests, storages and backup jobs, without the jobs' mail
    /// addresses and comments. "from" says where a storage really is.</summary>
    public const string Proxmox = """
        node=$(uname -n); node=${node%%.*}
        printf 'node\t%s\n' "$node"
        for x in 'guests /cluster/resources --type vm' "storages /nodes/$node/storage" 'jobs /cluster/backup'; do
          out=$(pvesh get ${x#* } --output-format json) || exit 1
          printf '%s\t%s\n' "${x%% *}" "$out" | sed -E 's/"(mailto|comment|notes-template)":"([^"\\]|\\.)*"/"\1":""/g'
        done
        awk '/^[a-z]+: / { n = $2; names[n] = 1 } { v[n, $1] = $2 }
          END { for (n in names) print "from\t" n "\t" v[n, "server"] " " v[n, "datastore"] v[n, "export"] v[n, "share"] " " v[n, "namespace"] v[n, "subdir"] }' /etc/pve/storage.cfg
        """;

    /// <summary>What runs inside each running guest: a look into containers, the guest
    /// agent's answer for VMs. One line per guest, what was found in it separated by \037.</summary>
    public const string Guests = """
        look='PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
          for a in $(hostname -I 2>/dev/null); do echo "address $a"; done
          for x in docker podman restic borg kopia snapper; do command -v $x >/dev/null 2>&1 && echo "runs $x"; done
          [ -f /etc/rancher/k3s/k3s.yaml ] && echo "k3s $(command -v k3s)"
          [ -d "/var/lib/plexmediaserver/Library/Application Support/Plex Media Server" ] && echo "runs plex"
          [ -f /etc/proxmox-backup/datastore.cfg ] && awk "\$1 == \"datastore:\" { n = \$2 } \$1 == \"path\" { print n, \$2 }" /etc/proxmox-backup/datastore.cfg |
            while read -r n p; do echo "datastore $n $(ls "$p/host" 2>/dev/null | tr "\n" ,)"; done
          true'
        answer='$2 == "id" { print "os", $4 } $2 == "ip-address" { print "address", $4 }'; export answer
        { pct list | awk 'NR != 1 && $2 == "running" { print "ct", $1 }'; qm list | awk 'NR != 1 && $3 == "running" { print "vm", $1 }'; } | xargs -P 4 -n 2 sh -c '
          if [ "$1" = ct ]; then out=$(timeout 20 pct exec "$2" -- sh -c "$0" 2>&1 </dev/null) && ok=1 || ok=0
          else out=$({ timeout 10 qm guest cmd "$2" get-osinfo && timeout 10 qm guest cmd "$2" network-get-interfaces; } 2>/dev/null </dev/null | awk -F "\"" "$answer"); [ -n "$out" ] && ok=1 || ok=0; fi
          printf "guest\t%s\t%s\t%s\n" "$2" $ok "$(printf "%s\n" "$out" | tr "\n\t" "\037 ")"' "$look"
        """;

    /// <summary>A cluster's claims, Velero and Homepage.</summary>
    public static string Kubernetes(string kubectl) => KubernetesTemplate.Replace("KUBECTL", Shell.Command(kubectl));

    private const string KubernetesTemplate = """
        k() { KUBECTL "$@"; }
        k get namespaces,nodes,persistentvolumeclaims,cronjobs -A -o 'jsonpath={range .items[*]}{.kind}{"\t"}{.metadata.namespace}{"\t"}{.metadata.name}{"\t"}{.metadata.uid}{"\t"}{.status.phase}{"\t"}{.spec.resources.requests.storage}{"\t"}{.spec.schedule}{"\t"}{.spec.jobTemplate.spec.template.spec.containers[*].image}{"\n"}{end}' || exit 1
        k get backupstoragelocations.velero.io -A -o 'jsonpath={range .items[*]}{"velero\t"}{.metadata.namespace}{"\n"}{end}' 2>/dev/null
        k -n homepage get configmap homepage-config -o name >/dev/null 2>&1 && echo homepage
        true
        """;

    /// <summary>TrueNAS: names, paths and switches only. Its queries can return credentials,
    /// so every one selects its fields.</summary>
    public const string TrueNas = """
        ask() { kind=$1; shift; out=$(midclt call "$@") || exit 1; printf '%s\t%s\n' "$kind" "$out"; }
        ask datasets pool.dataset.query '[]' '{"select":["id"]}'
        ask snapshots pool.snapshottask.query '[]' '{"select":["dataset","recursive","exclude","enabled"]}'
        ask cloudsync cloudsync.query '[]' '{"select":["description","path","direction","enabled"]}'
        ask replication replication.query '[]' '{"select":["name","source_datasets","target_dataset","direction","transport","enabled"]}'
        ask rsync rsynctask.query '[]' '{"select":["path","direction","enabled","desc"]}'
        ask cron cronjob.query '[]' '{"select":["description","enabled"]}'
        """;

    /// <summary>Which dataset each SMB share leads to.</summary>
    public const string TrueNasShares = """
        midclt call sharing.smb.query '[]' '{"select":["name","path"]}'
        """;
}
