using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MyDouyin.Messaging;

// A single ItemsSource for the lifetime of the ListView. A poll updates rows, not
// the whole visual tree. Never use a container index as a conversation identity.
internal sealed class InboxRows : ObservableCollection<Conversation>
{
    internal void Apply(Conversation[] sorted)
    {
        if (sorted.Length == 0)
        {
            if (Count != 0) Clear();
            return;
        }
        if (Count == 0)
        {
            foreach (var chat in sorted) Items.Add(chat);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return;
        }

        int first = 0;
        while (first < Count && first < sorted.Length && ReferenceEquals(this[first], sorted[first]))
            first++;
        if (first == Count && first == sorted.Length) return;

        var ids = new HashSet<string>(sorted.Select(c => c.ID), StringComparer.Ordinal);
        for (int i = Count - 1; i >= first; --i)
            if (!ids.Contains(this[i].ID)) RemoveAt(i);
        for (int i = first; i < sorted.Length; i++)
        {
            var next = sorted[i];
            if (i < Count && ReferenceEquals(this[i], next)) continue;
            if (i < Count && this[i].ID == next.ID)
            {
                this[i] = next;
                continue;
            }
            // New or re-ordered (pin or new message). Avoid Reset/Move on the
            // WinRT vector bridge, which can invalidate a pending ItemClick.
            for (int j = i + 1; j < Count; j++)
                if (this[j].ID == next.ID) { RemoveAt(j); break; }
            Insert(i, next);
        }
    }
}
