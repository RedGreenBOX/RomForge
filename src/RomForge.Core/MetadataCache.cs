namespace RomForge.Core;

// Per-reader bounded FIFO cache. Values must be immutable after insertion.
// No global state and no shared access across threads.
internal sealed class MetadataCache<TKey,TValue>(int capacity) where TKey:notnull
{
    private readonly Dictionary<TKey,TValue> values=new();
    private readonly Queue<TKey> order=new();
    internal bool TryGet(TKey key,out TValue value)=>values.TryGetValue(key,out value!);
    internal void Add(TKey key,TValue value)
    {
        if(capacity<=0||values.ContainsKey(key))return;
        if(values.Count>=capacity)values.Remove(order.Dequeue());
        values.Add(key,value);order.Enqueue(key);
    }
}
