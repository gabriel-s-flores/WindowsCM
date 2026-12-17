// SPDX-License-Identifier: GPL-3.0-or-later
using WindowsCM.Core.History;

namespace WindowsCM.Core.Tests.History;

// Verifies the read-through in-memory snapshot cache in SqliteHistoryStore
// stays strictly consistent across every mutation and filter combination.
public sealed class HistoryCacheTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void EmptyQuerySearch_ReusesCachedSnapshot_UntilMutated()
    {
        using var store = new SqliteHistoryStore("Data Source=:memory:");
        store.AddOrUpdate(new ClipboardItem(ItemKind.Text, "first", false, null, T0, null, null));
        store.AddOrUpdate(new ClipboardItem(ItemKind.Link, "https://example.com", true, "blue", T0.AddSeconds(1), null, "Example"));

        var first = store.Search("");
        var second = store.Search("");

        Assert.Same(first, second);
        Assert.Equal(2, first.Count);
        Assert.True(first[0].Pinned);

        // Filtered empty-query searches use the same snapshot accurately.
        Assert.Single(store.Search("", pinned: true));
        Assert.Single(store.Search("", excludePinned: true));
        Assert.Single(store.Search("", kind: ItemKind.Link));
        Assert.Single(store.Search("", tag: "blue"));
        Assert.Single(store.Search("", excludeTagged: true));
    }

    [Fact]
    public void EveryMutation_InvalidatesCachedSnapshotAndLookups()
    {
        using var store = new SqliteHistoryStore("Data Source=:memory:");
        var a = store.AddOrUpdate(new ClipboardItem(ItemKind.Text, "alpha", false, null, T0, null, null));
        var b = store.AddOrUpdate(new ClipboardItem(ItemKind.Image, "file:///c:/a.png", false, null, T0.AddSeconds(1), null, null));

        // Prime all caches
        var snap1 = store.Search("");
        Assert.Equal(b.Id, store.GetLatest()!.Id);
        Assert.Equal("alpha", store.GetById(a.Id)!.Content);
        Assert.Single(store.ImageContents());

        // SetTitle
        store.SetTitle(a.Id, "Renamed");
        var snap2 = store.Search("");
        Assert.NotSame(snap1, snap2);
        Assert.Equal("Renamed", store.GetById(a.Id)!.Title);

        // SetPinned
        store.SetPinned(a.Id, true);
        Assert.True(store.Search("")[0].Pinned);
        Assert.Equal(a.Id, store.Search("")[0].Id);

        // SetTag
        store.SetTag(a.Id, "red");
        Assert.Equal("red", store.GetById(a.Id)!.Tag);
        Assert.Single(store.Search("", tag: "red"));

        // SetMetadata & SetMetadataAndTitle
        store.SetMetadata(a.Id, "{\"k\":1}");
        Assert.Equal("{\"k\":1}", store.GetById(a.Id)!.MetadataJson);
        store.SetMetadataAndTitle(a.Id, "{\"k\":2}", "MetaTitle");
        Assert.Equal("MetaTitle", store.GetById(a.Id)!.Title);

        // RefreshDate makes a latest
        store.RefreshDate(a.Id, T0.AddMinutes(5));
        Assert.Equal(a.Id, store.GetLatest()!.Id);

        // TryUpdateContent
        Assert.Equal(-1, store.TryUpdateContent(a.Id, ItemKind.Code, "var x = 1;"));
        Assert.Equal(ItemKind.Code, store.GetById(a.Id)!.Kind);
        Assert.Equal("var x = 1;", store.GetById(a.Id)!.Content);

        // Delete
        Assert.True(store.Delete(b.Id));
        Assert.Null(store.GetById(b.Id));
        Assert.Empty(store.ImageContents());

        // Add + Evict (a is pinned/protected, so two unprotected items with maxCount=1 evicts one)
        store.AddOrUpdate(new ClipboardItem(ItemKind.Text, "old-unprotected", false, null, T0.AddHours(-2), null, null));
        store.AddOrUpdate(new ClipboardItem(ItemKind.Text, "newer-unprotected", false, null, T0.AddHours(-1), null, null));
        Assert.Equal(3, store.Search("").Count);
        Assert.Equal(1, store.Evict(maxCount: 1, maxAgeMinutes: 0, utcNow: T0.AddMinutes(10), protectPinned: true, protectTagged: true));
        Assert.Equal(2, store.Search("").Count);

        // Clear
        Assert.Equal(2, store.Clear(keepProtected: false));
        Assert.Empty(store.Search(""));
        Assert.Null(store.GetLatest());
    }
}
