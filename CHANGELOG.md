# Changelog

All notable changes to RestoreGuard are documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

> **Upgrading:** run `restoreguard doctor` once. A config with a leftover or
> misspelled setting used to run without it; now it stops with exit 2 and says
> what to fix.

### Added
- **`restoreguard discover [hosts]` lists what the config does not cover.** It looks
  at machines with fixed read-only commands and finds databases, Proxmox guests and
  backup jobs, volume claims, datasets, backup folders and repositories, schedules
  and disks. For most of what is missing it suggests a config entry that has passed
  the config check. It also works without a config, as a first step, and with
  `--json`. What `trueNas.excludeDatasets` lists is neither searched nor named,
  also where another machine mounts it.
- **`restoreguard guide` tells an agent, or a colleague, how to set this up for you:**
  what to ask you, the steps, and what only you decide. Limits, exclusions and
  suppressions are never to be touched just to get a green report. `restoreguard` is
  the only command it needs, so it needs no shell on your machines.
- `restoreguard schema [config|reporting|suppressions]` prints the JSON Schema of
  a config file, with every setting described. It is built from the types the
  installed version reads, so the two always match. A `"$schema"` key is allowed
  in every file, so an editor can complete and check settings.
- `restoreguard doctor --json`: the preflight as one JSON document, including
  config errors. The flag used to be accepted and ignored.
- Reports say what the verdict covers. `coverage.probes` lists everything the
  audit tried to read, `coverage.notConfigured` the config sections that are
  absent. The console report prints the second list.
- `doctor` checks what the `dashboardDrift` section needs.

### Security
- **A config value can no longer run its own command on a host.** `dockerPath`,
  `kubectl`, `rcloneRemote` and some names and paths went into the remote command
  line as they were, often as root. Every value is quoted now, and so are names
  that come from the hosts themselves.
- Values that are dangerous even when quoted are refused, by the config check and
  in guided setup: a leading dash (`find` would read `-delete` as an option), an
  SSH destination that ssh would take for one, an rclone remote defined on the spot.

### Changed
- `dockerPath` takes `docker`, `podman` or `nerdctl`, with a folder and `sudo` in
  front. `kubectl` takes `kubectl` or `k3s kubectl` (`k0s`, `microk8s`, `minikube`,
  `oc`), with a folder, `sudo`, `KUBECONFIG=` or an exec into a container in front,
  and `--kubeconfig` and `--context` behind. `rcloneRemote` takes a name from
  `rclone config` with its colon, or a full path.
- **Unknown settings are errors.** A misspelled section (`pveNode`) was ignored:
  its check never ran and the audit stayed green. The config, reporting and
  suppressions files now reject unknown, duplicate, missing and mistyped
  settings. All problems are listed at once, with a suggestion for typos.
- An audit with nothing configured exits 2 instead of printing a green report.
  `doctor` still checks a config that has only report destinations, and then
  also exits 2.
- `coversHosts` entries that are not in `dockerHosts`, an empty `coversHosts` and
  an empty `dashboardHostAliases` are errors: they checked nothing. Guided setup
  now asks which Docker hosts a dump folder on another machine covers.
- A name used twice in `fileBackups`, `zfsReplications` or `offsiteJobs` is an
  error: the entry with the fresh backup hid the dead one. So is an entry in
  `excludeDatasets` that can't match anything, like `/mnt/tank/private`.
- More databases need a dump: PostGIS, TimescaleDB, pgvector and Percona images,
  and images you built on an official one, recognized by their data folder.
  Exporters, `mongo-express`, PostgREST and dump sidecars no longer count as
  databases.
- The audit no longer reads the environment of containers, where passwords often
  are. It asks Docker for name, state, image, labels and mounts only.
- MongoDB.Driver 3.14.2 for the MongoDB report destination (was 3.13.0). It fixes
  several CVEs in the driver.
- Audit progress and `doctor` name the config section a line belongs to
  (`[dockerHosts]`, was `[docker]`).

### Fixed
- **A Docker host whose daemon was down passed as one without containers**, so
  nothing on it was checked and the audit stayed green. It is a provider error now.
