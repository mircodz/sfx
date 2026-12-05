using System.Collections.Concurrent;

namespace Sfx.Tui;

/// <summary>
/// Values read in the background when first asked for: null until a read succeeds. A failed read is tried again when
/// next asked for, and a refresh reads finished ones again while still answering with what they last were.
/// </summary>
internal sealed class Lookups<TKey, TValue>(Func<TKey, Task<TValue>> read)
    where TKey : notnull
    where TValue : class
{
    private readonly ConcurrentDictionary<TKey, Task<TValue>> _reads = new();
    private readonly ConcurrentDictionary<TKey, TValue> _known = new();

    public TValue? Get(TKey key)
    {
        var current = _reads.AddOrUpdate(key, read, (k, last) => last.IsFaulted || last.IsCanceled ? read(k) : last);
        if (current.IsCompletedSuccessfully)
        {
            _known[key] = current.Result;
        }
        return _known.GetValueOrDefault(key);
    }

    /// <summary>Reads the finished ones again when next asked for; reads still under way carry on.</summary>
    public void Refresh()
    {
        foreach (var (key, read) in _reads)
        {
            if (read.IsCompleted)
            {
                _reads.TryRemove(KeyValuePair.Create(key, read));
            }
        }
    }

    /// <summary>Forgets everything, e.g. once an action may have changed what was read.</summary>
    public void Forget()
    {
        _reads.Clear();
        _known.Clear();
    }
}
