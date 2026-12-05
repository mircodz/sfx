using Cellar.Terminal;
using Cellar.Widgets;
using Sfx.Core.Actions;

namespace Sfx.Tui;

/// <summary>One entry of a pick list.</summary>
public sealed record Choice(string Title, string? Subtitle, Action Pick);

/// <summary>What pages need from the screen: catalogue actions on the session they were built for, and loading and opening pages.</summary>
public interface IActionHost
{
    /// <summary>Whether the catalogue offers it on that target here; power actions wait for <c>:power</c>.</summary>
    bool Offers(ActionDef action, Args target);

    /// <summary>Asks for the action's inputs, confirms, then runs it and follows it in the activity strip.</summary>
    void Act(ActionDef action, Args target);

    /// <summary>application.upgrade's form starting at the newest provisioned version other than today's.</summary>
    void UpgradeToNewest(ActionDef action, Args application);

    /// <summary>
    /// The action on several targets after one confirmation, one after another until one fails; only actions whose
    /// inputs are all options can run this way.
    /// </summary>
    /// <param name="note">Shown in the confirmation, e.g. which rows are left out.</param>
    /// <param name="started">Called once they're confirmed.</param>
    void ActOnAll(ActionDef action, IReadOnlyList<Args> targets, string? note, Action started);

    /// <summary>Uploads a folder, .sfpkg or .zip from this machine into an image store folder.</summary>
    void Upload(string local, string folder);

    /// <summary>Loads something off the UI thread (saying <paramref name="title"/> meanwhile), then hands it to
    /// <paramref name="then"/> on the UI thread; a failure is shown as an error instead.</summary>
    void Load<T>(string title, Func<CancellationToken, Task<T>> load, Action<T> then);

    /// <summary>Loads the choices off the UI thread, then shows them as a searchable list.</summary>
    void Pick(string title, Func<CancellationToken, Task<IReadOnlyList<Choice>>> load);

    /// <summary>
    /// Shows the pages <paramref name="load"/> returns, the first one at the bottom: with <paramref name="replace"/>,
    /// instead of the pages shown now (the first is a root page, e.g. the applications); otherwise on top of them.
    /// </summary>
    void Open(string title, Func<CancellationToken, Task<IReadOnlyList<IResourceView>>> load, bool replace = false);

    void Warn(string message);

    /// <summary>Opens the <c>:</c> prompt with <paramref name="text"/> typed, e.g. a command that takes a path.</summary>
    void Command(string text);
}

/// <summary>An action on one kind of entity, bound to a table's selected row or to the entity a describe page shows.</summary>
public sealed record EntityAction<T>(string Id, string Title, Func<T, bool> Applies, Action<T> Run)
{
    /// <summary>The same on every kind of entity: <c>ctrl+r</c> restarts whatever is selected.</summary>
    public IReadOnlyList<KeySequence> Keys { get; init; } = [];

    public IReadOnlyList<string> Commands { get; init; } = [];

    /// <summary>Runs it on the marked rows, given a note on those left out and what to do once confirmed; null when it works on one row at a time.</summary>
    public Action<IReadOnlyList<T>, string?, Action>? RunAll { get; init; }

    public AppAction Bind(T subject, string group) =>
        new(Id, Title, () => Run(subject)) { Group = group, Keys = Keys, Commands = Commands, When = () => Applies(subject) };
}
