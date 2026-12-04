using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Cellar.Text;
using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Tui;

/// <summary>Switching contexts: each connection gets its own session, pages and actions.</summary>
internal sealed partial class Shell
{
    // One per connection, so an action started on a kept one can still run once switched away and back.
    private readonly ConditionalWeakTable<ClusterSession, ActionSession> _sessions = [];

    private void SwitchContext(string? name)
    {
        if (name is null)
        {
            ShowContexts();
        }
        else if (_store.Find(name) is { } context)
        {
            Connect(context);
        }
        else
        {
            Warn($"no context named '{name}'");
        }
    }

    private void TogglePower()
    {
        if (_session.Context.ReadOnly)
        {
            Warn($"{_session.Context.Name} is read-only");
            return;
        }

        _power = !_power;
        Info(_power ? "power actions unlocked; :power locks them again" : "power actions locked");
        UpdateStatus();
    }

    /// <summary>
    /// Whether <paramref name="session"/>, the one an action was started on, is still the one in use; if not, says
    /// nothing was done. Checked again once each dialog is answered, as the context may have been switched meanwhile.
    /// </summary>
    internal bool StillOn(ActionSession session)
    {
        if (session == _session)
        {
            return true;
        }

        Warn($"You switched to {_session.Context.Name}; this was for {session.Context.Name}. Nothing was done.");
        return false;
    }

    /// <summary>A saved context with its folders' rules applied, and <c>--readonly</c> over them all.</summary>
    internal ResolvedContext Resolve(ClusterContext saved)
    {
        var resolved = _store.Resolve(saved);
        return _readOnly ? resolved with { Context = resolved.Context with { ReadOnly = true, Power = false } } : resolved;
    }

    /// <summary>Switches to a saved context, read-only if its folder or <c>--readonly</c> says so: at once if the pool kept its connection.</summary>
    private void Connect(ClusterContext saved)
    {
        var context = Resolve(saved).Context;
        _connecting?.Cancel();
        var connecting = _connecting = new CancellationTokenSource();
        var connect = _pool.GetAsync(context, NotifyAsync, connecting.Token);
        if (connect.IsCompletedSuccessfully)
        {
            _connecting = null;
            Use(connect.Result, context.Power);
            return;
        }
        var message = _dialogs.Say($"connecting to {context.Name}…");

        _ = Task.Run(async () =>
        {
            try
            {
                var session = await connect;
                Post(() =>
                {
                    if (_connecting == connecting)
                    {
                        _connecting = null;
                        Use(session, context.Power);
                    }
                });
            }
            catch (Exception) when (connecting.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Post(() =>
                {
                    if (_connecting == connecting)
                    {
                        _connecting = null;
                        Error($"{context.Name}: {ClusterConnector.Describe(ex)}");
                    }
                });
            }
            finally
            {
                // Also when overtaken: a switch to a kept connection says nothing in its place.
                Post(() => _dialogs.Clear(message));
            }
        });
    }

    /// <summary>The kept connection in use failed its check: says so as a failed connect does; switching to it again reconnects.</summary>
    private void OnLost(ClusterSession cluster, Exception ex)
    {
        // While switching away from it, the switch says how it went.
        if (_session.Cluster == cluster && _connecting is null)
        {
            Error($"Lost {cluster.Context.Name}: {ClusterConnector.Describe(ex).TrimEnd('.')}. Switch to it again to reconnect.");
        }
    }

    /// <summary>Switches to a connected session, with power as its context is saved; internal so tests can switch without a cluster.</summary>
    internal void Use(ClusterSession session, bool power)
    {
        Attach(session, power);
        _summary.Content = StyledText.Empty();
        _summaryAt = default;
        _store.Active = session.Context.Name;
        ShowRoot(_views.Nodes());
        try
        {
            _store.Save();
        }
        catch (Exception ex)
        {
            Error($"Connected, but couldn't remember {session.Context.Name} as the current context: {ex.Message}");
        }
    }

    /// <summary>Its actions work on the session's pages and actions, which know nothing of what came before.</summary>
    [MemberNotNull(nameof(_session), nameof(_flow), nameof(_views))]
    private void Attach(ClusterSession session, bool power)
    {
        _session = _sessions.GetValue(session, s => new ActionSession(s, _log));
        _power = power;
        _flow = new ActionFlow(this, _session);
        _views = new Views(_session, _flow);
        // Read now, so the actions that depend on them are offered by the time they're asked for.
        _ = _session.GetSystemServicesAsync(CancellationToken.None);
        _ = _session.ClusterUpgrades.IsAzureManagedAsync(CancellationToken.None);
    }

    /// <summary>An action changed the cluster: what's shown of it is read again, if it's still the one shown.</summary>
    internal void Changed(ActionSession session)
    {
        if (session == _session)
        {
            _views.StoreChanged();
            _views.ActionChanged();
            Refresh();
        }
    }
}
