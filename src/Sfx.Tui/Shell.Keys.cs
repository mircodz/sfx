using Cellar.Terminal;
using Cellar.Widgets;
using Sfx.Core;

namespace Sfx.Tui;

/// <summary>What the keys and <c>:</c> commands that work on any page do.</summary>
internal sealed partial class Shell
{
    /// <summary>Every key and command that works on any page. Pages add their own, which win on the same key.</summary>
    private IReadOnlyList<AppAction> GlobalActions() =>
    [
        new("command", "Command", () => _line.Open(_commands)) { Keys = [":"], Footer = "cmd" },
        new("filter", "Filter rows, or search the text being read", OpenFilter) { Keys = ["/"], Footer = "filter" },
        new("palette", "Command palette", OpenPalette) { Keys = ["ctrl+p"], Commands = ["palette"], Footer = "palette" },
        new("help", "Keys", () => _keymap.ShowHelp(_app)) { Keys = ["?"], Commands = ["help"], Footer = "help" },
        new("refresh", "Refresh now; :refresh 2s, 1m or off sets how often it refreshes on its own", ChangeRefresh)
        {
            Keys = ["r"],
            Commands = ["refresh"],
            ArgumentHint = "[interval|off]",
        },
        new("copy", "Copy the selected name, or the text being read", Copy) { Keys = ["y"], Commands = ["copy"] },
        new("find", "Find a node, application or service by name, type or address; a partition by its id", text => _finder.Open(_views, text))
        {
            Keys = ["ctrl+f"],
            Commands = ["find", "f"],
            ArgumentHint = "[text|partition id]",
            Footer = "find",
        },
        new("last-error", "Show the last error in full", _dialogs.ShowLastError) { Keys = ["!"], Commands = ["error", "errors"] },
        new("quit", "Quit", _app.Quit) { Keys = ["q", "ctrl+c"], Commands = ["quit", "q"], Footer = "quit" },

        new("back", "Back", Back) { Group = Navigation, Keys = ["backspace", "h"], Commands = ["back"], Footer = "back" },
        new("escape", "Dismiss the error or warning, clear the marks or the filter, or go back", Escape) { Group = Navigation, Keys = ["esc"] },

        new("go.nodes", "Nodes", () => ShowRoot(_views.Nodes())) { Group = PagesGroup, Commands = ["nodes", "node", "no"] },
        new("go.applications", "Applications", () => ShowRoot(_views.Applications())) { Group = PagesGroup, Commands = ["apps", "app", "applications"] },
        new("go.cluster", "Cluster", () => ShowRoot(_views.DescribeCluster(_session.Context.Name))) { Group = PagesGroup, Commands = ["cluster"] },
        new("go.health", "Everything unhealthy, and why", () => ShowRoot(_views.Unhealthy())) { Group = PagesGroup, Commands = ["health", "unhealthy"] },
        new(
            "go.cluster-health",
            "Cluster health: evaluations and events",
            () => ShowRoot(_views.DescribeCluster(_session.Context.Name, Views.ClusterHealthTab)))
        {
            Group = PagesGroup,
            Commands = ["cluster-health"],
        },
        new("go.types", "Application types: provisioned versions and their service types", () => ShowRoot(_views.ApplicationTypes()))
        {
            Group = PagesGroup,
            Commands = ["types", "apptypes"],
        },
        new("go.store", "Image store: packages, folders and files", () => ShowRoot(_views.ImageStoreRoot()))
        {
            Group = PagesGroup,
            Commands = ["store", "imagestore"],
        },
        new("provision", "Upload a local application package (folder, .sfpkg or .zip) and provision it", Provision)
        {
            Commands = ["provision"],
            ArgumentHint = "<path>",
            When = () => !_session.ReadOnly,
        },
        new("go.upgrades", "Upgrades of the cluster and applications", () => ShowRoot(_views.Upgrades()))
        {
            Group = PagesGroup,
            Commands = ["upgrades", "updates", "up"],
        },
        new("go.activity", "Activity: what sfx changed, this session and before", () => ShowRoot(Views.Activity(_activity)))
        {
            Group = PagesGroup,
            Commands = ["activity", "act"],
        },
        new("go.events", "Events of the last hour; :events 6h for longer", ShowEvents)
        {
            Group = PagesGroup,
            Commands = ["events", "ev"],
            ArgumentHint = "[window]",
        },
        new("go.repairs", "Repair tasks: reboots, patching and other infrastructure work", () => ShowRoot(_views.Repairs()))
        {
            Group = PagesGroup,
            Commands = ["repairs", "repair", "rt"],
        },
        new("go.contexts", "Contexts; :ctx <name> switches", SwitchContext)
        {
            Group = PagesGroup,
            Keys = ["c"],
            Commands = ["ctx", "context", "contexts"],
            ArgumentHint = "[name]",
        },
        new("power", "Unlock or lock power actions (recover, delete, remove node state…)", TogglePower) { Commands = ["power"] },

        new("group", "Group rows by a column, e.g. :group type; :group alone ungroups", Group)
        {
            Group = Rows,
            Commands = ["group"],
            ArgumentHint = "[column]",
            When = () => Current?.Columns.Count > 0,
        },
        new("mark", "Mark the row, so row actions run on every marked row", () => Forward(Key.Char, ' '))
        {
            Group = Rows,
            Keys = ["space"],
            ShowInPalette = false,
            When = () => Current is { Actions.Count: > 0, Columns.Count: > 0 },
        },
        new("mark-all", "Mark every row shown, or unmark them all", () => Forward(Key.Char, '*'))
        {
            Group = Rows,
            Keys = ["*"],
            ShowInPalette = false,
            When = () => Current is { Actions.Count: > 0, Columns.Count: > 0 },
        },

        new("open", "Open row (or click it twice); on a group, fold or unfold it", () => Forward(Key.Enter))
        {
            Group = Movement,
            Keys = ["enter", "l"],
            ShowInPalette = false,
        },
        new("down", "Down", () => Forward(Key.Down)) { Group = Movement, Keys = ["j"], ShowInPalette = false },
        new("up", "Up", () => Forward(Key.Up)) { Group = Movement, Keys = ["k"], ShowInPalette = false },
        new("first", "First row", () => Forward(Key.Home)) { Group = Movement, Keys = ["g"], ShowInPalette = false },
        new("last", "Last row", () => Forward(Key.End)) { Group = Movement, Keys = ["G"], ShowInPalette = false },
    ];

