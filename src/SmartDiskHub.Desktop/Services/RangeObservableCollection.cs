using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SmartDiskHub.Desktop.Services;

/// <summary>
/// ObservableCollection that supports batched AddRange calls.
/// Raises a single Reset notification for WPF compatibility (avoiding NotSupportedException on range Add)
/// and fires <see cref="RangeAdded"/> with the newly added batch so subscribers can filter incrementally.
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    private bool _suppressNotification;

    public event Action<IReadOnlyList<T>>? RangeAdded;

    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var added = items as IReadOnlyList<T> ?? items.ToList();
        if (added.Count == 0) return;

        _suppressNotification = true;
        try
        {
            foreach (var item in added)
                Items.Add(item);
        }
        finally
        {
            _suppressNotification = false;
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        RangeAdded?.Invoke(added);
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (!_suppressNotification)
            base.OnCollectionChanged(e);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_suppressNotification)
            base.OnPropertyChanged(e);
    }
}
