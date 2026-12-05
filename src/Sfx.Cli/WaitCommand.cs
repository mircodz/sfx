using System.Diagnostics;
using System.Globalization;
using HealthState = Microsoft.ServiceFabric.Common.HealthState;
using NodeStatus = Microsoft.ServiceFabric.Common.NodeStatus;
using Microsoft.ServiceFabric.Common.Exceptions;
using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Web;
using static Sfx.Core.Actions.OperationPhase;

namespace Sfx.Cli;

/// <summary><c>sfx wait &lt;entity&gt; --healthy|--upgraded|--placed|--gone</c>: asks the cluster until the entity is so. Changes nothing.</summary>
internal static class WaitCommand
{
    /// <summary>How long <c>--upgraded</c> gives an upgrade just asked for to show up before there's none to wait for.</summary>
    private static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(1);

    public const string Help = """
        usage: sfx wait <entity> --healthy | --upgraded | --placed | --gone [--timeout <time>]

        Waits until the entity is so, asking the cluster every few seconds. Changes nothing.

          --healthy           its health is Ok: cluster, node/<name>, an application or service, partition/<id> or replica/...
          --upgraded          the upgrade of the cluster or an application (cluster, <app>, upgrade/...) completed;
                              exit 1 when it failed or rolled back. It follows the one in progress, or one that started
                              up to 2 minutes before the wait; an older one that ended doesn't count. When there's none,
                              it waits a minute for one to start, then exits 0 saying none is in progress.
          --placed            a partition, or every partition of a service, has its target replica (or instance) count ready;
                              an instance on every node (-1) can't be counted, so wait --healthy instead
          --gone              the entity no longer exists; done at once when it doesn't
          --timeout <time>    how long to wait (default 10m, at most 7d; e.g. 90s, 10m, 2h)

        Exit codes: 0 it is, 1 the upgrade failed, 4 the time ran out, 130 interrupted.
        """;

    public static Func<UiSession, CancellationToken, Task> Prepare(IReadOnlyList<string> args, CliOptions options, CliConsole console)
    {
        var name = HealthCommand.Single(args, "wait");
        Scripting.OutputOf(options, ["text"], "text");
        Scripting.Only(options, "wait", "--timeout", "--healthy", "--upgraded", "--placed", "--gone");
        var until = options.Until ?? throw CliFailure.Usage("Wait for what? Give --healthy, --upgraded, --placed or --gone.");
        var reference = EntityRef.Parse(name);
        if (until == "healthy")
        {
            HealthCommand.NeedsHealth(reference, name);
        }
        var timeout = options.Timeout ?? CliOptions.DefaultWait;
        return async (s, ct) =>
        {
            var clock = Stopwatch.StartNew();
            Probe probe;
            using (var resolving = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // The timeout covers finding the entity too, which may mean searching the cluster.
                resolving.CancelAfter(timeout);
                try
                {
                    probe = until == "gone"
                        ? Gone(s, reference)
                        : Condition(s, until, await new Resolver(s).ResolveAsync(reference, resolving.Token).WaitAsync(resolving.Token));
                }
                catch (OperationCanceledException) when (resolving.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new CliFailure($"{name}: not {until} after {Output.Duration(timeout)} (still looking it up).", ExitCode.Timeout);
                }
            }
            var now = "";
            var left = timeout - clock.Elapsed;
            var (phase, detail) = left > TimeSpan.Zero
                ? await Output.ShowingAsync(console, s.PollAsync(probe, TimeSpan.Zero, left, d => now = d, ct), () => $"{name}: {now}")
                : (TimedOut, "");
            switch (phase)
            {
                case Done:
                    console.Out.WriteLine($"{name}: {detail}");
                    break;
                case Failed:
                    throw new CliFailure($"{name}: {detail}", ExitCode.ClusterFailed);
                default:
                    var last = detail.Length > 0 ? $" ({detail.TrimEnd('.')})" : "";
                    throw new CliFailure($"{name}: not {until} after {Output.Duration(timeout)}{last}.", ExitCode.Timeout);
            }
        };
    }

