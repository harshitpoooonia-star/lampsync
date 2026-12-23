using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Xunit;

// docs/spec/pc-api.md: the laptop's phone-control server.
public class ApiSpec {
  const int StrangerRuns = 1500, GarbageRuns = 400, AssetRuns = 5000, QueryRuns = 400;

  class Rig : IDisposable {
    public readonly Hub Hub = Make.Hub(); public readonly AccessStore Store = Make.Store(); public readonly FakeBoard Board = new FakeBoard(); public readonly Phone Phone;
    int n;
    public Rig() { ThreadPool.SetMinThreads(64, 64); Hub.UseAccess(Store); Hub.Steps = 5; Board.Join(Hub); Phone = new Phone(Hub, Store); }
    public Device Device(bool viewOnly = false) {
      string why, tok; DateTime now = DateTime.UtcNow;
      PairRequest r = Store.Request("Dev", "10.9.0." + (++n), now, out why); Device d = Store.Approve(r.Id, viewOnly, now); Store.Status(r.Id, now, out tok);
      KnownGap.Setup(d != null, "device approved"); return d;
    }
    public KeyValuePair<int, string> Cmd(string q, string token) { return Phone.Get("/api/cmd?q=" + Uri.EscapeDataString(q), token); }
    public string Flags { get { return "" + Hub.SyncOn + Hub.MusicOn + Hub.PingPong + Hub.UseCover + Hub.Single + Hub.Steps; } }
    public void Dispose() { Phone.Dispose(); Board.Dispose(); }
  }
  static Dictionary<string, object> Json(KeyValuePair<int, string> a) { return Phone.Json(a.Value); }
  static string Keys(Dictionary<string, object> d) { return string.Join(",", d.Keys); }

  [Fact] public void RandomCallsWithoutAGoodTokenChangeNothing() {
    const int seed = 8101;
    using (Rig g = new Rig()) {
      Device off = g.Device(), gone = g.Device(), view = g.Device(true), good = g.Device();
      g.Store.SetEnabled(off.Id, false); g.Store.Remove(gone.Id);
      Random rnd = new Random(seed);
      string[] paths = { "state", "cmd", "sync", "music", "pingpong", "cover", "power", "", "pairx", "hello/x", "cmd/", "STATE", "../cmd" };
      string[] tokens = { null, "", off.Token, gone.Token, g.Store.AdminKey, good.Token.Substring(0, 31), good.Token + "0", good.Token.ToUpperInvariant(), new string('0', 32), view.Token };
      string[] queries = { "", "q=mode%3Dparty", "on=1", "on=0", "q=c%3D12&on=1", "name=x&id=y" };
      string flags = g.Flags; int before = g.Board.Requests.Count;
      for (int i = 0; i < StrangerRuns; i++) {
        string path = "/api/" + paths[rnd.Next(paths.Length)], query = queries[rnd.Next(queries.Length)], t = tokens[rnd.Next(tokens.Length)];
        if (t == view.Token && path == "/api/state") t = off.Token;
        bool inQuery = t != null && rnd.Next(2) == 0;
        if (inQuery) query += "&k=" + t;
        string method = new[] { "GET", "POST", "PUT", "DELETE" }[rnd.Next(4)];
        string extra = new[] { "", "Origin: http://" + g.Phone.Host + "\r\n", "Authorization: Bearer " + good.Token + "\r\n", "Cookie: x-key=" + good.Token + "\r\n", "x-forwarded-for: 127.0.0.1\r\n" }[rnd.Next(5)];
        string req = method + " " + path + "?" + query + " HTTP/1.1\r\nHost: " + g.Phone.Host + "\r\n" + (!inQuery && t != null ? "X-Key: " + t + "\r\n" : "") + extra + "\r\n";
        KeyValuePair<int, string> a = g.Phone.Raw(req);
        Assert.True((a.Key == 401 || a.Key == 403) && g.Flags == flags, "seed " + seed + " run " + i + " got " + a.Key + " for " + req);
      }
      Thread.Sleep(200);
      Assert.Equal(before, g.Board.Requests.Count);
      Assert.Equal(200, g.Phone.Get("/api/state", good.Token).Key);
    }
  }

  [Fact] public void HelloNeedsNothingAndSaysWhetherPairingIsOpen() {
    using (Rig g = new Rig()) {
      KeyValuePair<int, string> a = g.Phone.Get("/api/hello");
      Assert.Equal(200, a.Key); Assert.Equal("app,pairing", Keys(Json(a))); Assert.Equal("Lamp Sync", Json(a)["app"]); Assert.Equal(true, Json(a)["pairing"]);
      g.Store.SetBlockAll(true); Assert.Equal(false, Json(g.Phone.Get("/api/hello"))["pairing"]);
      g.Store.SetBlockAll(false); g.Phone.Server.Enabled = false; Assert.Equal(false, Json(g.Phone.Get("/api/hello"))["pairing"]);
    }
  }

