// Phone/widget control: a tiny HTTP server (no admin rights needed) that serves the web app in web/ and a JSON API.
// Every /api call needs the access key (shown on the Phone page); the page itself is public but useless without it.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

class RemoteServer {
  public const int Port = 8765;
  readonly Hub hub;
  readonly string keyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LampSync", "remote-key.txt");
  TcpListener listener;
  public string Key { get; private set; }
  public string Error;
  public volatile bool Enabled = true;
  static readonly Regex SafeQuery = new Regex(@"^[a-z0-9=&_.\-]{1,80}$");

  public RemoteServer(Hub hub) { this.hub = hub; Key = LoadKey(); }

  string LoadKey() {
    try { if (File.Exists(keyPath)) { string k = File.ReadAllText(keyPath).Trim(); if (k.Length >= 12) return k; } } catch { }
    byte[] b = new byte[9]; new Random(Guid.NewGuid().GetHashCode()).NextBytes(b);
    string key = Convert.ToBase64String(b).Replace('+', 'a').Replace('/', 'b');
    try { Directory.CreateDirectory(Path.GetDirectoryName(keyPath)); File.WriteAllText(keyPath, key); } catch { }
    return key;
  }

  public void Start() {
    try {
      listener = new TcpListener(IPAddress.Any, Port); listener.Start();
      Thread t = new Thread(Accept) { IsBackground = true }; t.Start();
    } catch (Exception ex) { Error = "Phone control unavailable: " + ex.Message; }
  }

