using System.Globalization;
using Microsoft.ServiceFabric.Common;

namespace Sfx.Core.Actions;

public sealed record ActionChoice(string Value, string Label, string? Hint = null);

/// <param name="Kind">How the browser asks for it: text, number, choice, flag, node (a node that's up, or none to let the
/// cluster choose), version (a provisioned version of the app's type), parameters (the app's parameters), or an upgrade
/// policy's seconds or percent.</param>
/// <param name="Default">Initial value; for text, what's typed in already (e.g. "fabric:/").</param>
/// <param name="Required">Has to be given: its default only starts it off.</param>
public sealed record ActionInputDto(
    string Name,
    string Label,
    string Kind,
    IReadOnlyList<ActionChoice>? Choices = null,
    string? Default = null,
    bool Required = false);

/// <param name="Risk">"confirm" asks first; "destructive" also has the user type <paramref name="ConfirmText"/>.</param>
/// <param name="Target">Identifies the entity; the browser sends it back unchanged to run the action.</param>
/// <param name="Signature">Proves the server offered this action on this target, so a request can't change either.</param>
/// <param name="Form">Edited in a side panel with a review step, rather than confirmed in a dialog.</param>
public sealed record ActionDto(
    string Id,
    string Title,
    string Risk,
    string? Warning,
    string? ConfirmText,
    IReadOnlyDictionary<string, string> Target,
    IReadOnlyList<ActionInputDto> Inputs,
    string Signature,
    bool Form);

/// <summary>An action's target or inputs by name; a missing or malformed one is refused as invalid.</summary>
public sealed class Args(IReadOnlyDictionary<string, string> values)
{
    public IReadOnlyDictionary<string, string> Values => values;

    public string this[string name] =>
        values.TryGetValue(name, out var value) ? value : throw SfxException.Invalid($"Missing '{name}'.");

    public string? Optional(string name) => values.TryGetValue(name, out var value) && value.Length > 0 ? value : null;

    public bool Flag(string name) => Optional(name) is "true" or "1" or "on";

    public int Int(string name) =>
        int.TryParse(this[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : throw SfxException.Invalid($"'{name}' must be a whole number.");

    public PartitionId Partition(string name) =>
        Guid.TryParse(this[name], out var id) ? new PartitionId(id) : throw SfxException.Invalid($"'{name}' isn't a partition id.");
}

public enum Risk { Confirm, Destructive }

/// <summary>One look at the cluster for how far a change got.</summary>
public delegate Task<(OperationPhase Phase, string Detail)> Probe(CancellationToken cancellationToken);

/// <param name="Describe">The change, as shown for confirmation and written to the action log.</param>
/// <param name="ConfirmText">What to type to confirm a destructive action; null on a target where it asks only y/n.</param>
/// <param name="Run">Makes the change; null when <paramref name="Start"/> does.</param>
/// <param name="Prepare">
/// Replaces <paramref name="Describe"/> for actions that must ask the cluster to say what they do; it checks the inputs
/// too, and refusing here logs nothing.
/// </param>
/// <param name="Check">
/// Refuses, asking the cluster, what <paramref name="Run"/> or <paramref name="Start"/> would, before anything changes:
/// run with the description, so a dry run and a confirmation refuse what the change would. Refusing here logs nothing.
/// </param>
/// <param name="Start">
/// Replaces <paramref name="Run"/> and <paramref name="Follow"/> for actions that must look at the cluster before
/// changing it; returns how to follow the change (null: done once requested).
/// </param>
/// <param name="Follow">
/// How to tell from the cluster that the change made at the given time has happened; null, or none returned, when it's
/// done once requested.
/// </param>
/// <param name="FollowFor">How long the UIs follow it before it counts as timed out; <see cref="ActionSession.DefaultFollow"/> if not said.</param>
/// <param name="Notes">What else the confirmation says, asking the cluster: the parameters an upgrade drops.</param>
public sealed record ActionDef(
    string Id,
    string Kind,
    string Title,
    Risk Risk,
    Func<Args, Args, string> Describe,
    Func<ActionSession, Args, Args, CancellationToken, Task>? Run,
    string? Warning = null,
    bool Power = false,
    Func<Args, bool>? Applies = null,
    Func<Args, string?>? ConfirmText = null,
    Func<Args, IReadOnlyList<ActionInputDto>>? Inputs = null,
    bool Form = false,
    bool NeedsFaultAnalysis = false,
    Func<ActionSession, Args, Args, CancellationToken, Task<string>>? Prepare = null,
    Func<ActionSession, Args, Args, CancellationToken, Task>? Check = null,
    Func<ActionSession, Args, Args, CancellationToken, Task<Probe?>>? Start = null,
    Func<ActionSession, Args, Args, DateTime, Probe?>? Follow = null,
    TimeSpan? FollowFor = null,
    Func<ActionSession, Args, Args, CancellationToken, Task<IReadOnlyList<string>>>? Notes = null)
{
    /// <summary>Destructive only where there's something to type: a cluster's rollback, not an application's.</summary>
    public Risk RiskOn(Args target) => Risk == Risk.Destructive && ConfirmText?.Invoke(target) is not null ? Risk.Destructive : Risk.Confirm;

    /// <summary>The change as confirmed and logged, after its checks, asking the cluster where the action must.</summary>
    public async Task<string> DescribeAsync(ActionSession session, Args target, Args inputs, CancellationToken cancellationToken)
    {
        if (Check is { } check)
        {
            await check(session, target, inputs, cancellationToken);
        }
        return Prepare is { } prepare ? await prepare(session, target, inputs, cancellationToken) : Describe(target, inputs);
    }

    /// <summary>Whether confirming it asks the cluster first: to check, describe or note.</summary>
    public bool AsksCluster => Check is not null || Prepare is not null || Notes is not null;

    public async Task<IReadOnlyList<string>> NotesAsync(ActionSession session, Args target, Args inputs, CancellationToken cancellationToken) =>
        Notes is { } notes ? await notes(session, target, inputs, cancellationToken) : [];

    public ActionDto ToDto(IReadOnlyDictionary<string, string> target, string signature)
    {
        var args = new Args(target);
        return new ActionDto(
            Id,
            Title,
            RiskOn(args) == Risk.Destructive ? "destructive" : "confirm",
            Warning,
            ConfirmText?.Invoke(args),
            target,
            Inputs?.Invoke(args) ?? [],
            signature,
            Form);
    }
}