  [Fact] public void SwitchedOffEveryOtherCallIsRefused() {
    using (Rig g = new Rig()) {
      Device d = g.Device(); g.Phone.Server.Enabled = false;
      foreach (string p in new[] { "/api/pair?name=a", "/api/pair/status?id=x", "/api/state", "/api/cmd?q=mode%3Dparty" }) Assert.Equal(403, g.Phone.Get(p, d.Token).Key);
      Assert.Equal(4, g.Phone.Server.Refused); Assert.Empty(g.Store.Pending(DateTime.UtcNow)); Assert.Empty(g.Board.Seen("/cmd"));
      Assert.Equal(200, g.Phone.Get("/").Key);
    }
  }

  [Fact] public void PairingOverHttpHandsTheTokenOutOnce() {
    using (Rig g = new Rig()) {
      PairRequest told = null; g.Phone.Server.Asked += r => told = r;
      KeyValuePair<int, string> a = g.Phone.Get("/api/pair?name=My+%3Cphone%3E");
      Assert.Equal(200, a.Key); Assert.Equal("id,code,name,expiresIn", Keys(Json(a)));
      Assert.Equal("My phone", Json(a)["name"]); Assert.Equal(300, Json(a)["expiresIn"]); Assert.Matches("^[0-9]{4}$", (string)Json(a)["code"]);
      string id = (string)Json(a)["id"]; Assert.Equal(id, told.Id); Assert.Equal("127.0.0.1", told.Ip);
      KeyValuePair<int, string> again = g.Phone.Get("/api/pair?name=b");
      Assert.Equal(403, again.Key); Assert.StartsWith("Slow down", (string)Json(again)["error"]); Assert.Equal(1, g.Phone.Server.Refused);
      Assert.Equal("{\"status\":\"pending\"}", g.Phone.Get("/api/pair/status?id=" + id).Value);
      Device d = g.Store.Approve(id, false, DateTime.UtcNow);
      Dictionary<string, object> s = Json(g.Phone.Get("/api/pair/status?id=" + id));
      Assert.Equal("approved", s["status"]); Assert.Equal(d.Token, s["token"]);
      Assert.Equal("{\"status\":\"unknown\"}", g.Phone.Get("/api/pair/status?id=" + id).Value);
      Assert.Equal("{\"status\":\"unknown\"}", g.Phone.Get("/api/pair/status").Value);
      Assert.Equal(200, g.Phone.Get("/api/state?k=" + d.Token).Key);
    }
  }

  [Fact] public void AnotherWebsitesOriginIsRefused() {
    using (Rig g = new Rig()) {
      Device d = g.Device();
      foreach (string origin in new[] { "http://evil.example", "null", "http://127.0.0.1", "http://" + g.Phone.Host + ".evil.example" }) {
        Assert.Equal(403, g.Phone.Get("/api/pair?name=x", null, "Origin: " + origin + "\r\n").Key);
        Assert.Equal(403, g.Phone.Get("/api/state", d.Token, "Origin: " + origin + "\r\n").Key);
      }
      Assert.Empty(g.Store.Pending(DateTime.UtcNow));
      Assert.Equal(200, g.Phone.Get("/api/state", d.Token, "Origin: http://" + g.Phone.Host + "\r\n").Key);
    }
  }

  [Fact] public void StateHasTheListedFields() {
    using (Rig g = new Rig()) {
      Device view = g.Device(true);
      KeyValuePair<int, string> a = g.Phone.Get("/api/state", view.Token);
      Dictionary<string, object> s = Json(a);
      Assert.Equal("online,soundbar,speaker,mode,fx,steps,single,choice,doing,sync,music,pingpong,cover,bpm,lamps", Keys(s));
      Assert.Equal(1, s["online"]); Assert.Equal("colour", s["mode"]); Assert.Equal(23, s["fx"]); Assert.Equal(5, s["steps"]); Assert.Null(s["bpm"]);
      object[] lamps = (object[])s["lamps"]; Assert.Equal(2, lamps.Length);
      Dictionary<string, object> left = (Dictionary<string, object>)lamps[0], right = (Dictionary<string, object>)lamps[1];
      Assert.Equal("name,on,power,colour,colourName,level,found", Keys(left));
      Assert.Equal("Left", left["name"]); Assert.Equal(true, left["on"]); Assert.Equal("#ff0000", left["colour"]); Assert.Equal("red", left["colourName"]); Assert.Equal(2, left["level"]);
      Assert.Equal(false, right["on"]); Assert.Equal("#000000", right["colour"]); Assert.Equal("", right["colourName"]);
    }
  }

