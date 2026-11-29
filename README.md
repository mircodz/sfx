# sfx

<div align="center">
    <img width="640" alt="sfx" src="https://raw.githubusercontent.com/mircodz/sfx/main/docs/img/3.png" /><br>
</div>

# Introduction

An explorer for [Azure Service Fabric](https://learn.microsoft.com/azure/service-fabric/) clusters, in the terminal
and in the browser. Browse nodes, applications, services, partitions and replicas; read health, manifests, upgrades
and load; and run cluster operations, with confirmations and an action log.

<img width="1912" height="1163" alt="" src="https://raw.githubusercontent.com/mircodz/sfx/main/docs/img/1.png" />

<img width="1744" height="1004" alt="" src="https://raw.githubusercontent.com/mircodz/sfx/main/docs/img/2.png" />

## Installation

```bash
dotnet tool install -g sfx
```

## Usage

```text
sfx [-c <context>]
sfx <endpoint> [--auth <methods>] [options]
sfx context <command>
sfx ui [<endpoint> | -c <context>]
sfx get|describe|health|actions|store ...
sfx run|wait|store upload|rm ...
```

```bash
# An unsecured cluster, e.g. a local dev cluster
sfx localhost

# Client certificate, checking the cluster's certificate by common name
sfx mycluster.westeurope.cloudapp.azure.com --auth cert \
  --cert-file ~/certs/client.pfx --server-cn mycluster.westeurope.cloudapp.azure.com

# Microsoft Entra ID (device code sign-in)
sfx https://mycluster:19080 --auth aad --server-thumbprint 0123ABCD...
```

### Contexts

Save clusters once and switch between them with `c` or `:ctx <name>` in the UI. Contexts live in
`~/.sfx/config.toml` (or `$SFX_CONFIG`). With saved contexts but no active one, `sfx` asks which to open and makes it
the active one.

```bash
sfx context add prod mycluster:19080 --auth cert --cert-thumbprint AB12... --server-cn mycluster --readonly
sfx context add dev localhost --use
sfx context add prod-weu prod-weu.westeurope.cloudapp.azure.com --auth cert --cert-thumbprint CD34... --folder prod/europe
sfx context list
sfx -c prod
```

Folders group contexts in `sfx context list` and the `c` page; `sfx context move <name> <folder>` refiles one. A
`[folders.<path>]` table gives a folder a label and color (`success`, `warning`, `danger`, `accent` or `neutral`),
and `readonly = true` makes every context in it and its subfolders read-only:

```toml
[folders.prod]
label = "PROD"
color = "danger"
readonly = true
```

### Web

```bash
sfx ui -c prod
sfx ui -c prod --port 7080 --no-browser
```

### Scripting

`get`, `describe`, `health`, `actions` and `store` read a cluster without a UI. They use
`-c <context>`, `--endpoint <endpoint>` (with `--auth`) or the active context. `-o json` prints what the browser
gets (best effort until 1.0); `-o name` prints names to pass back to sfx. Off a terminal they never prompt: a
sign-in that needs a person (`aad`, `claims-command --interactive`) fails instead, so use `cert` or a token command that signs in silently there.

```bash
sfx get nodes -c prod --health warning,error
sfx get services orders -o wide
sfx get partitions fabric:/orders/Counter -o name
sfx describe node/_Node_0 -o json
sfx health fabric:/orders            # why it's unhealthy, down to the events
sfx actions node/_Node_0             # what can be done to it; runs nothing
sfx store du store:/Store
```

`run <action> <entity>` runs any action `sfx actions` lists, with the same checks as the UIs and logged in the same
action log (marked as from the CLI). Inputs are `--arg key=value` (`param.<name>=<value>` for application parameters) or
`--args-file`. On a terminal it asks first; elsewhere it needs `--yes`. `--dry-run` checks and describes the change
without making it. It returns once the cluster accepted the change; `--wait [<time>]` follows it to the end. `wait`
waits for an entity to be healthy, upgraded, placed or gone; `store upload` copies a local folder to the image store.

```bash
sfx run node.deactivate node/_Node_0 --arg intent=restart --yes --wait 30m
sfx run application.upgrade fabric:/orders --arg version=2.0.0 --arg param.Greeting=hello --dry-run
sfx get nodes -o name --health error | xargs -n1 sfx run node.restart --yes
sfx store upload ./pkg/OrdersType store:/OrdersType_2.0.0 --yes
sfx wait fabric:/orders --upgraded --timeout 1h
```

Exit codes: 0 ok, 1 the cluster call failed, found nothing or the change failed, 2 usage or invalid input, 3 refused
(read-only, not offered, not confirmed) or the cluster's state is in the way, 4 no answer in time or the wait ran out,
5 couldn't connect or sign in, 130 interrupted. Errors go to stderr. `sfx <command> --help` has the details.

### Keys

| Key | |
| --- | --- |
| `enter` / `l` | open the selected row |
| `d` | describe the selected row |
| `backspace` / `h` | back |
| `esc` | dismiss an error, then clear the marks, then the filter, then go back |
| `/` | filter rows, or search the text being read (`n` / `N` step through matches) |
| `:` | command, e.g. `:nodes`, `:apps`, `:cluster`, `:health`, `:ctx prod` (below); `tab` completes |
| `ctrl+p` | command palette |
| `ctrl+f` | find a node, application or service by name, type or address, or a partition by its id, and open it |
| `!` | the last error in full |
| `space` / `*` | mark the row / mark every row, to run an action on all of them at once |
| `:group` | group the rows by a column, e.g. `:group type`; `:group` alone stops grouping |
| `r` | refresh; `:refresh 2s`, `:refresh 1m` or `:refresh off` changes how often it refreshes on its own |
| `y` | copy the selected name, or the text being read |
| `?` | every key on the current page |
| `q` | quit |

On a describe page, `]` / `[` switch tabs, `#` shows line numbers and `w` wraps long lines. `up` / `down` in the
`:` and `/` prompts go through earlier entries, kept in a `history` file next to the config.

Besides nodes and applications, `:` opens views across the whole cluster:

| Command | |
| --- | --- |
| `:upgrades` (`:updates`) | the cluster's and every application's upgrade: versions, mode, domains done, state, running ones first |
| `:events` | the event store's events of the last hour, newest first; `:events 6h` looks further back |
| `:activity` | what you changed through sfx: this session's operations, running ones too, then the action log |
| `:repairs` | repair tasks: reboots, patching and other infrastructure work, active ones first |
| `:health` (`:unhealthy`) | everything unhealthy, with the reason in one line; `enter` opens it |
| `:cluster-health` | the cluster's own health evaluation |
| `:find <text>` (`:f`) | the same as `ctrl+f`, starting with `<text>`; a partition id goes straight to the partition |
| `:types` (`:apptypes`) | application types: version, status, how many applications use it, and their service types |
| `:store` (`:imagestore`) | the image store: folders and files with sizes, packages with their type and whether provisioned |
| `:provision <path>` | upload a package from disk (a folder, `.sfpkg` or `.zip`; `tab` completes the path) and provision it |
| `:error` | the last error in full, like `!` |

Actions on the selected entity use the same key everywhere: `ctrl+r` restart, `ctrl+k` remove, `ctrl+d` delete
(or unprovision a type), `m` move, `x` deactivate, `a` activate, `s` scale, `ctrl+n` create, `e` edit, `u` upgrade,
`o` go to a replica's node, `p` provision a package in the image store. A running upgrade is steered from `:upgrades`
(`:resume`, `:rollback`, `:upgrade-mode`). The terminal offers the same actions as `sfx ui`. Every change asks for
confirmation and is appended to `~/.sfx/actions.log` with its outcome. Changes that take a while (restarts, moves,
scaling, deactivations, deletes, provisioning, creating, upgrades) show in the footer until the cluster has caught up.
