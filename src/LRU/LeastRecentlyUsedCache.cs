/*
 * This is a thread safe caching strategy implementation of Least Recently Used (LRU).
 * It defines the policy to evict elements from the cache to make room for new elements when the cache is full,
 * meaning it discards the least recently used items first.
 */

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LRU.Helpers;

namespace LRU;

/// <summary>
/// A dictionary with a maximum number of items, which removes the least recently used item to make room for a new one.
/// Reading an item with <see cref="TryGetValue"/> or the indexer, or writing it, marks it as the most recently used.
/// </summary>
/// <typeparam name="TKey">The type of the keys.</typeparam>
/// <typeparam name="TValue">The type of the values.</typeparam>
public class LeastRecentlyUsedCache<TKey, TValue> : IDictionary<TKey, TValue>
{
    private readonly int _capacity;
    private readonly IDictionary<TKey, LinkedNode<TKey, TValue>> _cacheValue;
    private readonly object _lockObj = new();
    private LinkedNode<TKey, TValue> _head;
    private LinkedNode<TKey, TValue> _tail;

    /// <summary>
    /// Creates an empty cache.
    /// </summary>
    /// <param name="capacity">The maximum number of items. Adding a new key to a full cache removes the least recently used item.</param>
    /// <param name="concurrencyLevel">The estimated number of threads that will update the cache concurrently.
    /// When it is 0 or less, the maximum number of thread pool threads is used.</param>
    /// <exception cref="ArgumentException"><paramref name="capacity"/> is 0 or less.</exception>
    public LeastRecentlyUsedCache(int capacity, int concurrencyLevel = 0)
    {
        if (concurrencyLevel <= 0)
        {
            ThreadPool.GetMaxThreads(out concurrencyLevel, out _);
        }

        _capacity = capacity > 0
            ? capacity
            : throw new ArgumentException("Must be greater than 0.", nameof(capacity));
        _cacheValue = new ConcurrentDictionary<TKey, LinkedNode<TKey, TValue>>(concurrencyLevel, _capacity);
        _head = null;
        _tail = null;
        Count = 0;
    }
        
    #region IDictionary Implementations

    /// <inheritdoc />
    public int Count { get; private set; }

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
    public bool TryGetValue(TKey key, out TValue value)
    {
        value = default;

        if (!_cacheValue.TryGetValue(key, out var entry))
        {
            return false;
        }

        MoveToHead(entry);

        lock (entry)
        {
            value = entry.Value;
        }

        return true;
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
            _cacheValue.Clear();
            _head = null;
            _tail = null;
            Count = 0;
        }
    }

    /// <summary>
    /// Gets or sets the value of a key and marks it as the most recently used.
    /// Getting a key that is not in the cache returns the default value, instead of throwing.
    /// </summary>
    /// <param name="key">The key.</param>
    public TValue this[TKey key]
    {
        get => TryGetValue(key, out var value) ? value : default;
        set => Put(key, value);
    }

    /// <inheritdoc />
    public ICollection<TKey> Keys => _cacheValue.Keys;

    /// <inheritdoc />
    public ICollection<TValue> Values => _cacheValue.Values.Select(x => x.Value).ToList();

    /// <summary>
    /// Checks whether the cache has the key with the given value, without marking it as used.
    /// </summary>
    /// <param name="item">The key and value to find.</param>
    /// <returns><c>true</c> if both match, otherwise <c>false</c>.</returns>
    public bool Contains(KeyValuePair<TKey, TValue> item) =>
        _cacheValue.TryGetValue(item.Key, out var obj) && obj.Value.Equals(item.Value);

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

        if (array.Length - arrayIndex < Count)
        {
            throw new ArgumentException("Not enough elements after arrayIndex in the destination array.");
        }

        lock (_lockObj)
        {
            var index = 0;
            foreach (var keyValuePair in _cacheValue)
            {
                array[arrayIndex + index++] =
                    new KeyValuePair<TKey, TValue>(keyValuePair.Key, keyValuePair.Value.Value);
            }
        }
    }

    /// <summary>
    /// Enumerates the items, in no particular order and without marking them as used.
    /// </summary>
    /// <returns>An enumerator over the items.</returns>
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() =>
        _cacheValue.Select(x => new KeyValuePair<TKey, TValue>(x.Key, x.Value.Value)).GetEnumerator();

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

    IEnumerator IEnumerable.GetEnumerator()
    {
        lock (_lockObj)
        {
            return _cacheValue.GetEnumerator();
        }
    }

    #endregion

    #region Private Methods
        
    private void MoveToHead(LinkedNode<TKey, TValue> entry)
    {
        if (entry == _head)
        {
            return;
        }

        lock (_lockObj)
        {
            RemoveFromLink(entry);
            AddToHead(entry);
        }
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
    }

    private void Put(TKey key, TValue value)
    {
        if (!_cacheValue.TryGetValue(key, out var entry))
        {
            lock (_lockObj)
            {
                if (!_cacheValue.TryGetValue(key, out entry))
                {
                    if (IsFull)
                    {
                        entry = _tail;
                        _cacheValue.Remove(_tail.Key);

                        entry.Key = key;
                        entry.Value = value;
                    }
                    else
                    {
                        ++Count;
                        entry = new LinkedNode<TKey, TValue>
                        {
                            Key = key,
                            Value = value
                        };
                    }

                    _cacheValue.Add(key, entry);
                }
            }
        }
        else
        {
            lock (entry)
            {
                entry.Value = value;
            }
        }

        MoveToHead(entry);

        _tail ??= _head;
    }

    private bool RemoveByKey(TKey key)
    {
        if (!_cacheValue.TryGetValue(key, out var entry))
        {
            return false;
        }

        lock (_lockObj)
        {
            RemoveFromLink(entry);
            _cacheValue.Remove(entry.Key);
            --Count;
        }

        return true;
    }

    private bool IsFull => Count == _capacity;

    #endregion
}
