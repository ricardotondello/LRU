/*
 * This is a thread safe caching strategy implementation of Least Recently Used (LRU).
 * It defines the policy to evict elements from the cache to make room for new elements when the cache is full,
 * meaning it discards the least recently used items first.
 */

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using LRU.Helpers;

namespace LRU;

/// <summary>
/// A dictionary with a maximum number of items, which removes the least recently used item to make room for a new one.
/// Reading an item with <see cref="TryGetValue"/> or the indexer, or writing it, marks it as the most recently used.
/// All members are thread-safe.
/// </summary>
/// <remarks>
/// The LINQ methods <c>ToList</c> and <c>ToArray</c> read the count and copy the items in two steps, so they can throw while
/// another thread adds items. Use <c>foreach</c>, <see cref="Keys"/> or <see cref="Values"/> instead, which read a copy.
/// </remarks>
/// <typeparam name="TKey">The type of the keys.</typeparam>
/// <typeparam name="TValue">The type of the values.</typeparam>
public class LeastRecentlyUsedCache<TKey, TValue> : IDictionary<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private const int MaxInitialSize = 1_000_000;

    // Values of these types are always read whole, so reading them does not need the lock
    private static readonly bool IsValueReadAtomic =
        !typeof(TValue).IsValueType ||
        Type.GetTypeCode(typeof(TValue)) is (>= TypeCode.Boolean and <= TypeCode.UInt32) or TypeCode.Single;

    // Can be read without the lock, but is only changed while holding it, together with the linked list
    private readonly ConcurrentDictionary<TKey, LinkedNode<TKey, TValue>> _cacheValue;
    private readonly object _lockObj = new();

    private volatile LinkedNode<TKey, TValue>? _head;
    private LinkedNode<TKey, TValue>? _tail;
    private volatile int _count;

    /// <summary>
    /// Creates an empty cache.
    /// </summary>
    /// <param name="capacity">The maximum number of items. Adding a new key to a full cache removes the least recently used item.</param>
    /// <param name="concurrencyLevel">Not used. It is kept for compatibility with earlier versions.</param>
    /// <exception cref="ArgumentException"><paramref name="capacity"/> is 0 or less.</exception>
    public LeastRecentlyUsedCache(int capacity, int concurrencyLevel = 0)
    {
        _capacity = capacity > 0
            ? capacity
            : throw new ArgumentException("Must be greater than 0.", nameof(capacity));

        // The level is 1 because only one thread at a time changes the dictionary.
        // The extra space keeps hash collisions rare, which makes every lookup faster.
        var initialSize = (int)Math.Min(_capacity * 2L, MaxInitialSize);
        _cacheValue = new ConcurrentDictionary<TKey, LinkedNode<TKey, TValue>>(1, Math.Max(initialSize, _capacity));
    }
        
    #region IDictionary Implementations

    /// <inheritdoc />
    public int Count => _count;

    /// <summary>
    /// Always <c>false</c>.
    /// </summary>
    public bool IsReadOnly => false;

    /// <summary>
    /// Gets the value of a key and marks it as the most recently used.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value, or the default value when the key is not in the cache.</param>
    /// <returns><c>true</c> if the key is in the cache, otherwise <c>false</c>.</returns>
