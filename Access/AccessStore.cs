using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

// Who may control the lamps. This laptop is the admin: it alone approves, disables and removes devices. A device asks to join
// (name + a 4-digit code shown on both screens), the admin approves it here, and only then does the device get a token.
// Nothing in here is reachable remotely except Request() and Status(), which can only ask and wait.
public class Device {
  public string Id, Name, Token;
  public DateTime Added, LastSeen;
  public bool Enabled = true, ViewOnly;
}

public class PairRequest {
  public string Id, Name, Ip, Code, Status = "pending", Token;
  public DateTime At;
}

public class AccessStore {
  public const int MaxDevices = 8;          // a board keeps this many tokens
  public const int MaxPending = 4;
  public static readonly TimeSpan RequestLife = TimeSpan.FromMinutes(5), MinGap = TimeSpan.FromSeconds(2);

  readonly object gate = new object();
  readonly string path;
  readonly Func<byte[], byte[]> protect, unprotect;
  readonly List<Device> devices = new List<Device>();
  readonly List<PairRequest> requests = new List<PairRequest>();
  readonly Dictionary<string, DateTime> lastAsk = new Dictionary<string, DateTime>();

  string secret;                                   // makes the key of each board; never leaves this laptop
  public string AdminKey { get; private set; }     // the one shared key of older Lamp Sync versions
  public bool BlockAll { get; private set; }       // kill switch: nothing but this laptop gets through, and no new requests
  public bool LockBoards { get; private set; }     // boards with firmware v4 are claimed by this laptop and take commands from approved devices only
  public int Version { get; private set; }          // goes up whenever the set of usable tokens changes (boards follow it)
  public event Action Changed;

  public AccessStore(string path, Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect) {
    this.path = path; this.protect = protect; this.unprotect = unprotect;
    LockBoards = true;
    if (!Load() || AdminKey == null) {
      if (File.Exists(path)) {   // keep the old keys and devices recoverable, and say so
        string copy = path + "." + DateTime.UtcNow.Ticks + ".unread";
        try {
          File.Copy(path, copy);
          LoadError = "The saved keys couldn't be read, so boards may not respond. Quit, rename " + Path.GetFileName(copy) + " back to " + Path.GetFileName(path) + " and start again.";
        } catch {
          keep = true;   // no copy, so the file is not written over
          LoadError = "The saved keys couldn't be read, so boards may not respond. Restart Lamp Sync to try again.";
        }
      }
      AdminKey = RandomHex(16); secret = null;
    }
    if (secret == null) { secret = RandomHex(16); Save(); }
  }

  // The key of one board: made from its id and the salt it was claimed with. No salt: an older Lamp Sync claimed it.
  public string BoardKey(string id, string salt) { return string.IsNullOrEmpty(salt) ? AdminKey : Hmac(secret, id + "|" + salt).Substring(0, 32); }

  // ---------- admin side ----------
  public List<Device> Devices() { lock (gate) return devices.ConvertAll(delegate (Device d) { return Copy(d); }); }

  public List<PairRequest> Pending(DateTime now) {
    lock (gate) {
      Expire(now);
      return requests.FindAll(delegate (PairRequest r) { return r.Status == "pending"; }).ConvertAll(delegate (PairRequest r) { return new PairRequest { Id = r.Id, Name = r.Name, Ip = r.Ip, Code = r.Code, At = r.At }; });
    }
  }

  public Device Approve(string requestId, bool viewOnly, DateTime now) {
    Device d;
    lock (gate) {
      Expire(now);
      PairRequest r = requests.Find(delegate (PairRequest x) { return x.Id == requestId && x.Status == "pending"; });
      if (r == null || devices.Count >= MaxDevices) return null;
      d = new Device { Id = RandomHex(4), Name = r.Name, Token = RandomHex(16), Added = now, LastSeen = DateTime.MinValue, ViewOnly = viewOnly };
      devices.Add(d);
      r.Status = "approved"; r.Token = d.Token;   // handed to the device once, by Status()
      Version++; Save();
    }
    Raise(); return Copy(d);
  }

  public bool Deny(string requestId) {
    lock (gate) { PairRequest r = requests.Find(delegate (PairRequest x) { return x.Id == requestId && x.Status == "pending"; }); if (r == null) return false; r.Status = "denied"; }
    Raise(); return true;
  }

  public bool SetEnabled(string id, bool on) { return Edit(id, delegate (Device d) { d.Enabled = on; }); }
  public bool SetViewOnly(string id, bool on) { return Edit(id, delegate (Device d) { d.ViewOnly = on; }); }