  public static List<string> Addresses() {
    List<string> l = new List<string>();
    try {
      foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces()) {
        if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
        foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
          if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254")) l.Add(u.Address.ToString());
      }
    } catch { }
    l.Sort(delegate (string x, string y) { return Rank(x).CompareTo(Rank(y)); });  // 192.168.x first, then 10.x, then the rest
    return l;
  }
  static int Rank(string ip) { return ip.StartsWith("192.168.") ? 0 : ip.StartsWith("10.") ? 1 : 2; }
  public string Link(string ip) { return "http://" + ip + ":" + Port + "/?k=" + Key; }

  void Accept() {
    while (hub.Running) {
      try { TcpClient c = listener.AcceptTcpClient(); ThreadPool.QueueUserWorkItem(delegate { Serve(c); }); }
      catch { Thread.Sleep(200); }
    }
  }

  void Serve(TcpClient c) {
    using (c) {
      try {
        c.ReceiveTimeout = c.SendTimeout = 3000;
        NetworkStream s = c.GetStream();
        byte[] buf = new byte[4096]; int n = s.Read(buf, 0, buf.Length);
        string head = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
        int eol = head.IndexOf("\r\n"); if (eol < 0) return;
        string[] rl = head.Substring(0, eol).Split(' ');
        if (rl.Length < 2) return;
        string full = rl[1], path = full, query = "";
        int qm = full.IndexOf('?'); if (qm >= 0) { path = full.Substring(0, qm); query = full.Substring(qm + 1); }
        Dictionary<string, string> q = ParseQuery(query);
        string type = "text/plain; charset=utf-8"; byte[] body;
        int code = 200;
        if (path.StartsWith("/api/")) {
          type = "application/json; charset=utf-8";
          string k; string hk = HeaderValue(head, "x-key");
          if (!Enabled) { code = 403; body = Json(new Dictionary<string, object> { { "error", "Phone control is off" } }); }
          else if (!(q.TryGetValue("k", out k) && k == Key) && hk != Key) { code = 401; body = Json(new Dictionary<string, object> { { "error", "Wrong or missing key" } }); }
          else { try { body = Json(Api(path, q)); } catch (Exception ex) { code = 400; body = Json(new Dictionary<string, object> { { "error", ex.Message } }); } }
        } else {
          string name = path == "/" ? "index.html" : path.TrimStart('/');
          body = Asset(name, ref type);
          if (body == null) { code = 404; body = Encoding.UTF8.GetBytes("Not found"); }
        }
        string hdr = "HTTP/1.1 " + code + (code == 200 ? " OK" : " Error") + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length
          + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] h = Encoding.ASCII.GetBytes(hdr);
        s.Write(h, 0, h.Length); s.Write(body, 0, body.Length);
      } catch { }
    }
  }

  static string HeaderValue(string head, string name) {
    foreach (string line in head.Split('\n')) { int i = line.IndexOf(':'); if (i > 0 && line.Substring(0, i).Trim().ToLowerInvariant() == name) return line.Substring(i + 1).Trim(); }
    return "";
  }
  static Dictionary<string, string> ParseQuery(string s) {
    Dictionary<string, string> d = new Dictionary<string, string>();
    foreach (string p in s.Split('&')) { if (p.Length == 0) continue; int i = p.IndexOf('='); string k = i < 0 ? p : p.Substring(0, i); d[k] = i < 0 ? "" : Uri.UnescapeDataString(p.Substring(i + 1).Replace('+', ' ')); }
    return d;
  }
  static byte[] Json(object o) { return Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(o)); }

  static byte[] Asset(string name, ref string type) {
    if (name.Contains("..") || name.Contains("/")) return null;
    Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream("web." + name);
    if (st == null) return null;
    using (st) using (MemoryStream ms = new MemoryStream()) {
      st.CopyTo(ms);
      type = name.EndsWith(".html") ? "text/html; charset=utf-8" : name.EndsWith(".png") ? "image/png" : name.EndsWith(".svg") ? "image/svg+xml"
        : name.EndsWith(".webmanifest") ? "application/manifest+json" : "text/plain; charset=utf-8";
      return ms.ToArray();
    }
  }

  // ---- API ----
  Dictionary<string, object> Api(string path, Dictionary<string, string> q) {
    string v;
    switch (path) {
      case "/api/state": break;
      case "/api/cmd":  // lamp command passthrough, e.g. lamp=both&c=12 or mode=party; whitelisted characters only
        if (!q.TryGetValue("q", out v) || !SafeQuery.IsMatch(v)) throw new Exception("Bad command");
        hub.Cmd(v); break;
      case "/api/sync": hub.SyncOn = q.TryGetValue("on", out v) && v == "1"; if (hub.SyncOn) hub.Cmd("mode=sync"); hub.SaveSettings(); break;
      case "/api/music": hub.SetMusic(q.TryGetValue("on", out v) && v == "1"); break;
      case "/api/pingpong": hub.PingPong = q.TryGetValue("on", out v) && v == "1"; hub.SaveSettings(); break;
      case "/api/cover": hub.UseCover = q.TryGetValue("on", out v) && v == "1"; hub.SaveSettings(); break;
      case "/api/power":  // all lamps on/off in one call (widgets)
        bool on = q.TryGetValue("on", out v) && v == "1";
        hub.Cmd("lamp=both&power=" + (on ? 1 : 0)); break;
      default: throw new Exception("Unknown call");
    }
    return State();
  }

  public Dictionary<string, object> State() {
    Dictionary<string, object> st = hub.AnyState();
    string[] names = hub.Names();
    List<object> lamps = new List<object>();
    for (int i = 0; i < 2; i++) {
      int s = hub.Showing(hub.Single && i == 1 ? 0 : i);
      Dictionary<string, object> l = J.Lamp(st, i);
      Color c = s >= 0 ? UI.LampColour(s) : Color.Black;
      lamps.Add(new Dictionary<string, object> {
        { "name", names[i] }, { "on", s >= 0 }, { "power", l == null || J.Bool(l, "power") },
        { "colour", s >= 0 ? string.Format("#{0:x2}{1:x2}{2:x2}", c.R, c.G, c.B) : "#000000" },
        { "colourName", s >= 0 ? Lamp.NameOf(s) : "" }, { "level", J.Int(l, "level") }
      });
    }
    MusicEngine m = hub.Music;
    return new Dictionary<string, object> {
      { "online", hub.Live().Count }, { "mode", J.Str(st, "mode") }, { "fx", J.Int(st, "fx") },
      { "steps", st == null ? hub.Steps : Math.Max(2, J.Int(st, "steps")) }, { "single", hub.Single },
      { "sync", hub.SyncOn }, { "music", hub.MusicOn }, { "pingpong", hub.PingPong }, { "cover", hub.UseCover },
      { "bpm", m != null && m.Bpm.HasValue ? (object)Math.Round(m.Bpm.Value) : null }, { "lamps", lamps }
    };
  }
}
