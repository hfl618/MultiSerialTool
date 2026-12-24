using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MultiSerialTool.Shared;

/// <summary>
/// 有上限的 ObservableCollection：超过上限时批量丢弃最旧条目并触发一次 Reset。
/// 批量裁剪避免每次新增都移除一条造成 O(n) 位移与高频界面刷新；
/// 界面若订阅 CollectionChanged，需要能处理 Reset（整体重建或忽略）。
/// </summary>
public sealed class BoundedObservableCollection<T> : ObservableCollection<T>
{
    private readonly int _maxCount;
    private readonly int _trimBatch;

    public BoundedObservableCollection(int maxCount)
    {
        if (maxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCount));

        _maxCount = maxCount;
        _trimBatch = Math.Max(1, maxCount / 10);
    }

    /// <summary>当前上限</summary>
    public int MaxCount => _maxCount;

    protected override void InsertItem(int index, T item)
    {
        base.InsertItem(index, item);
        TrimIfNeeded();
    }

    private void TrimIfNeeded()
    {
        int overflow = Count - _maxCount;
        if (overflow <= 0)
            return;

        int removeCount = Math.Min(Count, overflow + _trimBatch);
        var kept = new List<T>(Count - removeCount);
        for (int i = removeCount; i < Count; i++)
            kept.Add(this[i]);

        Items.Clear();
        foreach (var item in kept)
            Items.Add(item);

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