- The console report ended with "Overall: Green" when probes had failed and the rest
  was fine. It now says that the picture is not complete.
- **A dead dump job could hide behind another host's.** With one job per host, a
  container that has the same name on both was green as long as one host still
  had a dump. A dump now counts only for the hosts its job covers.
- A host that runs two engines (say, Postgres and MariaDB) can have one
  `logicalDbBackups` entry per method. Each entry used to report the other
  engine's databases as uncovered.
- Cloud-sync tasks of a dataset in `excludeDatasets` showed up in the audit.
- A config that is not valid JSON, or points at a missing suppressions file, gets
  a message and exit 2 instead of a stack trace.
- **The dashboard check missed tiles of hosts given as SSH aliases.** It compared the
  address in the tile with the alias, so containers that do have a tile were reported.
  It now knows the address an alias leads to, and looks up other names in tiles. For
  a tile that links to a reverse proxy it also reads the address in `siteMonitor`.
- **Accepting a finding could trade it for a `suppression/unknown-target` warning.** Only
  services, compose projects and storage counted as targets. File backups, off-site jobs,
  PBS datastores, Plex, volume claims, ZFS replications, cloud-sync tasks, SQLite copies
  and dashboard entries do now, too.
- With `requireProdNaming`, a database whose name lacks `prod` was reported as never
  dumped even when it had a dump. The dump counts now, and is checked like any other.
- A drive that failed SMART only because it was too hot looked like a dying one. For
  NVMe drives the finding now names the reason, and says what to do.
- The dashboard check ignored a Docker host it could not read. That is now a
  provider error, so the report is partial.
- Setting up reporting or the dashboard check from the menu keeps an explicit
  `"veleroNamespace": null`. It was dropped, which turned Velero checks back on.
- `doctor` and guided setup left a lock file in the restic repository. They now
  use `--no-lock`, as the audit does.
- A password in a repository URL (`rest:https://user:password@host`) showed up in
  `doctor` output and, after an error, in the stored report. It is hidden now.
- Names with letters like `ć` or `日` were garbled when the audit ran on Windows.
- Guided setup crashed when a Home Assistant VM id that is not a number was kept.
- Guided setup fetched the last 200 lines of an off-site log. It reads only the
  marker lines now, as the audit does.
- The README named the `logicalDbBackups` section `logicalDbBackup`.

## [0.1.16] - 2026-12-19

### Added
- Read-only Plex Media Server database-backup audit (`plex` section). It checks
  that Plex's own scheduled backups (`com.plexapp.plugins.library.db-YYYY-MM-DD`)
  exist, are fresh (`maxBackupAgeDays`, default 3.5) and are non-empty. It also
  checks that the library database is present, that the server runs, and that
  no `-wal`/`-shm` file sits next to a backup. Rule IDs:
  `plex-backup/never-ran`, `plex-backup/stale`, `plex-backup/empty`,
  `plex-db/missing`, `plex-db/hot-copy-risk` and `plex/not-running`.
  The audit makes one SSH round trip (`stat` plus a `/proc` process-name check).
  It never opens or copies a database. Also included: doctor preflight, config
  validation, a guided-setup section (the data directory is live-probed for a
  readable library database) and sanitized live fixtures. Native backups count
  as file-level backup artifacts (`plex-native`).
- `restoreguard --version` (or `version`) prints the version and the commit it
  was built from. The Docker image reports the release tag.
- Read-only S3-compatible object-storage immutability audits: mandatory bucket
  versioning, optional Object Lock/default retention, and optional newest-object
  freshness through signed GET metadata and bounded `ListObjectsV2` pagination.
  Rule IDs include `s3/versioning-disabled`, `s3/object-lock-*`,
  `s3/newest-object-*`, and `s3/unreachable`; ages print in hours. Includes configuration validation,
  doctor preflight, guided setup live probes, sanitized XML parser fixtures, and
  generated wizard transcripts. No probe object is written and no object body is
  downloaded.
- Moved `AwsSigV4` from RestoreGuard.Cli to RestoreGuard.Providers so both the
  existing report sink and the new provider use the same dependency-free signer.
  No reporting behavior changed.