#pragma warning disable CS8767 // IDictionary has no nullability annotations in .NET Standard 2.1
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
#pragma warning restore CS8767
    {
        if (!_cacheValue.TryGetValue(key, out var entry))
        {
            value = default;
            return false;
        }

        // The most recently used item is already in its place
        if (IsValueReadAtomic && _head == entry)
        {
            value = entry.Value;
            return true;
        }

        lock (_lockObj)
        {
            // Another thread may have removed the item since the lookup
            if (!entry.IsRemoved)
            {
                MoveToHead(entry);
            }

            value = entry.Value;
            return true;
        }
    }

    /// <summary>
    /// Adds a value. Unlike other dictionaries, it replaces the value when the key already exists, instead of throwing.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    public void Add(TKey key, TValue value) => Put(key, value);

    /// <summary>
    /// Adds an item, replacing the value when the key already exists.
    /// </summary>
    /// <param name="item">The key and value.</param>
    public void Add(KeyValuePair<TKey, TValue> item) => Put(item.Key, item.Value);

    /// <inheritdoc />
    public void Clear()
    {
        lock (_lockObj)
        {
            // Other threads may be about to use an item they already looked up
            for (var entry = _head; entry != null; entry = entry.Next)
            {
                entry.IsRemoved = true;
            }

            _cacheValue.Clear();
            _count = 0;
            _head = null;
            _tail = null;
        }
    }

    /// <summary>
    /// Gets or sets the value of a key and marks it as the most recently used.
    /// Getting a key that is not in the cache returns the default value, instead of throwing.
    /// </summary>
    /// <param name="key">The key.</param>
    public TValue this[TKey key]
    {
        [return: MaybeNull]
        get => TryGetValue(key, out var value) ? value : default!;
        set => Put(key, value);
    }

    /// <summary>
    /// A copy of the keys at the time of the call.
    /// </summary>
    public ICollection<TKey> Keys
    {
        get
        {
            lock (_lockObj)
            {
                return _cacheValue.Keys.ToList().AsReadOnly();
            }
        }
    }

    /// <summary>
    /// A copy of the values at the time of the call.
    /// </summary>
    [SuppressMessage("Major Code Smell", "S2365:Properties should not make collection or array copies",
        Justification = "IDictionary requires a property, and the copy is what makes reading it thread-safe.")]
    public ICollection<TValue> Values
    {
        get
        {
            lock (_lockObj)
            {
                return _cacheValue.Values.Select(x => x.Value).ToList();
            }
        }
    }

    /// <summary>
    /// Checks whether the cache has the key with the given value, without marking it as used.
    /// </summary>
    /// <param name="item">The key and value to find.</param>
    /// <returns><c>true</c> if both match, otherwise <c>false</c>.</returns>
    public bool Contains(KeyValuePair<TKey, TValue> item)
    {
        if (!_cacheValue.TryGetValue(item.Key, out var entry))
        {
            return false;
        }

        TValue value;
        if (IsValueReadAtomic)
        {
            value = entry.Value;
        }
        else
        {
            lock (_lockObj)
            {
                value = entry.Value;
            }
        }

        return EqualityComparer<TValue>.Default.Equals(value, item.Value);
    }

    /// <summary>
    /// Checks whether the cache has the key, without marking it as used.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns><c>true</c> if the key is in the cache, otherwise <c>false</c>.</returns>
    public bool ContainsKey(TKey key) => _cacheValue.ContainsKey(key);

    /// <inheritdoc />
    public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex)
    {
        if (array == null)
        {
            throw new ArgumentNullException(nameof(array));
        }

        if (arrayIndex < 0 || arrayIndex > array.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(arrayIndex));
        }

        lock (_lockObj)
        {
            if (array.Length - arrayIndex < _count)
            {
                throw new ArgumentException("Not enough elements after arrayIndex in the destination array.");
            }

            var index = 0;
            foreach (var keyValuePair in _cacheValue)
            {
                array[arrayIndex + index++] =
                    new KeyValuePair<TKey, TValue>(keyValuePair.Key, keyValuePair.Value.Value);
            }
        }
    }

    /// <summary>
    /// Enumerates a copy of the items at the time of the call, in no particular order and without marking them as used.
    /// </summary>
    /// <returns>An enumerator over the items.</returns>
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
    {
        List<KeyValuePair<TKey, TValue>> items;
        lock (_lockObj)
        {
            items = _cacheValue.Select(x => new KeyValuePair<TKey, TValue>(x.Key, x.Value.Value)).ToList();
        }

        return items.GetEnumerator();
    }

    /// <summary>
    /// Removes a key.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns><c>true</c> if the key was in the cache, otherwise <c>false</c>.</returns>
    public bool Remove(TKey key) => RemoveByKey(key);

    /// <summary>
    /// Removes the key of the item. The value is not compared.
    /// </summary>
    /// <param name="item">The item whose key is removed.</param>
    /// <returns><c>true</c> if the key was in the cache, otherwise <c>false</c>.</returns>
    public bool Remove(KeyValuePair<TKey, TValue> item) => RemoveByKey(item.Key);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    #endregion

    #region Private Methods

    // Except for Put and RemoveByKey, which take the lock, these must be called while holding it

    private void MoveToHead(LinkedNode<TKey, TValue> entry)
    {
        if (entry == _head)
        {
            return;
        }

        RemoveFromLink(entry);
        AddToHead(entry);
    }

    private void RemoveFromLink(LinkedNode<TKey, TValue> entry)
    {
        var next = entry.Next;
        var prev = entry.Prev;

        if (null != next)
        {
            next.Prev = entry.Prev;
        }

        if (null != prev)
        {
            prev.Next = entry.Next;
        }

        if (_head == entry)
        {
            _head = next;
        }

        if (_tail == entry)
        {
            _tail = prev;
        }
    }

    private void AddToHead(LinkedNode<TKey, TValue> entry)
    {
        entry.Prev = null;
        entry.Next = _head;

        if (null != _head)
        {
            _head.Prev = entry;
        }

        _head = entry;
        _tail ??= entry;
    }

    private void Put(TKey key, TValue value)
    {
        // Looking up and allocating before taking the lock keeps the time spent holding it short
        if (_cacheValue.TryGetValue(key, out var entry))
        {
            lock (_lockObj)
            {
                if (!entry.IsRemoved)
                {
                    Update(entry, value);
                    return;
                }
            }
        }

        var newEntry = new LinkedNode<TKey, TValue>(key, value);
        lock (_lockObj)
        {
            // Another thread may have added the key since the lookup
            if (!_cacheValue.TryAdd(key, newEntry))
            {
                Update(_cacheValue[key], value);
                return;
            }

            if (_count == _capacity)
            {
                RemoveEntry(_tail!); // The capacity is at least 1, so a full cache always has a tail
            }

            AddToHead(newEntry);
            _count++;
        }
    }

    private void Update(LinkedNode<TKey, TValue> entry, TValue value)
    {
        entry.Value = value;
        MoveToHead(entry);
    }

    private void RemoveEntry(LinkedNode<TKey, TValue> entry)
    {
        _cacheValue.TryRemove(entry.Key, out _);
        RemoveFromLink(entry);
        entry.IsRemoved = true;
        _count--;
    }

    private bool RemoveByKey(TKey key)
    {
        if (!_cacheValue.ContainsKey(key))
        {
            return false;
        }

        lock (_lockObj)
        {
            if (!_cacheValue.TryGetValue(key, out var entry))
            {
                return false;
            }

            RemoveEntry(entry);
            return true;
        }
    }

    #endregion
}
