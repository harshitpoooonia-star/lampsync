using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]   // IrBudget is static

// Reach into the app without editing it.
static class Priv {
  const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
  public static object Call(object target, string method, params object[] args) { return Invoke(target.GetType(), target, method, args); }
  public static object CallStatic(Type t, string method, params object[] args) { return Invoke(t, null, method, args); }
  static object Invoke(Type t, object target, string method, object[] args) {
    foreach (MethodInfo m in t.GetMethods(All))
      if (m.Name == method && m.GetParameters().Length == args.Length)
        try { return m.Invoke(target, args); } catch (TargetInvocationException ex) { throw ex.InnerException; }
    throw new MissingMethodException(t.Name, method);
  }
  public static object Get(object target, string field) { return target.GetType().GetField(field, All).GetValue(target); }
  public static void Set(object target, string field, object value) { target.GetType().GetField(field, All).SetValue(target, value); }
}

static class Make {
  public static string TempDir() { string d = Path.Combine(Path.GetTempPath(), "lampsync-spec-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

  // A real Hub that never touches the user's own settings file and has no threads running.
  public static Hub Hub() {
    Hub h = new Hub();
    Priv.Set(h, "settingsPath", Path.Combine(TempDir(), "tray.txt"));
    h.SyncOn = true; h.Single = false; h.MusicOn = h.PingPong = h.UseCover = h.VoiceOn = h.LoudOn = false; h.Steps = BrightnessSteps.Default; h.SoundDelayMs = 0;
    ((System.Collections.IDictionary)Priv.Get(h, "known")).Clear();
    return h;
  }
  public static AccessStore Store(string dir = null) {   // plain-text storage: DPAPI is Windows only
    return new AccessStore(Path.Combine(dir ?? TempDir(), "access.dat"), b => b, b => b);
  }
}

// A lamp board as seen from the laptop: answers HTTP on a free loopback port and records every request line.
class FakeBoard : IDisposable {
  readonly TcpListener l = new TcpListener(IPAddress.Loopback, 0);
  public readonly List<string> Requests = new List<string>();   // "/state?n=...&a=..."
  public Func<string, KeyValuePair<int, string>> Answer;         // path+query -> status, body
  volatile bool run = true;
  public string Ip { get { return "127.0.0.1:" + ((IPEndPoint)l.LocalEndpoint).Port; } }   // Board.Url is "http://" + Ip, so a port fits in
  public static KeyValuePair<int, string> Ok(string body) { return new KeyValuePair<int, string>(200, body); }
  public static KeyValuePair<int, string> Status(int code, string body) { return new KeyValuePair<int, string>(code, body); }
  public const string OpenState = "{\"id\":\"F958\",\"v\":4,\"drives\":\"ab\",\"names\":[\"Left\",\"Right\"],\"ssid\":\"home\",\"rssi\":-50,\"ip\":\"127.0.0.1\",\"setup\":false,\"irpow\":0,\"mode\":\"colour\",\"fx\":23,\"steps\":5,\"speed\":4,\"onr\":30,\"locked\":false,\"sync\":false,\"lamps\":[{\"power\":true,\"on\":true,\"shown\":4,\"colour\":4,\"level\":2,\"at\":2},{\"power\":true,\"on\":false,\"shown\":6,\"colour\":6,\"level\":1,\"at\":1}]}";

  public FakeBoard(Func<string, KeyValuePair<int, string>> answer = null) {
    Answer = answer ?? (p => Ok(p.StartsWith("/state") ? OpenState : "ok"));
    l.Start();
    new Thread(() => {
      while (run) try { TcpClient c = l.AcceptTcpClient(); ThreadPool.QueueUserWorkItem(_ => Serve(c)); } catch { }
    }) { IsBackground = true }.Start();
  }
  void Serve(TcpClient c) {
    using (c) try {
      NetworkStream s = c.GetStream(); s.ReadTimeout = 2000;
      byte[] b = new byte[8192]; int n = s.Read(b, 0, b.Length);
      string path = Encoding.ASCII.GetString(b, 0, n).Split(' ')[1];
      lock (Requests) Requests.Add(path);
      KeyValuePair<int, string> a = Answer(path); byte[] body = Encoding.UTF8.GetBytes(a.Value);
      byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 " + a.Key + " X\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
      s.Write(h, 0, h.Length); s.Write(body, 0, body.Length);
    } catch { }
  }
  public List<string> Seen(string startsWith) { lock (Requests) return Requests.FindAll(r => r.StartsWith(startsWith)); }
  public bool WaitFor(string startsWith, int ms = 3000) { DateTime end = DateTime.Now.AddMilliseconds(ms); while (DateTime.Now < end) { if (Seen(startsWith).Count > 0) return true; Thread.Sleep(10); } return false; }
  public void Dispose() { run = false; l.Stop(); }

  // Make the hub believe this board just said hello and has been polled.
  public Board Join(Hub hub, string hello = "hello id=F958 v=4 drives=ab locked=0") {
    Priv.Call(hub, "Hello", hello, Ip);
    foreach (Board b in hub.Live()) if (b.Ip == Ip) { Priv.Call(hub, "Refresh", b); return b; }
    throw new InvalidOperationException("board did not join");
  }
}

// The real phone-control server, on a free port instead of 8780 so it never clashes with a running Lamp Sync.
class Phone : IDisposable {
  public readonly RemoteServer Server;
  readonly TcpListener l = new TcpListener(IPAddress.Loopback, 0);
  volatile bool run = true;
  public Phone(Hub hub, AccessStore store) {
    Server = new RemoteServer(hub, store); l.Start();
    new Thread(() => { while (run) try { TcpClient c = l.AcceptTcpClient(); ThreadPool.QueueUserWorkItem(_ => Priv.Call(Server, "Serve", c)); } catch { } }) { IsBackground = true }.Start();
  }
  public string Host { get { return "127.0.0.1:" + ((IPEndPoint)l.LocalEndpoint).Port; } }

  // Sends raw request text (each part as its own TCP segment) and returns status + body.
  public KeyValuePair<int, string> Raw(params string[] parts) {
    using (TcpClient c = new TcpClient()) {
      c.NoDelay = true; c.Connect(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port); NetworkStream s = c.GetStream(); s.ReadTimeout = 5000;
      for (int i = 0; i < parts.Length; i++) { if (i > 0) Thread.Sleep(80); byte[] b = Encoding.ASCII.GetBytes(parts[i]); s.Write(b, 0, b.Length); }
      string r; using (StreamReader sr = new StreamReader(s, Encoding.UTF8)) r = sr.ReadToEnd();
      if (r.Length == 0) return new KeyValuePair<int, string>(0, "");
      return new KeyValuePair<int, string>(int.Parse(r.Split(' ')[1]), r.Substring(r.IndexOf("\r\n\r\n") + 4));
    }
  }
  public KeyValuePair<int, string> Get(string pathAndQuery, string token = null, string extraHeaders = "") {
    return Raw("GET " + pathAndQuery + " HTTP/1.1\r\nHost: " + Host + "\r\n" + (token != null ? "x-key: " + token + "\r\n" : "") + extraHeaders + "\r\n");
  }
  public static Dictionary<string, object> Json(string s) { return (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(s); }
  public void Dispose() { run = false; l.Stop(); }
}

public class HarnessTests {
  [Fact] public void RealServerAndRealHubAnswerThroughAFakeBoard() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); hub.UseAccess(store);
    using (FakeBoard b = new FakeBoard()) using (Phone p = new Phone(hub, store)) {
      b.Join(hub);
      Assert.Equal(401, p.Get("/api/state").Key);
      string why; PairRequest r = store.Request("Phone", "10.0.0.2", DateTime.UtcNow, out why);
      Device d = store.Approve(r.Id, false, DateTime.UtcNow);
      KeyValuePair<int, string> a = p.Get("/api/state", d.Token);
      Assert.Equal(200, a.Key); Assert.Equal("colour", Phone.Json(a.Value)["mode"]);
      Assert.Equal(200, p.Get("/api/cmd?q=" + Uri.EscapeDataString("lamp=both&c=12"), d.Token).Key);
      Assert.True(b.WaitFor("/cmd?lamp=both&c=12"));
    }
  }
}

// A confirmed gap: the body asserts what the spec wants, and today that assertion fails.
// The day the app is fixed this test fails with "looks fixed": delete the wrapper and keep the body as a normal test.
static class KnownGap {
  // For the groundwork inside a body: a failure here means the test is broken, not that the bug is still there.
  public static void Setup(bool ok, string what) { if (!ok) throw new InvalidOperationException("setup: " + what); }
  public static void Fixed(string finding, Action wanted) { wanted(); }   // was a gap, now a normal test
  public static void Reproduces(string finding, Action wanted) {
    try { wanted(); } catch (Xunit.Sdk.XunitException) { return; }   // any other exception is a broken test, so let it through
    throw new Xunit.Sdk.XunitException(finding + " looks fixed: remove KnownGap.Reproduces and keep its body as a normal test");
  }
}

static class Repo {   // for checks that compare source files, such as the colour tables of all clients
  public static string Read(string relative) {
    for (DirectoryInfo d = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); d != null; d = d.Parent)
      if (File.Exists(Path.Combine(d.FullName, "LampSync.csproj"))) return File.ReadAllText(Path.Combine(d.FullName, relative));
    throw new DirectoryNotFoundException("repository root");
  }
}