  public bool Remove(string id) {
    lock (gate) { if (devices.RemoveAll(delegate (Device d) { return d.Id == id; }) == 0) return false; Version++; Save(); }
    Raise(); return true;
  }

  public void RemoveAll() { lock (gate) { devices.Clear(); requests.Clear(); Version++; Save(); } Raise(); }

  public void SetBlockAll(bool on) {
    lock (gate) { if (BlockAll == on) return; BlockAll = on; Version++; Save(); }
    Raise();
  }

  public void SetLockBoards(bool on) {
    lock (gate) { if (LockBoards == on) return; LockBoards = on; Version++; Save(); }
    Raise();
  }

  // Hashes of the tokens the boards should accept right now. View only devices can't command, so their tokens stay off the boards.
  public List<string> BoardTokens() {
    lock (gate) {
      List<string> l = new List<string>();
      if (BlockAll) return l;
      foreach (Device d in devices) if (d.Enabled && !d.ViewOnly && l.Count < MaxDevices) l.Add(Sha256(d.Token));
      return l;
    }
  }

  // ---------- device side (remote) ----------
  // A device asks to join. Null + reason when it can't: blocked, too many waiting, or asking too fast.
  public PairRequest Request(string name, string ip, DateTime now, out string refusal) {
    refusal = null;
    lock (gate) {
      Expire(now);
      if (BlockAll) { refusal = "This laptop is not accepting new devices."; return null; }
      DateTime last;
      if (lastAsk.TryGetValue(ip, out last) && now - last < MinGap) { refusal = "Slow down: try again in a few seconds."; return null; }
      lastAsk[ip] = now;
      PairRequest same = requests.Find(delegate (PairRequest r) { return r.Status == "pending" && r.Ip == ip; });
      if (same != null) requests.Remove(same);   // one waiting request per address: a retry replaces the old one
      if (requests.FindAll(delegate (PairRequest r) { return r.Status == "pending"; }).Count >= MaxPending) { refusal = "Too many requests are waiting on the laptop."; return null; }
      PairRequest p = new PairRequest { Id = RandomHex(8), Name = CleanName(name), Ip = ip, Code = RandomCode(), At = now };
      requests.Add(p);
      Raise2();
      return new PairRequest { Id = p.Id, Name = p.Name, Ip = p.Ip, Code = p.Code, At = p.At };
    }
  }

  // pending | approved (token included, once) | denied | expired | unknown
  public string Status(string requestId, DateTime now, out string token) {
    token = null;
    lock (gate) {
      Expire(now);
      PairRequest r = requests.Find(delegate (PairRequest x) { return x.Id == requestId; });
      if (r == null) return "unknown";
      if (r.Status == "approved") { token = r.Token; r.Token = null; r.Status = "delivered"; return "approved"; }
      if (r.Status == "delivered") return "unknown";
      return r.Status;
    }
  }

  // The device behind a token, or null when the token is wrong, the device is switched off, or the kill switch is on.
  public bool Known(string token) {   // approved before, even if switched off or blocked now
    lock (gate) return !string.IsNullOrEmpty(token) && devices.Exists(delegate (Device d) { return Same(d.Token, token); });
  }

  public Device Find(string token, DateTime now) {
    if (string.IsNullOrEmpty(token)) return null;
    lock (gate) {
      if (BlockAll) return null;
      Device hit = null;
      foreach (Device d in devices) if (Same(d.Token, token) && hit == null) hit = d;   // no early exit: same time whichever matches
      if (hit == null || !hit.Enabled) return null;
      hit.LastSeen = now;
      return Copy(hit);
    }
  }

  public bool IsAdmin(string key) { return !string.IsNullOrEmpty(key) && Same(AdminKey, key); }

  // ---------- internals ----------
  bool Edit(string id, Action<Device> change) {
    lock (gate) {
      Device d = devices.Find(delegate (Device x) { return x.Id == id; });
      if (d == null) return false;
      change(d); Version++; Save();
    }
    Raise(); return true;
  }

  void Expire(DateTime now) {
    requests.RemoveAll(delegate (PairRequest r) { return now - r.At > RequestLife + (r.Status == "approved" ? TimeSpan.FromMinutes(10) : TimeSpan.Zero); });
    if (lastAsk.Count > 64) lastAsk.Clear();
  }

  void Raise() { Action a = Changed; if (a != null) a(); }
  void Raise2() { Action a = Changed; if (a != null) System.Threading.ThreadPool.QueueUserWorkItem(delegate { a(); }); }   // called under the lock: raise it on another thread

