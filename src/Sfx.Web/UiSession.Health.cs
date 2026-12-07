using Sfx.Core;

namespace Sfx.Web;

public sealed partial class UiSession
{
    private static readonly TimeSpan ReasonTimeout = TimeSpan.FromSeconds(30);

    // Shared across requests, so tabs polling at once still ask the cluster at most this many at a time.
    private readonly SemaphoreSlim _reasonGate = new(8);

    /// <summary>Why each entity is unhealthy, by id, asked again as soon as its health changes; ones whose reason can't be had are left out.</summary>
    internal async Task<IReadOnlyDictionary<string, string>> GetReasonsAsync(
        string kind,
        IEnumerable<(string Id, string Health)> entities,
        CancellationToken cancellationToken)
    {
        var pending = entities.DistinctBy(e => e.Id)
            .Select(e => (e.Id, Reason: Cache.GetAsync(
                Freshness.Health,
                ReasonKey(kind, e.Id, e.Health),
                ct => FetchReasonAsync(kind, e.Id, ct),
                cancellationToken)))
            .ToList();
        var reasons = new Dictionary<string, string>();
        foreach (var (id, reason) in pending)
        {
            try
            {
                if (await reason is { } text)
                {
                    reasons[id] = text;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }
        return reasons;
    }

    /// <summary>Keyed by health too, so an entity going from warning to error isn't explained by its old reason.</summary>
    internal static string ReasonKey(string kind, string id, string health) => $"{kind}\n{id}\n{health}";

    private async Task<string?> FetchReasonAsync(string kind, string id, CancellationToken cancellationToken)
    {
        await _reasonGate.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ReasonTimeout);
            return await HealthReasons.FetchAsync(Queries.Client, kind, id, timeout.Token);
        }
        finally
        {
            _reasonGate.Release();
        }
    }
}
