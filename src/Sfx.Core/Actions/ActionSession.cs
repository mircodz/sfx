using System.Collections.Concurrent;

namespace Sfx.Core.Actions;

/// <summary>Optional system services; what the cluster doesn't run isn't offered.</summary>
public sealed record SystemServices(bool EventStore, bool RepairManager, bool FaultAnalysis);

public enum OperationPhase
{
    Running,
    Done,
    Failed,
    TimedOut,
}

/// <summary>An action that was run, followed until the cluster has made the change.</summary>
/// <param name="Action">The catalogue id, or another name for changes outside it (an upload).</param>
/// <param name="Entity">What it ran on, named as the CLI names it: node/_Node_0, fabric:/orders, store:/OrdersPkg…</param>
/// <param name="Detail">How far it got, or why it failed; null until the first look at the cluster.</param>
/// <param name="Started">UTC.</param>
/// <param name="Finished">UTC; null while running.</param>
/// <param name="Progress">How far it is, 0 to 1, while that can be counted (an upload); null otherwise.</param>
/// <param name="LogError">Why the action log couldn't be written when it was requested.</param>
public sealed record Operation(
    string Id,
    string Action,
    string Context,
    string Entity,
    string Description,
    DateTime Started,
    OperationPhase Phase,
    string? Detail = null,
    DateTime? Finished = null,
    double? Progress = null,
    string? LogError = null);

/// <summary>
/// What actions need from a connection: the cluster's clients, which system services it runs, the action log, and the
/// operations run on it.
/// </summary>
public class ActionSession(ClusterSession cluster, ActionLog log)
{
    private const int KeptOperations = 50;

    private readonly Lock _logLock = new();
    private readonly Lock _operationsLock = new();
    private readonly List<Operation> _operations = [];
    private readonly ConcurrentDictionary<string, Task<Operation>> _following = new();
    // Each running operation's lease on the cluster, so its session stays open until it ends.
    private readonly ConcurrentDictionary<string, IDisposable> _leases = new();
    private Task<SystemServices>? _systemServices;
    private (DateTime At, bool Enabled)? _defaultServicesUpgrade;
    private ApplicationLifecycle? _lifecycle;
    private ImageStore? _imageStore;
    private ServiceSettings? _serviceSettings;

    public ClusterSession Cluster => cluster;
    public ClusterContext Context => cluster.Context;
    public bool ReadOnly => cluster.Context.ReadOnly;
    public ClusterQueries Queries => cluster.Queries;
    public ClusterInspector Inspector { get; } = new(cluster.Queries.Client);
    public ClusterOperations Operations { get; } = new(cluster.Queries.Client);
    public ClusterUpgrades ClusterUpgrades { get; } = new(cluster.Queries.Client);

    /// <summary>Shares this session's cached EnableDefaultServicesUpgrade.</summary>
    public ApplicationLifecycle Lifecycle => _lifecycle ??= new(Queries.Client, DefaultServicesUpgradeEnabledAsync);

    public ImageStore ImageStore => _imageStore ??= new(Queries.Client);
    public ServiceSettings ServiceSettings => _serviceSettings ??= new(Queries.Client);

    /// <summary>What's been read from the cluster, kept with the session so switching back finds it.</summary>
    public SessionCache Cache { get; } = new();

