using Cellar.Layout;
using Cellar.Terminal;
using Cellar.Text;
using Cellar.Widgets;
using Sfx.Core;
using Sfx.Core.Actions;
using Prompt = Cellar.Widgets.CommandLine;

namespace Sfx.Tui;

/// <summary>
/// The screen: the cluster's pages (a stack under a clickable breadcrumb) or the contexts page, and a footer that is
/// the status line or the <c>:</c> and <c>/</c> prompt, with the activity strip on its right. Keys, <c>:</c>
/// commands, the palette, help and the footer's shortcuts all come from one <see cref="Keymap"/>.
/// </summary>
internal sealed partial class Shell
{
    private const string Navigation = "Navigation";
    private const string Movement = "Movement";
    private const string PagesGroup = "Pages";
    private const string Rows = "Rows";
    private const string ClusterPage = "cluster";
    private const string ContextsPage = "contexts";

    private static readonly TimeSpan SummaryEvery = TimeSpan.FromSeconds(3);

    private readonly App _app;
    private readonly SessionPool _pool;
    private readonly ContextStore _store;
    private readonly Navigator _navigator = new() { BackKey = Key.Backspace };
    private readonly Switcher _main = new();
    private readonly ResourceView<ResolvedContext> _contexts;
    private readonly Dictionary<Widget, IResourceView> _pages = new(ReferenceEqualityComparer.Instance);
    private readonly Keymap _keymap = new();
    private readonly Prompt _line = new();
    private readonly CommandMode _commands;
    private readonly CommandMode _filter;
    private readonly StatusItem _contextItem;
    private readonly SpinnerStatusItem _loadingItem;
    private readonly StatusItem _updatedItem;
    private readonly ActionLog _log;
    private readonly Dialogs _dialogs;
    private readonly SessionActivity _activity;
    private readonly Finder _finder;
    private readonly Label _summary = new(StyledText.Empty());
    private readonly bool _readOnly;

    private ActionSession _session;
    private ActionFlow _flow;
    private Views _views;
    private bool _power;
    private CancellationTokenSource? _loading;
    private CancellationTokenSource? _connecting;
    private DateTime? _loadedAt;
    private TimeSpan _refreshInterval;
    private CancellationTokenSource? _autoRefresh;
    private StyledText? _loadError;
    private DateTime _summaryAt;
    private bool _summaryLoading;

    /// <param name="readOnly"><c>--readonly</c>: every context connected to in this run is read-only.</param>
    public Shell(App app, ClusterSession session, SessionPool pool, ContextStore store, TimeSpan refreshInterval, bool readOnly = false)
    {
        _app = app;
        _readOnly = readOnly;
        _pool = pool;
        _store = store;
        _log = new ActionLog(SfxHost.ActionLogPath(store));
        _dialogs = new Dialogs(app, _line);
        _finder = new Finder(app, _dialogs);
        Attach(session, session.Context.Power);
        pool.Lost += (cluster, ex) => Post(() => OnLost(cluster, ex));
        pool.Closed += cluster => Post(() => _workspaces.Remove(cluster));
        _activity = new SessionActivity(_log);
        _contexts = Views.Contexts(store, () => _session.Context.Name, Connect, Resolve, pool.IsKept);
        _contexts.Reload = Refresh;

        _keymap.Global.Add(GlobalActions());
        _keymap.AddScope("page", () => Current?.Actions ?? [], KeymapScope.PagePrecedence);

        var history = new CommandHistory(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.Path))!, "history"));
        _commands = new CommandMode(":")
        {
            Placeholder = "command, e.g. nodes, ctx prod, events 6h (tab completes)",
            History = history.For(':'),
            Completion = new KeymapCompletionSource(_keymap) { Arguments = Arguments },
            OnSubmit = RunCommand,
        };
        _filter = new CommandMode("/") { History = history.For('/'), OnChange = SetFilter, OnSubmit = SetFilter, OnCancel = () => SetFilter("") };

        var status = _line.Status;
        status.Keymap = _keymap;
        status.MessageDuration = TimeSpan.FromSeconds(8);
        status.ErrorHint = Styles.Muted("esc dismisses");
        _contextItem = status.Add(StyledText.Empty(), StatusAlignment.Left, priority: 100);
        _loadingItem = (SpinnerStatusItem)status.Add(new SpinnerStatusItem("loading…", StatusAlignment.Left, priority: 50));
        _updatedItem = status.Add(StyledText.Empty(), StatusAlignment.Left, priority: 40);

        _main.Add(ClusterPage, _navigator);
        _main.Add(ContextsPage, _contexts.Widget);
        _main.Show(ClusterPage);
        // The switcher only passes focus to its page once it has focus itself; a table ignores keys without it.
        _main.HasFocus = true;

        app.Root = new Stack(Direction.Vertical)
            .Add(_summary, Constraint.Length(1))
            .Add(_main, Constraint.Fill())
            .Add(new Footer(_line, new ActivityStrip(_activity.Tasks), _activity.Tasks), Constraint.Length(1));

        app.OnEvent = _line.Intercept;
        // An open overlay (help, palette, a dialog) keeps its keys to itself.
        app.OnUnhandledEvent = e => _app.TopOverlay is null && _keymap.Handle(e);
        app.OnMessage = message =>
        {
            if (message is Action action)
            {
                action();
                app.Invalidate();
            }
        };
        // Nothing a key or a message runs into ends the terminal: it's said, and the screen goes on.
        app.OnError = ex =>
        {
            Error(ex.GetBaseException().Message);
            return true;
        };
        _navigator.OnNavigate = _ => OnNavigated();

        ShowRoot(_views.Nodes());
        SetRefreshInterval(refreshInterval);
    }

    private bool OnContexts => _main.CurrentName == ContextsPage;

    /// <summary>The contexts page's table, for tests.</summary>
    internal Table<ResolvedContext> ContextsTable => _contexts.Table;

    private IResourceView? Current =>
        OnContexts ? _contexts
        : _navigator.Current is { } page && _pages.TryGetValue(page.Content, out var view) ? view
        : null;

    private StatusLine Status => _line.Status;

    /// <summary>Every key and command, the page's included.</summary>
    internal Keymap Keymap => _keymap;

    /// <summary>The current context's pages and actions, for tests.</summary>
    internal Views Views => _views;

    /// <summary>The pages shown, bottom first.</summary>
    internal IReadOnlyList<IResourceView> Pages => [.. _navigator.Stack.Select(page => _pages[page.Content])];

    internal Dialogs Dialogs => _dialogs;

    internal SessionActivity Activity => _activity;

    /// <summary>Whether power actions are unlocked, with <c>:power</c>.</summary>
    internal bool Power => _power;

    /// <summary>The footer's message, for tests.</summary>
    internal string? Message => Status.Message?.Text.PlainText;

    public Task NotifyAsync(string message)
    {
        Post(() => Warn(message));
        return Task.CompletedTask;
    }

    public void Command(string text) => _line.Open(_commands, text);

    private void Post(Action action) => _app.Post(action);

    private void Info(string text) => _dialogs.Info(text);

    public void Warn(string text) => _dialogs.Warn(text);

    private StyledText Error(string text) => _dialogs.Error(text);
}
