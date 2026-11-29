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
    private static readonly TimeSpan FollowTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FirstPoll = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly Lock _logLock = new();
    private readonly Lock _operationsLock = new();
    private readonly List<Operation> _operations = [];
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
    public Operation Track(string action, string entity, string description, Probe? probe)
    {
        if (probe is null)
        {
            return Open(action, entity, description, OperationPhase.Done, "Requested.");
        }
        var operation = Begin(action, entity, description);
        _ = Task.Run(() => FollowAsync(operation, probe));
        return operation;
    }

    /// <summary>
    /// Logs a change as requested and lists it as running, for one the caller drives itself (an upload) with
    /// <see cref="Progress"/> and then <see cref="FollowAsync"/> or <see cref="Finish"/>.
    /// </summary>
    public Operation Begin(string action, string entity, string description, string? detail = null) =>
        Open(action, entity, description, OperationPhase.Running, detail);

    /// <summary>How far a running operation is; <paramref name="progress"/> null once it can't be counted.</summary>
    public void Progress(Operation operation, string detail, double? progress) => Update(operation.Id, OperationPhase.Running, detail, null, progress);

    /// <summary>Ends an operation and logs how it ended.</summary>
    public void Finish(Operation operation, OperationPhase phase, string detail)
    {
        Changed();
        Update(operation.Id, phase, detail, DateTime.UtcNow);
        TryLog(operation.Description, phase == OperationPhase.Done ? "done" : $"failed: {detail}");
    }

    /// <summary>Polls until the change is done, failed or 30 minutes have passed, then finishes the operation.</summary>
    public async Task FollowAsync(Operation operation, Probe probe)
    {
        var (phase, detail) = await SettleAsync(operation, probe);
        Finish(operation, phase, detail);
    }

    /// <summary>What the front end caches about the cluster is out of date.</summary>
    protected virtual void Changed()
    {
    }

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

    private async Task<(OperationPhase, string)> SettleAsync(Operation operation, Probe probe)
    {
        // Not tied to any request: the operation outlives the one that started it.
        using var timeout = new CancellationTokenSource(FollowTimeout);
        try
        {
            await Task.Delay(FirstPoll, timeout.Token);
            while (true)
            {
                try
                {
                    var (phase, detail) = await probe(timeout.Token);
                    if (phase != OperationPhase.Running)
                    {
                        return (phase, detail);
                    }
                    Update(operation.Id, phase, detail, finished: null);
                }
                catch (Exception) when (!timeout.IsCancellationRequested)
                {
                    // A blip talking to the cluster; the next poll asks again.
                }
                await Task.Delay(PollInterval, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return (OperationPhase.TimedOut, $"Didn't finish within {FollowTimeout.TotalMinutes:0} minutes; check the cluster.");
        }
    }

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