    /// <summary>How to tell <paramref name="entity"/> is <paramref name="until"/>; a usage error when it can't be.</summary>
    private static Probe Condition(UiSession s, string until, Entity entity) => (until, entity) switch
    {
        ("healthy", _) => async ct =>
            (await HealthCommand.ReportAsync(s, entity, ct)).State is var state && state == HealthState.Ok
                ? (Done, "Healthy.")
                : (Running, $"{Dto.Health(state)}."),
        ("upgraded", Entity.Cluster or Entity.Application) => Upgraded(s, entity),
        ("upgraded", Entity.Upgrade { Of: var of }) => Upgraded(s, of),
        ("placed", Entity.Service v) => Placed(s, v.Id, null),
        ("placed", Entity.Partition p) => Placed(s, p.ServiceId, p.Id),
        ("upgraded", _) => throw CliFailure.Usage($"Upgrades are of the cluster or an application, and {entity.Name} is neither."),
        _ => throw CliFailure.Usage($"Only a service or a partition is placed, and {entity.Name} is neither."),
    };

    /// <summary>
    /// Follows an upgrade in progress, or one that started about when the wait did; one that ended before is history, so
    /// with no other for <see cref="StartGrace"/> there's nothing to wait for. Done when it completed; failed when it
    /// failed or rolled back.
    /// </summary>
    private static Probe Upgraded(UiSession s, Entity of)
    {
        var since = DateTime.UtcNow;
        var following = false;
        return async ct =>
        {
            var report = of is Entity.Application app
                ? UpgradeReport.From(await s.Inspector.GetApplicationUpgradeAsync(app.Id, ct))
                : await s.Inspector.FindClusterUpgradeAsync(ct) is { } progress ? UpgradeReport.From(progress) : null;
            following |= report?.InProgress == true;
            var (phase, detail) = report is null ? (Running, "Waiting for the upgrade to start.")
                : following ? Settle.UpgradeOutcome(report)
                : Settle.UpgradeSince(report, matches: true, since);
            return phase == Running && !following && DateTime.UtcNow - since >= StartGrace ? (Done, "No upgrade in progress.") : (phase, detail);
        };
    }

    /// <summary>Every partition (or <paramref name="partition"/>) is ready with the service's target count, as it is then.</summary>
    private static Probe Placed(UiSession s, string serviceId, Guid? partition) => Catalogue.Placed(
        s,
        serviceId,
        partition?.ToString(),
        async ct =>
        {
            var settings = await s.ServiceSettings.GetAsync(serviceId, ct);
            return (int.Parse(settings.Settings.First(x => x.Key == "count").Value, CultureInfo.InvariantCulture), settings.Stateful);
        });

    /// <summary>Looks it up again each time: done once the cluster says there's no such thing.</summary>
    private static Probe Gone(UiSession s, EntityRef reference) => reference is EntityRef.Cluster or EntityRef.Upgrade
        ? throw CliFailure.Usage("Only what can be removed can be gone: a node, application, service, partition, replica, type, code package or store path.")
        : async ct => await StillThereAsync(s, reference, ct) is { } why ? (Running, why) : (Done, "Gone.");

    /// <summary>Why it isn't gone yet, or null when the cluster says there's no such thing.</summary>
    private static async Task<string?> StillThereAsync(UiSession s, EntityRef reference, CancellationToken ct)
    {
        try
        {
            var entity = await new Resolver(s).ResolveAsync(reference, ct);
            if (entity is Entity.CodePackage c)
            {
                // Only a node that's up can say what it runs; one that isn't answers with nothing, which proves nothing.
                var status = (await s.Inspector.GetNodeAsync(c.NodeName, ct)).NodeStatus ?? NodeStatus.Unknown;
                if (status != NodeStatus.Up)
                {
                    return $"{c.NodeName} is {status}; can't tell yet.";
                }
                var running = await s.Deployed.GetCodePackagesAsync(c.NodeName, c.App.Id, c.ServicePackage, ct);
                return running.Any(x => x.Name == c.CodePackageName) ? "Still there." : null;
            }
            // These are only found by listing what holds them, as their actions are.
            if (entity is Entity.Replica or Entity.StorePath)
            {
                await ActionsCommand.ActionsAsync(s, entity, ct);
            }
            return "Still there.";
        }
        catch (Exception ex) when (ex is CliFailure { Missing: true } or SfxException { Kind: ErrorKind.NotFound }
            || ex is ServiceFabricException sf && ClusterQueries.IsGone(sf))
        {
            return null;
        }
    }
}
