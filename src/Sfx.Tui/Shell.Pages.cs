using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;

namespace Sfx.Tui;

/// <summary>The pages shown, how they're loaded and refreshed, and the status line about them.</summary>
internal sealed partial class Shell
{
    private void SetFilter(string text)
    {
        if (Current is { } page)
        {
            page.Filter = text;
        }
    }

    private void ShowContexts()
    {
        if (!OnContexts)
        {
            _main.Show(ContextsPage);
            // Once the rows are loaded (the first time, they aren't yet): start on the context in use.
            _contexts.Select(_session.Context.Name);
            Refresh();
        }
    }

    private void ShowCluster()
    {
        if (OnContexts)
        {
            _main.Show(ClusterPage);
            _loadedAt = null;
            Refresh();
        }
    }

    private void ShowRoot(IResourceView view)
    {
        _main.Show(ClusterPage);
        _pages.Clear();
        Register(view);
        _navigator.Reset(new Page($"{_session.Context.Name} · {view.Crumb}", view.Widget));
    }

    private void Push(IResourceView view)
    {
        Register(view);
        _navigator.Push(new Page(view.Crumb, view.Widget));
    }

    private void Register(IResourceView view)
    {
        view.Navigate = Push;
        view.Reload = Refresh;
        view.Warn = Warn;
        _pages[view.Widget] = view;
    }

    /// <summary>
    /// Shows <paramref name="pages"/>, the first one at the bottom: with <paramref name="replace"/>, instead of the pages
    /// shown now; otherwise on top of them.
    /// </summary>
    internal void Show(IReadOnlyList<IResourceView> pages, bool replace)
    {
        if (pages.Count == 0)
        {
            return;
        }
        if (replace)
        {
            ShowRoot(pages[0]);
        }
        foreach (var page in pages.Skip(replace ? 1 : 0))
        {
            Push(page);
        }
    }

    private void OnNavigated()
    {
        var onStack = _navigator.Stack.Select(page => page.Content).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var widget in _pages.Keys.Where(widget => !onStack.Contains(widget)).ToList())
        {
            _pages.Remove(widget);
        }

        _loadedAt = null;
        Refresh();
    }

    private void Refresh()
    {
        _loading?.Cancel();
        if (Current is not { } view)
        {
            return;
        }

        var loading = _loading = new CancellationTokenSource();
        UpdateStatus();
        RefreshSummary();

        _ = Task.Run(async () =>
        {
            try
            {
                var show = await view.LoadAsync(loading.Token);
                Post(() =>
                {
                    if (_loading != loading)
                    {
                        return;
                    }
                    _loading = null;
                    show();
                    _loadedAt = DateTime.Now;
                    // A failed load's error goes once a load works again; other errors stay until dismissed.
                    if (_loadError is not null && ReferenceEquals(Status.Message?.Text, _loadError))
                    {
                        Status.Dismiss();
                    }
                    _loadError = null;
                    UpdateStatus();
                });
            }
            catch (Exception) when (loading.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Post(() =>
                {
                    if (_loading == loading)
                    {
                        _loading = null;
                        _loadError = Error(ex.GetBaseException().Message);
                        UpdateStatus();
                    }
                });
            }
        });
    }

    /// <summary>The summary line: asked again with the page, but not more often than every few seconds.</summary>
    private void RefreshSummary()
    {
        if (_summaryLoading || DateTime.UtcNow - _summaryAt < SummaryEvery)
        {
            return;
        }

        _summaryLoading = true;
        _summaryAt = DateTime.UtcNow;
        var session = _session;
        var views = _views;
        _ = Task.Run(async () =>
        {
            StyledText text;
            try
            {
                text = Views.SummaryLine(await views.Overview.GetSummaryAsync(CancellationToken.None));
            }
            catch (Exception ex)
            {
                text = Styles.Muted($" summary unavailable: {ex.GetBaseException().Message}");
            }
            Post(() =>
            {
                _summaryLoading = false;
                if (session == _session)
                {
                    _summary.Content = text;
                }
            });
        });
    }

    private void SetRefreshInterval(TimeSpan interval)
    {
        _autoRefresh?.Cancel();
        _autoRefresh = null;
        _refreshInterval = interval;
        if (interval > TimeSpan.Zero)
        {
            _autoRefresh = new CancellationTokenSource();
            _ = AutoRefreshAsync(interval, _autoRefresh.Token);
        }
    }

    private async Task AutoRefreshAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                Post(() =>
                {
                    if (_loading is null && !cancellationToken.IsCancellationRequested)
                    {
                        Refresh();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>The context, its folder's label and the mode; then loading, or when it was updated.</summary>
    private void UpdateStatus()
    {
        var name = StyledText.Of($" {_session.Context.Name} ").Bold().Fg(Theme.Current.Accent);
        var context = StyledText.Of($" {_session.Context.Name} ").Bold().Fg(Theme.Current.Accent);
        if (_store.Resolve(_session.Context) is { Label: { } label } folder)
        {
            context.Append(label + " ").Bold().Fg(Styles.FolderColor(folder.Color));
        }
        if (_session.Context.ReadOnly)
        {
            context.Append("read-only").Fg(Theme.Current.Info);
        }
        else if (_power)
        {
            context.Append("POWER").Bold().Fg(Theme.Current.Error);
        }
        _contextItem.Text = context;
        _contextItem.ShortText = name;

        _loadingItem.Active = _loading is not null;
        _updatedItem.Visible = _loading is null && _loadedAt is not null;
        if (_loadedAt is { } at)
        {
            var every = _refreshInterval > TimeSpan.Zero ? $" · every {RefreshInterval.Format(_refreshInterval)}" : " · auto-refresh off";
            _updatedItem.Text = Styles.Muted($"updated {at:HH:mm:ss}{every}");
            _updatedItem.ShortText = Styles.Muted($"{at:HH:mm:ss}");
        }
    }
}