- Optional multi-cluster Kubernetes/K3s auditing with Velero, PVC, workload,
  and node protection checks plus read-only Doctor RBAC preflight. A PVC counts
  as backed up through the claim Velero records on each pod-volume backup
  (`velero.io/pvc-name`), so a pod replaced since the backup does not turn it RED.
- Guided setup support for Kubernetes/K3s clusters, with live readiness and
  optional Velero Backup-resource probes; a failed probe shows its cause. For K3s
  in a Proxmox LXC use `pct exec <id> -- /usr/local/bin/k3s kubectl`: `pct exec`
  has a minimal `PATH`, so a bare `k3s` is not found.

### Changed
- MongoDB.Driver 3.13.0 for the MongoDB report destination (was 3.10.0).

### Fixed

- **Off-site sync markers with extra fields:** a script that appends fields
  before the closing `===` (`=== sync finished rc=0 candidate=… chunks=… ===`)
  was read as having no runs since the change, so a job syncing daily showed
  `offsite/stale`. Trailing space-separated fields are now ignored.
- The `pbsOffsite` backup location names the configured log
  (`onedrive: (/var/log/… on host)`); it used to name a fixed
  `pbs-onedrive-sync.sh` script whatever the user ran.
- **Active off-site sync state:** an unfinished current run no longer overwrites
  the last completed result. `maxRunAgeHours` bounds the execution window; a
  job that exceeds it emits a RED hung finding instead of being treated as a
  successful or immediately failed mirror. A first observed log run and a
  fresh TrueNAS RUNNING task are explicitly YELLOW, never silently green.
  (Was misfiled under 0.1.13; it has not shipped in any release yet.)
- `doctor` no longer stops at "Nothing configured" when only report destinations
  are configured: it now verifies them, since `audit` delivers to them.
- The console summary's clean-service count no longer undercounts or goes
  negative (`-1 services clean`). It subtracted every finding target from the
  service count, but file-backup sets, PBS datastores, SQLite directories,
  storage and off-site jobs are not inventory services. It now counts the
  inventory services that no finding names, by name or compose project. The
  "across N services" figure is unchanged; the JSON report never carried this
  count.

## [0.1.15] - 2026-07-22

_This section was missing when 0.1.15 shipped. Its entries sat under Unreleased
until 2026-12-18._

### Added

- New check: `dashboard-registration-drift`
  - Detects Docker containers with published ports that are not registered in Homepage dashboard
  - Finding codes: 
    - `dashboard-registration-drift/unreachable` (Severity.Red) - Dashboard ConfigMap unavailable
    - `dashboard-registration-drift/unregistered` (Severity.Yellow) - Container running but not registered
  - Suppression model:
    - Red finding uses static key: `dashboard-registry`
    - Yellow findings use host-scoped keys: `{host-ip}/{container-name}` (e.g., `192.168.1.99/webapp`)
  - Matching logic:
    - Exact container name match (case-insensitive)
    - Precise host:port matching using URI parsing (no substring matching)
    - Default HTTP/HTTPS ports handled for standard ports 80/443

- **Report destinations (a standalone `reporting.json`)**: every audit now *delivers* its
  JSON report instead of only printing it — to a **folder** (timestamped
  `rg-report-<utc-ts>.json` + atomically-replaced `latest.json`, optional `keepLast`
  pruning), an **S3-compatible bucket** (MinIO/Garage/R2/AWS; hand-rolled SigV4, no SDK),
  and/or a **MongoDB collection** (one queryable document per report) — any combination,
  in parallel. The destinations live in their **own self-contained file** (the main
  config points at it via `reportingFile`, like `suppressionsFile`), so a second tool —
  e.g. HCC — can read the *same* file, connect to the same destination, and pull the
  reports back. Secret `*File` paths resolve against the reporting file's own directory,
  keeping it portable. With nothing configured, reports go to a per-user default folder
  (`Documents\RestoreGuard\reports` on Windows, `~/.local/share/restoreguard/reports`
  elsewhere; `RESTOREGUARD_REPORTS_DIR` overrides). The annotated destinations file
  ships as `reporting.sample.json`.
