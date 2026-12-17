// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Windows.Controls;
using WindowsCM.Core.History;

namespace WindowsCM.App;

// Synchronizes a ListBox's bound ObservableCollection<ClipboardItem> with the
// latest model snapshot without tearing down realized visual containers.
// - Unchanged list (the common case when reopening a popup): zero edits, zero
//   container churn.
// - Small delta (1-16 items copied/bumped/pinned/deleted): surgical in-place
//   Insert/RemoveAt/Move/Replace so untouched visible cards stay realized.
// - Bulk change (search filter, clear, order reversal): single fresh collection
//   swap so WPF emits one Reset instead of hundreds of per-item notifications.
internal static class ObservableListSync
{
    private const int MaxIncrementalChanges = 16;

    public static bool Sync(
        ItemsControl list,
        ref ObservableCollection<ClipboardItem> bound,
        IReadOnlyList<ClipboardItem> desired)
    {
        if (ReferenceEquals(list.ItemsSource, bound) && AreSequencesEqual(bound, desired))
        {
            return false;
        }

        if (!ReferenceEquals(list.ItemsSource, bound)
            || bound.Count == 0
            || desired.Count == 0
            || Math.Abs(bound.Count - desired.Count) > MaxIncrementalChanges
            || !CanPatchIncrementally(bound, desired))
        {
            bound = new ObservableCollection<ClipboardItem>(desired);
            list.ItemsSource = bound;
            return true;
        }

        var desiredIds = new HashSet<long>(desired.Count);
        for (var i = 0; i < desired.Count; i++)
        {
            desiredIds.Add(desired[i].Id);
        }

        for (var i = bound.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(bound[i].Id))
            {
                bound.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var next = desired[i];
            if (i < bound.Count && bound[i].Id == next.Id)
            {
                if (!ItemsEqual(bound[i], next))
                {
                    bound[i] = next;
                }
                continue;
            }

            var existingIndex = FindId(bound, next.Id, i + 1);
            if (existingIndex >= 0)
            {
                bound.Move(existingIndex, i);
                if (!ItemsEqual(bound[i], next))
                {
                    bound[i] = next;
                }
            }
            else
            {
                bound.Insert(i, next);
            }
        }

        while (bound.Count > desired.Count)
        {
            bound.RemoveAt(bound.Count - 1);
        }

        return true;
    }

    public static bool ItemsEqual(ClipboardItem a, ClipboardItem b) =>
        ReferenceEquals(a, b)
        || (a.Id == b.Id
            && a.Kind == b.Kind
            && a.Pinned == b.Pinned
            && a.CapturedAt == b.CapturedAt
            && string.Equals(a.Tag, b.Tag, StringComparison.Ordinal)
            && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
            && string.Equals(a.MetadataJson, b.MetadataJson, StringComparison.Ordinal)
            && string.Equals(a.Content, b.Content, StringComparison.Ordinal));

    private static bool AreSequencesEqual(ObservableCollection<ClipboardItem> bound, IReadOnlyList<ClipboardItem> desired)
    {
        if (bound.Count != desired.Count)
        {
            return false;
        }
        for (var i = 0; i < desired.Count; i++)
        {
            if (!ItemsEqual(bound[i], desired[i]))
            {
                return false;
            }
        }
        return true;
    }

    // Estimates whether the top of the list mostly matches (e.g., a few copies,
    // pins, or deletions) vs. a bulk reorder or search filter.
    private static bool CanPatchIncrementally(ObservableCollection<ClipboardItem> bound, IReadOnlyList<ClipboardItem> desired)
    {
        var desiredIds = new HashSet<long>(desired.Count);
        for (var i = 0; i < desired.Count; i++)
        {
            desiredIds.Add(desired[i].Id);
        }

        var removals = 0;
        var keptInOrder = 0;
        var boundIds = new HashSet<long>(bound.Count);
        for (var i = 0; i < bound.Count; i++)
        {
            var id = bound[i].Id;
            boundIds.Add(id);
            if (!desiredIds.Contains(id))
            {
                removals++;
                if (removals > MaxIncrementalChanges)
                {
                    return false;
                }
            }
        }

        var insertions = 0;
        var displaced = 0;
        for (var i = 0; i < desired.Count; i++)
        {
            var id = desired[i].Id;
            if (!boundIds.Contains(id))
            {
                insertions++;
                if (removals + insertions > MaxIncrementalChanges)
                {
                    return false;
                }
            }
            else if (i < bound.Count && bound[i].Id == id)
            {
                keptInOrder++;
            }
            else
            {
                displaced++;
            }
        }

        // Inserting 1 item at index 0 shifts every following item by +1, which
        // takes only 1 Insert operation (0 Moves). Detect reversals by checking
        // whether common items preserve relative order.
        if (displaced > MaxIncrementalChanges && !PreservesCommonOrder(bound, desired))
        {
            return false;
        }
        return removals + insertions <= MaxIncrementalChanges;
    }

    private static bool PreservesCommonOrder(ObservableCollection<ClipboardItem> bound, IReadOnlyList<ClipboardItem> desired)
    {
        var desiredPos = new Dictionary<long, int>(desired.Count);
        for (var i = 0; i < desired.Count; i++)
        {
            desiredPos[desired[i].Id] = i;
        }

        var lastPos = -1;
        var outOfOrder = 0;
        for (var i = 0; i < bound.Count; i++)
        {
            if (desiredPos.TryGetValue(bound[i].Id, out var pos))
            {
                if (pos < lastPos)
                {
                    outOfOrder++;
                    if (outOfOrder > MaxIncrementalChanges)
                    {
                        return false;
                    }
                }
                else
                {
                    lastPos = pos;
                }
            }
        }
        return true;
    }

    private static int FindId(ObservableCollection<ClipboardItem> list, long id, int startIndex)
    {
        for (var i = startIndex; i < list.Count; i++)
        {
            if (list[i].Id == id)
            {
                return i;
            }
        }
        return -1;
    }
}