    internal IEnumerable<string> Arguments(AppAction action, string typed) => action.Id switch
    {
        "go.contexts" => _store.Contexts.Select(context => context.Name),
        "go.events" => ["30m", "1h", "6h", "24h", "48h"],
        "refresh" => ["2s", "5s", "10s", "30s", "1m", "off"],
        "group" => Current is { } page ? page.Columns : [],
        "provision" or ImageStore.UploadActionId => PathCompletion.Complete(typed),
        _ => [],
    };

    private void RunCommand(string text)
    {
        text = text.Trim();
        if (text.Length > 0 && !_keymap.RunCommand(text))
        {
            Warn($"unknown command '{text.TrimStart(':')}' (ctrl+p lists everything)");
        }
    }

    private void OpenFilter()
    {
        _filter.Placeholder = Current is DescribeView ? "text to find in this tab" : "text in any column";
        _line.Open(_filter, Current?.Filter ?? "");
    }

    private bool Forward(Key key, char rune = '\0') =>
        Current?.Widget.OnEvent(new KeyEvent(key, new System.Text.Rune(rune), KeyModifiers.None)) ?? false;

    private void Back()
    {
        if (OnContexts)
        {
            ShowCluster();
        }
        else
        {
            _navigator.Pop();
        }
    }

    private void Escape()
    {
        if (Status.Message is { Level: StatusLevel.Error or StatusLevel.Warning })
        {
            Status.Dismiss();
        }
        else if (Current is { MarkCount: > 0 } marked)
        {
            marked.ClearMarks();
        }
        else if (Current is { Filter.Length: > 0 } filtered)
        {
            filtered.Filter = "";
        }
        else
        {
            Back();
        }
    }

    private void Group(string? column)
    {
        if (Current is not { Columns.Count: > 0 } page)
        {
            return;
        }
        if (!page.GroupBy(column))
        {
            Warn($"no column '{column}'; columns: {string.Join(", ", page.Columns)}");
        }
    }

    private void OpenPalette() =>
        _keymap.ShowPalette(
            _app,
            _store.Contexts.Select(context => new Command($"Switch to context {context.Name}", () => Connect(context), context.Endpoint)));

    /// <summary><c>:provision path</c>: uploads and provisions a package from this machine; without a path, asks for one.</summary>
    private void Provision(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Command("provision ");
            return;
        }
        _flow.Provision(path);
    }

    private void Copy()
    {
        if (Current?.CopyText is not { Length: > 0 } text)
        {
            return;
        }

        // OSC 52: the terminal puts it on the clipboard, which also works over SSH.
        _app.CopyToClipboard(text);
        Info(text.Contains('\n') ? $"copied {text.Count(c => c == '\n') + 1} lines" : $"copied {text}");
    }

    private void ShowEvents(string? window)
    {
        if (window is null)
        {
            ShowRoot(_views.Events(Views.DefaultEventWindow));
        }
        else if (RefreshInterval.TryParse(window, out var span) && span > TimeSpan.Zero)
        {
            ShowRoot(_views.Events(span));
        }
        else
        {
            Warn($"events takes how far back to look, like 30m, 6h or 48h, not '{window}'");
        }
    }

    /// <summary><c>:refresh</c> refreshes now; <c>:refresh 2s</c> (or <c>off</c>) changes the auto-refresh interval.</summary>
    private void ChangeRefresh(string? argument)
    {
        if (argument is null)
        {
            Refresh();
            return;
        }

        if (!RefreshInterval.TryParse(argument, out var interval))
        {
            Warn($"refresh takes an interval like 5s, 1m or off (at least {RefreshInterval.Format(RefreshInterval.Minimum)}), not '{argument}'");
            return;
        }

        SetRefreshInterval(interval);
        Info(interval > TimeSpan.Zero ? $"refreshing every {RefreshInterval.Format(interval)}" : "auto-refresh off; r refreshes");
        UpdateStatus();
    }
}
