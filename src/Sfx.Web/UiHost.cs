using System.Runtime.CompilerServices;
using Sfx.Core;

namespace Sfx.Web;

/// <param name="Messages">What sign-in has said so far, e.g. a device code to enter; shown while connecting.</param>
public sealed record ConnectingDto(string Context, IReadOnlyList<string> Messages, string? Error);

/// <param name="ReadOnly">After folder rules: a read-only folder makes every context in it read-only.</param>
/// <param name="Label">From the nearest folder that sets one.</param>
/// <param name="Kept">Whether its connection is kept, so switching to it is immediate.</param>
public sealed record ContextDto(
    string Name,
    string Endpoint,
    IReadOnlyList<string> Auth,
    bool ReadOnly,
    bool Power,
    bool Saved,
    string? Folder,
    string? Label,
    string? Color,
    bool Kept);

public sealed record FolderDto(string Path, string? Label, string? Color, bool ReadOnly);

/// <param name="Session">The current connection's <see cref="UiSession.Id"/>.</param>
/// <param name="ConfigPath">Where contexts are saved: ~/.sfx/config.toml, or $SFX_CONFIG.</param>
public sealed record ContextsDto(
    string Current,
    string Session,
    IReadOnlyList<ContextDto> Contexts,
    IReadOnlyList<FolderDto> Folders,
    ConnectingDto? Connecting,
    string ConfigPath);

/// <summary>
/// Connecting runs in the background so sign-in (e.g. a device code) can show in the browser; the current cluster stays
/// in use until the new one is ready, and stays if it fails. A connection the pool kept is switched to at once.
/// </summary>
public sealed class UiHost
{
    private readonly ContextStore _store;
    private readonly SessionPool _pool;
    private readonly ActionLog _log;
    private readonly string _version;
    private readonly bool _readOnly;
    private readonly Lock _lock = new();
    private UiSession _current;
    private Connecting? _connecting;

    // One per connection, so switching back to a kept one finds its caches and its id; it goes with the connection.
    private readonly ConditionalWeakTable<ClusterSession, UiSession> _sessions = [];

    // Every connection of this run by id, to tell a tab which context it's still showing.
    private readonly Dictionary<string, string> _shown = [];

    /// <param name="readOnly">--readonly: every context connected in this run is read-only, not just the first.</param>
    public UiHost(ClusterSession initial, ContextStore store, SessionPool pool, ActionLog log, string version, bool readOnly = false)
    {
        _store = store;
        _pool = pool;
        _log = log;
        _version = version;
        _readOnly = readOnly;
        _current = new UiSession(initial, log, version, Labelled(store, initial.Context));
        _sessions.Add(initial, _current);
        pool.Lost += OnLost;
    }

    private sealed class Connecting(string context)
    {
        public string Context => context;
        public List<string> Messages { get; } = [];
        public string? Error { get; set; }
        public bool Done { get; set; }
    }

    public UiSession Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    /// <summary>Saved contexts, plus the current one if it was given on the command line rather than saved.</summary>
    public ContextsDto Contexts()
    {
        lock (_lock)
        {
            var saved = _store.Contexts.Select(c => Dto(Resolve(c), saved: true)).ToList();
            if (saved.All(c => !c.Name.Equals(_current.Context.Name, StringComparison.OrdinalIgnoreCase)))
            {
                saved.Insert(0, Dto(new ResolvedContext(_current.Context, null, null), saved: false));
            }
            var connecting = _connecting is { Done: false } or { Error: not null } ? _connecting : null;
            return new ContextsDto(
                _current.Context.Name,
                _current.Id,
                saved,
                _store.Folders.Select(f => new FolderDto(f.Path, f.Label, f.Color, f.ReadOnly)).ToList(),
                connecting is null ? null : new ConnectingDto(connecting.Context, [.. connecting.Messages], connecting.Error),
                Home(_store.Path));
        }
    }

    /// <summary>Switches to a saved context, as the file says now: at once if its connection is kept, else once connected.</summary>
    public void Switch(string name)
    {
        lock (_lock)
        {
            _store.Reload();
            var saved = _store.Find(name) ?? throw SfxException.NotFound($"No context named '{name}'. Add it with 'sfx context add'.");
            var resolved = Resolve(saved);
            if (_connecting is { Done: false, Error: null } busy)
            {
                throw SfxException.Conflict($"Still connecting to {busy.Context}. Wait for it, then switch.");
            }
            var connecting = new Connecting(name);
            var session = _pool.GetAsync(resolved.Context, message => Notify(connecting, message), CancellationToken.None);
            _connecting = session.IsCompletedSuccessfully ? null : connecting;
            _ = SwitchAsync(session, resolved, connecting);
        }
    }

