using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ComMap.ViewModels;

/// <summary>
/// 支持一次性批量替换的集合：只发出一次 Reset 通知，避免逐条增删导致的高频 UI 刷新。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceWith(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
