using Soenneker.Atomics.ValueBools;
using Soenneker.Dictionaries.Concurrent.AutoClearing.Abstract;
using Soenneker.Extensions.ValueTask;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Dictionaries.Concurrent.AutoClearing;

/// <inheritdoc cref="IAutoClearingConcurrentDictionary{TKey, TValue}"/>
public sealed class AutoClearingConcurrentDictionary<TKey, TValue> : IAutoClearingConcurrentDictionary<TKey, TValue> where TKey : notnull
{
    private const int _defaultCapacity = 31;
    private ConcurrentDictionary<TKey, TValue>? _dict;

    private readonly Timer _timer;
    private readonly IEqualityComparer<TKey>? _comparer;
    private readonly int _concurrencyLevel;
    private readonly int _capacity;

    private ValueAtomicBool _ticking;
    private ValueAtomicBool _disposed;
    private ValueAtomicBool _dirty;

    // Static callback avoids per-tick allocations
    private static readonly TimerCallback _sTimerCb = static state => ((AutoClearingConcurrentDictionary<TKey, TValue>)state!).Tick();

    public AutoClearingConcurrentDictionary(TimeSpan clearInterval, int concurrencyLevel = 0, int capacity = _defaultCapacity,
        IEqualityComparer<TKey>? comparer = null)
    {
        if (clearInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(clearInterval));

        _concurrencyLevel = concurrencyLevel > 0 ? concurrencyLevel : Environment.ProcessorCount;
        _capacity = capacity > 0 ? capacity : _defaultCapacity;
        _comparer = comparer;

        _timer = new Timer(_sTimerCb, this, clearInterval, clearInterval);
    }

    private void MarkDirty()
    {
        // Hot reads through GetOrAdd should not contend on a shared cache line.
        if (!_dirty.Value)
            _dirty.TrySetTrue();
    }

    private void Tick()
    {
        if (_disposed.Value)
            return;

        if (!_ticking.TrySetTrue())
            return;

        try
        {
            if (!_dirty.TrySetFalse())
                return;

            Volatile.Write(ref _dict, null);
        }
        finally
        {
            _ticking.TrySetFalse();
        }
    }

    public void Clear()
    {
        ThrowIfDisposed();

        while (!_ticking.TrySetTrue())
        {
            ThrowIfDisposed();
            Thread.Yield();
        }

        try
        {
            _dirty.TrySetFalse();
            Volatile.Write(ref _dict, null);
        }
        finally
        {
            _ticking.TrySetFalse();
        }
    }

    public bool TryAdd(TKey key, TValue value)
    {
        while (true)
        {
            ThrowIfDisposed();
            ConcurrentDictionary<TKey, TValue> dict = Volatile.Read(ref _dict) ?? InitializeDictionary();
            bool added = dict.TryAdd(key, value);

            if (!ReferenceEquals(dict, Volatile.Read(ref _dict)))
                continue;

            if (added)
                MarkDirty();

            return added;
        }
    }

    public TValue GetOrAdd(TKey key, Func<TKey, TValue> valueFactory)
    {
        while (true)
        {
            ThrowIfDisposed();
            ConcurrentDictionary<TKey, TValue> dict = Volatile.Read(ref _dict) ?? InitializeDictionary();
            TValue value = dict.GetOrAdd(key, valueFactory);

            if (!ReferenceEquals(dict, Volatile.Read(ref _dict)))
                continue;

            MarkDirty();
            return value;
        }
    }

    public TValue GetOrAdd(TKey key, TValue value)
    {
        while (true)
        {
            ThrowIfDisposed();
            ConcurrentDictionary<TKey, TValue> dict = Volatile.Read(ref _dict) ?? InitializeDictionary();
            TValue result = dict.GetOrAdd(key, value);

            if (!ReferenceEquals(dict, Volatile.Read(ref _dict)))
                continue;

            MarkDirty();
            return result;
        }
    }

    public TValue AddOrUpdate(TKey key, Func<TKey, TValue> addFactory, Func<TKey, TValue, TValue> updateFactory)
    {
        while (true)
        {
            ThrowIfDisposed();
            ConcurrentDictionary<TKey, TValue> dict = Volatile.Read(ref _dict) ?? InitializeDictionary();
            TValue value = dict.AddOrUpdate(key, addFactory, updateFactory);

            if (!ReferenceEquals(dict, Volatile.Read(ref _dict)))
                continue;

            MarkDirty();
            return value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        while (true)
        {
            ThrowIfDisposed();
            ConcurrentDictionary<TKey, TValue>? dict = Volatile.Read(ref _dict);
            if (dict is null)
            {
                ArgumentNullException.ThrowIfNull(key);
                value = default;
                return false;
            }

            bool found = dict.TryGetValue(key, out value);

            if (ReferenceEquals(dict, Volatile.Read(ref _dict)))
                return found;
        }
    }

    public bool TryRemove(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        while (true)
        {
            ThrowIfDisposed();
            ConcurrentDictionary<TKey, TValue>? dict = Volatile.Read(ref _dict);
            if (dict is null)
            {
                ArgumentNullException.ThrowIfNull(key);
                value = default;
                return false;
            }

            bool removed = dict.TryRemove(key, out value);

            if (!ReferenceEquals(dict, Volatile.Read(ref _dict)))
                continue;

            if (removed)
                MarkDirty();

            return removed;
        }
    }

    public bool ContainsKey(TKey key) => TryGetValue(key, out _);

    public int Count
    {
        get
        {
            ThrowIfDisposed();
            return Volatile.Read(ref _dict)?.Count ?? 0;
        }
    }

    public IEnumerable<KeyValuePair<TKey, TValue>> Items
    {
        get
        {
            ThrowIfDisposed();
            // Items is a live view of this generation, even when initially empty.
            return Volatile.Read(ref _dict) ?? InitializeDictionary();
        }
    }

    public KeyValuePair<TKey, TValue>[] ToArray()
    {
        ThrowIfDisposed();
        return Volatile.Read(ref _dict)?.ToArray() ?? Array.Empty<KeyValuePair<TKey, TValue>>();
    }

    // Share the clear gate so concurrent first writers only allocate one table.
    private ConcurrentDictionary<TKey, TValue> InitializeDictionary()
    {
        var spin = new SpinWait();
        while (!_ticking.TrySetTrue())
        {
            if (Volatile.Read(ref _dict) is { } existing)
                return existing;

            spin.SpinOnce();
        }

        try
        {
            ThrowIfDisposed();
            if (_dict is not null)
                return _dict;

            var dict = new ConcurrentDictionary<TKey, TValue>(_concurrencyLevel, _capacity, _comparer);
            Volatile.Write(ref _dict, dict);
            return dict;
        }
        finally
        {
            _ticking.TrySetFalse();
        }
    }

    private void ReleaseDictionary()
    {
        var spin = new SpinWait();
        while (!_ticking.TrySetTrue())
            spin.SpinOnce();

        ConcurrentDictionary<TKey, TValue>? dict = Interlocked.Exchange(ref _dict, null);
        _ticking.TrySetFalse();
        dict?.Clear();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed.Value)
            throw new ObjectDisposedException(nameof(AutoClearingConcurrentDictionary<TKey, TValue>));
    }

    /// <summary>
    /// Releases resources used by the current instance.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed.TrySetTrue())
            return;

        _timer.Dispose();
        ReleaseDictionary();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed.TrySetTrue())
            return;

        await _timer.DisposeAsync()
                    .NoSync();
        ReleaseDictionary();
    }
}