    /// <summary>Shared by every page that lists them.</summary>
    public Task<IReadOnlyList<NodeRow>> GetNodesAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Live, nameof(NodeRow), Queries.GetNodesAsync, cancellationToken);

    /// <summary>Shared by every page that lists them.</summary>
    public Task<IReadOnlyList<ApplicationRow>> GetApplicationsAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Live, nameof(ApplicationRow), Queries.GetApplicationsAsync, cancellationToken);

    /// <summary>Every node, application and service to search, kept while it's rebuilt in the background.</summary>
    public Task<IReadOnlyList<SearchHit>> GetSearchIndexAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Search, nameof(SearchHit), new ClusterOverview(Queries).GetSearchIndexAsync, cancellationToken);

    public static readonly TimeSpan DefaultFollow = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long every change is followed before it counts as timed out, whatever its action says: <c>sfx run</c> follows
    /// for as long as it runs. Null: each action's own <see cref="ActionDef.FollowFor"/>.
    /// </summary>
    public TimeSpan? FollowTimeout { get; set; }

    /// <summary>How often the cluster is asked how far a change got, after a first look at <see cref="FirstPoll"/>.</summary>
    public TimeSpan PollInterval { get; internal set; } = TimeSpan.FromSeconds(3);

    public TimeSpan FirstPoll { get; internal set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Which optional system services the cluster runs; asked once per connection since they rarely change. A failed
    /// check isn't kept.
    /// </summary>
    public Task<SystemServices> GetSystemServicesAsync(CancellationToken cancellationToken)
    {
        var check = _systemServices ??= LoadSystemServicesAsync();
        if (check.IsFaulted)
        {
            _systemServices = null;
        }
        return check.WaitAsync(cancellationToken);
    }

    /// <summary>Null until checked, so nothing is hidden early.</summary>
    public SystemServices? KnownSystemServices => _systemServices is { IsCompletedSuccessfully: true } done ? done.Result : null;

    /// <summary>For tests: what the cluster runs, without asking it.</summary>
    internal void KnowSystemServices(SystemServices services) => _systemServices = Task.FromResult(services);

    private async Task<SystemServices> LoadSystemServicesAsync()
    {
        var names = (await Queries.GetServicesAsync(ClusterQueries.SystemApplicationId, CancellationToken.None))
            .Select(svc => svc.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Has(string service) => names.Contains($"{ClusterQueries.SystemApplicationName}/{service}");
        return new SystemServices(Has("EventStoreService"), Has("RepairManagerService"), Has("FaultAnalysisService"));
    }

    /// <summary>ClusterManager/EnableDefaultServicesUpgrade, read from the cluster manifest.</summary>
    public async Task<bool> DefaultServicesUpgradeEnabledAsync(CancellationToken cancellationToken)
    {
        if (_defaultServicesUpgrade is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1))
        {
            return cached.Enabled;
        }
        var enabled = DefaultServices.UpgradeEnabled(await Inspector.GetClusterManifestAsync(cancellationToken));
        _defaultServicesUpgrade = (DateTime.UtcNow, enabled);
        return enabled;
    }

    /// <summary>Appends to the action log; returns why it couldn't, rather than throwing.</summary>
    public string? TryLog(string action, string outcome)
    {
        try
        {
            lock (_logLock)
            {
                log.Append(cluster.Context.Name, cluster.Endpoint.ToString(), action, outcome);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    public IReadOnlyList<ActionLogEntry> ReadLog(int count)
    {
        lock (_logLock)
        {
            return log.ReadLast(count);
        }
    }

    /// <summary>The last 50, newest first.</summary>
    public IReadOnlyList<Operation> GetOperations()
    {
        lock (_operationsLock)
        {
            return [.. _operations];
        }
    }

    /// <summary>Logs a change as requested and lists it: followed in the background, or done when there's nothing to follow.</summary>
    /// <param name="followFor">How long the action is followed, unless <see cref="FollowTimeout"/> says otherwise.</param>
    public Operation Track(string action, string entity, string description, Probe? probe, TimeSpan? followFor = null)
    {
        if (probe is null)
        {
            return Open(action, entity, description, OperationPhase.Done, "Requested.");
        }
        var operation = Begin(action, entity, description);
        var follow = _following[operation.Id] = Task.Run(() => FollowAsync(operation, probe, followFor));
        _ = follow.ContinueWith(_ => _following.TryRemove(operation.Id, out var _), TaskScheduler.Default);
        return operation;
    }

    /// <summary>
    /// The operation once it's done, failed or timed out; as it is then (still running) once <paramref name="within"/> has
    /// passed, which leaves the follow going; as it is now when nothing follows it.
    /// </summary>
    public async Task<Operation> WhenFinishedAsync(Operation operation, TimeSpan within, CancellationToken cancellationToken)
    {
        if (_following.TryGetValue(operation.Id, out var follow))
        {
            try
            {
                return await follow.WaitAsync(within, cancellationToken);
            }
            catch (TimeoutException)
            {
            }
        }
        lock (_operationsLock)
        {
            return _operations.FirstOrDefault(o => o.Id == operation.Id) ?? operation;
        }
    }

    /// <summary>
    /// Logs a change as requested and lists it as running, for one the caller drives itself (an upload) with
    /// <see cref="Progress"/> and then <see cref="FollowAsync"/> or <see cref="Finish"/>. It holds a lease on the cluster
    /// session till then.
    /// </summary>
    public Operation Begin(string action, string entity, string description, string? detail = null)
    {
        var operation = Open(action, entity, description, OperationPhase.Running, detail);
        _leases[operation.Id] = cluster.Lease();
        return operation;
    }

    /// <summary>How far a running operation is; <paramref name="progress"/> null once it can't be counted.</summary>
    public void Progress(Operation operation, string detail, double? progress) => Update(operation.Id, OperationPhase.Running, detail, null, progress);

    /// <summary>Ends an operation and logs how it ended; returns it ended.</summary>
    public Operation Finish(Operation operation, OperationPhase phase, string detail)
    {
        Changed();
        var finished = operation with { Phase = phase, Detail = detail, Finished = DateTime.UtcNow, Progress = null };
        // Logged before it shows as finished, so whoever waits on it (a batch's next step) finds it recorded.
        TryLog(operation.Description, phase switch
        {
            OperationPhase.Done => "done",
            OperationPhase.TimedOut => ActionLogEntry.StoppedWatching,
            _ => $"failed: {detail}",
        });
        Update(finished.Id, phase, detail, finished.Finished);
        if (_leases.TryRemove(operation.Id, out var lease))
        {
            lease.Dispose();
        }
        return finished;
    }

    /// <summary>Polls until the change is done, failed or <paramref name="followFor"/> has passed, then finishes the operation.</summary>
    public async Task<Operation> FollowAsync(Operation operation, Probe probe, TimeSpan? followFor = null)
    {
        var (phase, detail) = await SettleAsync(operation, probe, FollowTimeout ?? followFor ?? DefaultFollow);
        return Finish(operation, phase, detail);
    }

    /// <summary>A change was made through sfx: what's been read of the cluster may be out of date.</summary>
    protected virtual void Changed() => Cache.Changed();

    private Operation Open(string action, string entity, string description, OperationPhase phase, string? detail)
    {
        var logError = TryLog(description, "ok");
        Changed();
        var started = DateTime.UtcNow;
        var operation = new Operation(
            Guid.NewGuid().ToString("N"),
            action,
            Context.Name,
            entity,
            description,
            started,
            phase,
            detail,
            phase == OperationPhase.Done ? started : null,
            LogError: logError);
        lock (_operationsLock)
        {
            _operations.Insert(0, operation);
            if (_operations.Count > KeptOperations)
            {
                _operations.RemoveRange(KeptOperations, _operations.Count - KeptOperations);
            }
        }
        return operation;
    }

    private async Task<(OperationPhase, string)> SettleAsync(Operation operation, Probe probe, TimeSpan limit)
    {
        try
        {
            // Not tied to any request: the operation outlives the one that started it.
            var (phase, detail) = await PollAsync(probe, FirstPoll, limit, d => Update(operation.Id, OperationPhase.Running, d, finished: null), default);
            return phase == OperationPhase.TimedOut ? (phase, $"Didn't finish within {Within(limit)}; check the cluster.") : (phase, detail);
        }
        catch (Exception ex)
        {
            return (OperationPhase.TimedOut, $"Stopped watching: {ex.GetBaseException().Message.TrimEnd('.')}; check the cluster.");
        }
    }

    /// <summary>
    /// Asks <paramref name="probe"/> after <paramref name="first"/>, then every <see cref="PollInterval"/>, until it's done
    /// or failed; <see cref="OperationPhase.TimedOut"/> with the last detail once <paramref name="timeout"/> has passed.
    /// Only <see cref="ClusterQueries.IsTransient"/> failures are asked again; any other is thrown.
    /// </summary>
    /// <param name="running">Each detail while it's still running.</param>
    public async Task<(OperationPhase Phase, string Detail)> PollAsync(
        Probe probe,
        TimeSpan first,
        TimeSpan timeout,
        Action<string> running,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var last = "";
        try
        {
            await Task.Delay(first, limit.Token);
            while (true)
            {
                try
                {
                    var (phase, detail) = await probe(limit.Token);
                    if (phase != OperationPhase.Running)
                    {
                        return (phase, detail);
                    }
                    running(last = detail);
                }
                catch (Exception ex) when (ClusterQueries.IsTransient(ex))
                {
                    // A blip talking to the cluster; the next poll asks again, and the delay below ends it once time is up.
                }
                await Task.Delay(PollInterval, limit.Token);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return (OperationPhase.TimedOut, last);
        }
    }

    /// <summary>"30 minutes", "2 hours", "90 seconds".</summary>
    private static string Within(TimeSpan time) => time switch
    {
        { Ticks: var t } when t % TimeSpan.TicksPerHour == 0 => Catalogue.Count((int)time.TotalHours, "hour"),
        { Ticks: var t } when t % TimeSpan.TicksPerMinute == 0 => Catalogue.Count((int)time.TotalMinutes, "minute"),
        _ => Catalogue.Count((int)Math.Ceiling(time.TotalSeconds), "second"),
    };

    private void Update(string id, OperationPhase phase, string? detail, DateTime? finished, double? progress = null)
    {
        lock (_operationsLock)
        {
            // Gone once 50 newer ones pushed it out.
            var index = _operations.FindIndex(o => o.Id == id);
            if (index >= 0)
            {
                _operations[index] = _operations[index] with { Phase = phase, Detail = detail, Finished = finished, Progress = progress };
            }
        }
    }
}