- **Per-destination `id` + `enabled`, and report `target`/`hash` metadata**: each
  destination in `reporting.json` has an `id` (any unique string; the wizard auto-generates
  a GUID) and `enabled` (default `true` — RG writes to all enabled destinations). Each report
  copy is stamped with its `target` (the id it was saved to; `null` on stdout) and a `hash`
  (SHA-256 of the report core, identical across copies) — new additive `--json` fields
  (`schemaVersion` stays 1) that let a reader dedup a report across targets and tell where/when
  it was saved. A duplicate `id` is rejected when `reporting.json` is read.
- **`r` menu entry — reporting wizard**: interactive destination setup that live-probes
  every answer (folder write test, S3 put+delete round-trip, MongoDB ping) and rewrites
  only the `reporting` section of the config.
- **`doctor` verifies report destinations** as part of preflight, and a destination
  that can't be written turns the audit run into exit `1` — delivery failures are as
  loud as findings (documented in the exit-code table).

### Changed

- `MongoDB.Driver` is now the CLI's only runtime package dependency (the mongo sink
  needs the wire protocol); the S3 sink deliberately stays dependency-free.

## [0.1.14] - 2026-07-07

### Added

- **`schemaVersion` on the `--json` report** (additive; currently `1`): the report
  contract now carries an explicit version, deliberately decoupled from RestoreGuard's
  product version — it bumps only on a *breaking* shape change (field renamed, removed,
  retyped, or given new meaning), never on additive growth. The canonical JSON Schema
  for each version lives in `contracts/restoreguard-report.v{N}.schema.json` and is the
  contract of record for downstream consumers. Existing consumers ignore the new field.
- **Full golden-snapshot test for the report shape** (`report-golden.v1.json`): replaces
  the previous 7-property spot-check, so any renamed/removed/retyped field now fails CI
  at the source instead of silently reaching a consumer.

## [0.1.13] - 2026-07-06

Six new checks, all live-verified against the development lab before release.

### Changed

- Wizard dialogue hardening (from the full-dialogue review): the docker path is
  now probed on the host; the dump method is validated at ask time (and the
  prompt now mentions `mongodump`); yes/no typos and garbage hour values are
  re-asked instead of silently meaning no/default; a rejected-then-skipped PVE
  node name no longer writes an invalid config; an empty PVE storage list warns
  that every guest will show RED; the borg repo prompt shows borg's remote
  syntax instead of restic's; the restore-canary prompt is shorter with a
  two-line explainer.

### Added

- **PBS sync jobs + proxmox-backup-client host backups** (rides on
  `pbsMaintenance`): PBS→PBS sync jobs are auto-discovered — when any exist, the
  last completed sync must succeed and be fresh (`pbs/sync-job-*`). Optional
  `hostBackups` lists bare-metal `proxmox-backup-client` backup ids that must
  have fresh snapshots under `host/` in the datastore
  (`pbs/host-backup-missing`, `/host-backup-stale`).
- **SQLite hot-copy detection** (`sqliteBackupDirs`): rsync/plain-copy backup
  folders of app data are scanned recursively for `-wal`/`-shm` files — those
  exist next to a database only while it is open, so inside a backup they prove
  the .db was copied mid-write (`sqlite/hot-copy`, RED). Wizard scans the folder
  live during setup; doctor preflights the path.
- **Generic off-site sync jobs** (`offsiteJobs`): any scheduled rclone script
  that logs the documented start/finish markers — multiple jobs, optional
  capacity probe (`rcloneRemote`), and a job whose log has no runs at all is now
  RED `offsite/never-ran` instead of silently checking nothing. `pbsOffsite`
  keeps working as the legacy single-job flavor. Wizard section parses the log
  live (shows the last run + rc before accepting); doctor preflights log + remote.
- **ZFS snapshot & replication check** (`zfsReplications`): sanoid/syncoid or
  plain `zfs send` on any SSH host. Source dataset must keep getting snapshots
  (`zfs-replication/no-snapshots`, `/snapshot-stale`); a configured replica's
  newest snapshot must be fresh too (`/replica-missing`, `/replica-stale`) —
  a dead replication looks fine because the replica keeps its old snapshots.
  Wizard section with live dataset probing + doctor preflight included.
