namespace LRU.Helpers;

internal class LinkedNode<TKey, TValue>(TKey key, TValue value)
{
    public LinkedNode<TKey, TValue>? Next { get; set; }
    public LinkedNode<TKey, TValue>? Prev { get; set; }
    public TKey Key { get; } = key;
    public TValue Value { get; set; } = value;
    public bool IsRemoved { get; set; }
}