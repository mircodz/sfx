namespace Sfx.Core.Actions;

/// <summary>The one way to run a <see cref="Catalogue"/> action, whichever front end asks.</summary>
/// <param name="stopping">
/// The front end shutting down: with the action timeout, the only thing that stops a change once it's checked.
/// </param>
/// <param name="host">What stopped, as the log and the message say it: "sfx ui stopped".</param>
public sealed class ActionRunner(ActionSession session, CancellationToken stopping = default, string host = "sfx")
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    /// <param name="gate">The front end's own refusals, before the cluster is asked anything: the browser's power and signature.</param>
    /// <param name="confirmed">Whether the user typed what a destructive action asks for.</param>
    /// <param name="cancellationToken">Stops the checks; once they pass, the change runs on its own token.</param>
    public async Task<Operation> RunAsync(
        string id,
        Args target,
        Args inputs,
        Action<ActionDef> gate,
        Func<string, bool> confirmed,
        CancellationToken cancellationToken)
    {
        // The session stays open until the change is tracked, which holds it from then on.
        using var lease = session.Cluster.Lease();
        var action = await CheckAsync(id, target, inputs, gate, confirmed, cancellationToken);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        run.CancelAfter(Timeout);
        string description;
        using (var checking = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.Token))
        {
            description = await action.DescribeAsync(session, target, inputs, checking.Token);
        }
        // Checked and confirmed: from here the caller going away mustn't stop the change halfway, unlogged and unfollowed.
        cancellationToken.ThrowIfCancellationRequested();
        var probe = await ChangeAsync(action, description, target, inputs, run.Token);
        return session.Track(action.Id, Catalogue.EntityOf(action.Kind, target), description, probe, action.FollowFor);
    }

    /// <summary>
    /// The checks and the description of <see cref="RunAsync"/>, asking the cluster where the action does, without
    /// changing or logging anything: a dry run, or the question before a change.
    /// </summary>
    public async Task<string> DescribeAsync(
        string id,
        Args target,
        Args inputs,
        Action<ActionDef> gate,
        Func<string, bool> confirmed,
        CancellationToken cancellationToken)
    {
        var action = await CheckAsync(id, target, inputs, gate, confirmed, cancellationToken);
        return await action.DescribeAsync(session, target, inputs, cancellationToken);
    }

    private async Task<ActionDef> CheckAsync(string id, Args target, Args inputs, Action<ActionDef> gate, Func<string, bool> confirmed, CancellationToken ct)
    {
        var action = Catalogue.Find(id) ?? throw SfxException.NotFound($"No action '{id}'.");
        if (session.ReadOnly)
        {
            throw SfxException.Refused("This context is read-only.");
        }
        gate(action);
        if (action.NeedsFaultAnalysis && !(await session.GetSystemServicesAsync(ct)).FaultAnalysis)
        {
            throw SfxException.Conflict($"'{action.Title}' needs the Fault Analysis Service (FaultAnalysisService), which this cluster doesn't run.");
        }
        if (!(action.Applies?.Invoke(target) ?? true))
        {
            throw SfxException.Conflict($"'{action.Title}' doesn't apply here.");
        }
        foreach (var input in action.Inputs?.Invoke(target) ?? [])
        {
            if (input is { Kind: "choice", Choices: { } choices } && !choices.Any(c => c.Value == inputs.Optional(input.Name)))
            {
                throw SfxException.Invalid($"'{input.Label}' must be one of: {string.Join(", ", choices.Select(c => c.Label))}.");
            }
        }
        if (action.ConfirmText?.Invoke(target) is { } expected && !confirmed(expected))
        {
            throw SfxException.Invalid($"Type '{expected}' to confirm.");
        }
        return action;
    }

    /// <summary>Makes the change, logging why it failed; returns how to follow it.</summary>
    private async Task<Probe?> ChangeAsync(ActionDef action, string description, Args target, Args inputs, CancellationToken ct)
    {
        // Asked for now: a change quicker than the answer (a node restarting) still counts as after it.
        var requested = DateTime.UtcNow;
        try
        {
            if (action.Start is { } start)
            {
                return await start(session, target, inputs, ct);
            }
            await action.Run!(session, target, inputs, ct);
        }
        // sfx turned the change down (bad input, or the cluster's state in the way) without making it: nothing to log. NotFound
        // is the cluster's answer about the entity, so it's logged like any failed call.
        catch (SfxException ex) when (ex.Kind is not ErrorKind.NotFound)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var why = stopping.IsCancellationRequested ? $"{host} stopped" : $"no answer within {Timeout.TotalMinutes:0} minutes";
            session.TryLog(description, $"{why}; check the cluster");
            throw SfxException.Unavailable($"{description}: {why}; check the cluster.");
        }
        catch (Exception ex)
        {
            session.TryLog(description, ex.GetBaseException().Message);
            throw;
        }
        return Follow(action, target, inputs, requested);
    }

    private Probe? Follow(ActionDef action, Args target, Args inputs, DateTime requested)
    {
        try
        {
            return action.Follow?.Invoke(session, target, inputs, requested);
        }
        // A change that can't be followed is done once requested.
        catch (SfxException)
        {
            return null;
        }
    }
}
