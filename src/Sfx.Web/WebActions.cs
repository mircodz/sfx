using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Web;

public sealed record ActionRequest(Dictionary<string, string> Target, Dictionary<string, string>? Inputs, string? Confirm, string? Signature);

public sealed record ActionResult(string Message);

/// <summary>The <see cref="Catalogue"/> in the browser: power actions need power unlocked, and every offer is signed.</summary>
internal static class WebActions
{
    /// <summary>The actions this session may run on one entity.</summary>
    public static IReadOnlyList<ActionDto> For(UiSession session, string kind, IReadOnlyDictionary<string, string> target) =>
        Catalogue.Offered(session, kind, new Args(target))
            .Where(a => !a.Power || session.Power)
            .Select(a => a.ToDto(target, session.Sign(a.Id, target)))
            .ToList();

    private static readonly TimeSpan ActionTimeout = TimeSpan.FromMinutes(10);

    /// <param name="cancellationToken">The request's: checks before the change stop when the tab goes away.</param>
    /// <param name="stopping">sfx ui shutting down: the only thing besides a timeout that stops a change once it's checked.</param>
    public static async Task<ActionResult> RunAsync(
        UiSession session,
        string id,
        ActionRequest request,
        CancellationToken cancellationToken,
        CancellationToken stopping = default)
    {
        if (Catalogue.Find(id) is not { } action)
        {
            throw SfxException.NotFound($"No action '{id}'.");
        }
        if (session.ReadOnly)
        {
            throw SfxException.Refused("This context is read-only.");
        }
        if (action.Power && !session.Power)
        {
            throw SfxException.Refused("Unlock power actions first.");
        }
        if (action.NeedsFaultAnalysis && !(await session.GetSystemServicesAsync(cancellationToken)).FaultAnalysis)
        {
            throw SfxException.Conflict(
                $"'{action.Title}' needs the Fault Analysis Service (FaultAnalysisService), which this cluster doesn't run.");
        }

        // The target comes back from the browser; only run it if this server offered exactly this action on exactly this target.
        if (!session.Verify(id, request.Target ?? [], request.Signature))
        {
            throw SfxException.Refused("This action wasn't offered on this target. Reload the page and try again.");
        }

        var target = new Args(request.Target ?? []);
        var inputs = new Args(request.Inputs ?? []);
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
        if (action.ConfirmText?.Invoke(target) is { } expected && request.Confirm != expected)
        {
            throw SfxException.Invalid($"Type '{expected}' to confirm.");
        }

        // Confirmed and checked: closing the tab mustn't stop the change halfway, unlogged and unfollowed.
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        operation.CancelAfter(ActionTimeout);
        var ct = operation.Token;

        var title = action.Prepare is { } prepare ? await prepare(session, target, inputs, ct) : action.Describe(target, inputs);
        Probe? probe = null;
        try
        {
            if (action.Start is { } start)
            {
                probe = await start(session, target, inputs, ct);
            }
            else
            {
                await action.Run!(session, target, inputs, ct);
            }
        }
        // Refused before anything was asked of the cluster: nothing to log.
        catch (SfxException ex) when (ex.Kind is not ErrorKind.NotFound)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var why = stopping.IsCancellationRequested ? "sfx ui stopped" : $"no answer within {ActionTimeout.TotalMinutes:0} minutes";
            session.TryLog(title, $"{why}; check the cluster");
            throw SfxException.Unavailable($"{title}: {why}; check the cluster.");
        }
        catch (Exception ex)
        {
            session.TryLog(title, ex.GetBaseException().Message);
            throw;
        }

        // The change is made: whatever happens to the log, don't report it as failed, or a retry would repeat it.
        var logError = session.TryLog(title, "ok");
        if (action.Start is not null)
        {
            session.Track(action.Id, title, probe);
        }
        else
        {
            session.Track(action, title, target, inputs);
        }
        return logError is not null
            ? new ActionResult($"{title}. Done, but the action log couldn't be written ({logError})")
            : new ActionResult(title);
    }
}