  [Fact] public void ViewOnlyGetsStateAndNothingElse() {
    using (Rig g = new Rig()) {
      Device view = g.Device(true); string flags = g.Flags;
      foreach (string p in new[] { "cmd?q=mode%3Dparty", "sync?on=0", "music?on=1", "pingpong?on=1", "cover?on=1", "power?on=0", "nothing" }) Assert.Equal(403, g.Phone.Get("/api/" + p, view.Token).Key);
      Assert.Equal(flags, g.Flags); Thread.Sleep(100); Assert.Empty(g.Board.Seen("/cmd"));
      Assert.Equal(200, g.Phone.Get("/api/state", view.Token).Key);
    }
  }

  [Fact] public void SwitchRoutesSetTheirFlag() {
    using (Rig g = new Rig()) {
      string t = g.Device().Token;
      Func<string, Dictionary<string, object>> get = p => { KeyValuePair<int, string> a = g.Phone.Get("/api/" + p, t); Assert.Equal(200, a.Key); return Json(a); };
      Assert.Equal(false, get("sync?on=0")["sync"]); Assert.False(g.Hub.SyncOn); Thread.Sleep(100); Assert.Empty(g.Board.Seen("/cmd"));
      Assert.Equal(true, get("sync?on=1")["sync"]); Assert.True(g.Board.WaitFor("/cmd?mode=sync&lamp=both&power=1"));
      Assert.Equal(false, get("sync")["sync"]);
      Assert.Equal(true, get("pingpong?on=1")["pingpong"]); Assert.True(g.Hub.PingPong); Assert.Equal(false, get("pingpong?on=yes")["pingpong"]);
      Assert.Equal(true, get("cover?on=1")["cover"]); Assert.True(g.Hub.UseCover); Assert.Equal(false, get("cover?on=0")["cover"]);
      g.Hub.MusicOn = true; Assert.Equal(false, get("music?on=0")["music"]); Assert.False(g.Hub.MusicOn);
      get("power?on=1"); Assert.True(g.Board.WaitFor("/cmd?lamp=both&power=1"));
      get("power"); Assert.True(g.Board.WaitFor("/cmd?lamp=both&power=0"));
      KeyValuePair<int, string> bad = g.Phone.Get("/api/nothing", t); Assert.Equal(400, bad.Key); Assert.Equal("Unknown call", Json(bad)["error"]);
    }
  }

  [Fact] public void RandomCommandsAreForwardedOnlyWithAllowedCharacters() {
    const int seed = 8104; const string ok = "abcdefghijklmnopqrstuvwxyz0123456789=&_.-", other = "ABZ ,;:/?#%+\"'<>\\\r\n\t\u00e9";
    using (Rig g = new Rig()) {
      Device d = g.Device(); Random rnd = new Random(seed);
      for (int i = 0; i < QueryRuns; i++) {
        int len = rnd.Next(8) == 0 ? 78 + rnd.Next(6) : rnd.Next(12);
        char[] c = new char[len]; for (int j = 0; j < len; j++) c[j] = len < 78 && rnd.Next(30) == 0 ? other[rnd.Next(other.Length)] : ok[rnd.Next(ok.Length)];
        string q = new string(c);
        if (q.EndsWith("\n")) continue;   // F-API-05
        bool want = q.Length >= 1 && q.Length <= 80 && q.All(x => ok.IndexOf(x) >= 0);
        KeyValuePair<int, string> a = g.Cmd(q, d.Token);
        string what = "seed " + seed + " run " + i + " q " + Uri.EscapeDataString(q);
        Assert.True(a.Key == (want ? 200 : 400), a.Key + ": " + what);
        if (!want) Assert.True((string)Json(a)["error"] == "Bad command", what);
      }
      Assert.Equal(400, g.Phone.Get("/api/cmd", d.Token).Key);
      Assert.Equal(200, g.Cmd("lamp=both&c=12", d.Token).Key); Assert.True(g.Board.WaitFor("/cmd?lamp=both&c=12"));
      Thread.Sleep(200);
      foreach (string r in g.Board.Seen("/cmd")) Assert.DoesNotContain(g.Store.AdminKey, r);   // an open board is sent no key
    }
  }

