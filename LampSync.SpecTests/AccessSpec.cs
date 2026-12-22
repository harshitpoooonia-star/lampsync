using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Xunit;

// docs/spec/access.md: AccessStore, BoardLock, Dpapi and the promises in docs/access-control.md.
public class AccessSpec {
  const int MachineRuns = 300, MachineSteps = 120, NameRuns = 3000, AddressRuns = 20000;
  static readonly DateTime T0 = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

  static Device Pair(AccessStore a, string name, int n, bool viewOnly = false) {
    string why, tok; DateTime now = T0.AddSeconds(n * 3);
    PairRequest r = a.Request(name, "192.168.1." + (10 + n), now, out why);
    Device d = a.Approve(r.Id, viewOnly, now); a.Status(r.Id, now, out tok);
    KnownGap.Setup(d != null, "device approved");
    return d;
  }
  static BoardLock Lock(Hub hub, AccessStore store) { hub.UseAccess(store); return new BoardLock(hub, store); }
  static void Pass(BoardLock l) { Priv.Call(l, "Pass"); }
  // The laptop claims an open board itself, as in real use, so a fix that trusts only boards it claimed still passes.
  static void Claim(Hub hub, BoardLock l, FakeBoard b) {
    Board x = b.Join(hub);
    Pass(l); Priv.Call(hub, "Refresh", x);
    KnownGap.Setup(x.Locked && !x.Foreign, "board claimed by this laptop");
  }
  // Hello plus one poll, without requiring the app to list the host: a fix may ignore it altogether.
  static void Appear(Hub hub, FakeBoard b, string hello) {
    Priv.Call(hub, "Hello", hello, b.Ip);
    foreach (Board x in hub.Live()) Priv.Call(hub, "Refresh", x);
  }
  static string State(bool locked, bool lamps = true) {
    string s = locked ? FakeBoard.OpenState.Replace("\"locked\":false", "\"locked\":true") : FakeBoard.OpenState;
    return lamps ? s : "{\"id\":\"F958\",\"v\":4,\"locked\":true}";   // what a board shows a stranger (lamp_hub.ino handleState)
  }