  static Device Copy(Device d) { return new Device { Id = d.Id, Name = d.Name, Token = d.Token, Added = d.Added, LastSeen = d.LastSeen, Enabled = d.Enabled, ViewOnly = d.ViewOnly }; }

  public static string CleanName(string s) {
    StringBuilder b = new StringBuilder();
    foreach (char c in s ?? "") if (b.Length < 24 && (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.' || c == '\'')) b.Append(c);
    string n = b.ToString().Trim();
    return n.Length == 0 ? "Unnamed device" : n;
  }

  public static bool Same(string a, string b) {
    if (a == null || b == null) return false;
    int diff = a.Length ^ b.Length;
    for (int i = 0; i < a.Length && i < b.Length; i++) diff |= a[i] ^ b[i];
    return diff == 0;
  }

  // The key is taken as its ASCII characters, as the board does.
  public static string Hmac(string key, string message) { using (HMACSHA256 h = new HMACSHA256(Encoding.ASCII.GetBytes(key))) return Hex(h.ComputeHash(Encoding.UTF8.GetBytes(message))); }
  public static string Sha256(string text) { using (SHA256 h = SHA256.Create()) return Hex(h.ComputeHash(Encoding.UTF8.GetBytes(text))); }

  public static string RandomHex(int bytes) {
    byte[] b = new byte[bytes];
    using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
    return Hex(b);
  }

  static string Hex(byte[] b) {
    StringBuilder s = new StringBuilder();
    foreach (byte x in b) s.Append(x.ToString("x2"));
    return s.ToString();
  }

  static string RandomCode() {
    byte[] b = new byte[4];
    using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
    return (BitConverter.ToUInt32(b, 0) % 10000).ToString("0000");
  }

  // ---------- storage: one small text file, encrypted for this Windows user ----------
  bool Load() {
    try {
      if (!File.Exists(path)) return false;
      byte[] raw = null;
      for (int i = 0; raw == null; i++)   // another program (antivirus, backup) may hold the file for a moment
        try { raw = File.ReadAllBytes(path); } catch (IOException) { if (i >= 4) throw; System.Threading.Thread.Sleep(200); }
      string text = Encoding.UTF8.GetString(unprotect(raw));
      foreach (string line in text.Split('\n')) {
        string l = line.TrimEnd('\r');
        if (l.StartsWith("admin=")) AdminKey = l.Substring(6);
        else if (l.StartsWith("secret=") && l.Length == 39) secret = l.Substring(7);
        else if (l == "block=1") BlockAll = true;
        else if (l == "lockboards=0") LockBoards = false;
        else if (l.StartsWith("dev=")) {
          string[] p = l.Substring(4).Split('\t');
          long ticks;
          if (p.Length >= 6 && p[2].Length == 32 && long.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
            devices.Add(new Device { Id = p[0], Name = CleanName(p[1]), Token = p[2], Added = new DateTime(ticks, DateTimeKind.Utc), Enabled = p[4] == "1", ViewOnly = p[5] == "1" });
        }
      }
      return AdminKey != null && AdminKey.Length == 32;
    } catch { devices.Clear(); AdminKey = secret = null; return false; }   // unreadable (another Windows user, damaged): start closed, with a new admin key
  }

  readonly bool keep;
  public string LoadError { get; private set; }
  public string SaveError;   // set while the last save failed: changes are lost on restart

  void Save() {
    if (keep) return;
    try {
      StringBuilder s = new StringBuilder();
      s.Append("admin=").Append(AdminKey).Append('\n').Append("secret=").Append(secret).Append('\n').Append("block=").Append(BlockAll ? 1 : 0).Append('\n').Append("lockboards=").Append(LockBoards ? 1 : 0).Append('\n');
      foreach (Device d in devices)
        s.Append("dev=").Append(d.Id).Append('\t').Append(d.Name).Append('\t').Append(d.Token).Append('\t').Append(d.Added.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(d.Enabled ? 1 : 0).Append('\t').Append(d.ViewOnly ? 1 : 0).Append('\n');
      Directory.CreateDirectory(Path.GetDirectoryName(path));
      File.WriteAllBytes(path + ".tmp", protect(Encoding.UTF8.GetBytes(s.ToString())));
      if (File.Exists(path)) File.Replace(path + ".tmp", path, null); else File.Move(path + ".tmp", path);
      SaveError = null;
    } catch (Exception ex) { SaveError = "Couldn't save the device list, so this change is lost on restart: " + ex.Message; }
  }
}
