using System;
using System.Collections.Generic;
using System.Threading;

// Keeps the lamp boards (firmware v4 and newer) in line with the access list: claims an open board for this laptop, then makes
// the board's list of accepted token hashes match the approved devices. Older boards can't prove who they are and are left alone.
class BoardLock {
  readonly Hub hub;
  readonly AccessStore access;
  readonly AutoResetEvent wake = new AutoResetEvent(false);
  readonly Dictionary<string, KeyValuePair<int, DateTime>> done = new Dictionary<string, KeyValuePair<int, DateTime>>();   // board address -> access version it was synced at, when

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
      if (b.V < 4 || b.Id.Length == 0) continue;
      try {
        if (!access.LockBoards) { if (b.Locked && !b.Foreign) { Unlock(b); done.Remove(b.Ip); } continue; }
        // Claimed by an older Lamp Sync: its key was sent around in the open, so claim it again with a new one.
        if (b.Locked && b.Key == access.AdminKey) Unlock(b);
        if (!b.Locked) {
          string salt = AccessStore.RandomHex(16);
          Hub.Call(b, "/admin/claim", "k=" + access.BoardKey(b.Id, salt) + "&s=" + salt, null, 2000);
          done.Remove(b.Ip); hub.Refresh(b);   // so its key is known right away
          continue;
        }
        if (b.Foreign) continue;
        KeyValuePair<int, DateTime> last;
        if (done.TryGetValue(b.Ip, out last) && last.Key == access.Version && (DateTime.Now - last.Value).TotalSeconds < 60) continue;
        Sync(b);
        done[b.Ip] = new KeyValuePair<int, DateTime>(access.Version, DateTime.Now);
      } catch { }
    }
  }

  static string Get(Board b, string path, string query) { return Hub.Call(b, path, query, null, 2000); }

  static void Unlock(Board b) { Get(b, "/admin/unlock", ""); b.Locked = false; b.ProvenKey = null; }

  void Sync(Board b) {
    Dictionary<string, object> d = J.Parse(Get(b, "/admin/list", ""));
    HashSet<string> onBoard = new HashSet<string>();
    object[] arr = J.Get(d, "tokens") as object[];
    if (arr != null) foreach (object o in arr) onBoard.Add(o.ToString());
    Dictionary<string, string> want = new Dictionary<string, string>();   // the board lists the first 8 of each hash
    foreach (string hash in access.BoardTokens()) want[hash.Substring(0, 8)] = hash;
    foreach (string id in onBoard) if (!want.ContainsKey(id)) Get(b, "/admin/del", "t=" + id);   // first: a full board refuses the add
    foreach (KeyValuePair<string, string> w in want) if (!onBoard.Contains(w.Key)) Get(b, "/admin/add", "t=" + w.Value);
  }
}
