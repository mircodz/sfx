# sfx

<div align="center">
    <img width="640" alt="sfx" src="https://raw.githubusercontent.com/mircodz/sfx/main/docs/img/3.png" /><br>
</div>

A Service Fabric explorer for the terminal and the browser.

<img width="1912" height="1163" alt="" src="https://raw.githubusercontent.com/mircodz/sfx/main/docs/img/1.png" />

<img width="1744" height="1004" alt="" src="https://raw.githubusercontent.com/mircodz/sfx/main/docs/img/2.png" />

## Install

```bash
dotnet tool install -g sfx
```

## Connect

```bash
sfx localhost

sfx mycluster.westeurope.cloudapp.azure.com --auth cert \
  --cert-file ~/certs/client.pfx --server-cn mycluster.westeurope.cloudapp.azure.com

sfx https://mycluster:19080 --auth aad --server-thumbprint 0123ABCD...
```

## Contexts

Saved in `~/.sfx/config.toml`, or `$SFX_CONFIG`.

```bash
sfx context add dev localhost --use
sfx context add prod mycluster:19080 --auth cert --cert-thumbprint AB12... --server-cn mycluster --readonly
sfx context add prod-weu prod-weu.westeurope.cloudapp.azure.com --auth cert --cert-thumbprint CD34... --folder prod/europe
sfx context list
sfx -c prod
```

```toml
[folders.prod]
label = "PROD"
color = "danger"
readonly = true
```

## Browser

```bash
sfx ui -c prod
sfx ui -c prod --port 7080 --no-browser
```

## Scripting

```bash
sfx get nodes -c prod --health warning,error
sfx get services orders -o wide
sfx describe node/_Node_0 -o json
sfx health fabric:/orders
sfx actions node/_Node_0

sfx run node.deactivate node/_Node_0 --arg intent=restart --yes --wait 30m
sfx run application.upgrade fabric:/orders --arg version=2.0.0 --arg param.Greeting=hello --dry-run
sfx get nodes -o name --health error | xargs -n1 sfx run node.restart --yes
sfx wait fabric:/orders --upgraded --timeout 1h

sfx store du
sfx store upload ./pkg/OrdersType store:/OrdersType_2.0.0 --yes
```

In a script, changes need `--yes`; in a terminal sfx asks. Exit codes: 0 ok, 1 failed, 2 usage, 3 refused,
4 timed out, 5 couldn't connect. `sfx <command> --help` has the rest.

## Keys

| Key | |
| --- | --- |
| `enter` | open |
| `d` | describe |
| `backspace` | back |
| `/` | filter |
| `:` | command, e.g. `:nodes`, `:apps`, `:ctx prod` |
| `ctrl+p` | command palette |
| `ctrl+f` | find |
| `space` / `*` | mark a row / every row |
| `r` | refresh |
| `y` | copy |
| `!` | last error |
| `?` | every key on this page |
| `q` | quit |

| Command | |
| --- | --- |
| `:upgrades` | running and recent upgrades |
| `:events` | the last hour of events, `:events 6h` for more |
| `:activity` | what you changed |
| `:repairs` | repair tasks |
| `:health` | everything unhealthy |
| `:types` | application types |
| `:store` | the image store |
| `:provision <path>` | upload and provision a package |
| `:group <column>` | group rows |
| `:refresh 2s` | refresh interval, or `off` |

Actions: `ctrl+r` restart, `ctrl+k` remove, `ctrl+d` delete, `m` move, `x` deactivate, `a` activate, `s` scale,
`ctrl+n` create, `e` edit, `u` upgrade. Every change asks first and goes to `~/.sfx/actions.log`.
