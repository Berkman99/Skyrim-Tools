using System.Collections;

namespace NpcAppearanceManager.App.ViewModels;

/// <summary>A list as long as it will be from the start, whose items are each made the first time they're asked for (when they come on screen).</summary>
public sealed class MadeWhenShown<T>(int count, Func<int, T> make) : IList, IReadOnlyList<T> where T : class
{
    private readonly T?[] _made = new T?[count];

    /// <summary>Those made so far.</summary>
    public IEnumerable<T> Made => _made.OfType<T>();

    public int Count => _made.Length;
    public T this[int index] => _made[index] ??= make(index);
    public int IndexOf(object? value) => value == null ? -1 : Array.IndexOf(_made, value);
    public bool Contains(object? value) => IndexOf(value) >= 0;
    public IEnumerator<T> GetEnumerator() { for (var i = 0; i < Count; i++) yield return this[i]; }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void CopyTo(Array array, int index) { for (var i = 0; i < Count; i++) array.SetValue(this[i], index + i); }

    object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => _made;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
}
