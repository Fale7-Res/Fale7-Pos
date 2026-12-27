using System.Text.Json;

namespace Falah.Client.Ordering;

/// <summary>
/// Owner, 2026-12-26: «مشكلة الريلود المفاجئ اللي بيحصل كل شوية». The menu (every minute) and the waiting list (every 30 s) are
/// still asked again; a list on screen is brought to the new answer in place - an item whose answer did not change keeps its
/// object, so the screen does not clear, jump or redraw it.
/// </summary>
public static class CollectionSync
{
    /// <summary>What a server answer says, as one string: two equal answers give the same string.</summary>
    public static string Fingerprint(object? value) => JsonSerializer.Serialize(value);

    /// <summary>The fresh list with each item replaced by the item already on screen that has the same key (each one used once).</summary>
    public static IReadOnlyList<T> Reuse<T>(IEnumerable<T> current, IEnumerable<T> fresh, Func<T, string> key) where T : class
    {
        var waiting = new Dictionary<string, Queue<T>>(StringComparer.Ordinal);
        foreach (var item in current)
        {
            var k = key(item);
            if (!waiting.TryGetValue(k, out var q)) waiting[k] = q = new Queue<T>();
            q.Enqueue(item);
        }
        return fresh.Select(item => waiting.TryGetValue(key(item), out var q) && q.Count > 0 ? q.Dequeue() : item).ToList();
    }

    /// <summary>Owner, 2026-12-27: «لو السعر اتغير يختفي و يتحط الجديد». The fresh list with each item replaced by the item already on
    /// screen that has the same key (each one used once); <paramref name="update"/> brings that item to its fresh copy in place, so the
    /// screen keeps the item and changes only what changed on it.</summary>
    public static IReadOnlyList<T> Refresh<T>(IEnumerable<T> current, IEnumerable<T> fresh, Func<T, string> key, Action<T, T> update) where T : class
    {
        var waiting = new Dictionary<string, Queue<T>>(StringComparer.Ordinal);
        foreach (var item in current)
        {
            var k = key(item);
            if (!waiting.TryGetValue(k, out var q)) waiting[k] = q = new Queue<T>();
            q.Enqueue(item);
        }
        return fresh.Select(item =>
        {
            if (!waiting.TryGetValue(key(item), out var q) || q.Count == 0) return item;
            var kept = q.Dequeue();
            update(kept, item);
            return kept;
        }).ToList();
    }

    /// <summary>Brings <paramref name="target"/> to <paramref name="fresh"/> (compared by object): items already in place are not touched.</summary>
    public static void Sync<T>(IList<T> target, IReadOnlyList<T> fresh) where T : class
    {
        for (var i = 0; i < fresh.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], fresh[i])) continue;
            var later = -1;
            for (var j = i + 1; j < target.Count; j++)
                if (ReferenceEquals(target[j], fresh[i])) { later = j; break; }
            if (later >= 0)
                for (var n = later - i; n > 0; n--) target.RemoveAt(i);
            else
                target.Insert(i, fresh[i]);
        }
        while (target.Count > fresh.Count) target.RemoveAt(target.Count - 1);
    }
}
