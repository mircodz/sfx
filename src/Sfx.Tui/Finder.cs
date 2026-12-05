using Cellar.Widgets;
using Sfx.Core;

namespace Sfx.Tui;

/// <summary>
/// <c>ctrl+f</c>: a search over every node, application and service, by name, type or address, as it's typed;
/// a partition id finds the partition. The chosen one opens where it sits: applications › services › partitions.
/// </summary>
internal sealed class Finder(App app, Dialogs dialogs)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);

    private (Views Views, DateTime At, Task<IReadOnlyList<SearchHit>> Index)? _index;

    public void Open(Views views, string? text)
    {
        var index = Index(views);
        SearchPicker? picker = null;
        picker = new SearchPicker(query => views.SearchChoices(index.IsCompletedSuccessfully ? index.Result : null, query), text ?? "")
        {
            Loading = () => !index.IsCompleted,
        };
        if (!index.IsCompleted)
        {
            _ = index.ContinueWith(_ => dialogs.Post(() => picker.Refresh()), TaskScheduler.Default);
        }

        var overlay = new Overlay(picker)
        {
            Placement = OverlayPlacement.Top,
            WidthPercent = 70,
            Height = Math.Max(8, Math.Min(24, app.Size.Height - 4)),
            Margin = 3,
            Modal = true,
            ScrimOpacity = 0.4,
        };
        picker.OnClose = () => app.RemoveOverlay(overlay);
        app.PushOverlay(overlay);
    }

    /// <summary>Every node, application and service, kept for a little while so searching again is instant.</summary>
    private Task<IReadOnlyList<SearchHit>> Index(Views views)
    {
        if (_index is { } cached && cached.Views == views && DateTime.UtcNow - cached.At < KeepFor && !cached.Index.IsFaulted)
        {
            return cached.Index;
        }

        var index = views.Overview.GetSearchIndexAsync(CancellationToken.None);
        _index = (views, DateTime.UtcNow, index);
        _ = index.ContinueWith(
            t => dialogs.Post(() => dialogs.Error($"find: {t.Exception!.GetBaseException().Message}")),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        return index;
    }
}