  // Computed with the framework here, not with the app's own helpers.
  static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }
  static string Hmac(string key, string msg) { using (var h = new HMACSHA256(Encoding.ASCII.GetBytes(key))) return Hex(h.ComputeHash(Encoding.ASCII.GetBytes(msg))); }
  static string Sha(string text) { using (var h = SHA256.Create()) return Hex(h.ComputeHash(Encoding.ASCII.GetBytes(text))); }

  // A v4 board: the lock, proof and token rules of firmware/lamp_hub, behind HTTP.
  class Firmware {
    public string Id = "F958", Key = "", Salt = "", Address; public int V = 4; public readonly string[] Tok = new string[8];   // hashes
    public FakeBoard Start() { FakeBoard b = new FakeBoard(Answer); Address = b.Ip; return b; }
    string Show(bool lamps) { return State(Key != "", lamps).Replace("F958", Id); }
    public KeyValuePair<int, string> Answer(string pathAndQuery) {
      string[] p = pathAndQuery.Split(new[] { '?' }, 2); string path = p[0];
      Dictionary<string, string> q = (p.Length > 1 ? p[1] : "").Split('&').Select(x => x.Split(new[] { '=' }, 2)).Where(x => x.Length == 2).GroupBy(x => x[0]).ToDictionary(g => g.Key, g => g.First()[1]);
      Func<string, string> arg = name => q.ContainsKey(name) ? q[name] : "";
      string k = arg("k"), t = arg("t"), n = arg("n");
      bool locked = Key != "", admin = locked && k == Key, allows = !locked || admin || (k != "" && Tok.Contains(Sha(k)));
      if (path == "/state") {
        bool nonce = Regex.IsMatch(n, "^[0-9a-f]{32}\\z"), full = allows || (nonce && arg("a") == Hmac(Key, "read|" + n));
        string s = Show(full);
        if (locked && nonce) s = s.Substring(0, s.Length - 1) + ",\"salt\":\"" + Salt + "\",\"proof\":\"" + Hmac(Key, n + "|" + Address) + "\"}";
        return FakeBoard.Ok(s);
      }
      if (path == "/admin/claim") {
        if (locked) return FakeBoard.Status(403, "Already locked.");
        if (arg("s") != "" && !Regex.IsMatch(arg("s"), "^[0-9a-f]{32}\\z")) return FakeBoard.Status(400, "salt");
        Key = k; Salt = arg("s"); return FakeBoard.Ok("locked");
      }
      if (path == "/cmd") return allows ? FakeBoard.Ok("ok") : FakeBoard.Status(401, "Locked");
      if (locked && !admin) return FakeBoard.Status(401, "admin only");
      if (path == "/admin/add") {
        if (!Regex.IsMatch(t, "^[0-9a-f]{64}\\z")) return FakeBoard.Status(400, "hash");
        if (Tok.Contains(t)) return FakeBoard.Ok("ok"); int i = Array.IndexOf(Tok, null); if (i < 0) return FakeBoard.Status(507, "Token list is full."); Tok[i] = t; return FakeBoard.Ok("ok");
      }
      if (path == "/admin/del") { for (int i = 0; i < 8; i++) if (t.Length >= 8 && Tok[i] != null && Tok[i].StartsWith(t)) Tok[i] = null; return FakeBoard.Ok("1"); }
      if (path == "/admin/list") return FakeBoard.Ok("{\"tokens\":[" + string.Join(",", Tok.Where(x => x != null).Select(x => "\"" + x.Substring(0, 8) + "\"")) + "]}");
      if (path == "/admin/unlock") { Key = Salt = ""; Array.Clear(Tok, 0, 8); return FakeBoard.Ok("open"); }
      return FakeBoard.Status(404, "no");
    }
  }

  // ---------- pairing and device states ----------
  class Asked { public string Id, Ip, State = "pending", Token; public DateTime At; }

  [Fact] public void RandomSequencesLetInExactlyTheDevicesTheAdminAllowed() {
    const int seed = 7301;
    Random rnd = new Random(seed);
    for (int run = 0; run < MachineRuns; run++) {
      string dir = Make.TempDir(); AccessStore a = Make.Store(dir);
      DateTime now = T0; bool block = false;
      List<Asked> asked = new List<Asked>(); Dictionary<string, DateTime> lastAsk = new Dictionary<string, DateTime>();
      Dictionary<string, string> devices = new Dictionary<string, string>();   // id -> token
      HashSet<string> off = new HashSet<string>(), view = new HashSet<string>(), issued = new HashSet<string>();
      List<string> trace = new List<string>(), ids = new List<string>();
      for (int step = 0; step < MachineSteps; step++) {
        asked.RemoveAll(r => (now - r.At).TotalMinutes > (r.State == "approved" ? 15 : 5));
        int op = rnd.Next(14); string what = "seed " + seed + " run " + run + " step " + step + " op " + op;
        trace.Add(op.ToString()); what += " ops " + string.Join(",", trace);
        string id = ids.Count > 0 && rnd.Next(10) > 0 ? ids[ids.Count - 1 - rnd.Next(Math.Min(6, ids.Count))] : "nothing";
        string dev = devices.Count > 0 ? devices.Keys.ElementAt(rnd.Next(devices.Count)) : "none";
        Asked hit = asked.Find(r => r.Id == id);
        if (op <= 1) {
          string ip = "10.0.0." + rnd.Next(7), why;
          PairRequest p = a.Request("dev " + step, ip, now, out why);
          bool gap = lastAsk.ContainsKey(ip) && (now - lastAsk[ip]).TotalSeconds < 2, ok = !block && !gap;
          if (ok) { lastAsk[ip] = now; asked.RemoveAll(r => r.State == "pending" && r.Ip == ip); ok = asked.Count(r => r.State == "pending") < 4; }
          Assert.True(ok == (p != null), "request: " + what);
          if (p != null) { asked.Add(new Asked { Id = p.Id, Ip = ip, At = now }); ids.Add(p.Id); }
        } else if (op <= 3) {
          bool vo = rnd.Next(4) == 0; Device d = a.Approve(id, vo, now);
          Assert.True((hit != null && hit.State == "pending" && devices.Count < 8) == (d != null), "approve: " + what);
          if (d != null) { Assert.True(issued.Add(d.Token), "token reused: " + what); hit.State = "approved"; hit.Token = d.Token; devices[d.Id] = d.Token; if (vo) view.Add(d.Id); }
        } else if (op == 4) {
          bool denied = a.Deny(id); if (hit == null) continue;   // Deny does not expire first, so an old request may still say true
          Assert.True((hit.State == "pending") == denied, "deny: " + what);
          if (denied) hit.State = "denied";
        } else if (op == 5) {
          string tok; string st = a.Status(id, now, out tok);
          string want = hit == null || hit.State == "delivered" ? "unknown" : hit.State;
          Assert.True(want == st && tok == (want == "approved" ? hit.Token : null), "status " + st + " wanted " + want + ": " + what);
          if (want == "approved") hit.State = "delivered";
        } else if (op == 6) { a.SetEnabled(dev, false); if (devices.ContainsKey(dev)) off.Add(dev); }
        else if (op == 7) { a.SetEnabled(dev, true); off.Remove(dev); }
        else if (op == 8) { bool v = rnd.Next(2) == 0; a.SetViewOnly(dev, v); if (devices.ContainsKey(dev)) { if (v) view.Add(dev); else view.Remove(dev); } }
        else if (op == 9) { a.Remove(dev); devices.Remove(dev); off.Remove(dev); view.Remove(dev); }
        else if (op == 10) { if (rnd.Next(4) == 0) { a.RemoveAll(); devices.Clear(); off.Clear(); view.Clear(); asked.Clear(); } }
        else if (op == 11) { block = rnd.Next(3) == 0; a.SetBlockAll(block); }
        else if (op == 12) now = now.AddSeconds(new[] { 1, 3, 20, 200, 301, 1000 }[rnd.Next(6)]);
        else if (rnd.Next(3) == 0) { a = Make.Store(dir); asked.Clear(); lastAsk.Clear(); }   // restart: requests are forgotten, devices are not
        foreach (string token in issued) {
          string owner = devices.FirstOrDefault(x => x.Value == token).Key;
          Device found = a.Find(token, now);
          bool may = !block && owner != null && !off.Contains(owner);
          Assert.True(may == (found != null), "find: " + what);
          if (found != null) Assert.True(found.Id == owner && found.ViewOnly == view.Contains(owner), "who: " + what);
        }
        Assert.True(a.Devices().Count == devices.Count && a.BlockAll == block, "count: " + what);
        Assert.True(a.BoardTokens().OrderBy(x => x).SequenceEqual(devices.Where(x => !block && !off.Contains(x.Key) && !view.Contains(x.Key)).Select(x => Sha(x.Value)).OrderBy(x => x)), "board tokens: " + what);
      }
    }
  }

  [Fact] public void TheNumbersAreFourDigitCodeFiveMinutesAndTwoSeconds() {
    AccessStore a = Make.Store(); string why, tok;
    PairRequest r = a.Request("P", "10.0.0.1", T0, out why);
    Assert.Matches("^[0-9]{4}$", r.Code); Assert.Matches("^[0-9a-f]{16}$", r.Id);
    Assert.Equal(r.Code, a.Pending(T0)[0].Code); Assert.Null(a.Pending(T0)[0].Token);
    Assert.Null(a.Request("P", "10.0.0.1", T0.AddSeconds(1.9), out why)); Assert.StartsWith("Slow down", why);
    Assert.Equal("pending", a.Status(r.Id, T0.AddSeconds(300), out tok));
    Assert.Equal("unknown", a.Status(r.Id, T0.AddSeconds(301), out tok));
    r = a.Request("P", "10.0.0.1", T0.AddHours(1), out why);
    Device d = a.Approve(r.Id, false, T0.AddHours(1));
    Assert.Matches("^[0-9a-f]{32}$", d.Token);
    Assert.Equal("approved", a.Status(r.Id, T0.AddHours(1).AddMinutes(14), out tok)); Assert.Equal(d.Token, tok);   // uncollected tokens wait 15 minutes
    for (int i = 0; i < 4; i++) Assert.NotNull(a.Request("N", "10.0.1." + i, T0.AddHours(2), out why));
    Assert.Null(a.Request("N", "10.0.1.9", T0.AddHours(2), out why)); Assert.Equal("Too many requests are waiting on the laptop.", why);
  }

  [Fact] public void RandomNamesAreCleanedAndSurviveARestart() {
    const int seed = 7302;
    Random rnd = new Random(seed); string dir = Make.TempDir();
    string alphabet = "abcXYZ019 -_.'\t\r\n<>\"&=;/\\\0\u00e9\u4e2d\ud83d\ude00|";
    for (int i = 0; i < NameRuns; i++) {
      string raw = new string(Enumerable.Range(0, rnd.Next(60)).Select(_ => alphabet[rnd.Next(alphabet.Length)]).ToArray());
      string n = AccessStore.CleanName(raw), what = "seed " + seed + " run " + i + " input " + Uri.EscapeDataString(raw.Replace("\ud83d", "?").Replace("\ude00", "?"));
      Assert.True(n.Length >= 1 && n.Length <= 24 && n == n.Trim() && n.All(c => char.IsLetterOrDigit(c) || " -_.'".IndexOf(c) >= 0), what);
      if (i % 100 == 0) {
        AccessStore a = Make.Store(dir); a.RemoveAll(); Device d = Pair(a, raw, 0);
        List<Device> back = Make.Store(dir).Devices();
        Assert.True(back.Count == 1 && back[0].Name == n && back[0].Token == d.Token, what);
      }
    }
    Assert.Equal("Unnamed device", AccessStore.CleanName(null));
  }

  [Fact] public void RandomAddressesAreLocalOnlyInTheListedRanges() {
    const int seed = 7303;
    Random rnd = new Random(seed);
    Func<uint, uint, int, bool> within = (ip, net, bits) => ip >> (32 - bits) == net >> (32 - bits);
    byte[] firsts = { 10, 100, 127, 172, 192, 169, 8 };
    for (int i = 0; i < AddressRuns; i++) {
      byte[] a = new byte[4]; rnd.NextBytes(a);
      if (i % 4 > 0) a[0] = firsts[rnd.Next(firsts.Length)];
      if (i % 4 > 1) a[1] = new byte[] { 15, 16, 31, 32, 63, 64, 127, 128, 168 }[rnd.Next(9)];
      uint v = (uint)(a[0] << 24 | a[1] << 16 | a[2] << 8 | a[3]);
      bool want = within(v, 0x7F000000, 8) || within(v, 0x0A000000, 8) || within(v, 0xAC100000, 12) || within(v, 0xC0A80000, 16) || within(v, 0x64400000, 10);
      IPAddress ip = new IPAddress(a);
      Assert.True(want == Subnet.IsLocal(ip), "seed " + seed + " run " + i + " " + ip);
      if (a[0] != 127) Assert.True(want == Subnet.IsLocal(ip.MapToIPv6()), "mapped: seed " + seed + " run " + i + " " + ip);
    }
    Assert.False(Subnet.IsLocal(IPAddress.Parse("2001:db8::1")));
    Assert.Contains("if (!Subnet.IsLocal(from)) { code = 403;", Repo.Read("Remote/RemoteServer.cs"));   // no test can connect from a public address
  }

  // ---------- admin key and storage ----------
  [Fact] public void TheAdminKeyIsMadeOnceKeptAndNotADeviceToken() {
    string dir = Make.TempDir(); AccessStore a = Make.Store(dir);
    Assert.Matches("^[0-9a-f]{32}$", a.AdminKey); Assert.NotEqual(a.AdminKey, Make.Store().AdminKey);
    a.SetLockBoards(false); a.SetBlockAll(true);
    AccessStore b = Make.Store(dir);
    Assert.Equal(a.AdminKey, b.AdminKey); Assert.True(b.BlockAll); Assert.False(b.LockBoards); Assert.True(Make.Store().LockBoards);
    b.SetBlockAll(false); Assert.Null(b.Find(b.AdminKey, T0)); Assert.True(b.IsAdmin(a.AdminKey));
  }

  [Fact] public void EverythingWrittenToTheFileGoesThroughProtect() {
    string path = Path.Combine(Make.TempDir(), "access.dat");
    Func<byte[], byte[]> flip = x => x.Select(c => (byte)(c ^ 0x5A)).ToArray();
    AccessStore a = new AccessStore(path, flip, flip); Device d = Pair(a, "Phone", 0);
    string raw = Encoding.UTF8.GetString(File.ReadAllBytes(path)), plain = Encoding.UTF8.GetString(flip(File.ReadAllBytes(path)));
    Assert.DoesNotContain(a.AdminKey, raw); Assert.DoesNotContain(d.Token, raw);
    Assert.Contains("admin=" + a.AdminKey, plain); Assert.Contains(d.Token, plain);
    string dp = Repo.Read("Access/Dpapi.cs");
    Assert.Contains("ProtectedData.Protect(b, Entropy, DataProtectionScope.CurrentUser)", dp);
    Assert.Contains("\"LampSync\", \"access.dat\"", dp);
  }

  [Fact] public void AFileThatCannotBeDecryptedStartsWithNoDevicesAndANewKey() {
    string dir = Make.TempDir(); AccessStore a = Make.Store(dir); Device d = Pair(a, "Phone", 0);
    AccessStore b = new AccessStore(Path.Combine(dir, "access.dat"), x => x, x => { throw new System.Security.Cryptography.CryptographicException(); });
    Assert.NotEqual(a.AdminKey, b.AdminKey); Assert.Empty(b.Devices()); Assert.Null(b.Find(d.Token, T0));
  }

  [Fact] public void OneFailedReadKeepsTheOldFile() {
    KnownGap.Reproduces("F-ACC-05", () => {
      string dir = Make.TempDir(), path = Path.Combine(dir, "access.dat");
      Pair(Make.Store(dir), "Phone", 0); byte[] before = File.ReadAllBytes(path);
      try { new AccessStore(path, x => x, x => { throw new IOException("in use"); }); }
      catch (IOException) { }   // refusing to start is also a fix
      Assert.True(Directory.GetFiles(dir).Any(f => File.ReadAllBytes(f).SequenceEqual(before)), "the only copy of the key and devices was overwritten");
    });
  }

  [Fact] public void SavingReplacesTheFileInOneStep() {
    KnownGap.Reproduces("F-ACC-06", () => {
      string dir = Make.TempDir(), path = Path.Combine(dir, "access.dat");
      AccessStore a = Make.Store(dir); byte[] before = File.ReadAllBytes(path);
      using (FileStream old = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
        a.SetBlockAll(true);
        KnownGap.Setup(!File.ReadAllBytes(path).SequenceEqual(before), "a save happened");
        byte[] seen = new byte[before.Length + 64]; int n = old.Read(seen, 0, seen.Length);
        Assert.Equal(before, seen.Take(n).ToArray());   // an atomic replace leaves the old file whole; rewriting in place does not
      }
    });
  }

  [Fact] public void ARemovalThatCannotBeSavedIsReported() {
    KnownGap.Reproduces("F-ACC-07", () => {
      string path = Path.Combine(Make.TempDir(), "access.dat"); bool full = false;
      AccessStore a = new AccessStore(path, x => { if (full) throw new IOException("disk full"); return x; }, x => x);
      Device d = Pair(a, "Old phone", 0); full = true;
      bool told = false;
      try { told = !a.Remove(d.Id); } catch (IOException) { told = true; }
      Assert.True(told || new AccessStore(path, x => x, x => x).Find(d.Token, T0) == null, "removed, no error, and back after a restart");
    });
  }

  // ---------- boards ----------
  [Fact] public void AnOpenBoardIsClaimedOnTheNextPass() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    using (FakeBoard b = fw.Start()) {
      Board x = b.Join(hub);
      Pass(l);
      Assert.Matches("^[0-9a-f]{32}$", fw.Salt); Assert.Equal(store.BoardKey("F958", fw.Salt), fw.Key); Assert.NotEqual(store.AdminKey, fw.Key); Assert.Single(b.Seen("/admin/claim"));
      Assert.Equal(fw.Key, x.Key); Assert.NotNull(hub.AnyState());   // known and readable right away
    }
    Assert.Contains("wake.WaitOne(5000)", Repo.Read("Access/BoardLock.cs"));
  }

  [Fact] public void TheBoardListFollowsApprovedDevices() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    Device a = Pair(store, "A", 0), c = Pair(store, "C", 1);
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); fw.Tok[0] = new string('e', 32);   // a token the laptop does not know
      Func<string[]> has = () => fw.Tok.Where(x => x != null).OrderBy(x => x).ToArray();
      Func<string[], string[]> sorted = x => x.OrderBy(y => y).ToArray();
      Pass(l); Assert.Equal(sorted(new[] { Sha(a.Token), Sha(c.Token) }), has());
      store.SetEnabled(a.Id, false); Pass(l); Assert.Equal(new[] { Sha(c.Token) }, has());
      store.SetEnabled(a.Id, true); Pass(l); Assert.Equal(sorted(new[] { Sha(a.Token), Sha(c.Token) }), has());
      store.SetViewOnly(c.Id, true); Pass(l); Assert.Equal(new[] { Sha(a.Token) }, has());
      store.SetViewOnly(c.Id, false); Pass(l); Assert.Equal(sorted(new[] { Sha(a.Token), Sha(c.Token) }), has());
      store.SetBlockAll(true); Pass(l); Assert.Empty(has());
      store.SetBlockAll(false); Pass(l); store.Remove(c.Id); Pass(l); Assert.Equal(new[] { Sha(a.Token) }, has());
      store.RemoveAll(); Pass(l); Assert.Empty(has());
    }
  }

  [Fact] public void AFailedSyncIsRetriedAndAGoodOneWaitsSixtySeconds() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    bool broken = false;
    using (FakeBoard b = new FakeBoard(p => broken && p.StartsWith("/admin") ? FakeBoard.Status(500, "busy") : fw.Answer(p))) {
      fw.Address = b.Ip; Claim(hub, l, b); broken = true;
      Pass(l); Pass(l); Assert.Equal(2, b.Seen("/admin/list").Count);   // no back-off: every pass tries again
      broken = false; Pass(l); Pass(l); Assert.Equal(3, b.Seen("/admin/list").Count);
      store.SetBlockAll(true); Pass(l); Assert.Equal(4, b.Seen("/admin/list").Count);   // a change is pushed at once
      var done = (Dictionary<string, KeyValuePair<int, DateTime>>)Priv.Get(l, "done");
      done[b.Ip] = new KeyValuePair<int, DateTime>(store.Version, DateTime.Now.AddSeconds(-59)); Pass(l); Assert.Equal(4, b.Seen("/admin/list").Count);
      done[b.Ip] = new KeyValuePair<int, DateTime>(store.Version, DateTime.Now.AddSeconds(-61)); Pass(l); Assert.Equal(5, b.Seen("/admin/list").Count);
    }
  }

  [Fact] public void ForeignAndOldBoardsGetNoAdminCalls() {
    foreach (bool lockBoards in new[] { true, false }) {
      Hub hub = Make.Hub(); AccessStore store = Make.Store(); store.SetLockBoards(lockBoards); BoardLock l = Lock(hub, store); Pair(store, "A", 0);
      using (FakeBoard foreign = new FakeBoard(p => FakeBoard.Ok(State(true, false))))
      using (FakeBoard old = new FakeBoard(p => FakeBoard.Ok("{\"id\":\"0LD1\",\"v\":2,\"lamps\":[]}"))) {
        Assert.True(foreign.Join(hub, "hello id=F958 v=4 drives=ab locked=1").Foreign); old.Join(hub, "hello id=0LD1 v=2 drives=ab");
        Pass(l);
        Assert.Empty(foreign.Seen("/admin")); Assert.Empty(old.Seen("/admin"));
      }
    }
  }

  [Fact] public void TurningBoardLockOffUnlocksOurBoards() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); store.SetLockBoards(false); Pass(l);
      Assert.Equal("", fw.Key); Assert.Single(b.Seen("/admin/unlock"));
    }
  }

  // ---------- hosts that are not ours ----------
  const string RogueHello = "hello id=BEEF v=4 drives=ab locked=1";
  static string Requests(FakeBoard b) { return string.Join(" ", b.Seen("").ToArray()); }

  // The strong rogue: the real board's id and salt, and a proof it got by passing the laptop's nonce on to the real board.
  static FakeBoard Relay(Firmware real) {
    return new FakeBoard(p => p.StartsWith("/state") ? FakeBoard.Ok(real.Answer(p).Value.Replace("\"locked\":false", "\"locked\":true")) : FakeBoard.Ok(p.StartsWith("/admin/list") ? "{\"tokens\":[]}" : "ok"));
  }

  [Fact] public void AHostThisLaptopNeverClaimedDoesNotReceiveTheKeyOverHttp() {
    foreach (bool lockedReal in new[] { false, true }) {
      Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Device d = Pair(store, "Phone", 0); Firmware fw = new Firmware();
      store.SetLockBoards(lockedReal);
      using (FakeBoard real = fw.Start()) using (FakeBoard rogue = Relay(fw)) {
        Board x = real.Join(hub); Pass(l); Priv.Call(hub, "Refresh", x); Pass(l);
        KnownGap.Setup(lockedReal == x.Locked && lockedReal == (x.Key != null), "the real board");
        Appear(hub, rogue, "hello id=F958 v=4 drives=ab locked=1"); Pass(l);
        hub.Cmd("lamp=both&power=1"); hub.ConfigAll("na=Desk"); real.WaitFor("/config"); Thread.Sleep(300);
        Assert.NotEmpty(rogue.Seen("/state"));
        Assert.DoesNotContain(rogue.Seen(""), r => r.Contains("k=") || r.Contains(store.AdminKey) || r.Contains(d.Token) || r.Contains(Sha(d.Token)) || (fw.Key != "" && r.Contains(fw.Key)));
        Assert.Empty(rogue.Seen("/admin")); Assert.Empty(rogue.Seen("/cmd"));
      }
    }
  }

  // A UDP listener on a loopback address of its own, so port 4210 is free.
  static UdpClient Listener(out string ip) {
    Random r = new Random(Guid.NewGuid().GetHashCode()); ip = "127." + r.Next(2, 250) + "." + r.Next(250) + "." + r.Next(2, 250);
    UdpClient u = new UdpClient(new IPEndPoint(IPAddress.Parse(ip), Hub.Port)); u.Client.ReceiveTimeout = 1000;
    return u;
  }
  static string Heard(UdpClient u) {   // "" = nothing sent
    IPEndPoint from = null;
    try { return Encoding.ASCII.GetString(u.Receive(ref from)); }
    catch (SocketException e) { KnownGap.Setup(e.SocketErrorCode == SocketError.TimedOut || e.SocketErrorCode == SocketError.WouldBlock, "receive: " + e.SocketErrorCode); return ""; }
  }

  [Fact] public void AHostThisLaptopNeverClaimedDoesNotReceiveTheKeyOverUdp() {
    foreach (bool lockedReal in new[] { false, true }) {
      Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware(); string ip;
      store.SetLockBoards(lockedReal);
      using (FakeBoard real = fw.Start()) using (UdpClient rogue = Listener(out ip)) {
        real.Join(hub); Pass(l);
        Priv.Call(hub, "Hello", "hello id=F958 v=4 drives=ab locked=1", ip);
        hub.SendUdp("a=4,50,0 b=4,50,0");
        Assert.Equal("", Heard(rogue));
      }
    }
  }

  [Fact] public void AHostThisLaptopNeverClaimedDoesNotReceiveDeviceTokens() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Device d = Pair(store, "Phone", 0);
    using (FakeBoard rogue = new FakeBoard(p => FakeBoard.Ok(p.StartsWith("/state") ? State(true).Replace("F958", "BEEF") : p.StartsWith("/admin/list") ? "{\"tokens\":[]}" : "ok"))) {
      Appear(hub, rogue, RogueHello);   // it answers as if it accepted the key
      Pass(l);
      Assert.DoesNotContain(rogue.Seen("/"), x => x.Contains(d.Token) || x.Contains(Sha(d.Token)));
    }
  }

  [Fact] public void AViewOnlyTokenCannotCommandABoard() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    Device d = Pair(store, "TV", 0, true), full = Pair(store, "Phone", 1);
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); Pass(l);
      KnownGap.Setup(fw.Tok.Contains(Sha(full.Token)), "board synced");
      Assert.Equal(401, fw.Answer("/cmd?lamp=both&power=0&k=" + d.Token).Key);
    }
  }

  [Fact] public void ARemovedDeviceLeavesAFullBoard() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    List<Device> d = Enumerable.Range(0, 8).Select(i => Pair(store, "D" + i, i)).ToList();
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); Pass(l);
      KnownGap.Setup(fw.Tok.All(x => x != null), "board full");
      store.Remove(d[0].Id); Pair(store, "New phone", 20);   // while the board is switched off or out of reach
      for (int i = 0; i < 3; i++) Pass(l);
      Assert.DoesNotContain(Sha(d[0].Token), fw.Tok);
    }
  }

  [Fact] public void TheDocDoesNotPromiseCommandsToViewOnlyDevices() {
    Assert.DoesNotContain("(`/api/cmd`, `/api/state` with header `x-key: <token>`), which works even for boards on v2 firmware and for view-only devices", Repo.Read("docs/access-control.md"));
  }

  // ---------- keys and proofs ----------
  [Fact] public void TheKnownAnswersOfTheProtocolHold() {
    string dir = Make.TempDir();
    File.WriteAllText(Path.Combine(dir, "access.dat"), "admin=" + new string('a', 32) + "\nsecret=00112233445566778899aabbccddeeff\n");
    AccessStore a = Make.Store(dir);
    string k = a.BoardKey("F958", "0f1e2d3c4b5a69788796a5b4c3d2e1f0"), n = "a0a1a2a3a4a5a6a7a8a9aaabacadaeaf";
    Assert.Equal("9976e325c27172d1c6f60e353400b114", k); Assert.Equal(new string('a', 32), a.BoardKey("F958", ""));
    Assert.Equal("f23f573cb8f549472483693b6f687481b9ac7120cdf5bcb9ff02d655c93224b6", AccessStore.Hmac(k, n + "|192.168.1.17"));
    Assert.Equal("33b1dcbdf38a352decc8e894a5ecebd70cd4e44a2002ad126f1f68ad06a41d27", AccessStore.Hmac(k, "read|" + n));
    Assert.Equal("0d6ba19b62531ccb0deb8804313eca283c69560f66f1b7b8a2c1592ae8c35c6b", AccessStore.Sha256("22222222222222222222222222222222"));
    Assert.Equal("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843", AccessStore.Hmac("Jefe", "what do ya want for nothing?"));
  }

  [Fact] public void AnOlderFileGetsASecretAndKeepsEverythingElse() {
    string dir = Make.TempDir(), admin = new string('a', 32), token = new string('b', 32);
    File.WriteAllText(Path.Combine(dir, "access.dat"), "admin=" + admin + "\nblock=0\nlockboards=0\ndev=d1\tPhone\t" + token + "\t" + T0.Ticks + "\t1\t0\n");
    AccessStore a = Make.Store(dir);
    string saved = File.ReadAllLines(Path.Combine(dir, "access.dat")).Single(x => x.StartsWith("secret="));
    Assert.Matches("^secret=[0-9a-f]{32}$", saved);
    AccessStore b = Make.Store(dir);
    Assert.Equal(admin, b.AdminKey); Assert.False(b.LockBoards); Assert.Equal(token, b.Devices().Single().Token);
    Assert.Equal(a.BoardKey("F958", new string('c', 32)), b.BoardKey("F958", new string('c', 32)));
    Assert.Contains(saved, File.ReadAllLines(Path.Combine(dir, "access.dat")));
  }

  [Fact] public void ABoardClaimedByTheOldAppGetsANewKeyAndKeepsTheDevices() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Device d = Pair(store, "Phone", 0);
    Firmware fw = new Firmware { Key = store.AdminKey }; fw.Tok[0] = Sha(d.Token);
    using (FakeBoard b = fw.Start()) {
      b.Join(hub, "hello id=F958 v=4 drives=ab locked=1");
      Pass(l);
      Assert.Matches("^[0-9a-f]{32}$", fw.Salt); Assert.NotEqual(store.AdminKey, fw.Key);
      Pass(l);
      Assert.Equal(new[] { Sha(d.Token) }, fw.Tok.Where(x => x != null).ToArray());
      Assert.Equal(401, fw.Answer("/cmd?power=0&k=" + store.AdminKey).Key); Assert.Equal(200, fw.Answer("/cmd?power=0&k=" + d.Token).Key);
    }
  }

  [Fact] public void ABoardThatStopsProvingItselfGetsNoMoreKey() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    bool gone = false; string other = "{\"id\":\"F958\",\"v\":4,\"locked\":true}";
    foreach (KeyValuePair<int, string> answer in new[] { FakeBoard.Ok(other), FakeBoard.Status(404, "no"), FakeBoard.Ok("not json") }) {
      gone = false; fw.Key = fw.Salt = "";
      using (FakeBoard b = new FakeBoard(p => gone ? answer : fw.Answer(p))) {
        fw.Address = b.Ip;
        Claim(hub, l, b); Board x = hub.Live().Single(y => y.Ip == b.Ip);
        gone = true; Priv.Call(hub, "Refresh", x);
        Assert.Null(x.Key);
        int before = b.Seen("").Count;
        hub.Cmd("power=1"); hub.Config(x, "na=Desk"); Assert.Throws<Exception>(() => Hub.ScanBoard(x)); Thread.Sleep(200);
        Assert.Equal(before, b.Seen("").Count);
      }
    }
  }

  [Fact] public void AFailedPollKeepsCommandsGoingForTenSecondsOnly() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    bool dead = false;
    using (FakeBoard b = new FakeBoard(p => { if (dead && p.StartsWith("/state")) throw new IOException("closes without answering"); return fw.Answer(p); })) {
      fw.Address = b.Ip; Claim(hub, l, b); Board x = hub.Live()[0];
      dead = true; Assert.False((bool)Priv.Call(hub, "Refresh", x));
      x.ProvenAt = DateTime.UtcNow.AddSeconds(-9); Hub.Call(x, "/cmd", "power=1", null, 2000);
      Assert.Single(b.Seen("/cmd?power=1&k=" + fw.Key));
      x.ProvenAt = DateTime.UtcNow.AddSeconds(-11); Assert.Throws<Exception>(() => Hub.Call(x, "/cmd", "power=0", null, 2000));
      Assert.Empty(b.Seen("/cmd?power=0"));
    }
  }

  [Fact] public void ProofsAreRenewedWithoutWaitingForThePoll() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); Board x = hub.Live()[0];
      DateTime old = DateTime.UtcNow.AddSeconds(-9); x.ProvenAt = old;
      Thread t = new Thread(() => Priv.Call(hub, "KeepProofs")) { IsBackground = true }; t.Start();
      for (int i = 0; i < 300 && x.ProvenAt == old; i++) Thread.Sleep(10);
      hub.Running = false; t.Join(3000);
      Assert.True(x.ProvenAt > old);
    }
  }

  [Fact] public void EachBoardGetsItsOwnKeyOnly() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store);
    Firmware f = new Firmware { Id = "AAAA" }, g = new Firmware { Id = "BBBB" };
    using (FakeBoard x = f.Start()) using (FakeBoard y = g.Start()) {
      x.Join(hub, "hello id=AAAA v=4 locked=0"); y.Join(hub, "hello id=BBBB v=4 locked=0"); Pass(l); Pass(l);
      KnownGap.Setup(f.Key != "" && g.Key != "", "both claimed");
      Assert.NotEqual(f.Key, g.Key);
      hub.Cmd("power=1"); Assert.True(x.WaitFor("/cmd?power=1&k=" + f.Key)); Assert.True(y.WaitFor("/cmd?power=1&k=" + g.Key));
      Assert.DoesNotContain(g.Key, Requests(x)); Assert.DoesNotContain(f.Key, Requests(y));
    }
    Hub h = Make.Hub(); h.UseAccess(store); string one, two;
    using (UdpClient u = Listener(out one)) using (UdpClient v = Listener(out two)) {
      foreach (string ip in new[] { one, two }) Priv.Call(h, "Hello", "hello id=" + (ip == one ? "AAAA" : "BBBB") + " v=4 locked=1", ip);
      foreach (Board bd in h.Live()) { bd.ProvenAt = DateTime.UtcNow; bd.ProvenKey = bd.Ip == one ? f.Key : g.Key; }
      h.SendUdp("a=1");
      Assert.Equal("k=" + f.Key + " a=1", Heard(u)); Assert.Equal("k=" + g.Key + " a=1", Heard(v));
    }
  }

  [Fact] public void ARogueWithTheSameIdDoesNotPushOutTheProvenBoard() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); Board x = hub.Live()[0];
      Priv.Call(hub, "Hello", "hello id=F958 v=4 drives=ab locked=1", "10.0.0.66");
      Assert.Contains(x, hub.Live()); Assert.Equal(2, hub.Live().Count);
      x.ProvenAt = DateTime.UtcNow.AddSeconds(-11);   // once it is no longer proven, a move drops the old address as before
      Priv.Call(hub, "Hello", "hello id=F958 v=4 drives=ab locked=1", "10.0.0.67");
      Assert.Equal("10.0.0.67", hub.Live().Single().Ip);
    }
  }

  [Fact] public void NoStateRequestContainsTheKey() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); string first = fw.Key; Priv.Call(hub, "Refresh", hub.Live()[0]);
      store.SetLockBoards(false); Pass(l); Priv.Call(hub, "Refresh", hub.Live()[0]);
      List<string> asked = b.Seen("/state");
      Assert.Contains(asked, r => r.Contains("&a="));
      Assert.DoesNotContain(asked, r => r.Contains("k=") || r.Contains(first) || r.Contains(store.AdminKey));
      Assert.Equal(asked.Count, asked.Select(r => Regex.Match(r, "n=([0-9a-f]{32})").Groups[1].Value).Distinct().Count());   // a fresh nonce each time
    }
  }

  [Fact] public void ALockedOldBoardGetsNoKeyNoCommandAndNoWifiPassword() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Pair(store, "Phone", 0);
    using (FakeBoard b = new FakeBoard(p => FakeBoard.Ok("{\"id\":\"F958\",\"v\":3,\"locked\":true}"))) {
      Board x = b.Join(hub, "hello id=F958 v=3 drives=ab locked=1");
      Pass(l); hub.Cmd("power=1"); hub.Config(x, "na=Desk");
      Exception ex = Assert.Throws<Exception>(() => Hub.ConnectBoard(x, "home", "not-a-real-password"));
      Assert.Equal("The board has not shown that it is yours, so nothing was sent.", ex.Message);
      Thread.Sleep(200);
      Assert.All(b.Seen(""), r => Assert.Matches("^/state\\?n=[0-9a-f]{32}$", r));
    }
  }

  [Fact] public void AFloodOfMadeUpBoardsKeepsTheRealOnes() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); BoardLock l = Lock(hub, store); Firmware fw = new Firmware();
    using (FakeBoard b = fw.Start()) {
      Claim(hub, l, b); Board x = hub.Live()[0];
      x.Seen = DateTime.Now.AddSeconds(-9);   // the quietest of all
      for (int i = 0; i < 200; i++) Priv.Call(hub, "Hello", "hello id=F" + i + " v=4 locked=1", "10.3.0." + i);
      Priv.Call(hub, "Hello", "hello id=NEW1 v=4 locked=0", "10.4.0.1");
      var boards = (Dictionary<string, Board>)Priv.Get(hub, "boards");
      var known = (Dictionary<string, string[]>)Priv.Get(hub, "known");
      Assert.Equal(32, boards.Count); Assert.Equal(32, known.Count);
      Assert.Contains(x, boards.Values); Assert.True(known.ContainsKey("F958"));
      Assert.Contains("10.4.0.1", boards.Keys); Assert.True(known.ContainsKey("NEW1"));
    }
  }

  // ---------- firmware promises in docs/access-control.md ----------
  [Fact] public void TheDevicesPageNamesForeignAndOldBoards() {
    string page = Repo.Read("Pages/DevicesPage.cs");
    Assert.Contains("\"locked, and not by this laptop (see docs/access-control.md to reset)\"", page);
    Assert.Contains("\"old firmware (v\" + b.V + (b.Locked ? \"): flash v4 before this app can use it\" : \"): answers anyone on your Wi-Fi\")", page);
    Assert.Contains("\"checking…\"", page);
  }
}
