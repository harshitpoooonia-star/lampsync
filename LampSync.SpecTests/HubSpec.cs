using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Xunit;

// Checks for docs/spec/hub.md: Hub, settings, discovery, hotkey, USB, crash log.
public class HubSpec {
  const int Seed = 4211;

  // ---- helpers ----
  static void Prove(Board b, string key) { b.ProvenAt = DateTime.UtcNow; b.ProvenKey = key; }
  static string PathOf(Hub h) { return (string)Priv.Get(h, "settingsPath"); }
  static Dictionary<string, string[]> Known(Hub h) { return (Dictionary<string, string[]>)Priv.Get(h, "known"); }
  static Dictionary<string, Board> Boards(Hub h) { return (Dictionary<string, Board>)Priv.Get(h, "boards"); }
  static long Unix() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
  // Make.Hub() may have read the developer's own tray.txt: put every saved value back to its default.
  static Hub Fresh(string path = null) {
    Hub h = Make.Hub();
    h.LoudToggle = true; h.LoudSens = 50; h.MicId = ""; h.Hotkey = "Ctrl+Alt+L";
    h.Regions = new[] { new RectangleF(0, 0, 0.5f, 1), new RectangleF(0.5f, 0, 0.5f, 1) };
    if (path != null) Priv.Set(h, "settingsPath", path);
    return h;
  }
  static Hub Reload(Hub h) { Hub n = Fresh(PathOf(h)); n.LoadSettings(); return n; }
  static void Hello(Hub h, string line, string ip) { Priv.Call(h, "Hello", line, ip); }
  static void Age(Board b, double seconds) { b.Seen = DateTime.Now.AddSeconds(-seconds); }
  static string State(string id, string drives, string extra = "", int steps = 5, bool on = true, int shown = 4) {
    string lamp = "{\"power\":true,\"on\":" + (on ? "true" : "false") + ",\"shown\":" + shown + "}";
    return "{\"id\":\"" + id + "\",\"v\":3,\"drives\":\"" + drives + "\",\"steps\":" + steps + extra + ",\"lamps\":[" + lamp + "," + lamp + "]}";
  }
  static FakeBoard Board(Func<string> state) { return new FakeBoard(p => FakeBoard.Ok(p.StartsWith("/state") ? state() : "ok")); }
  static string[] Udp(Action act, int lines = 1) {
    using (UdpClient rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, Hub.Port))) {
      rx.Client.ReceiveTimeout = 2000; act();
      List<string> got = new List<string>(); IPEndPoint ep = null;
      for (int i = 0; i < lines; i++) got.Add(Encoding.ASCII.GetString(rx.Receive(ref ep)));
      return got.ToArray();
    }
  }

  // ---- sending ----
  [Fact] public void UdpLineHasColourPercentDarkPerLampAndTheKeyWhenThereIsOne() {
    Hub h = Fresh(); Hello(h, "hello id=A v=3 drives=ab", "127.0.0.1");
    ScreenSampler s = new ScreenSampler { Brightness = 1 }, d = new ScreenSampler { Brightness = 0, Dark = true };
    Assert.Equal("4,55,0", Priv.Call(h, "Part", 4, s));
    Assert.Equal("6,5,1", Priv.Call(h, "Part", 6, d));
    Assert.Equal("a=4,55,0 b=6,5,1", Udp(() => h.SendUdp("a=4,55,0 b=6,5,1"))[0]);
    Prove(h.Live()[0], "key-a");
    Assert.Equal("k=key-a a=1", Udp(() => h.SendUdp("a=1"))[0]);
  }

  [Fact] public void MusicSendsTheSameLineAndOneLampModeCopiesLampA() {
    Hub h = Fresh(); Hello(h, "hello id=A v=3 drives=ab", "127.0.0.1");
    HubSink sink = new HubSink(h);
    string[] got = Udp(() => { sink.Send(0, Color.Red, 1); sink.Send(1, Color.Blue, 0); }, 2);
    Assert.Equal(new[] { "a=4,55,0 b=7,0,0", "a=4,55,0 b=6,5,0" }, got);
    h.Single = true; sink = new HubSink(h);
    got = Udp(() => { sink.Send(1, Color.Blue, 1); sink.Send(2, Color.Blue, 1); sink.Send(0, Color.Lime, 1); });
    Assert.Equal("a=5,55,0 b=5,55,0", got[0]);
  }

  [Fact] public void PercentsLandOnTheStepLevels() {
    for (int steps = 2; steps <= 10; steps++) {
      for (int level = 0; level < steps; level++) Assert.Equal(5 + (int)Math.Round(50.0 * level / (steps - 1)), BrightnessSteps.Percent(level / (steps - 1f), steps));
      foreach (float low in new[] { -1f, float.NaN }) Assert.Equal(5, BrightnessSteps.Percent(low, steps));
      Assert.Equal(55, BrightnessSteps.Percent(2, steps));
    }
  }

  [Fact] public void CommandsGoToEveryLiveBoardWithTheKey() {
    Hub h = Fresh();
    using (FakeBoard x = Board(() => State("X", "a"))) using (FakeBoard y = Board(() => State("Y", "b"))) using (FakeBoard gone = Board(() => State("Z", "ab"))) {
      x.Join(h, "hello id=X drives=a"); y.Join(h, "hello id=Y drives=b"); Age(gone.Join(h, "hello id=Z"), 11);
      foreach (Board bd in h.Live()) Prove(bd, "key-" + bd.Id);
      // one call at a time: Mono now and then drops one of two requests sent to a host at the same moment
      h.Cmd("lamp=a&c=12");
      Assert.True(x.WaitFor("/cmd?lamp=a&c=12&k=key-X")); Assert.True(y.WaitFor("/cmd?lamp=a&c=12&k=key-Y"));
      h.ConfigAll("na=Desk");
      Assert.True(x.WaitFor("/config?na=Desk&k=key-X")); Assert.True(y.WaitFor("/config?na=Desk&k=key-Y"));
      h.Config(h.DrivenBy(0)[0], "drives=ab"); Assert.True(x.WaitFor("/config?drives=ab"));
      Assert.Empty(y.Seen("/config?drives")); Assert.Empty(gone.Seen("/cmd"));
    }
  }

  [Fact] public void ScreenModeWakeCalibrateAndStepsCommands() {
    Hub h = Fresh();
    using (FakeBoard b = Board(() => State("X", "ab"))) {
      b.Join(h);
      h.SyncMode(); Assert.True(b.WaitFor("/cmd?mode=sync&lamp=both&power=1"));
      h.ResetDarkest(); Assert.True(b.WaitFor("/cmd?calib=1"));
      h.SetSteps(99); Assert.Equal(10, h.Steps); Assert.True(b.WaitFor("/cmd?steps=10")); Assert.Contains("steps=10", File.ReadAllLines(PathOf(h)));
      h.Wake(1); Assert.True(b.WaitFor("/cmd?lamp=b&power=0"));
      Thread.Sleep(400); Assert.Empty(b.Seen("/cmd?lamp=b&power=1"));
      Assert.True(b.WaitFor("/cmd?lamp=b&power=1"));
      h.Wake(-1); Assert.True(b.WaitFor("/cmd?lamp=both&power=0"));
      Assert.True(b.WaitFor("/cmd?lamp=both&power=1"));
    }
  }

  [Fact] public void ABoardWithOtherStepsIsSetToTheAppsSteps() {
    Hub h = Fresh(); Assert.Equal(5, h.Steps);
    Assert.Contains("steps = 3", Repo.Read("firmware/lamp_hub/lamp_hub.ino"));
    using (FakeBoard b = Board(() => State("X", "ab", "", 3))) using (FakeBoard same = Board(() => State("Y", "ab"))) {
      b.Join(h); same.Join(h, "hello id=Y");
      Assert.True(b.WaitFor("/cmd?steps=5")); Assert.Empty(same.Seen("/cmd"));
    }
  }

  [Fact] public void AHungBoardDoesNotDelayTheOther() {
    Hub h = Fresh(); ManualResetEvent release = new ManualResetEvent(false);
    using (FakeBoard hung = new FakeBoard(p => { if (p.StartsWith("/cmd")) release.WaitOne(3000); return FakeBoard.Ok("ok"); }))
    using (FakeBoard ok = Board(() => State("Y", "b"))) {
      Hello(h, "hello id=X drives=a", hung.Ip); Hello(h, "hello id=Y drives=b", ok.Ip);
      try {
        h.Cmd("c=4"); Assert.True(hung.WaitFor("/cmd?c=4"));
        Assert.True(ok.WaitFor("/cmd?c=4", 1500), "second board waited for the hung one");
      } finally { release.Set(); }
    }
  }

  // ---- which board speaks for a lamp ----
  [Fact] public void ShowingComesFromTheDrivingBoardAndTheLowestDrivesWins() {
    Hub h = Fresh(); Assert.Equal(-2, h.Showing(0)); Assert.Null(h.PowerOff(0)); Assert.Equal(new[] { "Left", "Right" }, h.Names());
    h.ShowA = -1; h.ShowB = 6; Assert.Equal(-1, h.Showing(0)); Assert.Equal(6, h.Showing(1));
    using (FakeBoard both = Board(() => State("AB", "ab", ",\"names\":[\"Both\",\"B2\"]", 5, true, 12)))
    using (FakeBoard onlyB = Board(() => State("B", "b", ",\"names\":[\"OnlyB\",\"B1\"]", 5, true, 16)))
    using (FakeBoard onlyA = Board(() => State("A", "a", ",\"names\":[\"Desk\",\"Bed\"]", 5, false, 8))) {
      both.Join(h, "hello id=AB"); onlyB.Join(h, "hello id=B drives=b"); Board a = onlyA.Join(h, "hello id=A drives=a");
      Assert.Equal(-1, h.Showing(0));    // "a" sorts before "ab"; it says off
      Assert.Equal(12, h.Showing(1));    // "ab" sorts before "b"
      Assert.Equal(new[] { "Desk", "Bed" }, h.Names()); Assert.Equal("A", h.AnyState()["id"]);
      Assert.False(h.PowerOff(0));
      Age(a, 11); Assert.Equal(12, h.Showing(0)); Assert.Equal("Both", h.Names()[0]);
    }
  }

  [Fact] public void LastRealColourIsKeptWhenTheScreenIsBlack() {
    Hub h = Fresh(); h.ShowA = 6; Assert.Equal(Lamp.Shade[6], h.ScreenColor(0));
    h.ShowA = -1; Assert.Equal(Lamp.Shade[6], h.ScreenColor(0)); h.ShowA = -2; Assert.Equal(Lamp.Shade[6], h.ScreenColor(0));
    Assert.Equal(Color.White, h.ScreenColor(1));
  }

  // ---- finding boards ----
  [Fact] public void HelloAddsOneBoardPerIdAtItsNewestAddress() {
    Hub h = Fresh();
    Hello(h, "hello id=7F3A v=3 drives=a locked=1", "10.0.0.5");
    Board b = h.Live()[0];
    Assert.Equal("7F3A", b.Id); Assert.Equal(3, b.V); Assert.Equal("a", b.Drives); Assert.True(b.Locked);
    Assert.Equal("Board 7F3A", b.Label); Assert.Equal("http://10.0.0.5", b.Url);
    Hello(h, "hello id=7F3A v=3 drives=a locked=0", "10.0.0.9");
    Assert.Single(h.Live()); Assert.Equal("10.0.0.9", h.Live()[0].Ip); Assert.False(h.Live()[0].Locked);
    Hello(h, "hello ip=10.0.0.7 drives=b", "10.0.0.7");   // v1 firmware: no id
    Assert.Equal(2, h.Live().Count); Assert.Equal("Board 10.0.0.7", h.Live()[1].Label); Assert.Single(Known(h));
    Assert.Contains("String s = \"hello id=\" + boardId + \" v=\" + VERSION + \" drives=\" + driveStr() + \" locked=\"", Repo.Read("firmware/lamp_hub/lamp_hub.ino"));
  }

  [Fact] public void ABoardIsGoneAfterTenSecondsAndMissingUntilForgotten() {
    Hub h = Fresh(); Hello(h, "hello id=X", "10.0.0.5"); Board b = h.Live()[0];
    Age(b, 9); Assert.Single(h.Live()); Assert.Empty(h.Missing());
    Age(b, 10.5); Assert.Empty(h.Live()); Assert.Equal(new[] { "X" }, h.Missing().ToArray());
    h.Forget("X"); Assert.Empty(h.Missing()); Assert.DoesNotContain("board=", File.ReadAllText(PathOf(h)));
  }

  [Fact] public void AnHttpAnswerAloneKeepsABoardAndALockedOneWithoutProofIsForeign() {
    Hub h = Fresh(); string body = "{\"id\":\"X\",\"v\":3,\"locked\":true}";
    using (FakeBoard f = Board(() => body)) {
      Board b = f.Join(h, "hello id=X"); Assert.True(b.Foreign); Assert.Null(h.AnyState());
      body = State("X", "a", ",\"locked\":true"); Age(b, 60);
      Assert.True((bool)Priv.Call(h, "Refresh", b)); Assert.True(b.Foreign); Assert.Equal("a", b.Drives); Assert.Single(h.Live());
      body = "[1]"; Age(b, 60); Assert.False((bool)Priv.Call(h, "Refresh", b)); Assert.Empty(h.Live());
    }
  }

  [Fact] public void SweepWaitsLongerAfterEachFruitlessTry() {
    Hub h = Fresh(); h.Running = false;   // the sweep threads see this and probe nothing
    Func<int, double, bool> sweeps = (fruitless, ago) => {
      DateTime last = DateTime.Now.AddSeconds(-ago);
      Priv.Set(h, "sweeping", false); Priv.Set(h, "fruitlessSweeps", fruitless); Priv.Set(h, "lastSweep", last);
      Priv.Call(h, "MaybeSweep");
      bool did = (DateTime)Priv.Get(h, "lastSweep") != last;
      return did;
    };
    foreach (KeyValuePair<int, int> w in new Dictionary<int, int> { { 0, 15 }, { 1, 30 }, { 3, 120 }, { 9, 300 } }) {
      Assert.False(sweeps(w.Key, w.Value - 2), "after " + w.Key); Assert.True(sweeps(w.Key, w.Value + 2), "after " + w.Key);
    }
    Hello(h, "hello id=X", "10.0.0.5"); Assert.False(sweeps(3, 1000));   // all known boards here: no sweep, and the wait resets
    Assert.Equal(0, Priv.Get(h, "fruitlessSweeps"));
  }

  [Fact] public void SweepAsksStateAndTakesOnlyBoardAnswers() {
    Assert.Empty(BoardFinder.Sweep(() => false));
    string src = Repo.Read("Net/BoardFinder.cs");
    Assert.Contains("new Thread[24]", src); Assert.Contains("J.Http(\"http://\" + ip + \"/state\", null, 500)", src);
    Assert.Contains("if (d != null && d.ContainsKey(\"id\") && d.ContainsKey(\"v\"))", src);
  }

  [Fact] public void SubnetGivesOnlyPrivateNeighboursOfEachInterface() {
    const int N = 5000; Random r = new Random(Seed);
    for (int i = 0; i < N; i++) {
      byte[] a = new byte[4], m = new byte[4]; r.NextBytes(a);
      int kind = r.Next(4); if (kind == 0) a[0] = 10; if (kind == 1) { a[0] = 172; a[1] = (byte)r.Next(14, 34); } if (kind == 2) { a[0] = 192; a[1] = 168; }
      uint mask = uint.MaxValue << r.Next(0, 17);
      for (int k = 0; k < 4; k++) m[k] = (byte)(mask >> (24 - 8 * k));
      List<string> got = Subnet.Candidates(new[] { new IPAddress(a) }, new[] { new IPAddress(m) });
      string why = "seed " + Seed + " iteration " + i + " " + new IPAddress(a) + " / " + new IPAddress(m);
      bool priv = a[0] == 10 || (a[0] == 172 && a[1] >= 16 && a[1] <= 31) || (a[0] == 192 && a[1] == 168);
      if (!priv) { Assert.True(got.Count == 0, why); continue; }
      int size = 256 - Math.Max((int)m[3], 0), want = Math.Max(0, size - 2) - (a[3] % size == 0 || a[3] % size == size - 1 ? 0 : 1);
      Assert.True(got.Count == want && got.Count <= 254, why + ": " + got.Count + " not " + want);
      foreach (string s in got) {
        byte[] c = IPAddress.Parse(s).GetAddressBytes();
        Assert.True(c[0] == a[0] && c[1] == a[1] && c[2] == a[2] && c[3] != a[3] && (c[3] & m[3]) == (a[3] & m[3]), why + " gave " + s);
      }
    }
    Assert.Empty(Subnet.Candidates(new[] { IPAddress.IPv6Loopback }, new[] { IPAddress.IPv6Any }));
  }

  [Fact] public void TwoInterfacesOnOneSubnetProbeTheLaptopItself() {
    KnownGap.Reproduces("F-HUB-07", () => {
      IPAddress mask = IPAddress.Parse("255.255.255.0");
      List<string> got = Subnet.Candidates(new[] { IPAddress.Parse("192.168.1.5"), IPAddress.Parse("192.168.1.6") }, new[] { mask, mask });
      Assert.DoesNotContain("192.168.1.5", got); Assert.DoesNotContain("192.168.1.6", got);
    });
  }

  [Fact] public void HostileHelloLinesNeverThrowOrBreakTheList() {
    const int N = 1500; Random r = new Random(Seed); Hub h = Fresh();
    string[] bits = { "hello", " ", "id=", "v=", "drives=", "locked=", "=", "==", "a", "b", "1", "99999999999", "-1", ",", "\n", "\r", "\0", "é", "ip=" };
    for (int i = 0; i < N; i++) {
      StringBuilder s = new StringBuilder("hello ");
      for (int k = r.Next(12); k > 0; k--) s.Append(bits[r.Next(bits.Length)]);
      if (i % 500 == 0) s.Append('x', 60000);
      string ip = "10.1.0." + r.Next(20), why = "seed " + Seed + " iteration " + i + " " + s.ToString(0, Math.Min(200, s.Length)).Replace("\n", "\\n");
      try { Hello(h, s.ToString(), ip); } catch (Exception ex) { Assert.Fail(why + ": " + ex.Message); }
      Assert.True(Boards(h).Count <= 20, why);
      foreach (KeyValuePair<string, Board> kv in Boards(h)) Assert.True(kv.Value.Ip == kv.Key && kv.Value.Id != null && kv.Value.Drives != null, why);
      Assert.True(h.Live().Exists(b => b.Ip == ip), why);
    }
  }

  [Fact] public void FakeHellosCannotGrowTheSavedListPastTheCap() {
    Hub h = Fresh();
    for (int i = 0; i < 300; i++) Hello(h, "hello id=F" + i, "10.2." + i / 200 + "." + i % 200);
    h.SaveSettings();
    int lines = Array.FindAll(File.ReadAllLines(PathOf(h)), l => l.StartsWith("board=")).Length;
    Assert.True(lines <= 64 && Boards(h).Count <= 64, lines + " board lines saved, " + Boards(h).Count + " boards held");
  }

  [Fact] public void AnIdWithALineBreakCannotWriteSettingsLines() {
    Hub h = Fresh(); Hello(h, "hello id=x\nsync=0\nvoice=1\ny", "10.0.0.66");
    Hub n = Reload(h);
    Assert.True(n.SyncOn && !n.VoiceOn, "a hello packet changed the saved settings: screen sync " + n.SyncOn + ", microphone " + n.VoiceOn);
  }

  [Fact] public void AnIdWithACommaIsNotSaved() {
    Hub h = Fresh(); Hello(h, "hello id=a,b", "10.0.0.66");
    Assert.Equal(new List<string>(Known(h).Keys).ToArray(), new List<string>(Known(Reload(h)).Keys).ToArray());
  }

  [Fact] public void ABoardSeenEveryDayKeepsAnOldDateOnDisk() {
    KnownGap.Reproduces("F-HUB-04", () => {
      Hub h = Fresh(); long old = Unix() - 13 * 86400;
      File.WriteAllText(PathOf(h), "board=X,10.0.0.5," + old + "\n"); h = Reload(h);
      KnownGap.Setup(Known(h).ContainsKey("X"), "saved board loaded");
      Hello(h, "hello id=X", "10.0.0.5");   // then Quit, which saves nothing
      string line = Array.Find(File.ReadAllLines(PathOf(h)), l => l.StartsWith("board=X,"));
      KnownGap.Setup(line != null, "board line on disk");
      long days = (Unix() - long.Parse(line.Split(',')[2])) / 86400;
      Assert.True(days == 0, "saved date is " + days + " days old");
    });
  }

  [Fact] public void ABoardSendingNullNamesGetsTheDefaultNames() {
    Hub h = Fresh();
    using (FakeBoard f = Board(() => State("X", "ab", ",\"names\":[null,null]"))) {
      f.Join(h);
      Exception ex = Record.Exception(() => h.Names());
      Assert.True(ex == null, "Names threw " + ex);
    }
  }

  [Fact] public void EightThreadsForTwoSecondsThrowNothing() {
    Hub h = Fresh(); List<string> errors = new List<string>(); DateTime end = DateTime.Now.AddSeconds(2);
    Action<int, Random>[] jobs = {
      (i, r) => Hello(h, "hello id=T" + r.Next(30), "127.9.0." + r.Next(1, 4)),
      (i, r) => Hello(h, "hello id=U" + r.Next(30) + " drives=a", "127.9.1." + r.Next(1, 4)),
      (i, r) => { h.Showing(r.Next(2)); h.Names(); h.PowerOff(r.Next(2)); h.ScreenColor(r.Next(2)); },
      (i, r) => { h.Missing(); h.AnyState(); h.DrivenBy(0); },
      (i, r) => h.SaveSettings(),
      (i, r) => { h.Forget("T" + r.Next(30)); h.SendUdp("a=4,5,0 b=4,5,0"); Thread.Sleep(2); },
      (i, r) => { h.Cmd("c=4"); Thread.Sleep(600); },   // few boards, few calls: thousands of queued HTTP calls starve Mono's thread pool
      (i, r) => h.Live() };
    List<Thread> threads = new List<Thread>();
    for (int t = 0; t < jobs.Length; t++) {
      Action<int, Random> job = jobs[t]; int seed = Seed + t;
      Thread th = new Thread(() => {
        Random r = new Random(seed);
        for (int i = 0; DateTime.Now < end; i++) try { job(i, r); } catch (Exception ex) { lock (errors) errors.Add("seed " + seed + " iteration " + i + ": " + ex); break; }
      });
      threads.Add(th); th.Start();
    }
    foreach (Thread th in threads) Assert.True(th.Join(10000), "a thread hung");
    Assert.True(errors.Count == 0, string.Join("\n", errors.ToArray()));
    h.SaveSettings(); Assert.Equal(Known(h).Count, Known(Reload(h)).Count);
  }

  // ---- JSON and board WiFi ----
  [Fact] public void JsonHelpersTakeAnything() {
    const int N = 3000; Random r = new Random(Seed);
    object[] values = { null, 1, -5, 2.5, 1e300, "x", "7", "", true, false, new object[0], new object[] { 1, "a", null }, new Dictionary<string, object>() };
    for (int i = 0; i < N; i++) {
      Dictionary<string, object> d = r.Next(10) == 0 ? null : new Dictionary<string, object>();
      if (d != null) foreach (string k in new[] { "k", "lamps" }) if (r.Next(3) > 0) d[k] = values[r.Next(values.Length)];
      string why = "seed " + Seed + " iteration " + i;
      try {
        object v = J.Get(d, "k"); string s = J.Str(d, "k"); J.Int(d, "k"); J.Lamp(d, r.Next(4)); Net.From(v);
        Assert.True(s != null && J.Bool(d, "k") == (v is bool && (bool)v), why);
      } catch (Exception ex) { Assert.Fail(why + ": " + ex); }
    }
    Assert.Equal(0, J.Int(null, "k")); Assert.Equal("", J.Str(null, "k")); Assert.Null(J.Parse("[1]"));
  }

  [Fact] public void ScanWaitsForTheListAndSortsByStrength() {
    int asked = 0;
    using (FakeBoard f = new FakeBoard(p => FakeBoard.Ok(++asked < 3 ? "{\"scanning\":true}" : "{\"nets\":[{\"ssid\":\"far\",\"rssi\":-80},7,{\"ssid\":\"near\",\"rssi\":-40,\"lock\":true}]}"))) {
      List<Net> nets = Hub.ScanBoard(new Board { Ip = f.Ip });
      Assert.Equal(3, asked); Assert.Equal("near", nets[0].Ssid); Assert.True(nets[0].Lock); Assert.Equal("far", nets[1].Ssid); Assert.Equal(2, nets.Count);
    }
  }

  [Fact] public void ConnectReportsTheBoardsOwnResult() {
    foreach (string result in new[] { "ok 10.0.0.2", "fail" })
      using (FakeBoard f = new FakeBoard(p => FakeBoard.Ok(p.StartsWith("/wifistatus") ? "{\"result\":\"" + result + "\"}" : "ok"))) {
        Result x = Hub.ConnectBoard(new Board { Ip = f.Ip }, "home", "not-a-real-password");
        Assert.Equal(result != "fail", x.Ok); Assert.Contains("home", x.Message); Assert.DoesNotContain("not-a-real-password", x.Message);
        Assert.Single(f.Seen("/wifi").FindAll(q => !q.StartsWith("/wifistatus")));
        Assert.DoesNotContain("not-a-real-password", string.Join(" ", f.Seen("").ToArray()));   // body only, never the address
      }
    using (FakeBoard f = new FakeBoard(p => FakeBoard.Status(400, "name too long")))
      Assert.Equal("name too long", Assert.Throws<Exception>(() => Hub.ConnectBoard(new Board { Ip = f.Ip }, "home", "x")).Message);
  }

  // ---- USB ----
  [Fact] public void UsbRefusesTabsAndLineBreaksBeforeWriting() {
    UsbBoard u = (UsbBoard)FormatterServices.GetUninitializedObject(typeof(UsbBoard));   // no port: any write would throw
    foreach (string bad in new[] { "a\tb", "a\nb", "a\rb" }) {
      Assert.False(u.Connect(bad, "x").Ok); Assert.False(u.Connect("home", bad).Ok);
      Assert.Equal("Tabs and line breaks can't be sent over USB.", u.Connect("home", bad).Message);
    }
  }

  [Fact] public void UsbLinesMatchTheFirmware() {
    string app = Repo.Read("LampSync.cs"), ino = Repo.Read("firmware/lamp_hub/lamp_hub.ino");
    Assert.Contains("new SerialPort(name, 115200) { NewLine = \"\\n\"", app);
    Assert.Contains("port.Write(\"info\\n\");", app); Assert.Contains("WaitFor(\"INFO \", 5, \"info\\n\")", app);
    Assert.Contains("else if (s == \"info\") Serial.println(\"INFO \" + stateJson());", ino);
    Assert.Contains("port.Write(\"scan\\n\");", app); Assert.Contains("WaitFor(\"NETS \", 15, null)", app);
    Assert.Contains("if (s == \"scan\") { int n = WiFi.scanNetworks(); Serial.println(\"NETS \" + netsJson(n));", ino);
    Assert.Contains("port.Write(\"wifi\\t\" + ssid + \"\\t\" + pass + \"\\n\");", app); Assert.Contains("DateTime.Now.AddSeconds(25)", app);
    Assert.Contains("else if (s.startsWith(\"wifi\\t\"))", ino);
    Assert.Contains("else if (s == \"unlock\") { acc.unlock(); saveAccess(); Serial.println(\"UNLOCKED\"); }", ino);
    Assert.DoesNotContain("\"unlock", app);
  }

  [Fact] public void TheWifiPasswordReachesNoLogOrFile() {
    string app = Repo.Read("LampSync.cs");
    Func<string, string, string> between = (a, b) => app.Substring(app.IndexOf(a), app.IndexOf(b) - app.IndexOf(a));
    foreach (string code in new[] { between("class UsbBoard", "// ======================= look"), between("// ---- board WiFi over HTTP", "// ---- settings") })
      Assert.DoesNotMatch(new Regex(@"File\.|Crash\.|Console\.|Debug\.|Trace\.|StreamWriter"), code);
    foreach (Match m in Regex.Matches(app, @"Crash\.Log\([^)]*\)")) Assert.DoesNotContain("pass", m.Value);
  }

  // ---- settings ----
  static readonly string[] SettingKeys = { "sync", "phone", "single", "music", "auto", "pingpong", "cover", "delay", "hotkey", "steps", "spk", "voice", "loud", "loudmode", "loudsens", "mic", "board", "ra", "rb" };
  static string Dump(Hub h) {
    List<string> l = new List<string> { "" + h.SyncOn, "" + h.Single, "" + h.MusicOn, "" + h.Auto, "" + h.PingPong, "" + h.UseCover, "" + h.VoiceOn, "" + h.LoudOn, "" + h.LoudToggle,
      "" + h.LoudSens, h.MicId, h.Hotkey, "" + h.Steps, "" + h.SoundDelayMs, "" + h.SpeakerOn };
    List<string> k = new List<string>(); foreach (KeyValuePair<string, string[]> kv in Known(h)) k.Add(kv.Key + "," + kv.Value[0] + "," + kv.Value[1]);
    k.Sort(); l.AddRange(k); return string.Join("|", l.ToArray());
  }

  [Fact] public void RandomSettingsSaveAndLoadEqual() {
    const int N = 200; Random r = new Random(Seed); string path = Path.Combine(Make.TempDir(), "tray.txt");
    Func<bool> coin = () => r.Next(2) == 0;
    for (int i = 0; i < N; i++) {
      Hub h = Fresh(path);
      h.SyncOn = coin(); h.Single = coin(); h.MusicOn = coin(); h.Auto = coin(); h.PingPong = coin(); h.UseCover = coin(); h.VoiceOn = coin(); h.LoudOn = coin(); h.LoudToggle = coin(); h.SpeakerOn = coin();
      h.LoudSens = r.Next(101); h.Steps = r.Next(2, 11); h.SoundDelayMs = r.Next(501);
      h.MicId = coin() ? "" : "{0.0.1}.{mic=" + r.Next() + ", é}"; h.Hotkey = coin() ? "Ctrl+Alt+L" : "Shift+Win+F" + r.Next(1, 13);
      for (int k = r.Next(4); k > 0; k--) Known(h)["B" + r.Next(1000)] = new[] { "10.0.0." + r.Next(255), "" + (Unix() - r.Next(13 * 86400)) };
      for (int k = 0; k < 2; k++) h.Regions[k] = new RectangleF((float)r.NextDouble(), (float)r.NextDouble(), (float)r.NextDouble(), (float)r.NextDouble());
      h.SaveSettings();
      Hub n = Reload(h); string why = "seed " + Seed + " iteration " + i + " " + File.ReadAllText(path);
      Assert.True(Dump(h) == Dump(n), why + "\n" + Dump(h) + "\n" + Dump(n));
      for (int k = 0; k < 2; k++) {
        float[] a = { h.Regions[k].X, h.Regions[k].Y, h.Regions[k].Width, h.Regions[k].Height }, b = { n.Regions[k].X, n.Regions[k].Y, n.Regions[k].Width, n.Regions[k].Height };
        for (int j = 0; j < 4; j++) Assert.True(Math.Abs(a[j] - b[j]) < 0.00051, why);
      }
      List<string> keys = new List<string>(); foreach (string line in File.ReadAllLines(path)) keys.Add(line.Substring(0, line.IndexOf('=')));
      foreach (string k in keys) Assert.Contains(k, SettingKeys);
      Assert.True(keys.Count == 18 + Known(h).Count, why);
      Assert.False(File.Exists(path + ".tmp"), why);
    }
  }

  [Fact] public void DamagedSettingsNeverThrowOrLeaveARange() {
    const int N = 400; Random r = new Random(Seed);
    string[] values = { "", "-1", "999999999999", "101", "501", "1", "0", "abc", "1,2,3", "a,b,c", ",,,,", "NaN,1,1,1", "é\0", "=" };
    for (int i = 0; i < N; i++) {
      Hub h = Fresh(); List<byte> bytes = new List<byte>();
      for (int k = r.Next(20); k > 0; k--) {
        byte[] junk = new byte[r.Next(30)]; r.NextBytes(junk);
        if (r.Next(3) == 0) bytes.AddRange(junk); else bytes.AddRange(Encoding.UTF8.GetBytes(SettingKeys[r.Next(SettingKeys.Length)] + "=" + values[r.Next(values.Length)]));
        bytes.Add((byte)'\n');
      }
      bytes.AddRange(Encoding.ASCII.GetBytes("\nmic=end"));
      File.WriteAllBytes(PathOf(h), bytes.ToArray());
      string why = "seed " + Seed + " iteration " + i + " " + Convert.ToBase64String(bytes.ToArray());
      try { h.LoadSettings(); } catch (Exception ex) { Assert.Fail(why + ": " + ex); }
      Assert.True(h.MicId == "end", "stopped early, " + why);
      Assert.True(h.Steps >= 2 && h.Steps <= 10 && h.SoundDelayMs >= 0 && h.SoundDelayMs <= 500 && h.LoudSens >= 0 && h.LoudSens <= 100 && h.Hotkey.Length > 0, why);
    }
  }

  [Fact] public void LimitsAndTwoWeekExpiry() {
    Hub h = Fresh(); string p = PathOf(h);
    File.WriteAllText(p, "steps=1\ndelay=-4\nloudsens=900\nhotkey=\nboard=old,10.0.0.1," + (Unix() - 14 * 86400 - 5) + "\nboard=new,10.0.0.2," + (Unix() - 14 * 86400 + 60) + "\nboard=,x," + Unix() + "\nboard=short,x\n");
    h.LoadSettings();
    Assert.Equal(2, h.Steps); Assert.Equal(0, h.SoundDelayMs); Assert.Equal(100, h.LoudSens); Assert.Equal("Ctrl+Alt+L", h.Hotkey);
    Assert.Equal(new[] { "new" }, new List<string>(Known(h).Keys).ToArray());
    File.WriteAllText(p, "steps=40\ndelay=9000\nloudsens=-9\n"); h.LoadSettings();
    Assert.Equal(10, h.Steps); Assert.Equal(500, h.SoundDelayMs); Assert.Equal(0, h.LoudSens);
  }

  [Fact] public void ADamagedAreaLineLoadsAsGiven() {
    KnownGap.Reproduces("F-HUB-09", () => {
      Hub h = Fresh(); File.WriteAllText(PathOf(h), "ra=NaN,-5,1e30,7\n"); h.LoadSettings();
      RectangleF q = h.Regions[0];
      Assert.True(q.X >= 0 && q.Y >= 0 && q.Right <= 1 && q.Bottom <= 1, "loaded " + q);
    });
  }

  [Fact] public void AFailedSaveLeavesTheOldFile() {
    Hub h = Fresh(); h.SaveSettings(); string before = File.ReadAllText(PathOf(h));
    Directory.CreateDirectory(PathOf(h) + ".tmp");   // the new copy can't be written
    h.SyncOn = false; h.SaveSettings();
    Assert.Equal(before, File.ReadAllText(PathOf(h)));
    Assert.Contains("File.Replace(tmp, settingsPath, null)", Repo.Read("LampSync.cs"));
  }

  // ---- hotkey ----
  // by reflection: HotkeyWindow is a NativeWindow and this project does not reference WinForms
  static bool Parse(string text, out uint mod, out uint vk) {
    object[] a = { text, 0u, 0u };
    bool ok = (bool)typeof(Hub).Assembly.GetType("HotkeyWindow").GetMethod("Parse").Invoke(null, a);
    mod = (uint)a[1]; vk = (uint)a[2]; return ok;
  }
  [Fact] public void HotkeyAcceptsModifiersPlusOneKey() {
    string[] mods = { "Ctrl", "control", "ALT", "Shift", "win" }; uint[] bit = { 2, 2, 1, 4, 8 };
    List<KeyValuePair<string, uint>> keys = new List<KeyValuePair<string, uint>>();
    foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789") keys.Add(new KeyValuePair<string, uint>(c.ToString().ToLower(), c));
    for (int f = 1; f <= 12; f++) keys.Add(new KeyValuePair<string, uint>("F" + f, (uint)(0x6F + f)));
    uint mod, vk;
    for (int m = 1; m < 32; m++) foreach (KeyValuePair<string, uint> k in keys) {
      string text = ""; uint want = 0;
      for (int i = 0; i < 5; i++) if ((m & (1 << i)) != 0) { text += mods[i] + " + "; want |= bit[i]; }
      Assert.True(Parse(text + k.Key, out mod, out vk) && mod == want && vk == k.Value, text + k.Key);
    }
    foreach (string no in new[] { null, "", "L", "F5", "Ctrl", "Ctrl+Alt", "Ctrl+Alt+F13", "Ctrl+Alt+F0", "Ctrl+Space", "+++", "Ctrl-L" })
      Assert.False(Parse(no, out mod, out vk), no);
    Assert.Contains("press Ctrl+Alt+L from anywhere", Repo.Read("SETUP.md"));
  }

  [Fact] public void RandomHotkeyTextNeverThrows() {
    const int N = 20000; Random r = new Random(Seed);
    string[] bits = { "+", "Ctrl", "Alt", " ", "f", "F", "1", "99999999999", "-", "L", "é", "\0", "shift", "win", "xx" };
    for (int i = 0; i < N; i++) {
      StringBuilder s = new StringBuilder(); for (int k = r.Next(10); k > 0; k--) s.Append(bits[r.Next(bits.Length)]);
      uint mod = 0, vk = 0; bool ok = false;
      try { ok = Parse(s.ToString(), out mod, out vk); } catch (Exception ex) { Assert.Fail("seed " + Seed + " iteration " + i + " " + s + ": " + ex); }
      Assert.True(!ok || (mod > 0 && mod < 16 && vk > 0), "seed " + Seed + " iteration " + i + " " + s);
    }
  }

  [Fact] public void AMistypedModifierIsAccepted() {
    KnownGap.Reproduces("F-HUB-08", () => {
      uint mod, vk;
      Assert.False(Parse("Ctrl+Shfit+L", out mod, out vk), "registered as modifiers " + mod);
    });
  }

  // ---- program ----
  [Fact] public void CrashLogHasTimePlaceAndStackAndStaysSmall() {
    FieldInfo f = typeof(Crash).GetField("LogPath", BindingFlags.Static | BindingFlags.NonPublic);
    Assert.EndsWith(Path.Combine("LampSync", "crash.log"), (string)f.GetValue(null));
    object real = f.GetValue(null); string tmp = Path.Combine(Make.TempDir(), "sub", "crash.log");
    f.SetValue(null, tmp);
    try {
      Exception caught; try { throw new InvalidOperationException("boom"); } catch (Exception ex) { caught = ex; }
      Crash.Log("window", caught);
      string s = File.ReadAllText(tmp);
      Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d window\r\nSystem\.InvalidOperationException: boom[\s\S]*HubSpec[\s\S]*\r\n\r\n$", s);
      File.WriteAllText(tmp, new string('x', 200000)); Crash.Log("unhandled", null); Assert.True(new FileInfo(tmp).Length > 200000);
      Crash.Log("unhandled", null); string after = File.ReadAllText(tmp);
      Assert.True(after.Length < 100); Assert.Contains("unhandled\r\n(no details)", after);
      f.SetValue(null, Path.GetDirectoryName(tmp)); Crash.Log("window", null);   // a folder: must not throw
    } finally { f.SetValue(null, real); }
  }

  [Fact] public void OneInstanceAndTrayStart() {
    string app = Repo.Read("LampSync.cs");
    Assert.Contains("new Mutex(true, \"LampSyncTray\", out first)", app);
    Assert.Contains("if (!first) { show.Set(); return; }", app);
    Assert.Contains("Array.IndexOf(args, \"--tray\") < 0", app);
    Assert.Contains("if (openWindow) form.Bring();", app);
    Assert.Contains("while (show.WaitOne()) try { form.BeginInvoke((MethodInvoker)form.Bring); }", app);
    Assert.Contains("Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);", app);
  }

  [Fact] public void ListenerAndPollTimes() {
    Assert.Equal(4210, Hub.Port); Assert.Equal(4211, Hub.HelloPort);
    string app = Repo.Read("LampSync.cs");
    Assert.Contains("if (!s.StartsWith(\"hello\")) continue;", app);
    Assert.Contains("TotalSeconds > 30 && Live().Count > 0) break;", app);
    Assert.Contains("if (round++ % 4 == 0)", app); Assert.Contains("System.Threading.Thread.Sleep(1500);", app);
    Assert.Contains("foreach (Board b in Live()) Refresh(b);", app);
  }

  [Fact] public void TheProjectBuildsEveryAppFolderForNet48() {
    string p = Repo.Read("LampSync.csproj");
    foreach (string part in new[] { "<TargetFramework>net48</TargetFramework>", "<AssemblyName>Lamp Sync</AssemblyName>", "<OutputType>WinExe</OutputType>",
      "Include=\"LampSync.cs\"", "Include=\"Music\\*.cs\"", "Include=\"Remote\\*.cs\"", "Include=\"Listen\\*.cs\"", "Include=\"Net\\*.cs\"", "Include=\"Access\\*.cs\"", "Include=\"Pages\\*.cs\"", "Include=\"web\\*\"" })
      Assert.Contains(part, p);
    Assert.Contains("dotnet build LampSync.csproj", Repo.Read("README.md"));
  }
}
