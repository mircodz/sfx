using Sfx.Core.Actions;
using Sfx.Web;

namespace Sfx.Cli;

/// <summary><c>sfx run &lt;action&gt; &lt;entity&gt;</c>: one catalogue action, checked, confirmed and logged as the UIs run it.</summary>
internal sealed class RunCommand(UiSession s, ActionDef definition, CliOptions options, CliConsole console, bool json)
{
    public const string Help = """
        usage: sfx run <action> <entity> [--arg <key>=<value> ...] [--args-file <file>] [--reset-param <name> ...]
                       [--dry-run] [--yes] [--wait [<time>]] [-o text|json]

        Runs one of the actions sfx actions <entity> lists, as the UIs do: the same checks, and the same action log
        (marked as from the CLI). <action> is its id (node.deactivate, replica.move, ...); the entity may come anywhere
        after it. On a terminal it asks first, and a destructive action has you type its name; elsewhere it needs --yes.

          --arg <key>=<value>     an input, as sfx actions lists it; param.<name>=<value> sets an application parameter
          --args-file <file>      inputs as a JSON object with the same keys; "parameters": {...} for application parameters
          --reset-param <name>    application.upgrade: put a parameter back to its default; the ones not given keep their values
          --dry-run               check and describe the change, asking the cluster where the action does; change nothing
          --yes                   confirm without asking
          --wait [<time>]         follow the change until it's done (default 10m, at most 7d; e.g. 90s, 10m, 2h)
          -o text|json            json: {action, entity, context, description, state, detail, started, finished}

        Without --wait it returns once the cluster accepted the change. Exit codes: 0 done (or accepted), 1 the change
        failed, 2 invalid input, 3 refused (read-only, not offered on the entity, not confirmed), 4 --wait ran out (the
        change may still be going on), 130 interrupted (the change goes on).
        """;

    public static Func<UiSession, CancellationToken, Task> Prepare(IReadOnlyList<string> args, CliOptions options, CliConsole console)
    {
        var (id, name) = args switch
        {
            [var a, var e] => (a, e),
            [] or [_] => throw CliFailure.Usage("Which action, on what? e.g. sfx run node.deactivate node/_Node_0."),
            _ => throw CliFailure.Usage($"Unexpected argument '{args[2]}'."),
        };
        var json = Scripting.OutputOf(options, ["text", "json"], "text") == "json";
        Scripting.Only(options, "run", "--arg", "--args-file", "--reset-param", "--dry-run", "--yes", "--wait");
        var definition = Catalogue.Find(id) ?? throw Unknown(id);
        var given = RunInputs.Read(options);
        var reference = EntityRef.Parse(name);
        return (s, ct) => new RunCommand(s, definition, options, console, json).RunAsync(reference, given, ct);
    }

    private async Task RunAsync(EntityRef reference, IReadOnlyDictionary<string, string> given, CancellationToken ct)
    {
        var action = await OfferedAsync(await new Resolver(s).ResolveAsync(reference, ct), ct);
        var target = new Args(action.Target);
        var inputs = RunInputs.For(action, given);
        var runner = new ActionRunner(s, host: "sfx run");
        var description = await runner.DescribeAsync(action.Id, target, inputs, _ => { }, _ => true, ct);
        foreach (var note in await definition.NotesAsync(s, target, inputs, ct))
        {
            console.Error.WriteLine(note);
        }
        if (options.DryRun)
        {
            var entity = Catalogue.EntityOf(definition.Kind, target);
            Report(console, json, new Result(action.Id, entity, s.Context.Name, description, "dry-run", "Nothing changed."), options.Wait);
            return;
        }
        var confirmed = await ConfirmAsync(console, options, s.Context.Name, description, action.Warning, action.ConfirmText, ct);
        // The follow ends with sfx, logging nothing more; only --wait bounds how long sfx stays to see the change end.
        s.FollowTimeout = Timeout.InfiniteTimeSpan;
        var started = await runner.RunAsync(action.Id, target, inputs, _ => { }, typed => typed == confirmed, ct);
        Report(console, json, options.Wait is { } wait ? await WaitAsync(started, wait, ct) : started, options.Wait);
    }

    /// <summary>The action as offered on <paramref name="entity"/>; refused, saying why, when it isn't.</summary>
    private async Task<ActionDto> OfferedAsync(Entity entity, CancellationToken ct)
    {
        if (definition.Kind != entity.Kind && !(definition.Kind == "upgrade" && entity is Entity.Cluster or Entity.Application))
        {
            throw CliFailure.Refused($"{definition.Id} acts on {Noun(definition.Kind)}, and {entity.Name} is {Noun(entity.Kind)}.");
        }
        RequireWritable(s);
        if ((await ActionsCommand.ActionsAsync(s, entity, ct)).FirstOrDefault(a => a.Id == definition.Id) is { } offered)
        {
            return offered;
        }
        if (definition.NeedsFaultAnalysis && !(await s.GetSystemServicesAsync(ct)).FaultAnalysis)
        {
            throw CliFailure.Refused($"{definition.Id} needs the Fault Analysis Service, which this cluster doesn't run.");
        }
        throw CliFailure.Refused($"{definition.Id} doesn't apply to {entity.Name} as it is now; sfx actions {entity.Name} lists what does.");
    }