    /// <summary>
    /// What sign-in says: shown by the switch while it connects; afterwards (a kept connection renewing its token), by
    /// every tab, through the connection in use.
    /// </summary>
    private Task Notify(Connecting connecting, string message)
    {
        UiSession current;
        lock (_lock)
        {
            if (_connecting == connecting && connecting is { Done: false, Error: null })
            {
                connecting.Messages.Add(message);
                return Task.CompletedTask;
            }
            current = _current;
        }
        var name = connecting.Context;
        current.Notice(current.Context.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? message : $"{name}: {message}", error: false);
        return Task.CompletedTask;
    }

    private async Task SwitchAsync(Task<ClusterSession> connect, ResolvedContext resolved, Connecting connecting)
    {
        try
        {
            var cluster = await connect;
            lock (_lock)
            {
                var session = _sessions.GetValue(cluster, c => new UiSession(c, _log, _version, resolved));
                session.Reset(resolved);
                Use(session);
                connecting.Done = true;
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                connecting.Error = $"Couldn't connect to {connecting.Context}: {ClusterConnector.Describe(ex).TrimEnd('.')}. Still on {_current.Context.Name}.";
            }
        }
    }

    /// <summary>
    /// The kept connection in use failed its check: says so as a failed switch does, and to every tab through the
    /// connection; switching to it again reconnects.
    /// </summary>
    private void OnLost(ClusterSession cluster, Exception ex)
    {
        lock (_lock)
        {
            // While switching away from it, the switch says how it went.
            if (_current.Cluster == cluster && _connecting is not { Done: false, Error: null })
            {
                var name = cluster.Context.Name;
                var error = $"Lost {name}: {ClusterConnector.Describe(ex).TrimEnd('.')}. Switch to it again to reconnect.";
                _connecting = new Connecting(name) { Error = error };
                _current.Notice(error, error: true);
            }
        }
    }

    internal void Use(UiSession session)
    {
        _pool.Use(session.Cluster);
        lock (_lock)
        {
            _shown.TryAdd(_current.Id, _current.Context.Name);
            _current = session;
        }
    }

    /// <summary>
    /// Refuses a change from a tab showing an earlier connection than <paramref name="session"/> (it sends the one it
    /// shows as <see cref="WebServer.SessionHeader"/>), which would otherwise land on a cluster the tab isn't showing.
    /// </summary>
    public void Expect(UiSession session, HttpContext context)
    {
        var tab = context.Request.Headers[WebServer.SessionHeader].ToString();
        if (tab == session.Id)
        {
            return;
        }
        string? shown;
        lock (_lock)
        {
            shown = _shown.GetValueOrDefault(tab);
        }
        var current = session.Context.Name;
        var message = shown is null || shown.Equals(current, StringComparison.OrdinalIgnoreCase)
            ? $"sfx ui reconnected to {current} since this tab loaded it. Reload to continue."
            : $"This tab is on {shown} but sfx ui switched to {current}. Reload to continue.";
        throw SfxException.Conflict(message);
    }

    /// <summary>Forgets a failed attempt once the browser has shown it.</summary>
    public void Dismiss()
    {
        lock (_lock)
        {
            if (_connecting is { Error: not null })
            {
                _connecting = null;
            }
        }
    }

    /// <summary>The config path with the home directory as ~.</summary>
    private static string Home(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var full = Path.GetFullPath(path);
        return home.Length > 0 && full.StartsWith(home, StringComparison.Ordinal) ? "~" + full[home.Length..] : full;
    }

    /// <summary>A saved context as it connects in this run: folder rules apply, and so does --readonly.</summary>
    internal ResolvedContext Resolve(ClusterContext saved)
    {
        var resolved = _store.Resolve(saved);
        return _readOnly ? resolved with { Context = resolved.Context with { ReadOnly = true, Power = false } } : resolved;
    }

    private ContextDto Dto(ResolvedContext r, bool saved)
    {
        var c = r.Context;
        return new(c.Name, c.Endpoint, c.Auth.Count > 0 ? c.Auth : ["none"], c.ReadOnly, c.Power, saved, c.Folder, r.Label, r.Color, _pool.IsKept(c));
    }

    /// <summary>Folder label and color for a saved context; one given on the command line has none.</summary>
    private static ResolvedContext Labelled(ContextStore store, ClusterContext context) =>
        store.Find(context.Name) is { } saved ? store.Resolve(saved) with { Context = context } : new ResolvedContext(context, null, null);
}
