# LRU

A thread-safe Least Recently Used (LRU) cache for C#. When the cache is full, it removes the item that has not been used for the longest time to make room for the new one.

`LeastRecentlyUsedCache<TKey, TValue>` implements `IDictionary<TKey, TValue>`, so you can use it like any other dictionary.

## Installation 🚀

```shell
dotnet add package LRU
```

## How to use it 🛠️

```csharp
using LRU;
```

```csharp
public record Client(int Id, string Name);
```

```csharp
var cache = new LeastRecentlyUsedCache<int, Client>(capacity: 3);

cache.Add(1, new Client(1, "client 1"));
cache.Add(2, new Client(2, "client 2"));
cache.Add(3, new Client(3, "client 3"));

// Reading client 1 marks it as the most recently used, so client 2 is now the oldest
cache.TryGetValue(1, out _);

// The cache is full, so client 2 is removed
cache.Add(4, new Client(4, "client 4"));

Console.WriteLine(cache.TryGetValue(1, out var client)); // True
Console.WriteLine(cache.ContainsKey(2)); // False
```

## Differences from `Dictionary` 📌

- `Add` replaces the value when the key already exists, instead of throwing.
- The indexer returns the default value when the key does not exist, instead of throwing.
- `TryGetValue`, the indexer and `Add` mark the item as the most recently used. `ContainsKey`, `Contains` and enumeration do not.
- Items are enumerated in no particular order, not by last use.

## Compatibility 🧩

The package targets .NET Standard 2.1, so it works with .NET Core 3.0 and later, including all current .NET versions. It has no runtime dependencies.

## Feedback 💬

The source code is on [GitHub](https://github.com/ricardotondello/LRU). Found a bug or have an idea? Please [open an issue](https://github.com/ricardotondello/LRU/issues).
