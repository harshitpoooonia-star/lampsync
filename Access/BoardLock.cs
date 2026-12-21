using System;
using System.Collections.Generic;
using System.Threading;

// Keeps the lamp boards (firmware v3 and newer) in line with the access list: claims an open board for this laptop, then makes
// the board's list of accepted device tokens match the approved devices. Boards on v2 firmware have no lock and are left alone.
class BoardLock {
  readonly Hub hub;
  readonly AccessStore access;
  readonly AutoResetEvent wake = new AutoResetEvent(false);
  readonly Dictionary<string, KeyValuePair<int, DateTime>> done = new Dictionary<string, KeyValuePair<int, DateTime>>();   // board id -> access version it was synced at, when

  public BoardLock(Hub hub, AccessStore access) { this.hub = hub; this.access = access; access.Changed += delegate { wake.Set(); }; }

  public void Start() { Thread t = new Thread(Loop) { IsBackground = true }; t.Start(); }
  public void Stop() { wake.Set(); }

  void Loop() {
    while (hub.Running) {
      try { Pass(); } catch { }
      wake.WaitOne(5000);
    }
  }

  void Pass() {
    foreach (Board b in hub.Live()) {
      if (b.V < 3 || b.Id.Length == 0) continue;
      try {
        if (!access.LockBoards) { if (b.Locked && !b.Foreign) { Get(b, "/admin/unlock", ""); done.Remove(b.Id); } continue; }
        if (!b.Locked) { Get(b, "/admin/claim", ""); done.Remove(b.Id); continue; }   // the board locks itself and says so in its next hello
        if (b.Foreign) continue;
        KeyValuePair<int, DateTime> last;
        if (done.TryGetValue(b.Id, out last) && last.Key == access.Version && (DateTime.Now - last.Value).TotalSeconds < 60) continue;
        Sync(b);
        done[b.Id] = new KeyValuePair<int, DateTime>(access.Version, DateTime.Now);
      } catch { }
    }
  }

  static string Get(Board b, string path, string query) { return J.Http(b.Url + path + Hub.QS(query), null, 2000); }

  void Sync(Board b) {
    Dictionary<string, object> d = J.Parse(Get(b, "/admin/list", ""));
    HashSet<string> onBoard = new HashSet<string>();
    object[] arr = J.Get(d, "tokens") as object[];
    if (arr != null) foreach (object o in arr) onBoard.Add(o.ToString());
    HashSet<string> want = new HashSet<string>();
    foreach (string tok in access.BoardTokens()) {
      string id = tok.Substring(0, 8); want.Add(id);
      if (!onBoard.Contains(id)) Get(b, "/admin/add", "t=" + tok);
    }
    foreach (string id in onBoard) if (!want.Contains(id)) Get(b, "/admin/del", "t=" + id);
  }
}