- **Restore canary** (`fileBackups[].canaryPath`, restic/borg): every audit
  streams a configured sentinel file out of the *latest* snapshot and counts the
  bytes on the host — a real end-to-end restore drill through decryption and
  chunk reads, with nothing written and no content leaving the machine. A
  0-byte restore is RED (`restore-canary/failed`).
- **3-2-1 hygiene check** (`three-two-one/image-local-only`, YELLOW): a Proxmox
  guest whose every image backup lands on non-shared storage of its own node —
  the backup dies with the box. Backup artifacts now internally carry the node
  that physically holds them, which disambiguates same-named local storages
  (`local` exists on every node).

## [0.1.12] - 2026-07-06

### Added

- NuGet.org listing now shows a readme, icon, and project URL.
- README status badges (CI, NuGet, release, license).
- Dependabot (`dependabot.yml`): weekly GitHub Actions + NuGet updates.
- Issue forms (bug / feature) and a pull-request template.

### Changed

- Release version is now taken from the git tag (`-p:Version` in the release
  pipeline) instead of a hardcoded csproj `<Version>`, so a published package can
  no longer disagree with its tag. The csproj value is a local-dev default only.

## [0.1.11] - 2026-07-06

### Added

- Continuous-integration workflow (`ci.yml`): build + test on every push and
  pull request.
- Contributor scaffolding: `CONTRIBUTING.md`, `SECURITY.md`,
  `CODE_OF_CONDUCT.md`, `.editorconfig`, and this changelog.

### Changed

- NuGet.org publishing now uses **trusted publishing (OIDC)** — a short-lived,
  keyless token minted at release time instead of a stored API key. This is the
  first release to actually reach NuGet.org (`dotnet tool install -g RestoreGuard`).
- Release pipeline replaces an existing GitHub Release on re-tag instead of
  failing.

## [0.1.10] - 2026-07-06

First public snapshot of RestoreGuard (**Greylag Goose**) — a read-only
backup-integrity and restore-drift auditor for homelabs.

### Added

- Read-only audit engine that cross-checks declared vs. live infrastructure and
  reports RED/YELLOW/GREEN per service, with `audit`, `doctor`, `--json`, a
  first-run setup wizard, and an interactive menu.
- Checks: mount drift, stale/config-hash drift, logical DB dump coverage
  (with method-mismatch detection), image backups (Proxmox PBS/vzdump), file-level
  backup tools (restic, borg, kopia, snapper, Home Assistant, archive dirs),
  TrueNAS (ZFS snapshots, cloud-sync, pool health/scrub), off-site freshness and
  capacity, SMART disk health, and suppression hygiene.
- First-class suppressions (`suppressions.json`): reported in their own section,
  never silently dropped, expiring on their review date.
- Cron-friendly exit codes (`0` green/yellow, `1` a RED finding or provider
  error, `2` config/preflight problem).
- Distribution: self-contained binaries (linux/macOS/windows), Debian package,
  multi-arch Docker image on GHCR, and a .NET global tool.

### Fixed

- Interactive-audit freeze on Windows caused by concurrent `ssh` children
  competing for the console input handle; child stdin is now closed (`ssh -n`
  equivalent). Added live per-probe progress to stderr, a 120s hard timeout per
  SSH command, and graceful `Ctrl+C` cancellation that still emits a partial
  report.

[Unreleased]: https://github.com/OfBirds/RestoreGuard/compare/v0.1.16...HEAD
[0.1.16]: https://github.com/OfBirds/RestoreGuard/compare/v0.1.15...v0.1.16
[0.1.15]: https://github.com/OfBirds/RestoreGuard/compare/v0.1.14...v0.1.15
[0.1.14]: https://github.com/OfBirds/RestoreGuard/compare/v0.1.13...v0.1.14
[0.1.13]: https://github.com/OfBirds/RestoreGuard/compare/v0.1.12...v0.1.13
[0.1.12]: https://github.com/OfBirds/RestoreGuard/compare/v0.1.11...v0.1.12
[0.1.11]: https://github.com/OfBirds/RestoreGuard/compare/v0.1.10...v0.1.11
[0.1.10]: https://github.com/OfBirds/RestoreGuard/releases/tag/v0.1.10