  [Fact] public void RandomBytesNeverStopTheServer() {
    const int seed = 8102;
    using (Rig g = new Rig()) {
      Device d = g.Device(); Random rnd = new Random(seed); int port = int.Parse(g.Phone.Host.Split(':')[1]);
      string[] bits = { "GET ", "/api/", "cmd", "pair", "?", "&", "=", "%", "%zz", "\r\n", "\r\n\r\n", " ", ":", "Host", "Origin: //", "x-key: ", "..", "/", "\0" };
      for (int i = 0; i < GarbageRuns; i++) {
        byte[] b;
        if (i % 2 == 0) { b = new byte[rnd.Next(1, 6000)]; rnd.NextBytes(b); }
        else b = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, rnd.Next(1, 40)).Select(_ => bits[rnd.Next(bits.Length)])));
        using (TcpClient c = new TcpClient()) {
          c.Connect(IPAddress.Loopback, port); c.GetStream().Write(b, 0, b.Length);
          if (i % 3 == 0) c.LingerState = new LingerOption(true, 0);   // hang up with a reset, before the reply
        }
        if (i % 20 == 19) Assert.True(g.Phone.Get("/api/state", d.Token).Key == 200, "seed " + seed + " run " + i);
      }
      Thread.Sleep(200);
      Assert.Equal(200, g.Phone.Get("/api/state", d.Token).Key);
    }
  }

  // ---------- web app files ----------
  static byte[] Embedded(string name) {
    using (Stream s = typeof(RemoteServer).Assembly.GetManifestResourceStream("web." + name)) using (MemoryStream m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); }
  }

  [Fact] public void RandomNamesOnlyEverGiveEmbeddedWebFiles() {
    const int seed = 8103;
    string[] files = { "index.html", "icon.png", "manifest.webmanifest" };
    Assert.Equal(files.Select(f => "web." + f).OrderBy(x => x), typeof(RemoteServer).Assembly.GetManifestResourceNames().Where(x => x.StartsWith("web.")).OrderBy(x => x));
    Random rnd = new Random(seed);
    string outside = Path.Combine(Make.TempDir(), "secret.txt"); File.WriteAllText(outside, "secret");
    string[] bits = { "index", ".html", "icon", ".png", "manifest", ".webmanifest", "web.", "..", ".", "/", "\\", "%2e", "%2f", "etc", "passwd", "LampSync", "access.dat", "INDEX", " ", "\0", outside, "" };
    for (int i = 0; i < AssetRuns; i++) {
      string name = i < files.Length ? files[i] : string.Concat(Enumerable.Range(0, rnd.Next(1, 5)).Select(_ => bits[rnd.Next(bits.Length)]));
      byte[] got = (byte[])Priv.CallStatic(typeof(RemoteServer), "Asset", name, "text/plain");
      string what = "seed " + seed + " run " + i + " name " + Uri.EscapeDataString(name);
      if (files.Contains(name)) Assert.True(got != null && got.SequenceEqual(Embedded(name)), what);
      else Assert.True(got == null, what);
    }
  }

  [Fact] public void TheWebAppIsServedWithoutAToken() {
    using (Rig g = new Rig()) {
      string index = Encoding.UTF8.GetString(Embedded("index.html"));
      Assert.Equal(index, g.Phone.Get("/").Value); Assert.Equal(index, g.Phone.Get("/index.html?x=1").Value);
      Assert.Equal(200, g.Phone.Get("/manifest.webmanifest").Key); Assert.Equal(200, g.Phone.Get("/icon.png").Key);
      foreach (string p in new[] { "/nothing", "/../LampSync.cs", "//etc/passwd", "/web.index.html", "/api" }) Assert.Equal(404, g.Phone.Get(p).Key);
      using (TcpClient c = new TcpClient()) {
        c.Connect(IPAddress.Loopback, int.Parse(g.Phone.Host.Split(':')[1]));
        byte[] req = Encoding.ASCII.GetBytes("GET /manifest.webmanifest HTTP/1.1\r\n\r\n"); c.GetStream().Write(req, 0, req.Length);
        string reply = new StreamReader(c.GetStream()).ReadToEnd();
        foreach (string h in new[] { "Content-Type: application/manifest+json", "Cache-Control: no-store", "X-Content-Type-Options: nosniff", "Connection: close" }) Assert.Contains(h, reply);
      }
    }
  }

  // ---------- known gaps ----------
  [Fact] public void ARequestFromAnotherSiteWithoutOriginCannotStartPairing() {
    KnownGap.Reproduces("F-API-01", () => {
      using (Rig g = new Rig()) {   // what <img src="http://laptop:8780/api/pair?name=x"> on another site sends
        g.Phone.Get("/api/pair?name=x", null, "Referer: http://evil.example/\r\nSec-Fetch-Site: cross-site\r\nSec-Fetch-Mode: no-cors\r\n");
        Assert.Empty(g.Store.Pending(DateTime.UtcNow));
      }
    });
  }

  [Fact] public void AHostNameThatIsNotThisLaptopIsRefused() {
    KnownGap.Fixed("F-API-02", () => {
      using (Rig g = new Rig()) {
        g.Phone.Raw("GET /api/pair?name=x HTTP/1.1\r\nHost: evil.example:8780\r\nOrigin: http://evil.example:8780\r\n\r\n");
        Assert.Empty(g.Store.Pending(DateTime.UtcNow));
      }
    });
  }

  [Fact] public void SwitchingPhoneControlOffSurvivesARestart() {
    KnownGap.Fixed("F-API-03", () => {
      Hub hub = Make.Hub(); string dir = Make.TempDir();
      RemoteServer a = new RemoteServer(hub, Make.Store(dir)); a.Enabled = false; hub.SaveSettings();
      Hub next = Make.Hub(); Priv.Set(next, "settingsPath", Priv.Get(hub, "settingsPath")); next.LoadSettings();
      KnownGap.Setup(File.Exists((string)Priv.Get(hub, "settingsPath")), "settings were saved");
      Assert.False(new RemoteServer(next, Make.Store(dir)).Enabled);
    });
  }

  [Fact] public void ASlowRequestIsCutOff() {
    using (Rig g = new Rig()) {
      var clock = System.Diagnostics.Stopwatch.StartNew();
      string[] drip = new string[60]; for (int i = 0; i < drip.Length; i++) drip[i] = "G";   // one byte per 80 ms, never finished
      try { g.Phone.Raw(drip); } catch (IOException) { }
      Assert.True(clock.ElapsedMilliseconds < 4500, "held for " + clock.ElapsedMilliseconds + " ms");
    }
  }

  [Fact] public void SoundbarCommandGoesToOneBoard() {
    using (Rig g = new Rig()) using (FakeBoard other = new FakeBoard()) {
      Board b = other.Join(g.Hub, "hello id=EF48 v=4 drives=b locked=0");
      foreach (Board x in g.Hub.Live()) x.State["bar"] = 1;
      g.Hub.Cmd("spk=mute");
      SpinWait.SpinUntil(() => g.Board.Seen("/cmd").Count + other.Seen("/cmd").Count > 0, 3000); Thread.Sleep(300);
      Assert.Equal(1, g.Board.Seen("/cmd").Count + other.Seen("/cmd").Count);
    }
  }

  [Fact] public void SpeakerSwitchFollowsPowerAndCanBeCorrected() {
    using (Rig g = new Rig()) {
      g.Hub.Cmd("spk=power"); Assert.False(g.Hub.SpeakerOn);   // no soundbar board: nothing sent, nothing remembered
      foreach (Board x in g.Hub.Live()) x.State["bar"] = 1;
      g.Hub.Cmd("spk=power"); Assert.True(g.Hub.SpeakerOn);
      g.Hub.Cmd("spk=mute"); Assert.True(g.Hub.SpeakerOn);
      g.Hub.Cmd("spk=flip"); Assert.False(g.Hub.SpeakerOn);
      SpinWait.SpinUntil(() => g.Board.Seen("/cmd").Count >= 2, 3000); Thread.Sleep(300);
      Assert.Equal(2, g.Board.Seen("/cmd").Count);   // flip sends nothing
    }
  }

  [Fact] public void HeadersInASecondPacketStillCount() {
    KnownGap.Fixed("F-API-04", () => {
      using (Rig g = new Rig()) {
        Device d = g.Device();
        KeyValuePair<int, string> a = g.Phone.Raw("GET /api/state HTTP/1.1\r\nHost: " + g.Phone.Host + "\r\n", "x-key: " + d.Token + "\r\n\r\n");
        Assert.Equal(200, a.Key);
      }
    });
  }

  [Fact] public void ATrailingNewlineIsABadCommand() {
    KnownGap.Reproduces("F-API-05", () => {
      using (Rig g = new Rig()) Assert.Equal(400, g.Cmd("mode=party\n", g.Device().Token).Key);
    });
  }

  [Fact] public void AnApprovedDeviceCannotChangeTheBrightnessSteps() {
    KnownGap.Reproduces("F-API-06", () => {
      using (Rig g = new Rig()) {
        g.Cmd("steps=10", g.Device().Token); g.Board.WaitFor("/cmd", 1000);   // may never come
        Assert.Empty(g.Board.Seen("/cmd?steps="));
      }
    });
  }
}