    internal static void RequireWritable(UiSession s)
    {
        if (s.ReadOnly)
        {
            throw CliFailure.Refused($"{s.Context.Name} is read-only; it changes nothing.");
        }
    }

    /// <summary>
    /// Asks before a change (warning first): y/N, or to type <paramref name="confirmText"/>. Returns what it was confirmed with:
    /// <paramref name="confirmText"/>, also given by --yes. Refused when not confirmed, or with no terminal to ask and no --yes.
    /// </summary>
    internal static async Task<string?> ConfirmAsync(
        CliConsole console,
        CliOptions options,
        string context,
        string description,
        string? warning,
        string? confirmText,
        CancellationToken ct)
    {
        if (options.Yes)
        {
            return confirmText;
        }
        if (!console.Interactive)
        {
            throw CliFailure.Refused($"{description}: pass --yes to confirm it; there's no terminal to ask.");
        }
        if (warning is not null)
        {
            console.Error.WriteLine(warning);
        }
        if (confirmText is not null)
        {
            var typed = await console.AskAsync($"{context}: {description}. Type {confirmText} to confirm: ", ct);
            return typed?.Trim() == confirmText ? confirmText : throw NotConfirmed();
        }
        var answer = await console.AskAsync($"{context}: {description}? [y/N] ", ct);
        return answer?.Trim().ToLowerInvariant() is "y" or "yes" ? null : throw NotConfirmed();
    }

    /// <summary>
    /// Follows the change until it ends, or (timed out, though the session isn't told) <paramref name="wait"/> runs out;
    /// Ctrl+C stops the waiting, not the change.
    /// </summary>
    private async Task<Operation> WaitAsync(Operation started, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            var now = await Output.ShowingAsync(console, s.WhenFinishedAsync(started, wait, ct), () => Status(s, started));
            return now.Phase == OperationPhase.Running ? now with { Phase = OperationPhase.TimedOut } : now;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new CliFailure($"Stopped waiting; {started.Description} goes on.", ExitCode.Interrupted);
        }
    }

    /// <summary>The progress line for a running change: its description and how far it is.</summary>
    internal static string Status(UiSession s, Operation operation) =>
        $"{operation.Description}: {s.GetOperations().FirstOrDefault(o => o.Id == operation.Id)?.Detail ?? "started"}";

    /// <summary>How a change went: one line, or the JSON object; then a failed or unfinished one fails the command.</summary>
    internal static void Report(CliConsole console, bool json, Operation operation, TimeSpan? wait)
    {
        if (operation.LogError is { } why)
        {
            console.Error.WriteLine($"sfx: couldn't write the action log: {why}");
        }
        Report(console, json, Result.Of(operation), wait);
    }

    internal static void Report(CliConsole console, bool json, Result result, TimeSpan? wait)
    {
        var line = result.Detail is null ? $"{result.Description}: {result.State}." : $"{result.Description}: {result.State}. {result.Detail}";
        var failure = result.State switch
        {
            "failed" => new CliFailure(line, ExitCode.ClusterFailed),
            // Finished: sfx stopped watching it itself, and the detail says why.
            "timed-out" when result.Finished is not null => new CliFailure(line, ExitCode.Timeout),
            "timed-out" => new CliFailure($"{result.Description}: not done within {Output.Duration(wait)}; it may still be going on.", ExitCode.Timeout),
            _ => null,
        };
        if (json)
        {
            Output.WriteJson(console.Out, result);
        }
        else if (failure is null)
        {
            console.Out.WriteLine(line);
        }
        if (failure is not null)
        {
            throw failure;
        }
    }

    private static CliFailure NotConfirmed() => CliFailure.Refused("Not confirmed; nothing changed.");

    /// <summary>No such id: a usage error naming the ones on the same kind or with the same verb.</summary>
    private static CliFailure Unknown(string id)
    {
        var dot = id.IndexOf('.');
        var (kind, verb) = dot > 0 ? (id[..dot] + ".", id[dot..]) : (id + ".", "." + id);
        var close = Catalogue.All
            .Select(a => a.Id)
            .Where(a => a.StartsWith(kind, StringComparison.OrdinalIgnoreCase) || a.EndsWith(verb, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return CliFailure.Usage(close is { Count: > 0 } ids
            ? $"No action '{id}'; did you mean {string.Join(", ", ids)}?"
            : $"No action '{id}'; sfx actions <entity> lists the ones it has.");
    }

    private static string Noun(string kind) => kind switch
    {
        "cluster" => "the cluster",
        "application" or "upgrade" => $"an {kind}",
        "codepackage" => "a code package",
        "type" => "an application type",
        "store" => "an image store path",
        _ => $"a {kind}",
    };

    /// <summary>What <c>-o json</c> prints; <paramref name="State"/>: dry-run, running, done, failed or timed-out.</summary>
    internal sealed record Result(
        string Action,
        string Entity,
        string Context,
        string Description,
        string State,
        string? Detail,
        DateTime? Started = null,
        DateTime? Finished = null)
    {
        public static Result Of(Operation o) => new(
            o.Action,
            o.Entity,
            o.Context,
            o.Description,
            o.Phase == OperationPhase.TimedOut ? "timed-out" : o.Phase.ToString().ToLowerInvariant(),
            o.Detail,
            o.Started,
            o.Finished);
    }
}
