using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Falah.Client.Ordering;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-26: «مشكلة الريلود المفاجئ اللي بيحصل كل شوية». The minute check stays; what is on screen changes
/// only where the answer changed - an unchanged list raises nothing, a changed item is the only one replaced.</summary>
public sealed class CollectionSyncTests
{
    private sealed record Item(string Id, int Price);

    private static List<NotifyCollectionChangedEventArgs> Watch(ObservableCollection<Item> list)
    {
        var events = new List<NotifyCollectionChangedEventArgs>();
        list.CollectionChanged += (_, e) => events.Add(e);
        return events;
    }

    private static string Key(Item i) => $"{i.Id}|{i.Price}";

    [Fact]
    public void The_same_answer_changes_nothing_on_screen()
    {
        var a = new Item("a", 1); var b = new Item("b", 2);
        var list = new ObservableCollection<Item> { a, b };
        var events = Watch(list);

        var fresh = CollectionSync.Reuse(list, new[] { new Item("a", 1), new Item("b", 2) }, Key);
        CollectionSync.Sync(list, fresh);

        Assert.Empty(events);
        Assert.Same(a, list[0]);
        Assert.Same(b, list[1]);
    }

    [Fact]
    public void One_changed_item_is_the_only_one_replaced()
    {
        var a = new Item("a", 1); var b = new Item("b", 2); var c = new Item("c", 3);
        var list = new ObservableCollection<Item> { a, b, c };
        var events = Watch(list);

        CollectionSync.Sync(list, CollectionSync.Reuse(list, new[] { new Item("a", 1), new Item("b", 5), new Item("c", 3) }, Key));

        Assert.Equal(new[] { "a|1", "b|5", "c|3" }, list.Select(Key));
        Assert.Same(a, list[0]);
        Assert.Same(c, list[2]);
        Assert.Equal(2, events.Count);   // the old b out, the new b in; a and c untouched
    }

    [Fact]
    public void Added_removed_and_moved_items_end_in_the_answers_order()
    {
        var a = new Item("a", 1); var b = new Item("b", 2); var c = new Item("c", 3);
        var list = new ObservableCollection<Item> { a, b, c };

        CollectionSync.Sync(list, CollectionSync.Reuse(list, new[] { new Item("c", 3), new Item("d", 4), new Item("a", 1) }, Key));

        Assert.Equal(new[] { "c|3", "d|4", "a|1" }, list.Select(Key));
        Assert.Same(c, list[0]);
        Assert.Same(a, list[2]);
    }

    [Fact]
    public void An_empty_answer_empties_the_list_and_a_first_answer_fills_it()
    {
        var list = new ObservableCollection<Item> { new("a", 1) };
        CollectionSync.Sync(list, Array.Empty<Item>());
        Assert.Empty(list);

        CollectionSync.Sync(list, new[] { new Item("x", 9), new Item("y", 8) });
        Assert.Equal(new[] { "x|9", "y|8" }, list.Select(Key));
    }

    [Fact]
    public void Two_items_with_the_same_key_each_keep_one_old_copy()
    {
        var first = new Item("a", 1); var second = new Item("a", 1);
        var list = new ObservableCollection<Item> { first, second };

        var fresh = CollectionSync.Reuse(list, new[] { new Item("a", 1), new Item("a", 1) }, Key);

        Assert.Same(first, fresh[0]);
        Assert.Same(second, fresh[1]);
    }

    [Fact]
    public void A_fingerprint_tells_two_equal_answers_from_a_changed_one()
    {
        Assert.Equal(CollectionSync.Fingerprint(new Item("a", 1)), CollectionSync.Fingerprint(new Item("a", 1)));
        Assert.NotEqual(CollectionSync.Fingerprint(new Item("a", 1)), CollectionSync.Fingerprint(new Item("a", 2)));
    }
}
