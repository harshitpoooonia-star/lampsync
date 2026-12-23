// Phone/widget control: a tiny HTTP server (no admin rights needed) that serves the web app in web/ and a JSON API.
// Nobody gets in on a shared link: a device asks (/api/pair), the admin approves it on this laptop (Devices page), and only
// then does the device receive its own token. Every other /api call needs that token; the admin can switch a device off any time.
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
  public const int Port = 8780;
  readonly Hub hub;
  readonly AccessStore access;
  TcpListener listener;
  public string Error;
  public bool Enabled { get { return hub.PhoneOn; } set { hub.PhoneOn = value; hub.SaveSettings(); } }
  public volatile int Refused;                      // calls turned away (no token, wrong token, switched off): the admin sees the count
  public event Action<PairRequest> Asked;            // a device asked to join: the tray tells the admin
  static readonly Regex SafeQuery = new Regex(@"^[a-z0-9=&_.\-]{1,80}$");

  public RemoteServer(Hub hub, AccessStore access) { this.hub = hub; this.access = access; }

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
        bool lan = false;   // an adapter with a gateway is the real network; WSL, Hyper-V and VPN adapters have none and go last
        foreach (GatewayIPAddressInformation g in n.GetIPProperties().GatewayAddresses)
          if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) lan = true;
        foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
          if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254")) l.Insert(lan ? 0 : l.Count, u.Address.ToString());
      }
    } catch { }
    return l;
  }
  public string Link(string ip) { return "http://" + ip + ":" + Port + "/"; }

  void Accept() {
    while (hub.Running) {
      try { TcpClient c = listener.AcceptTcpClient(); ThreadPool.QueueUserWorkItem(delegate { Serve(c); }); }
      catch { Thread.Sleep(200); }
    }
  }

  static Dictionary<string, object> Err(string m) { return new Dictionary<string, object> { { "error", m } }; }

  void Serve(TcpClient c) {
    using (c) {
      try {
        c.ReceiveTimeout = c.SendTimeout = 3000;
        IPAddress from = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
        NetworkStream s = c.GetStream();
        byte[] buf = new byte[4096]; int n = 0, got;
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();   // one deadline for the whole request, not per read
        do { c.ReceiveTimeout = Math.Max(1, 3000 - (int)clock.ElapsedMilliseconds); got = s.Read(buf, n, buf.Length - n); n += got; } while (got > 0 && n < buf.Length && Encoding.ASCII.GetString(buf, 0, n).IndexOf("\r\n\r\n") < 0);
        string head = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
        int eol = head.IndexOf("\r\n"); if (eol < 0) return;
        string[] rl = head.Substring(0, eol).Split(' ');
        if (rl.Length < 2) return;
        string full = rl[1], path = full, query = "";
        int qm = full.IndexOf('?'); if (qm >= 0) { path = full.Substring(0, qm); query = full.Substring(qm + 1); }
        Dictionary<string, string> q = ParseQuery(query);
        string type = "text/plain; charset=utf-8"; byte[] body;
        int code = 200;
        if (!Subnet.IsLocal(from)) { code = 403; body = Json(Err("Local network only")); type = "application/json; charset=utf-8"; }
        else if (path.StartsWith("/api/")) {
          type = "application/json; charset=utf-8";
          try { body = Json(Handle(path, q, head, from, ref code)); }
          catch (Exception ex) { code = 400; body = Json(Err(ex.Message)); }
        } else {
          string name = path == "/" ? "index.html" : path.TrimStart('/');
          body = Asset(name, ref type);
          if (body == null) { code = 404; body = Encoding.UTF8.GetBytes("Not found"); }
        }
        string hdr = "HTTP/1.1 " + code + (code == 200 ? " OK" : " Error") + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length
          + "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
        byte[] h = Encoding.ASCII.GetBytes(hdr);
        s.Write(h, 0, h.Length); s.Write(body, 0, body.Length);
      } catch { }
    }
  }

  // ---- who is asking ----
  object Handle(string path, Dictionary<string, string> q, string head, IPAddress from, ref int code) {
    if (path == "/api/hello") return new Dictionary<string, object> { { "app", "Lamp Sync" }, { "pairing", Enabled && !access.BlockAll } };
    if (!Enabled) { code = 403; Refused++; return Err("Phone control is off on the laptop"); }
    if (CrossSite(head)) { code = 403; Refused++; return Err("Not allowed from another website"); }
    if (path == "/api/pair") return Pair(q, from, ref code);
    if (path == "/api/pair/status") return PairStatus(q, ref code);

    string k; string token = HeaderValue(head, "x-key");
    if (token.Length == 0 && q.TryGetValue("k", out k)) token = k;
    Device d = access.Find(token, DateTime.UtcNow);
    if (d == null) { code = access.Known(token) ? 403 : 401; Refused++; return Err(access.BlockAll ? "This laptop has blocked other devices" : "Not approved. Ask for access, then approve it on the laptop."); }
    if (d.ViewOnly && path != "/api/state") { code = 403; return Err("This device may look but not control"); }
    return Api(path, q);
  }

  // A browser tab on some other website can send requests to this port but must not be able to start a pairing: it can't set Origin to ours.
  static bool CrossSite(string head) {
    string origin = HeaderValue(head, "origin"), host = HeaderValue(head, "host");
    if (!OurName(host)) return true;
    if (origin.Length == 0) return false;   // apps and same-site GETs send none
    int i = origin.IndexOf("//");
    return (i < 0 ? origin : origin.Substring(i + 2)) != host;
  }

  // A DNS-rebound website arrives under its own name; this laptop is only ever an address or its own name.
  static bool OurName(string host) {
    int c = host.LastIndexOf(':'); if (c >= 0) host = host.Substring(0, c);
    IPAddress ip; string me = Environment.MachineName;
    return host.Length == 0 || IPAddress.TryParse(host, out ip) || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
      || string.Equals(host, me, StringComparison.OrdinalIgnoreCase) || string.Equals(host, me + ".local", StringComparison.OrdinalIgnoreCase);
  }

  object Pair(Dictionary<string, string> q, IPAddress from, ref int code) {
    string name; q.TryGetValue("name", out name);
    string why;
    PairRequest r = access.Request(name, from.ToString(), DateTime.UtcNow, out why);
    if (r == null) { code = 403; Refused++; return Err(why); }
    Action<PairRequest> a = Asked; if (a != null) a(r);
    return new Dictionary<string, object> { { "id", r.Id }, { "code", r.Code }, { "name", r.Name }, { "expiresIn", (int)AccessStore.RequestLife.TotalSeconds } };
  }

  object PairStatus(Dictionary<string, string> q, ref int code) {
    string id, token; q.TryGetValue("id", out id);
    string st = access.Status(id ?? "", DateTime.UtcNow, out token);
    Dictionary<string, object> d = new Dictionary<string, object> { { "status", st } };
    if (token != null) d["token"] = token;
    return d;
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

  // ---- API (approved devices only) ----
  Dictionary<string, object> Api(string path, Dictionary<string, string> q) {
    string v;
    switch (path) {
      case "/api/state": break;
      case "/api/cmd":  // lamp command passthrough, e.g. lamp=both&c=12 or mode=party; whitelisted characters only
        if (!q.TryGetValue("q", out v) || !SafeQuery.IsMatch(v)) throw new Exception("Bad command");
        hub.Cmd(v); break;
      case "/api/choice":
        if (!q.TryGetValue("v", out v) || (v != "auto" && v != "screen" && v != "music" && v != "colour")) throw new Exception("Bad choice");
        hub.Choose(v); break;
      case "/api/sync": hub.SyncOn = q.TryGetValue("on", out v) && v == "1"; if (hub.SyncOn) hub.SyncMode(); hub.SaveSettings(); break;
      case "/api/music": hub.SetMusic(q.TryGetValue("on", out v) && v == "1"); break;
      case "/api/pingpong": hub.PingPong = q.TryGetValue("on", out v) && v == "1"; hub.SaveSettings(); break;
      case "/api/cover": hub.UseCover = q.TryGetValue("on", out v) && v == "1"; hub.SaveSettings(); break;
      case "/api/power":  // all lamps on/off in one call (widgets)
        bool on = q.TryGetValue("on", out v) && v == "1";
        hub.Cmd("lamp=both&power=" + (on ? 1 : 0)); break;
      default: throw new Exception("Unknown call");
    }
    hub.Settle(1500);
    return State();
  }

  public Dictionary<string, object> State() {
    Dictionary<string, object> st = hub.AnyState();
    string[] names = hub.Names();
    List<object> lamps = new List<object>();
    for (int i = 0; i < 2; i++) {
      int s = hub.Showing(hub.Single && i == 1 ? 0 : i);
      Dictionary<string, object> l = hub.LampState(i);
      Color c = s >= 0 ? UI.LampColour(s) : Color.Black;
      lamps.Add(new Dictionary<string, object> {
        { "name", names[i] }, { "on", s >= 0 }, { "power", l == null || J.Bool(l, "power") },
        { "colour", s >= 0 ? string.Format("#{0:x2}{1:x2}{2:x2}", c.R, c.G, c.B) : "#000000" },
        { "colourName", s >= 0 ? Lamp.NameOf(s) : "" }, { "level", J.Int(l, "level") },
        { "found", hub.DrivenBy(hub.Single && i == 1 ? 0 : i).Count > 0 }
      });
    }
    MusicEngine m = hub.Music;
    return new Dictionary<string, object> {
      { "online", hub.Live().Count }, { "soundbar", hub.Soundbar() }, { "speaker", hub.SpeakerOn }, { "mode", J.Str(st, "mode") }, { "fx", J.Int(st, "fx") },
      { "steps", st == null ? hub.Steps : Math.Max(2, J.Int(st, "steps")) }, { "single", hub.Single },
      { "choice", hub.Choice(st) }, { "doing", hub.Doing(st) }, { "sync", hub.SyncOn }, { "music", hub.MusicOn }, { "pingpong", hub.PingPong }, { "cover", hub.UseCover },
      { "bpm", m != null && m.Bpm.HasValue ? (object)Math.Round(m.Bpm.Value) : null }, { "lamps", lamps }
    };
  }
}
