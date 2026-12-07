using System.Globalization;
using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;
using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Tui;

/// <summary>
/// Catalogue actions on one session: asks for their inputs, confirms, runs them through the <see cref="ActionRunner"/>
/// and follows them in the activity strip. Whatever is started on a session runs on it, or not at all once the
/// context has been switched.
/// </summary>
internal sealed class ActionFlow(Shell shell, ActionSession session) : IActionHost
{
    private const int Listed = 8;
    private const string OneRowAtATime = "that action works on one row at a time; esc clears the marks";
    private static readonly TimeSpan FollowEvery = TimeSpan.FromSeconds(1);
    private static readonly Dictionary<string, string> Empty = [];

    private Dialogs Dialogs => shell.Dialogs;

    private string Context => session.Context.Name;

    public bool Offers(ActionDef action, Args target) => (!action.Power || shell.Power) && Catalogue.Offered(session, action.Kind, target).Contains(action);

    public void Act(ActionDef action, Args target)
    {
        if (!Ready())
        {
            return;
        }
        if (action.Form)
        {
            LoadForm(action, target, newest: false);
        }
        else
        {
            Ask(action, target, Questions(action, target), [], inputs => Confirm(action, target, inputs, [], back: null));
        }
    }

    public void UpgradeToNewest(ActionDef action, Args application)
    {
        if (Ready())
        {
            LoadForm(action, application, newest: true);
        }
    }

    public void ActOnAll(ActionDef action, IReadOnlyList<Args> targets, string? note, Action started)
    {
        if (!Ready())
        {
            return;
        }
        if (action.Form || Questions(action, targets[0]).Count > 0)
        {
            Dialogs.Warn(OneRowAtATime);
            return;
        }
        // Typing the context's name (to roll back the cluster's upgrade) isn't swapped for a count of rows.
        if (targets.Any(t => action.ConfirmText?.Invoke(t) == Context))
        {
            Dialogs.Warn($"that action on the cluster works on its own row, confirmed by typing {Context}; esc clears the marks");
            return;
        }

        var title = $"{action.Title} {Noun(action.Kind)}: {targets.Count} marked {(targets.Count == 1 ? "row" : "rows")}";
        var flags = Flags(action, targets[0]);
        var listed = targets.Take(Listed).Select(target => StyledText.Of("  " + action.Describe(target, new Args(Empty))).Fg(Theme.Current.Foreground));
        var dialog = new ConfirmDialog($"{Context}: {title}")
        {
            Details = [.. listed, .. Footnotes(targets.Count, note)],
            Warning = (action.Warning is { } warning ? warning + " " : "") + "They run one after another, and stop at the first that fails.",
            Risk = targets.Any(t => RiskOf(action, t) == ConfirmRisk.Destructive) ? ConfirmRisk.Destructive : ConfirmRisk.Normal,
            ConfirmText = targets.Count.ToString(CultureInfo.InvariantCulture),
            Toggles = flags.Select(Toggle).ToList(),
        };
        Dialogs.Confirm(dialog, result =>
        {
            if (result.Confirmed && shell.StillOn(session))
            {
                started();
                RunAll(action, targets, Chosen(flags, result, []), title);
            }
        });
    }

