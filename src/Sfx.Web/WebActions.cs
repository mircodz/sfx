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

    /// <param name="cancellationToken">The request's: checks before the change stop when the tab goes away.</param>
    public static async Task<ActionResult> RunAsync(
        UiSession session,
        string id,
        ActionRequest request,
        CancellationToken cancellationToken,
        CancellationToken stopping = default)
    {
        var target = request.Target ?? [];
        var operation = await new ActionRunner(session, stopping, "sfx ui").RunAsync(
            id,
            new Args(target),
            new Args(request.Inputs ?? []),
            action => Gate(session, action, target, request.Signature),
            expected => request.Confirm == expected,
            cancellationToken);
        // The change is made: whatever happened to the log, don't report it as failed, or a retry would repeat it.
        return new ActionResult(
            operation.LogError is { } why ? $"{operation.Description}. Done, but the action log couldn't be written ({why})" : operation.Description);
    }

    private static void Gate(UiSession session, ActionDef action, IReadOnlyDictionary<string, string> target, string? signature)
    {
        if (action.Power && !session.Power)
        {
            throw SfxException.Refused("Unlock power actions first.");
        }
        // The target comes back from the browser; only run it if this server offered exactly this action on exactly this target.
        if (!session.Verify(action.Id, target, signature))
        {
            throw SfxException.Refused("This action wasn't offered on this target. Reload the page and try again.");
        }
    }
}
