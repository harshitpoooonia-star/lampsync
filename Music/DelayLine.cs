using System.Collections.Generic;

// Items that become due at a time; PopDue hands back everything due, in time order.
public class DelayLine<T> {
  readonly List<KeyValuePair<double, T>> q = new List<KeyValuePair<double, T>>();
  public int Count { get { return q.Count; } }
  public void Add(double due, T item) {
    int i = q.Count;
    while (i > 0 && q[i - 1].Key > due) i--;
    q.Insert(i, new KeyValuePair<double, T>(due, item));
  }
  public List<T> PopDue(double now) {
    List<T> l = new List<T>();
    while (q.Count > 0 && q[0].Key <= now) { l.Add(q[0].Value); q.RemoveAt(0); }
    return l;
  }
  public void Clear() { q.Clear(); }
}