    public void Upload(string local, string folder)
    {
        if (!Ready())
        {
            return;
        }
        var full = PathCompletion.Expand(local);
        if (Directory.Exists(full))
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
            var to = Join(folder, ImageStore.SafeName(name));
            ConfirmUpload($"Upload {name} to {to}", full, full, to, null, null);
        }
        else if (File.Exists(full) && PathCompletion.IsPackage(full))
        {
            OpenPackage(local, package =>
            {
                var to = Join(folder, package.StorePath);
                ConfirmUpload($"Upload {package.TypeName} {package.TypeVersion} to {to}", full, package.Folder, to, null, package);
            });
        }
        else
        {
            Dialogs.Warn($"{local} isn't a folder, an .sfpkg or a .zip");
        }
    }

    /// <summary><c>:provision path</c>: uploads a package from this machine, provisions it, and follows it until its type is available.</summary>
    public void Provision(string path)
    {
        if (Ready())
        {
            OpenPackage(path, package => ConfirmUpload(
                $"Upload {package.TypeName} {package.TypeVersion} to {package.StorePath} and provision it",
                PathCompletion.Expand(path),
                package.Folder,
                package.StorePath,
                (package.TypeName, package.TypeVersion),
                package));
        }
    }

    public void Load<T>(string title, Func<CancellationToken, Task<T>> load, Action<T> then) => Dialogs.Load(title, load, Guard(then));

    public void Pick(string title, Func<CancellationToken, Task<IReadOnlyList<Choice>>> load) =>
        Dialogs.Load(title, load, Guard<IReadOnlyList<Choice>>(choices => Dialogs.Pick(title, choices.Select(c => c with { Pick = Guard(c.Pick) }).ToList())));

    public void Open(string title, Func<CancellationToken, Task<IReadOnlyList<IResourceView>>> load, bool replace = false) =>
        Dialogs.Load(title, load, Guard<IReadOnlyList<IResourceView>>(pages => shell.Show(pages, replace)));

    public void Warn(string message) => Dialogs.Warn(message);

    public void Command(string text) => shell.Command(text);

    private bool Ready()
    {
        if (!shell.StillOn(session))
        {
            return false;
        }
        if (session.ReadOnly)
        {
            Dialogs.Warn($"{Context} is read-only");
            return false;
        }
        return true;
    }

    private Action Guard(Action then) => () =>
    {
        if (shell.StillOn(session))
        {
            then();
        }
    };

    private Action<T> Guard<T>(Action<T> then) => value =>
    {
        if (shell.StillOn(session))
        {
            then(value);
        }
    };

    private static IReadOnlyList<ActionInputDto> Questions(ActionDef action, Args target) =>
        (action.Inputs?.Invoke(target) ?? []).Where(input => input.Kind != "flag").ToList();

    /// <summary>Asked as options of the confirmation, by their first letter: <c>f</c> force.</summary>
    private static IReadOnlyList<ActionInputDto> Flags(ActionDef action, Args target) =>
        action.Form ? [] : (action.Inputs?.Invoke(target) ?? []).Where(input => input.Kind == "flag").ToList();

    private static ConfirmToggle Toggle(ActionInputDto flag) => new(flag.Name[0], flag.Label);

    private static Dictionary<string, string> Chosen(IReadOnlyList<ActionInputDto> flags, ConfirmResult result, Dictionary<string, string> inputs)
    {
        foreach (var flag in flags)
        {
            inputs[flag.Name] = result.Toggles.Any(t => t.On && t.Key == flag.Name[0]) ? "true" : "false";
        }
        return inputs;
    }

    /// <summary>The inputs that aren't options, one after another: a choice or a node from a list, anything else in the footer.</summary>
    private void Ask(
        ActionDef action,
        Args target,
        IReadOnlyList<ActionInputDto> questions,
        Dictionary<string, string> answers,
        Action<Dictionary<string, string>> then)
    {
        if (answers.Count == questions.Count)
        {
            then(answers);
            return;
        }

        var input = questions[answers.Count];
        var question = $"{action.Title} {Catalogue.EntityOf(action.Kind, target)}: {input.Label.ToLowerInvariant()}";
        var answer = Guard<string>(value =>
        {
            answers[input.Name] = value;
            Ask(action, target, questions, answers, then);
        });
        switch (input.Kind)
        {
            case "choice":
                Dialogs.Pick(question, input.Choices!.Select(c => new Choice(c.Label, c.Hint, () => answer(c.Value))).ToList());
                break;
            case "node":
                Pick(question, ct => NodeChoicesAsync(target.Optional("node"), answer, ct));
                break;
            default:
                Dialogs.Ask(question + "?", input.Default ?? "", input.Kind == "number" ? WholeNumber : null, answer);
                break;
        }
    }

    private static string? WholeNumber(string text) => int.TryParse(text, CultureInfo.InvariantCulture, out _) ? null : "a whole number";

    /// <summary>The nodes that are up, other than <paramref name="exclude"/>, or letting the cluster choose (empty).</summary>
    private async Task<IReadOnlyList<Choice>> NodeChoicesAsync(string? exclude, Action<string> pick, CancellationToken cancellationToken)
    {
        var nodes = await session.Queries.GetNodesAsync(cancellationToken);
        return
        [
            new Choice("Let the cluster choose", "best fit", () => pick("")),
            .. nodes
                .Where(n => n.Name != exclude && n.Status == "Up")
                .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                .Select(n => new Choice(n.Name, $"UD {n.UpgradeDomain} · FD {n.FaultDomain}", () => pick(n.Name))),
        ];
    }

    private void LoadForm(ActionDef action, Args target, bool newest)
    {
        var title = $"{action.Title} {Catalogue.EntityOf(action.Kind, target)}";
        Dialogs.Load(title, ct => ActionForms.LoadAsync(session, action, target, newest, ct), Guard<ActionForm>(form => ShowForm(action, target, title, form)));
    }

    /// <summary>The form, then its review: the confirmation lists what changed, and no goes back to the form, as it was.</summary>
    private void ShowForm(ActionDef action, Args target, string title, ActionForm form) =>
        Dialogs.Form(title, form.Fields, form.AllowUnchanged, Guard(() =>
            Confirm(action, target, form.Inputs(), ActionForms.Changes(form.Fields), () => ShowForm(action, target, title, form))));

    /// <summary>
    /// Asks before running: y/n, or typing <see cref="ActionDef.ConfirmText"/>; the headline starts with the context.
    /// Inputs the action refuses are explained, then <paramref name="back"/> asks again.
    /// </summary>
    private void Confirm(ActionDef action, Args target, Dictionary<string, string> inputs, IReadOnlyList<StyledText> details, Action? back)
    {
        try
        {
            if (!action.AsksCluster)
            {
                Confirm(action, target, inputs, details, action.Describe(target, new Args(inputs)), back);
            }
            else
            {
                Dialogs.Load(
                    $"checking {Catalogue.EntityOf(action.Kind, target)}",
                    ct => ReviewAsync(action, target, new Args(inputs), ct),
                    Guard<(string Headline, IReadOnlyList<string> Notes)>(review =>
                        Confirm(action, target, inputs, [.. details, .. review.Notes.Select(Warning)], review.Headline, back)),
                    back);
            }
        }
        catch (SfxException ex)
        {
            Dialogs.Error($"{action.Title} {Catalogue.EntityOf(action.Kind, target)}: {ex.Message}");
            back?.Invoke();
        }
    }

    private async Task<(string Headline, IReadOnlyList<string> Notes)> ReviewAsync(ActionDef action, Args target, Args inputs, CancellationToken ct) =>
        (await action.DescribeAsync(session, target, inputs, ct), await action.NotesAsync(session, target, inputs, ct));

    private static StyledText Warning(string note) => Styles.Colored(note, Theme.Current.Warning);

    private void Confirm(ActionDef action, Args target, Dictionary<string, string> inputs, IReadOnlyList<StyledText> details, string headline, Action? back)
    {
        var flags = Flags(action, target);
        var dialog = new ConfirmDialog($"{Context}: {headline}")
        {
            Details = details,
            Warning = action.Warning,
            Risk = RiskOf(action, target),
            ConfirmText = action.ConfirmText?.Invoke(target) ?? "",
            Toggles = flags.Select(Toggle).ToList(),
        };
        Dialogs.Confirm(dialog, result =>
        {
            if (!result.Confirmed)
            {
                if (back is not null && shell.StillOn(session))
                {
                    back();
                }
            }
            else if (shell.StillOn(session))
            {
                Chosen(flags, result, inputs);
                Run(action, target, inputs, headline);
            }
        });
    }

    private void Run(ActionDef action, Args target, Dictionary<string, string> inputs, string title)
    {
        var task = shell.Activity.Start(Context, title);
        var runner = Runner();
        // Taken before the work is queued, so switching away meanwhile can't close the session.
        var lease = session.Cluster.Lease();
        _ = Task.Run(async () =>
        {
            using var held = lease;
            try
            {
                await FollowAsync(await runner(action, target, inputs), task);
            }
            catch (Exception ex)
            {
                Failed(task, title, ex);
            }
        });
    }

    /// <summary>
    /// One after another as one task in the strip, each settled before the next starts; stops at the first that fails
    /// or is no longer followed.
    /// </summary>
    private void RunAll(ActionDef action, IReadOnlyList<Args> targets, Dictionary<string, string> inputs, string title)
    {
        var task = shell.Activity.Start(Context, title);
        var runner = Runner();
        // Between steps no operation holds the session; taken before the work is queued.
        var lease = session.Cluster.Lease();
        _ = Task.Run(async () =>
        {
            using var held = lease;
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                if (!await NextAsync(task, () => runner(action, target, inputs), action.Describe(target, new Args(inputs)), i, targets.Count))
                {
                    return;
                }
            }
            task.Succeed($"{targets.Count} of {targets.Count} done");
            Dialogs.Post(() => shell.Changed(session));
        });
    }

    /// <summary>Runs the <paramref name="index"/>th of a batch until it settles; false, with the task ended, when the batch stops there.</summary>
    private async Task<bool> NextAsync(ActivityTask task, Func<Task<Operation>> run, string each, int index, int count)
    {
        var done = $"{index} of {count} done";
        task.Report((double)index / count, $"{done}; {each}");
        Operation? last;
        try
        {
            last = await SettledAsync(await run(), running => task.Report((index + (running.Progress ?? 0)) / count, $"{done}; {each}"));
        }
        catch (Exception ex)
        {
            Failed(task, each, ex.GetBaseException().Message, $" ({done})");
            return false;
        }
        switch (last?.Phase)
        {
            case OperationPhase.Done:
                return true;
            case OperationPhase.Failed:
                Failed(task, each, last.Detail ?? "failed", $" ({done})");
                return false;
            default:
                task.Cancel($"Stopped watching {each}; it may still be running ({done})");
                Dialogs.Post(() => shell.Changed(session));
                return false;
        }
    }

    /// <summary>Runs an action with the power the screen has now as the gate, and its confirmation already answered.</summary>
    private Func<ActionDef, Args, Dictionary<string, string>, Task<Operation>> Runner()
    {
        var power = shell.Power;
        var runner = new ActionRunner(session);
        return (action, target, inputs) => runner.RunAsync(
            action.Id,
            target,
            new Args(inputs),
            a =>
            {
                if (a.Power && !power)
                {
                    throw SfxException.Refused($"'{a.Title}' is a power action; :power unlocks it");
                }
            },
            _ => true,
            CancellationToken.None);
    }

    /// <summary>Mirrors the operation's progress into the strip until the session says it has ended.</summary>
    private async Task FollowAsync(Operation operation, ActivityTask task)
    {
        Dialogs.Post(() => shell.Changed(session));
        var last = await SettledAsync(operation, running => task.Report(running.Progress, running.Detail ?? "requested"));
        switch (last?.Phase)
        {
            case OperationPhase.Done:
                task.Succeed(last.Detail ?? "done");
                break;
            case OperationPhase.Failed:
                task.Fail(last.Detail ?? "failed");
                break;
            default:
                task.Cancel(last?.Detail ?? "no longer followed");
                break;
        }
        Dialogs.Post(() => shell.Changed(session));
    }

    /// <summary>The operation once the session says it has ended, reported to <paramref name="running"/> each second till then.</summary>
    private async Task<Operation?> SettledAsync(Operation operation, Action<Operation> running)
    {
        while (Latest(operation) is { Phase: OperationPhase.Running } now)
        {
            running(now);
            // Woken as soon as it ends when the session follows it, else (an upload) at the next tick.
            var tick = Task.Delay(FollowEvery);
            if ((await session.WhenFinishedAsync(now, FollowEvery, CancellationToken.None)).Phase == OperationPhase.Running)
            {
                await tick;
            }
        }
        return Latest(operation);
    }

    private Operation? Latest(Operation operation) => session.GetOperations().FirstOrDefault(o => o.Id == operation.Id);

    private void Failed(ActivityTask task, string title, Exception ex) => Failed(task, title, ex.GetBaseException().Message);

    private void Failed(ActivityTask task, string title, string message, string progress = "")
    {
        task.Fail($"{message}{progress}");
        Dialogs.Post(() =>
        {
            Dialogs.Error($"{title}: {message}");
            shell.Changed(session);
        });
    }

    private void OpenPackage(string path, Action<LocalPackage> then) =>
        Dialogs.Load($"reading {path}", _ => Task.Run(() => LocalPackage.Open(PathCompletion.Expand(path))), package =>
        {
            if (shell.StillOn(session))
            {
                then(package);
            }
            else
            {
                package.Dispose();
            }
        });

    private void ConfirmUpload(string title, string from, string folder, string to, (string Name, string Version)? provision, LocalPackage? package)
    {
        try
        {
            ImageStore.UploadPath(to);
        }
        catch (SfxException ex)
        {
            package?.Dispose();
            Dialogs.Warn(ex.Message);
            return;
        }
        var dialog = new ConfirmDialog($"{Context}: {title}")
        {
            Details = Facts(("From", from), ("To", $"image store › {to}")),
            Warning = provision is null
                ? "Whatever is already there under that name is overwritten."
                : "Registers its type once uploaded; :types shows it once it's available.",
        };
        Dialogs.Confirm(dialog, result =>
        {
            if (result.Confirmed && shell.StillOn(session))
            {
                StartUpload(title, folder, to, provision, package);
            }
            else
            {
                package?.Dispose();
            }
        });
    }

    private void StartUpload(string title, string folder, string to, (string Name, string Version)? provision, LocalPackage? package)
    {
        var task = shell.Activity.Start(Context, title);
        // Until the upload's operation holds the session; taken before the work is queued.
        var lease = session.Cluster.Lease();
        _ = Task.Run(async () =>
        {
            using var held = lease;
            try
            {
                if (provision is var (name, version))
                {
                    await PackageUploads.RefuseProvisionedAsync(session, name, version, CancellationToken.None);
                }
                var operation = PackageUploads.Begin(session, to, title);
                await Task.WhenAll(PackageUploads.RunAsync(session, operation, folder, to, provision), FollowAsync(operation, task));
            }
            catch (Exception ex)
            {
                Failed(task, title, ex);
            }
            finally
            {
                package?.Dispose();
            }
        });
    }

    private static ConfirmRisk RiskOf(ActionDef action, Args target) =>
        action.RiskOn(target) == Risk.Destructive ? ConfirmRisk.Destructive : ConfirmRisk.Normal;

    private static IEnumerable<StyledText> Footnotes(int count, string? note)
    {
        if (count > Listed)
        {
            yield return Styles.Muted($"  and {count - Listed} more");
        }
        if (note is not null)
        {
            yield return Styles.Muted(note);
        }
    }

    private static string Noun(string kind) => kind switch
    {
        "codepackage" => "code package",
        "type" => "application type",
        "store" => "image store entry",
        _ => kind,
    };

    private static string Join(string folder, string name) => folder.Length == 0 ? name : $"{folder}/{name}";

    /// <summary>"From  /src/pkg" lines for a confirmation.</summary>
    private static IReadOnlyList<StyledText> Facts(params (string Label, string Value)[] facts)
    {
        var width = facts.Max(f => f.Label.Length) + 2;
        return facts.Select(f => StyledText.Of(f.Label.PadRight(width)).Fg(Theme.Current.Muted).Append(f.Value).Fg(Theme.Current.Foreground)).ToList();
    }
}
