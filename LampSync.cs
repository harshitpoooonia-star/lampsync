// Lamp Sync: desktop app for the lamp_hub ESP32 boards.
//  - Samples one screen area per lamp and streams the colours over WiFi (UDP 4210).
//  - Window: lamp control + identify, screen-area editor, board list (which lamp each board drives, WiFi).
//  - Closing the window keeps sync running in the tray; Quit is in the tray menu.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program {
  [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
  [STAThread]
  static void Main(string[] args) {
    bool first;
    using (Mutex m = new Mutex(true, "LampSyncTray", out first))
    using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "LampSyncShow")) {
      if (!first) { show.Set(); return; }  // already running: bring its window up
      SetProcessDPIAware();
      AppDomain.CurrentDomain.UnhandledException += delegate (object o, UnhandledExceptionEventArgs e) { Crash.Log("unhandled", e.ExceptionObject as Exception); };
      Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);   // a bad click is logged, not fatal
      Application.ThreadException += delegate (object o, ThreadExceptionEventArgs e) { Crash.Log("window", e.Exception); };
      Application.EnableVisualStyles();
      Application.SetCompatibleTextRenderingDefault(false);
      Application.Run(new TrayApp(show, Array.IndexOf(args, "--tray") < 0));
    }
  }
}

// What went wrong, for the next person to look at: %APPDATA%\LampSync\crash.log (kept under 200 KB).
static class Crash {
  static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LampSync", "crash.log");
  public static void Log(string where, Exception ex) {
    try {
      Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
      if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 200000) File.Delete(LogPath);
      File.AppendAllText(LogPath, DateTime.Now.ToString("s") + " " + where + "\r\n" + (ex == null ? "(no details)" : ex.ToString()) + "\r\n\r\n");
    } catch { }
  }
}

static class Lamp {
  public const int White = 7;
  public static readonly int[] HueButtons = { 4, 8, 12, 16, 20, 5, 9, 13, 17, 21, 10, 6, 14, 18, 22 };
  public static readonly double[] Hues = { 0, 15, 30, 41, 60, 120, 150, 180, 199, 210, 231, 240, 270, 285, 315 };
  public static readonly Dictionary<int, Color> Shade = new Dictionary<int, Color>();
  public static readonly Dictionary<int, string> Name = new Dictionary<int, string>();

  static Lamp() {
    Add(4, "#ff0000", "red"); Add(8, "#ff4000", "red-orange"); Add(12, "#ff8000", "orange");
    Add(16, "#ffb000", "amber"); Add(20, "#ffff00", "yellow"); Add(5, "#00ff00", "green");
    Add(9, "#00ff80", "spring green"); Add(13, "#00ffff", "cyan"); Add(17, "#00b0ff", "sky blue");
    Add(21, "#0080ff", "azure"); Add(10, "#3050ff", "light blue"); Add(6, "#0000ff", "blue");
    Add(14, "#8000ff", "purple"); Add(18, "#c000ff", "violet"); Add(22, "#ff00c0", "pink");
    Add(7, "#ffffff", "white");
  }

  static void Add(int b, string hex, string name) { Shade[b] = ColorTranslator.FromHtml(hex); Name[b] = name; }

  public static string NameOf(int b) { string n; return Name.TryGetValue(b, out n) ? n : ("button " + b); }

  public static void Hsv(double r, double g, double b, out double h, out double s, out double v) {
    double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b)), d = mx - mn;
    v = mx; s = mx > 0 ? d / mx : 0; h = 0;
    if (d > 0) {
      if (mx == r) h = ((g - b) / d) % 6; else if (mx == g) h = (b - r) / d + 2; else h = (r - g) / d + 4;
      h *= 60; if (h < 0) h += 360;
    }
  }

  public static int NearestSlot(double h) {
    int best = 0; double bd = 999;
    for (int i = 0; i < Hues.Length; i++) {
      double d = Math.Abs(Hues[i] - h); d = Math.Min(d, 360 - d);
      if (d < bd) { bd = d; best = i; }
    }
    return best;
  }
}

// One sampler per lamp's screen area. Grab() captures the screen once for both.
class ScreenSampler {
  public const int W = 64, H = 36;
  const double Tau = 0.35;      // seconds: smoothing time constant while a scene is steady
  const double CutRatio = 0.6;  // share of colour weight that moved in one frame = hard cut, skip smoothing
  const double DarkOn = 0.025, DarkOff = 0.045, DarkHold = 0.5;  // black screen: mean value, seconds before lamp goes off
  [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
  [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
  [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
  [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int sw, int sh, int rop);

  public double Colourful, Brightness;
  public bool Dark;

  readonly int n = Lamp.Hues.Length;
  readonly double[] bins;   // smoothed per-pixel hue weights
  static readonly Bitmap small = new Bitmap(W, H, PixelFormat.Format32bppArgb);
  double last = -1, darkSince = -1;
  int cutFrames;

  public ScreenSampler() { bins = new double[n]; }

  // GDI halftone downscale straight from the desktop DC: no full-resolution bitmap per frame.
  public static byte[] Grab(out int stride) {
    Rectangle b = Screen.PrimaryScreen.Bounds;
    IntPtr src = GetDC(IntPtr.Zero);
    try {
      using (Graphics g = Graphics.FromImage(small)) {
        IntPtr dst = g.GetHdc();
        try {
          SetStretchBltMode(dst, 3); // COLORONCOLOR: half the CPU of HALFTONE, and colour buckets need no smoothing
          if (!StretchBlt(dst, 0, 0, W, H, src, b.Left, b.Top, b.Width, b.Height, 0x00CC0020))
            throw new InvalidOperationException("screen capture failed");
        } finally { g.ReleaseHdc(dst); }
      }
    } finally { ReleaseDC(IntPtr.Zero, src); }
    BitmapData d = small.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    byte[] px = new byte[d.Stride * H];
    Marshal.Copy(d.Scan0, px, 0, px.Length);
    small.UnlockBits(d);
    stride = d.Stride;
    return px;
  }

  // Screen thumbnail for the area editor, same halftone downscale.
  public static Bitmap Preview(int w, int h) {
    Rectangle b = Screen.PrimaryScreen.Bounds;
    Bitmap bm = new Bitmap(w, h, PixelFormat.Format32bppRgb);
    IntPtr src = GetDC(IntPtr.Zero);
    try {
      using (Graphics g = Graphics.FromImage(bm)) {
        IntPtr dst = g.GetHdc();
        try { SetStretchBltMode(dst, 4); StretchBlt(dst, 0, 0, w, h, src, b.Left, b.Top, b.Width, b.Height, 0x00CC0020); }
        finally { g.ReleaseHdc(dst); }
      }
    } finally { ReleaseDC(IntPtr.Zero, src); }
    return bm;
  }

  // Columns x0..x1-1 of a Grab() frame -> lamp button.
  public int Decide(byte[] px, int stride, int x0, int x1, int current, double now) { return Decide(px, stride, x0, x1, 0, H, current, now); }

  // Cells [x0,x1) x [y0,y1) of a Grab() frame -> lamp button.
  public int Decide(byte[] px, int stride, int x0, int x1, int y0, int y1, int current, double now) {
    double[] fb = new double[n];
    double vsum = 0;
    for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) {
      int i = y * stride + x * 4;
      double bb = px[i] / 255.0, gg = px[i + 1] / 255.0, rr = px[i + 2] / 255.0;
      double h, s, v; Lamp.Hsv(rr, gg, bb, out h, out s, out v);
      vsum += v;
      if (s <= 0) continue;
      double w = s * s * v;
      // share the weight between the two table hues around h, so a hue on a boundary doesn't swap bins
      int lo = n - 1; while (lo > 0 && Lamp.Hues[lo] > h) lo--;
      int hi = (lo + 1) % n; double span = (Lamp.Hues[hi] - Lamp.Hues[lo] + 360) % 360, f = (h - Lamp.Hues[lo] + 360) % 360 / span;
      fb[lo] += w * (1 - f); fb[hi] += w * f;
    }
    double px1 = (x1 - x0) * (y1 - y0);
    for (int i = 0; i < n; i++) fb[i] /= px1;
    return Step(fb, vsum / px1, now, current);
  }

  // One frame of per-pixel hue weights in, lamp button out. Public for the self-check.
  public int Step(double[] fb, double fv, double now, int current) {
    double moved = 0, mass = 0;
    for (int i = 0; i < n; i++) { moved += Math.Abs(fb[i] - bins[i]); mass += fb[i] + bins[i]; }

    // Steady scene: low-pass over time so flicker and quick flashes don't drive the lamp.
    // Hard cut: snap to the new frame, but only once it has lasted two frames, so a one-frame flash can't.
    bool looksCut = (mass > 0.02 && moved > CutRatio * mass) || Math.Abs(fv - Brightness) > 0.35;
    cutFrames = looksCut ? cutFrames + 1 : 0;
    double a = last < 0 || cutFrames >= 2 ? 1 : 1 - Math.Exp(-(now - last) / Tau);
    last = now;
    Colourful = 0;
    for (int i = 0; i < n; i++) {
      bins[i] += a * (fb[i] - bins[i]);
      Colourful += bins[i];
    }
    Brightness += a * (fv - Brightness);

    // Black screen (video fade, loading): lamp off once it has stayed black for DarkHold seconds.
    if (Brightness < DarkOn) { if (darkSince < 0) darkSince = now; }
    else if (Brightness > DarkOff) darkSince = -1;
    Dark = darkSince >= 0 && now - darkSince >= DarkHold;

    int top = 0;
    for (int i = 1; i < n; i++) if (bins[i] > bins[top]) top = i;
    // Dim scenes: judge colour relative to brightness, else a dark but saturated scene reads as "no colour" -> white.
    double chroma = Colourful * Math.Max(1, 0.25 / Math.Max(Brightness, 0.06));
    if (current == Lamp.White && chroma < 0.045) return Lamp.White;
    if (chroma < 0.03) return Lamp.White;
    int slotNow = Array.IndexOf(Lamp.HueButtons, current);
    if (slotNow >= 0 && bins[slotNow] * 1.25 >= bins[top]) return current;
    return Lamp.HueButtons[top];
  }

}


// ======================= boards + sync engine (no UI) =======================
class Board {
  public string Ip, Id = "", Drives = "ab";
  public int V = 1;
  public DateTime Seen;
  public bool Locked, Probing;   // Locked: takes commands from approved devices only.
  public string ProvenKey; public DateTime ProvenAt;   // ProvenAt is UTC
  // The key this board has shown it holds. It counts for 10 s, as long as Live() does.
  public string Key { get { string k = ProvenKey; return k != null && (DateTime.UtcNow - ProvenAt).TotalSeconds < 10 ? k : null; } }
  public bool Foreign { get { return Locked && Key == null; } }   // locked, and not shown to be by this laptop
  public Dictionary<string, object> State;  // last /state, null until fetched (v1 boards have fewer fields)
  public string Label { get { return "Board " + (Id.Length > 0 ? Id : Ip); } }
  public string Url { get { return "http://" + Ip; } }
}

class Net {
  public string Ssid; public int Rssi; public bool Lock;
  public static List<Net> From(object arr) {
    List<Net> l = new List<Net>();
    object[] a = arr as object[];
    if (a != null) foreach (object o in a) {
      Dictionary<string, object> d = o as Dictionary<string, object>;
      if (d != null) l.Add(new Net { Ssid = J.Str(d, "ssid"), Rssi = J.Int(d, "rssi"), Lock = J.Bool(d, "lock") });
    }
    l.Sort(delegate (Net x, Net y) { return y.Rssi.CompareTo(x.Rssi); });
    return l;
  }
}

class Result { public bool Ok; public string Message; public Result(bool ok, string m) { Ok = ok; Message = m; } }

static class J {
  static readonly JavaScriptSerializer ser = new JavaScriptSerializer();
  public static Dictionary<string, object> Parse(string s) { return ser.DeserializeObject(s) as Dictionary<string, object>; }
  public static object Get(Dictionary<string, object> d, string k) { object o; return d != null && d.TryGetValue(k, out o) ? o : null; }
  public static string Str(Dictionary<string, object> d, string k) { object o = Get(d, k); return o == null ? "" : o.ToString(); }
  public static int Int(Dictionary<string, object> d, string k) { object o = Get(d, k); try { return o == null ? 0 : Convert.ToInt32(o); } catch { return 0; } }
  public static bool Bool(Dictionary<string, object> d, string k) { object o = Get(d, k); return o is bool && (bool)o; }
  public static Dictionary<string, object> Lamp(Dictionary<string, object> state, int i) {
    object[] a = Get(state, "lamps") as object[];
    return a != null && a.Length > i ? a[i] as Dictionary<string, object> : null;
  }

  public static string Http(string url, string post, int timeoutMs) {
    HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
    r.Timeout = timeoutMs; r.ReadWriteTimeout = timeoutMs; r.Proxy = null; r.KeepAlive = false;
    try {
      if (post != null) {
        byte[] d = Encoding.UTF8.GetBytes(post);
        r.Method = "POST"; r.ContentType = "application/x-www-form-urlencoded"; r.ContentLength = d.Length;
        using (Stream s = r.GetRequestStream()) s.Write(d, 0, d.Length);
      }
      using (WebResponse resp = r.GetResponse()) using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) return sr.ReadToEnd();
    } catch (WebException ex) {  // the board explains a 400 in the body
      if (ex.Response == null) throw;
      using (StreamReader sr = new StreamReader(ex.Response.GetResponseStream(), Encoding.UTF8)) throw new Exception(sr.ReadToEnd());
    }
  }
  public static string Q(string s) { return Uri.EscapeDataString(s); }
}

class Hub {
  public const int Port = 4210, HelloPort = 4211;
  const int MaxBoards = 32;   // anyone on the Wi-Fi can make up boards
  readonly ScreenSampler[] samplers = { new ScreenSampler(), new ScreenSampler() };
  readonly UdpClient tx = new UdpClient();
  readonly Dictionary<string, Board> boards = new Dictionary<string, Board>();   // by address
  readonly Dictionary<string, string[]> known = new Dictionary<string, string[]>();   // board id -> { address, last seen (unix s) }: boards that have been here, kept across runs
  readonly string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LampSync", "tray.txt");
  readonly object saveLock = new object();
  DateTime lastSweep = DateTime.MinValue;
  int fruitlessSweeps;
  volatile bool sweeping;

  public volatile bool SyncOn = true, Single = false, Running = true, PhoneOn = true;
  public RectangleF[] Regions = { new RectangleF(0, 0, 0.5f, 1), new RectangleF(0.5f, 0, 0.5f, 1) };  // screen fractions, lamp a / b
  public volatile int ShowA = -2, ShowB = -2;   // what the screen says per lamp; -1 = black screen, -2 = sync off
  public volatile string Error;
  volatile string captureError;   // screen capture only: cleared by the next good frame
  // music layer (see Music/): when MusicOn and audio is flowing, the mixer drives the lamps instead of the screen loop
  public volatile bool MusicOn, PingPong, UseCover;
  public volatile int Steps = BrightnessSteps.Default;   // brightness levels on the lamp; pushed to the board, which steps one level per press
  public volatile int SoundDelayMs = 0;
  public string Hotkey = "Ctrl+Alt+L";
  public volatile bool Auto;          // music sync that steps aside for silence and full screen (Music/AutoRule.cs)
  public bool ChoiceSaved;            // false until this laptop has stored a choice: the app then starts in Auto
  public MusicEngine Music;
  // voice control and loud-sound reaction (see Listen/): off until the user turns them on
  public volatile bool VoiceOn, LoudOn, LoudToggle = true;
  public volatile int LoudSens = 50;
  public string MicId = "";
  public ListenEngine Ears;
  public AccessStore Access;
  readonly Color[] lastScreen = { Color.White, Color.White };

  public void UseAccess(AccessStore a) { Access = a; }

  // Every board call except /state. A board gets its own key only, and a locked one gets nothing until it has proven itself.
  public static string Call(Board b, string path, string query, string post, int timeoutMs) {
    string k = b.Key;
    if (k != null) query = query.Length > 0 ? query + "&k=" + k : "k=" + k;
    else if (b.Locked) throw new Exception("The board has not shown that it is yours, so nothing was sent.");
    return J.Http(b.Url + path + (query.Length > 0 ? "?" + query : ""), post, timeoutMs);
  }

  readonly object musicGate = new object();
  public void SetMusic(bool on, bool auto = false) { lock (musicGate) {
    MusicOn = on; Auto = on && auto;
    try {
      if (on) { if (Music == null) Music = new MusicEngine(this); Music.Start(); }
      else if (Music != null) Music.Stop();
    } catch (Exception ex) { Error = "Music: " + ex.Message; MusicOn = false; }
    SaveSettings();
  } }

  // The home screen's four choices: "auto", "screen", "music", "colour". All but Colour mean screen mode on the boards.
  public void Choose(string c) {
    if (c == "colour") { SetMusic(false); Cmd("mode=colour&lamp=both&power=1"); return; }
    SyncOn = true;
    SetMusic(c != "screen", c == "auto");   // saves
    SyncMode();
  }

  public string Choice(Dictionary<string, object> st) {
    string mode = J.Str(st, "mode");
    if (mode.Length > 0 && mode != "sync") return "colour";
    if (MusicOn) return Auto ? "auto" : "music";
    return SyncOn ? "screen" : "";
  }

  // One line that says what the lamps are doing right now.
  public string Doing(Dictionary<string, object> st) {
    if (st == null) return "Looking for your lamps…";
    switch (J.Str(st, "mode")) {
      case "colour": return "Your colour";
      case "rainbow": return "Rainbow";
      case "party": return "Party";
      case "fx": return "Effect";
    }
    if (MusicOn && Music != null && Music.Active) return "Following the music";
    return SyncOn ? "Following the screen" : "Screen sync is off";
  }

  // Start, change or stop the microphone features to match VoiceOn / LoudOn (slow: runs in the background).
  public void ApplyListen() {
    SaveSettings();
    if (Ears == null) { if (!VoiceOn && !LoudOn) return; Ears = new ListenEngine(this); }
    Ears.Apply();
  }

  // Colour the screen area of this lamp calls for; the last real colour while the screen is black or sync is off.
  public Color ScreenColor(int lamp) {
    int b = lamp == 0 ? ShowA : ShowB;
    Color c;
    if (b >= 0 && Lamp.Shade.TryGetValue(b, out c)) lastScreen[lamp] = c;
    return lastScreen[lamp];
  }

  public Hub() { LoadSettings(); tx.EnableBroadcast = true; }

  public void Start() { Thread(Work); Thread(Listen); Thread(Poll); Thread(KeepProofs); }
  static void Thread(ThreadStart f) { Thread t = new Thread(f); t.IsBackground = true; t.Start(); }

  // ---- screen -> lamps ----
  void Work() {
    Stopwatch clock = Stopwatch.StartNew();
    double lastSend = 0;
    int[] cur = { -1, -1 };
    byte[] last = null;
    double changed = 0;
    int period = 100;
    while (Running) {
      double started = clock.Elapsed.TotalSeconds;
      try {
        string mode = J.Str(AnyState(), "mode");
        period = 100;
        if (SyncOn && (mode.Length == 0 || mode == "sync")) {   // in Colour or an effect the boards ignore the screen
          int stride; byte[] px = ScreenSampler.Grab(out stride);
          double now = clock.Elapsed.TotalSeconds;
          if (!Same(px, last)) { last = px; changed = now; }
          else if (now - changed > 2 && !(MusicOn && Music != null && Music.Active)) period = 250;   // still picture: grab 4 times a second, not 10
          int n = Single ? 1 : 2;  // one IR LED: both lamps see the same commands, so sample one area
          for (int i = 0; i < n; i++) {
            int x0, x1, y0, y1; Cells(Regions[i], out x0, out x1, out y0, out y1);
            cur[i] = samplers[i].Decide(px, stride, x0, x1, y0, y1, cur[i], now);
          }
          ScreenSampler sa = samplers[0], sb = Single ? samplers[0] : samplers[1];
          int ca = cur[0], cb = Single ? cur[0] : cur[1];
          ShowA = sa.Dark ? -1 : ca; ShowB = sb.Dark ? -1 : cb;
          if (now - lastSend >= 0.1 && !(MusicOn && Music != null && Music.Active)) { SendUdp("a=" + Part(ca, sa) + " b=" + Part(cb, sb)); lastSend = now; }
          if (Error == captureError) Error = null;
          captureError = null;
        } else { ShowA = ShowB = -2; }
      } catch (Exception ex) { Error = captureError = ex.Message; }
      System.Threading.Thread.Sleep(Math.Max(10, 100 - (int)((clock.Elapsed.TotalSeconds - started) * 1000)));  // ~10 frames/s = send rate
      if (period > 100) System.Threading.Thread.Sleep(period - 100);
    }
  }

  public static bool Same(byte[] a, byte[] b) {
    if (a == null || b == null || a.Length != b.Length) return false;
    for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
    return true;
  }

  public static void Cells(RectangleF r, out int x0, out int x1, out int y0, out int y1) {
    int W = ScreenSampler.W, H = ScreenSampler.H;
    x0 = Math.Max(0, Math.Min(W - 1, (int)Math.Round(r.Left * W))); x1 = Math.Max(x0 + 1, Math.Min(W, (int)Math.Round(r.Right * W)));
    y0 = Math.Max(0, Math.Min(H - 1, (int)Math.Round(r.Top * H))); y1 = Math.Max(y0 + 1, Math.Min(H, (int)Math.Round(r.Bottom * H)));
  }

  string Part(int c, ScreenSampler s) { return c + "," + BrightnessSteps.Percent((float)s.Brightness, Steps) + "," + (s.Dark ? 1 : 0); }

  public void SetSteps(int n) { Steps = BrightnessSteps.Clamp(n); SaveSettings(); Cmd("steps=" + Steps); }   // board recalibrates to its darkest level
  public void ResetDarkest() { Cmd("calib=1"); }

  // Unicast to boards that are here; until one is, there is nobody to send to.
  public void SendUdp(string msg) {
    foreach (Board b in Live()) {
      string key = b.Key;
      if (key == null && b.Locked) continue;
      byte[] data = Encoding.ASCII.GetBytes(key == null ? msg : "k=" + key + " " + msg);
      try { tx.Send(data, data.Length, new IPEndPoint(IPAddress.Parse(b.Ip), Port)); } catch (Exception ex) { Error = ex.Message; }
    }
  }

  // ---- discovery ----
  // A board is here when it said hello in the last 10 s, or answered an HTTP call in that time (hello broadcasts don't always get through).
  public List<Board> Live() {
    List<Board> l = new List<Board>();
    lock (boards) foreach (Board b in boards.Values) if ((DateTime.Now - b.Seen).TotalSeconds < 10) l.Add(b);
    l.Sort(delegate (Board x, Board y) { return string.Compare(x.Drives, y.Drives, StringComparison.Ordinal); });
    return l;
  }

  // Ids of boards that have been here before but aren't answering now.
  public List<string> Missing() {
    List<string> ids = new List<string>();
    HashSet<string> live = new HashSet<string>();
    foreach (Board b in Live()) live.Add(b.Id);
    lock (boards) foreach (string id in known.Keys) if (!live.Contains(id)) ids.Add(id);
    return ids;
  }

  public void Forget(string id) { lock (boards) known.Remove(id); SaveSettings(); }

  // An id goes into the settings file and into the board's key, so only plain ones count.
  static string Id(string s) { return Regex.IsMatch(s, @"^[A-Za-z0-9_-]{1,32}\z") ? s : ""; }

  // Remember (or update) a board: one entry per board id, at its newest address, unless the old one has proven itself.
  Board Touch(string ip, string id) {
    lock (boards) {
      if (id.Length > 0) {
        List<string> stale = new List<string>();
        foreach (KeyValuePair<string, Board> kv in boards) if (kv.Key != ip && kv.Value.Id == id && kv.Value.Key == null) stale.Add(kv.Key);   // the board moved (router restart): drop its old address
        foreach (string s in stale) boards.Remove(s);
      }
      Board b;
      if (!boards.TryGetValue(ip, out b)) {
        b = new Board { Ip = ip };
        if (boards.Count >= MaxBoards) {   // the one quiet the longest makes room
          Board old = null;
          foreach (Board x in boards.Values) if (x.Key == null && (old == null || x.Seen < old.Seen)) old = x;
          if (old != null) boards.Remove(old.Ip);
        }
        if (boards.Count < MaxBoards) boards[ip] = b;
      }
      if (id.Length > 0 && id != b.Id) { b.Id = id; b.ProvenKey = null; }
      b.Seen = DateTime.Now;
      return b;
    }
  }

  void Remember(Board b) {
    if (b.Id.Length == 0) return;
    bool save = false;
    lock (boards) {
      string[] old;
      string now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
      if (!known.TryGetValue(b.Id, out old) || old[0] != b.Ip) save = true;
      known[b.Id] = new[] { b.Ip, now };
      TrimKnown(b.Id);
    }
    if (save) SaveSettings();
  }

  // Keeps the saved ids to MaxBoards, dropping the ones unseen the longest. Call under lock(boards).
  void TrimKnown(string keep) {
    while (known.Count > MaxBoards) {
      HashSet<string> safe = new HashSet<string> { keep };
      foreach (Board x in boards.Values) if (x.Key != null) safe.Add(x.Id);
      string old = null; long oldest = long.MaxValue;
      foreach (KeyValuePair<string, string[]> kv in known) { long t; long.TryParse(kv.Value[1], out t); if (!safe.Contains(kv.Key) && t < oldest) { old = kv.Key; oldest = t; } }
      if (old == null) return;
      known.Remove(old);
    }
  }

  void Listen() {   // hello packets: "hello id=7F3A v=3 drives=ab locked=1" (v1: "hello ip=.. drives=ab")
    while (Running) {
      UdpClient rx = null;
      try {
        rx = new UdpClient();
        rx.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        rx.Client.Bind(new IPEndPoint(IPAddress.Any, HelloPort));
        rx.Client.ReceiveTimeout = 8000;
        DateTime lastRx = DateTime.Now;
        while (Running) {
          try {
            IPEndPoint ep = null;
            string s = Encoding.ASCII.GetString(rx.Receive(ref ep));
            lastRx = DateTime.Now;
            if (!s.StartsWith("hello")) continue;
            Hello(s, ep.Address.ToString());
          } catch (SocketException ex) {
            if (ex.SocketErrorCode == SocketError.TimedOut) {   // quiet: fine, unless boards answer over HTTP and we still hear nothing (the socket died with a network change)
              if ((DateTime.Now - lastRx).TotalSeconds > 30 && Live().Count > 0) break;
              continue;
            }
            if (ex.SocketErrorCode == SocketError.ConnectionReset) continue;   // Windows reports a stale ICMP error on UDP: harmless
            break;
          }
        }
      } catch (Exception ex) { Error = "Can't listen for boards: " + ex.Message; }
      finally { if (rx != null) try { rx.Close(); } catch { } }
      for (int i = 0; i < 30 && Running; i++) System.Threading.Thread.Sleep(100);   // then bind again
    }
  }

  void Hello(string s, string ip) {
    string id = "", drives = null; int v = 1; bool locked = false;
    foreach (string tok in s.Split(' ')) {
      int eq = tok.IndexOf('='); if (eq < 0) continue;
      string k = tok.Substring(0, eq), val = tok.Substring(eq + 1);
      if (k == "id") id = val; else if (k == "v") int.TryParse(val, out v); else if (k == "drives") drives = val; else if (k == "locked") locked = val == "1";
    }
    Board b = Touch(ip, Id(id));
    lock (boards) { b.V = v; if (drives != null) b.Drives = drives; b.Locked = locked; }
    Remember(b);
  }

  // Details for the UI (names, WiFi, mode, what each lamp shows), a second way to know a board is there, and the board's proof
  // that it holds its key. The key is never part of the request.
  public bool Refresh(Board b) {
    try {
      Dictionary<string, object> d = null;
      for (int i = 0; i < 2; i++) {   // again when it has just proven itself: now it gets the read code and shows its details
        string had = b.Key, nonce = AccessStore.RandomHex(16), key = null;
        d = J.Parse(J.Http(b.Url + "/state?n=" + nonce + (had == null ? "" : "&a=" + AccessStore.Hmac(had, "read|" + nonce)), null, 1500));
        if (d == null) { b.ProvenKey = null; return false; }
        string id = Id(J.Str(d, "id"));
        if (Access != null && id.Length > 0) {
          string k = Access.BoardKey(id, J.Str(d, "salt"));
          if (AccessStore.Same(AccessStore.Hmac(k, nonce + "|" + b.Ip), J.Str(d, "proof"))) key = k;
        }
        lock (boards) {
          b.State = d; b.Seen = DateTime.Now;
          if (id.Length > 0) b.Id = id;
          int v = J.Int(d, "v"); if (v > 0) b.V = v;
          string dr = J.Str(d, "drives"); if (dr.Length > 0) b.Drives = dr;
          b.Locked = J.Bool(d, "locked");
          if (key != null) b.ProvenAt = DateTime.UtcNow;
          b.ProvenKey = key;
        }
        if (key == null || J.Get(d, "lamps") != null) break;
      }
      Remember(b);
      int bs = J.Int(d, "steps"); if (bs > 0 && bs != Steps) { string q = "steps=" + Steps; ThreadPool.QueueUserWorkItem(delegate { try { Call(b, "/cmd", q, null, 2000); } catch { } }); }   // this app is the source of truth
      return true;
    } catch (WebException) { return false; }   // no answer: the last proof runs out by itself
    catch (IOException) { return false; }
    catch { b.ProvenKey = null; return false; }   // an answer, but not a board's
  }

  void Probe(Board b) {
    if (b.Probing) return;
    b.Probing = true; ThreadPool.QueueUserWorkItem(delegate { try { Refresh(b); } finally { b.Probing = false; } });
  }

  // Poll asks one board after another, so made-up boards that never answer could hold it past a proof's 10 s. This doesn't wait for them.
  void KeepProofs() {
    while (Running) {
      List<Board> proven;
      lock (boards) proven = new List<Board>(boards.Values).FindAll(delegate (Board b) { return b.ProvenKey != null; });
      foreach (Board b in proven) if ((DateTime.UtcNow - b.ProvenAt).TotalSeconds > 4) Probe(b);
      System.Threading.Thread.Sleep(1000);
    }
  }

  void Poll() {
    int round = 0;
    while (Running) {
      try {
        foreach (Board b in Live()) Refresh(b);
        if (round++ % 4 == 0) {   // every ~6 s: boards that went quiet but may still answer, and a search if some are missing
          List<Board> quiet;
          lock (boards) quiet = new List<Board>(boards.Values);
          foreach (Board b in quiet) if ((DateTime.Now - b.Seen).TotalSeconds >= 10) Probe(b);
          MaybeSweep();
        }
      } catch { }
      System.Threading.Thread.Sleep(1500);
    }
  }

  // Ask every address on this subnet when a known board is missing (or none was ever found); waits longer after each fruitless try.
  void MaybeSweep() {
    if (sweeping) return;
    int live = Live().Count, missing = Missing().Count;
    if (live > 0 && missing == 0) { fruitlessSweeps = 0; return; }
    double wait = Math.Min(300, 15 * Math.Pow(2, fruitlessSweeps));
    if ((DateTime.Now - lastSweep).TotalSeconds < wait) return;
    lastSweep = DateTime.Now; sweeping = true;
    ThreadPool.QueueUserWorkItem(delegate {
      try {
        int before = Live().Count;
        Dictionary<string, Dictionary<string, object>> found = BoardFinder.Sweep(delegate { return Running; });
        foreach (KeyValuePair<string, Dictionary<string, object>> kv in found) {
          Board b = Touch(kv.Key, Id(J.Str(kv.Value, "id")));
          Refresh(b);
        }
        fruitlessSweeps = Live().Count > before ? 0 : fruitlessSweeps + 1;
      } catch { fruitlessSweeps++; }
      finally { sweeping = false; }
    });
  }

  public void Search() { fruitlessSweeps = 0; lastSweep = DateTime.MinValue; }   // look for missing boards now, not after the back-off

  // ---- commands ----
  public void Cmd(string query) {
    if (query.Contains("mode=sync") && !SyncOn) { SyncOn = true; SaveSettings(); }
    if (query == "spk=flip") { SpeakerOn = !SpeakerOn; SaveSettings(); return; }   // the switch was wrong: correct it, send nothing
    if (query.StartsWith("spk=")) {   // one board only: two presses of Power or Mute cancel out
      Board one = Live().Find(delegate (Board b) { return J.Int(b.State, "bar") > 0; });
      if (one != null) CmdTo(one, query);
      if (one != null && query == "spk=power") { SpeakerOn = !SpeakerOn; SaveSettings(); }
      return;
    }
    if (MusicOn && query.Contains("&c=")) SetMusic(false);   // a picked colour ends music, from any screen
    // lamp control: every board gets it (idempotent, so peer forwarding doubling up is harmless)
    foreach (Board b in Live()) CmdTo(b, query);
  }
  public void Config(Board b, string query) { ThreadPool.QueueUserWorkItem(delegate { try { Call(b, "/config", query, null, 2000); } catch { } }); }
  public void ConfigAll(string query) { foreach (Board b in Live()) Config(b, query); }
  public void CmdTo(Board b, string query) {
    Interlocked.Increment(ref pending);
    ThreadPool.QueueUserWorkItem(delegate { try { Call(b, "/cmd", query, null, 2000); if (Access != null) Refresh(b); } catch { } finally { Interlocked.Decrement(ref pending); } });   // read back at once, so every screen shows the change
  }
  int pending;
  // Waits for the commands on their way, so an answer to a phone shows the new state and not the old one.
  public void Settle(int ms) { SpinWait.SpinUntil(() => Volatile.Read(ref pending) == 0, ms); }   // steps/calib are lamp commands: /config ignores them

  // Everything on, in screen mode: what "Screen sync" and the Screen button mean. (A lamp left switched off, say by a phone, would otherwise stay dark.)
  public void SyncMode() { Cmd("mode=sync&lamp=both&power=1"); }

  // A lamp that is dark although the board thinks it is on missed an IR command: off, then on again puts the lamp and board back in step.
  public void Wake(int lamp) {
    string l = "lamp=" + (lamp < 0 ? "both" : "ab"[lamp].ToString());
    Cmd(l + "&power=0");
    ThreadPool.QueueUserWorkItem(delegate { System.Threading.Thread.Sleep(900); Cmd(l + "&power=1"); });
  }

  public Dictionary<string, object> AnyState() { foreach (Board b in Live()) if (b.State != null && J.Get(b.State, "lamps") != null) return b.State; return null; }

  public bool SpeakerOn;   // a guess: the bar has only a Power toggle and IR has no reply
  public int Soundbar() { foreach (Board b in Live()) if (J.Int(b.State, "bar") > 0) return J.Int(b.State, "bar"); return 0; }   // remote type, 0 = none

  // What the board driving this lamp says about it (another board's copy can be stale).
  public Dictionary<string, object> LampState(int i) {
    foreach (Board b in DrivenBy(i)) { Dictionary<string, object> l = J.Lamp(b.State, i); if (l != null) return l; }
    return J.Lamp(AnyState(), i);
  }

  public string[] Names() {
    object[] n = J.Get(AnyState(), "names") as object[];
    return n != null && n.Length == 2 ? new string[] { n[0] as string ?? "Left", n[1] as string ?? "Right" } : new string[] { "Left", "Right" };
  }

  public List<Board> DrivenBy(int lamp) {
    List<Board> l = new List<Board>();
    foreach (Board b in Live()) if (b.Drives.IndexOf(lamp == 0 ? 'a' : 'b') >= 0) l.Add(b);
    return l;
  }

  // Lamp button the lamp is showing (from the board driving it), -1 = off, -2 = unknown.
  public int Showing(int lamp) {
    foreach (Board b in DrivenBy(lamp)) {
      Dictionary<string, object> l = J.Lamp(b.State, lamp);
      if (l != null) return J.Bool(l, "on") ? J.Int(l, "shown") : -1;
    }
    int s = lamp == 0 ? ShowA : ShowB;
    return s == -2 ? -2 : s;
  }

  // Is this lamp switched off (power flag false) on the board that drives it? null = no board has said.
  public bool? PowerOff(int lamp) {
    foreach (Board b in DrivenBy(lamp)) { Dictionary<string, object> l = J.Lamp(b.State, lamp); if (l != null) return !J.Bool(l, "power"); }
    Dictionary<string, object> any = J.Lamp(AnyState(), lamp);
    return any == null ? (bool?)null : !J.Bool(any, "power");
  }

  // ---- board WiFi over HTTP ----
  public static List<Net> ScanBoard(Board b) {
    for (int k = 0; k < 20; k++) {
      Dictionary<string, object> d = J.Parse(Call(b, "/scan", "", null, 4000));
      if (d != null && d.ContainsKey("nets")) return Net.From(d["nets"]);
      System.Threading.Thread.Sleep(700);
    }
    throw new Exception("The board didn't finish scanning. Try again.");
  }

  public static Result ConnectBoard(Board b, string ssid, string pass) {
    Call(b, "/wifi", "", "ssid=" + J.Q(ssid) + "&pass=" + J.Q(pass), 4000);  // throws with the board's reason if it refuses
    // The board drops off this network while it tries the new one (up to 15 s): silence means "still trying", not success.
    DateTime end = DateTime.Now.AddSeconds(32);
    bool silent = false;
    while (DateTime.Now < end) {
      System.Threading.Thread.Sleep(1000);
      Dictionary<string, object> d;
      try { d = J.Parse(Call(b, "/wifistatus", "", null, 1500)); } catch { silent = true; continue; }
      string r = J.Str(d, "result");
      if (r.StartsWith("ok")) return new Result(true, "Connected to " + ssid + ".");
      if (r == "fail") return new Result(false, "Couldn't connect to " + ssid + ". Check the password, and that it's a 2.4 GHz network. The board is back on its old network.");
    }
    return silent ? new Result(false, "The board didn't come back to this network, so it most likely joined " + ssid + ". It shows up here again only if this laptop is on " + ssid + " too.")
                  : new Result(false, "No answer from the board. Check the list in a minute.");
  }

  // ---- settings ----
  public void LoadSettings() {
    try {
      if (!File.Exists(settingsPath)) return;
      foreach (string line in File.ReadAllLines(settingsPath)) {
        if (line == "sync=0") SyncOn = false;
        if (line == "phone=0") PhoneOn = false;
        if (line == "single=1") Single = true;
        if (line == "spk=1") SpeakerOn = true;
        if (line == "music=1") MusicOn = true;
        if (line.StartsWith("auto=")) { ChoiceSaved = true; Auto = line == "auto=1"; }
        if (line == "pingpong=1") PingPong = true;
        if (line == "cover=1") UseCover = true;
        if (line == "voice=1") VoiceOn = true;
        if (line == "loud=1") LoudOn = true;
        if (line == "loudmode=colour") LoudToggle = false;
        if (line.StartsWith("loudsens=")) { int n; if (int.TryParse(line.Substring(9), out n)) LoudSens = Math.Max(0, Math.Min(100, n)); }
        if (line.StartsWith("mic=")) MicId = line.Substring(4);
        if (line.StartsWith("board=")) {   // board=ID,ADDRESS,LASTSEEN: forget boards unseen for two weeks
          string[] p = line.Substring(6).Split(',');
          long t;
          if (p.Length == 3 && Id(p[0]).Length > 0 && long.TryParse(p[2], out t) && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t < 14 * 86400) known[p[0]] = new[] { p[1], p[2] };
        }
        if (line.StartsWith("steps=")) { int n; if (int.TryParse(line.Substring(6), out n)) Steps = BrightnessSteps.Clamp(n); }
        if (line.StartsWith("delay=")) { int d; if (int.TryParse(line.Substring(6), out d)) SoundDelayMs = Math.Max(0, Math.Min(500, d)); }
        if (line.StartsWith("hotkey=") && line.Length > 7) Hotkey = line.Substring(7);
        for (int i = 0; i < 2; i++) if (line.StartsWith(i == 0 ? "ra=" : "rb=")) {
          string[] p = line.Substring(3).Split(',');
          float[] f = new float[4];
          bool ok = p.Length == 4;
          for (int k = 0; ok && k < 4; k++) ok = float.TryParse(p[k], NumberStyles.Float, CultureInfo.InvariantCulture, out f[k]);
          if (ok) Regions[i] = new RectangleF(f[0], f[1], f[2], f[3]);
        }
      }
      lock (boards) TrimKnown(null);
    } catch { }
  }

  public void SaveSettings() {
    lock (saveLock) try {
      Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
      List<string> lines = new List<string> { "sync=" + (SyncOn ? 1 : 0), "phone=" + (PhoneOn ? 1 : 0), "single=" + (Single ? 1 : 0), "music=" + (MusicOn ? 1 : 0), "auto=" + (Auto ? 1 : 0), "pingpong=" + (PingPong ? 1 : 0), "cover=" + (UseCover ? 1 : 0), "delay=" + SoundDelayMs, "hotkey=" + Hotkey, "steps=" + Steps, "spk=" + (SpeakerOn ? 1 : 0),
        "voice=" + (VoiceOn ? 1 : 0), "loud=" + (LoudOn ? 1 : 0), "loudmode=" + (LoudToggle ? "toggle" : "colour"), "loudsens=" + LoudSens, "mic=" + MicId };
      lock (boards) foreach (KeyValuePair<string, string[]> kv in known) lines.Add("board=" + kv.Key + "," + kv.Value[0] + "," + kv.Value[1]);
      for (int i = 0; i < 2; i++) {
        RectangleF r = Regions[i];
        lines.Add((i == 0 ? "ra=" : "rb=") + string.Join(",", new string[] { F(r.X), F(r.Y), F(r.Width), F(r.Height) }));
      }
      string tmp = settingsPath + ".tmp";
      File.WriteAllLines(tmp, lines.ToArray());
      if (File.Exists(settingsPath)) File.Replace(tmp, settingsPath, null); else File.Move(tmp, settingsPath);   // a crash mid-write can't leave half a file
    } catch { }
  }
  static string F(float v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
}

// Music mixer -> lamp protocol: nearest hue button (or white for greys) + brightness percent, same UDP line as screen sync.
class HubSink : ILampSink {
  readonly Hub hub;
  readonly int[] btn = { Lamp.White, Lamp.White }, pct = { 0, 0 };
  public HubSink(Hub hub) { this.hub = hub; }
  public static int ButtonFor(Color c) {
    double h, s, v; Lamp.Hsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out h, out s, out v);
    return s < 0.15 ? Lamp.White : Lamp.HueButtons[Lamp.NearestSlot(h)];
  }
  public void Send(int lampIndex, Color color, float brightness) {
    if (lampIndex < 0 || lampIndex > 1 || (hub.Single && lampIndex == 1)) return;   // one IR LED: lamp b copies lamp a
    btn[lampIndex] = ButtonFor(color);
    pct[lampIndex] = BrightnessSteps.Percent(brightness, hub.Steps);
    if (hub.Single) { btn[1] = btn[0]; pct[1] = pct[0]; }
    hub.SendUdp("a=" + btn[0] + "," + pct[0] + ",0 b=" + btn[1] + "," + pct[1] + ",0");
  }
}

// Global hotkey ("Ctrl+Alt+L"): a message-only window so it works while the main window is hidden in the tray.
class HotkeyWindow : NativeWindow, IDisposable {
  [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
  [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
  public event MethodInvoker Pressed;
  bool reg;
  public HotkeyWindow() { CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); }  // HWND_MESSAGE

  public static bool Parse(string text, out uint mod, out uint vk) {
    mod = 0; vk = 0;
    foreach (string raw in (text ?? "").Split('+')) {
      string t = raw.Trim().ToLowerInvariant();
      if (t == "ctrl" || t == "control") mod |= 2; else if (t == "alt") mod |= 1; else if (t == "shift") mod |= 4; else if (t == "win") mod |= 8;
      else if (t.Length == 1 && (char.IsLetterOrDigit(t[0]))) vk = (uint)char.ToUpperInvariant(t[0]);
      else if (t.Length >= 2 && t[0] == 'f') { int n; if (int.TryParse(t.Substring(1), out n) && n >= 1 && n <= 12) vk = (uint)(0x6F + n); }
    }
    return vk != 0 && mod != 0;   // a bare key would steal normal typing
  }

  public bool Register(string text) {
    if (reg) { UnregisterHotKey(Handle, 1); reg = false; }
    uint mod, vk;
    if (!Parse(text, out mod, out vk)) return false;
    reg = RegisterHotKey(Handle, 1, mod | 0x4000, vk);   // MOD_NOREPEAT
    return reg;
  }

  protected override void WndProc(ref Message m) {
    if (m.Msg == 0x0312 && Pressed != null) Pressed();
    base.WndProc(ref m);
  }
  public void Dispose() { if (reg) UnregisterHotKey(Handle, 1); DestroyHandle(); }
}

// USB setup for a new board: line protocol of lamp_hub v2 ("scan" / "info" / "wifi<TAB>name<TAB>pass").
class UsbBoard : IDisposable {
  readonly SerialPort port;
  public UsbBoard(string name) {
    port = new SerialPort(name, 115200) { NewLine = "\n", ReadTimeout = 500, Encoding = Encoding.UTF8, DtrEnable = false, RtsEnable = false };
    port.Open();
  }
  string WaitFor(string prefix, double seconds, string resend) {
    DateTime end = DateTime.Now.AddSeconds(seconds);
    while (DateTime.Now < end) {
      try {
        string line = port.ReadLine().TrimEnd('\r');
        if (line.StartsWith(prefix)) return line.Substring(prefix.Length);
      } catch (TimeoutException) { if (resend != null) port.Write(resend); }
    }
    return null;
  }
  public Dictionary<string, object> Info() {
    port.DiscardInBuffer();
    port.Write("info\n");
    string j = WaitFor("INFO ", 5, "info\n");  // the port opening may have reset the board: keep asking while it boots
    if (j == null) throw new Exception("No answer on " + port.PortName + ". Is lamp_hub v2 flashed on it, and the Arduino serial monitor closed?");
    return J.Parse(j);
  }
  public List<Net> Scan() {
    port.Write("scan\n");
    string j = WaitFor("NETS ", 15, null);
    if (j == null) throw new Exception("The board didn't finish scanning. Try again.");
    return Net.From(J.Parse("{\"n\":" + j + "}")["n"]);
  }
  public Result Connect(string ssid, string pass) {
    if ((ssid + pass).IndexOfAny(new char[] { '\t', '\n', '\r' }) >= 0) return new Result(false, "Tabs and line breaks can't be sent over USB.");
    port.Write("wifi\t" + ssid + "\t" + pass + "\n");
    DateTime end = DateTime.Now.AddSeconds(25);
    while (DateTime.Now < end) {
      string r = WaitFor("WIFI ", (end - DateTime.Now).TotalSeconds, null);
      if (r == null) break;
      if (r.StartsWith("ok")) return new Result(true, "Connected to " + ssid + ". The board restarts on it and shows up on the Boards page in a few seconds.");
      if (r == "fail") return new Result(false, "Couldn't connect to " + ssid + ". Check the password, and that it's a 2.4 GHz network.");
    }
    return new Result(false, "No answer from the board.");
  }
  public void Dispose() { try { port.Close(); } catch { } }
}

// ======================= look =======================
static class UI {
  public static float Scale = 1;
  public static int D(double v) { return (int)Math.Round(v * Scale); }
  // iOS dark-mode system colours: black base, grouped fills, systemBlue accent, systemGreen switches.
  public static readonly Color Bg = Hex("#000000"), Side = Hex("#121214"), Card = Hex("#1c1c1e"), Card2 = Hex("#2c2c2e"),
    Hover = Hex("#3a3a3c"), Line = Hex("#38383a"), Text = Hex("#ffffff"), Dim = Hex("#98989f"), Acc = Hex("#0a84ff"),
    Sel = Hex("#1a3a5c"), Ok = Hex("#30d158"), Warn = Hex("#ff9f0a"), Field = Hex("#1c1c1e");
  public static Font Body, Small, Bold, Title, Big, H2;
  static string Face() {  // Segoe UI Variable is Windows 11's answer to SF Pro; fall back to Segoe UI on older Windows
    foreach (FontFamily f in FontFamily.Families) if (f.Name == "Segoe UI Variable Display") return f.Name;
    return "Segoe UI";
  }
  public static void Init(float scale) {
    Scale = scale; string face = Face();
    Body = new Font(face, 10.5f); Small = new Font(face, 9f); Bold = new Font(face, 10.5f, FontStyle.Bold);
    Title = new Font(face, 24f, FontStyle.Bold); Big = new Font(face, 15f, FontStyle.Bold); H2 = new Font(face, 8.5f, FontStyle.Bold);
  }
  public static Color Hex(string h) { return ColorTranslator.FromHtml(h); }
  public static GraphicsPath Round(RectangleF r, float rad) {
    GraphicsPath p = new GraphicsPath();
    float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
    if (d <= 0) { p.AddRectangle(r); return p; }
    p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
    p.CloseFigure();
    return p;
  }
  public static Label Label(string text, Font f, Color c) {
    return new Label { Text = text, Font = f, ForeColor = c, AutoSize = true, BackColor = Color.Transparent };
  }
  public static Label Wrap(string text, Font f, Color c) {
    return new Label { Text = text, Font = f, ForeColor = c, AutoSize = false, BackColor = Color.Transparent };
  }
  public static TextBox Box() {
    return new TextBox { BackColor = Field, ForeColor = Text, BorderStyle = BorderStyle.FixedSingle, Font = Body };
  }
  public static Color LampColour(int b) { Color c; return Lamp.Shade.TryGetValue(b, out c) ? c : Line; }
  public static string Signal(int rssi) { return rssi > -55 ? "Excellent" : rssi > -67 ? "Good" : rssi > -78 ? "Fair" : "Weak"; }
}

class Btn : Control {
  public bool Selected, Primary, Nav;   // Nav: sidebar row (left aligned, tinted when selected)
  public Color? Swatch;
  bool hover, down;
  public Btn(string text) {
    Text = text;
    SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    Cursor = Cursors.Hand; Font = UI.Body; ForeColor = UI.Text;
    Size = new Size(Math.Max(UI.D(88), TextRenderer.MeasureText(text, UI.Body).Width + UI.D(34)), UI.D(36));
  }
  protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) OnClick(EventArgs.Empty); base.OnKeyDown(e); }
  public void Select(bool v) { if (Selected != v) { Selected = v; Invalidate(); } }
  protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
  protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
  protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
  protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
  protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
  protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics;
    g.Clear(BackColor);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    bool on = hover && Enabled;
    RectangleF r = new RectangleF(1, 1, Width - 3, Height - 3);
    if (Swatch.HasValue) {  // colour dot: a ring marks the chosen one, like iOS's colour picker
      float d = Math.Min(r.Width, r.Height) - (Selected ? UI.D(8) : 0);
      RectangleF dot = new RectangleF((Width - d) / 2, (Height - d) / 2, d, d);
      using (SolidBrush b = new SolidBrush(Enabled ? Swatch.Value : Color.FromArgb(90, Swatch.Value))) g.FillEllipse(b, dot);
      using (Pen hl = new Pen(Color.FromArgb(70, Color.White), 1)) g.DrawEllipse(hl, dot);
      if (Selected || on) using (Pen pn = new Pen(Selected ? UI.Text : UI.Dim, UI.D(2))) g.DrawEllipse(pn, 1, 1, Width - 3, Height - 3);
      return;
    }
    Color fill, text = UI.Text;
    if (Nav) { fill = Selected ? Color.FromArgb(60, 120, 120, 128) : on ? Color.FromArgb(34, 120, 120, 128) : BackColor; text = Selected ? UI.Acc : ForeColor; }
    else if (Primary || Selected) { fill = down ? ControlPaint.Dark(UI.Acc, 0.1f) : on ? ControlPaint.Light(UI.Acc, 0.15f) : UI.Acc; }
    else fill = down ? UI.Hover : on ? UI.Hover : UI.Card2;
    if (!Enabled) { text = UI.Dim; if (Primary || Selected) fill = UI.Card2; }
    using (GraphicsPath p = UI.Round(r, Nav ? UI.D(10) : r.Height / 2))
    using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
    TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | (Nav ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter);
    Rectangle tr = Nav ? new Rectangle(UI.D(14), 0, Width - UI.D(20), Height) : ClientRectangle;
    TextRenderer.DrawText(g, Text, Font, tr, text, f);
  }
}

class Toggle : Control {  // iOS switch: green track, white knob that slides
  bool on; float pos;
  readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 15 };
  public event EventHandler Changed;
  public bool Checked { get { return on; } set { if (on != value) { on = value; anim.Start(); } } }
  public Toggle(string text) {
    Text = text;
    SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    Cursor = Cursors.Hand; Font = UI.Body; ForeColor = UI.Text;
    Size = new Size(UI.D(51 + 14) + TextRenderer.MeasureText(text, UI.Body).Width, UI.D(31));
    anim.Tick += delegate {
      float target = on ? 1 : 0; pos += (target - pos) * 0.4f;
      if (Math.Abs(target - pos) < 0.02f) { pos = target; anim.Stop(); }
      Invalidate();
    };
  }
  protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) OnClick(EventArgs.Empty); base.OnKeyDown(e); }
  protected override void Dispose(bool d) { if (d) anim.Dispose(); base.Dispose(d); }
  protected override void OnClick(EventArgs e) { on = !on; anim.Start(); if (Changed != null) Changed(this, e); base.OnClick(e); }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics;
    g.Clear(BackColor);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    int w = UI.D(51), h = UI.D(31), y = (Height - h) / 2;
    Color track = Blend(UI.Hover, UI.Ok, pos);
    using (GraphicsPath p = UI.Round(new RectangleF(0, y, w, h), h / 2f)) using (SolidBrush b = new SolidBrush(track)) g.FillPath(b, p);
    int k = h - UI.D(4), x = (int)(UI.D(2) + pos * (w - k - UI.D(4)));
    using (SolidBrush sh = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillEllipse(sh, x, y + UI.D(2) + UI.D(1.5), k, k);
    using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, x, y + UI.D(2), k, k);
    TextRenderer.DrawText(g, Text, Font, new Rectangle(w + UI.D(14), 0, Width - w - UI.D(14), Height), ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
  }
  static Color Blend(Color a, Color b, float t) { return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t)); }
}

// iOS slider: thin track filled with the accent colour, big white knob.
class Slider : Control {
  public int Minimum, Maximum = 100, Value;
  public event EventHandler Changed, Released;
  bool drag;
  public Slider() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Cursor = Cursors.Hand; Height = UI.D(32); }
  int K { get { return UI.D(28); } }
  protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
  protected override void OnKeyDown(KeyEventArgs e) {
    int v = Math.Max(Minimum, Math.Min(Maximum, Value + (e.KeyCode == Keys.Left ? -1 : e.KeyCode == Keys.Right ? 1 : 0)));
    if (v != Value) { Value = v; Invalidate(); if (Changed != null) Changed(this, EventArgs.Empty); if (Released != null) Released(this, EventArgs.Empty); }
    base.OnKeyDown(e);
  }
  void SetFrom(int x) {
    float t = Math.Max(0, Math.Min(1, (x - K / 2f) / Math.Max(1, Width - K)));
    int v = Minimum + (int)Math.Round(t * (Maximum - Minimum));
    if (v != Value) { Value = v; Invalidate(); if (Changed != null) Changed(this, EventArgs.Empty); }
  }
  protected override void OnMouseDown(MouseEventArgs e) { drag = true; Capture = true; SetFrom(e.X); base.OnMouseDown(e); }
  protected override void OnMouseMove(MouseEventArgs e) { if (drag) SetFrom(e.X); base.OnMouseMove(e); }
  protected override void OnMouseUp(MouseEventArgs e) { if (drag && Released != null) Released(this, EventArgs.Empty); drag = false; Capture = false; base.OnMouseUp(e); }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
    float t = Maximum > Minimum ? (Value - Minimum) / (float)(Maximum - Minimum) : 0;
    float cx = K / 2f + t * (Width - K), cy = Height / 2f, th = UI.D(4);
    using (GraphicsPath p = UI.Round(new RectangleF(K / 2f, cy - th / 2, Width - K, th), th / 2)) using (SolidBrush b = new SolidBrush(UI.Hover)) g.FillPath(b, p);
    if (cx > K / 2f) using (GraphicsPath p = UI.Round(new RectangleF(K / 2f, cy - th / 2, cx - K / 2f, th), th / 2)) using (SolidBrush b = new SolidBrush(UI.Acc)) g.FillPath(b, p);
    using (SolidBrush sh = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillEllipse(sh, cx - K / 2f, cy - K / 2f + UI.D(2), K, K);
    using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, cx - K / 2f, cy - K / 2f, K, K);
  }
}

class Card : Panel {  // grouped-inset card with a faint glass sheen: lighter top edge, hairline border
  public Card() {
    SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    BackColor = UI.Bg;
  }
  public T Add<T>(T c) where T : Control { c.BackColor = UI.Card; Controls.Add(c); return c; }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics;
    g.Clear(BackColor);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    RectangleF r = new RectangleF(0.5f, 0.5f, Width - 2, Height - 2);
    using (GraphicsPath p = UI.Round(r, UI.D(20))) {
      using (SolidBrush b = new SolidBrush(UI.Card)) g.FillPath(b, p);
      // Child controls paint the flat card colour, so the glass sheen is kept to the edges: a bright rim fading downward, plus a specular line along the top.
      using (Pen spec = new Pen(Color.FromArgb(46, 255, 255, 255), 1)) g.DrawLine(spec, UI.D(20), 1.5f, Width - UI.D(20), 1.5f);
      using (LinearGradientBrush rim = new LinearGradientBrush(new RectangleF(0, 0, Width, Height), Color.FromArgb(70, 255, 255, 255), Color.FromArgb(14, 255, 255, 255), 90f))
      using (Pen pn = new Pen(rim, 1)) g.DrawPath(pn, p);
    }
  }
}

class Orb : Control {  // a lamp, drawn: glowing in its colour, dark when off
  public int Button = -2;
  public bool Chosen;        // ringed: colour and brightness apply to this lamp
  public float Level = -1;   // 0..1 brightness drawn as a ring around the lamp (like an Activity ring); -1 = no ring
  public Orb() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics;
    g.Clear(BackColor);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    bool lit = Button >= 0;
    Color c = lit ? UI.LampColour(Button) : UI.Card2;
    if (lit) using (GraphicsPath glow = new GraphicsPath()) {
      glow.AddEllipse(0, 0, Width, Height);
      using (PathGradientBrush pb = new PathGradientBrush(glow) { CenterColor = Color.FromArgb(150, c), SurroundColors = new Color[] { Color.FromArgb(0, c) } })
        g.FillEllipse(pb, 0, 0, Width, Height);
    }
    if (Level >= 0) {
      float ring = UI.D(6), pad = UI.D(4);
      RectangleF rr = new RectangleF(pad + ring / 2, pad + ring / 2, Width - 2 * pad - ring, Height - 2 * pad - ring);
      using (Pen tr = new Pen(Color.FromArgb(60, 120, 120, 128), ring)) g.DrawEllipse(tr, rr);
      if (lit) using (Pen pg = new Pen(c, ring) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(pg, rr, -90, Math.Max(8f, Level * 360f));
    }
    if (Chosen) using (Pen ch = new Pen(UI.Text, UI.D(2))) g.DrawEllipse(ch, UI.D(2), UI.D(2), Width - UI.D(5), Height - UI.D(5));
    int m = Width / 4;
    RectangleF cube = new RectangleF(m, m, Width - 2 * m, Height - 2 * m);
    using (GraphicsPath p = UI.Round(cube, UI.D(12))) {
      using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
      using (Pen pn = new Pen(lit ? Color.FromArgb(120, Color.White) : UI.Line, UI.D(1.5))) g.DrawPath(pn, p);
    }
  }
}

// Screen thumbnail with one draggable, resizable box per lamp.
class RegionEditor : Control {
  public Bitmap Shot;
  public RectangleF[] Regions = new RectangleF[2];
  public bool Single;
  public string[] Names = { "Left", "Right" };
  public int[] Showing = { -2, -2 };
  public event EventHandler Changed;
  int drag = -1, edge;  // edge bits: 1 left, 2 top, 4 right, 8 bottom, 15 = move
  PointF grab; RectangleF start;

  public RegionEditor() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); }

  Rectangle Screen() {  // screen picture rectangle, letterboxed to the monitor's shape
    Rectangle b = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
    float ar = (float)b.Width / b.Height;
    int w = Width, h = (int)(w / ar);
    if (h > Height) { h = Height; w = (int)(h * ar); }
    return new Rectangle((Width - w) / 2, (Height - h) / 2, w, h);
  }
  RectangleF ToPx(RectangleF f) { Rectangle s = Screen(); return new RectangleF(s.X + f.X * s.Width, s.Y + f.Y * s.Height, f.Width * s.Width, f.Height * s.Height); }

  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics;
    g.Clear(BackColor);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    Rectangle s = Screen();
    using (GraphicsPath clip = UI.Round(s, UI.D(10))) {
      g.SetClip(clip);
      if (Shot != null) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(Shot, s); }
      else using (SolidBrush b = new SolidBrush(UI.Card2)) g.FillRectangle(b, s);
      using (SolidBrush dim = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillRectangle(dim, s);
      g.ResetClip();
      using (Pen pn = new Pen(UI.Line)) g.DrawPath(pn, clip);
    }
    for (int i = Single ? 0 : 1; i >= 0; i--) {
      RectangleF r = ToPx(Regions[i]);
      Color c = Showing[i] >= 0 ? UI.LampColour(Showing[i]) : (i == 0 ? UI.Acc : UI.Hex("#ff8ad8"));
      if (Shot != null) { g.SetClip(r); g.DrawImage(Shot, s); g.ResetClip(); }  // undimmed inside the box
      using (SolidBrush b = new SolidBrush(Color.FromArgb(40, c))) g.FillRectangle(b, r);
      using (Pen pn = new Pen(c, UI.D(2.5))) g.DrawRectangle(pn, r.X, r.Y, r.Width, r.Height);
      int k = UI.D(9);
      using (SolidBrush b = new SolidBrush(c))
        foreach (PointF p in new PointF[] { new PointF(r.Left, r.Top), new PointF(r.Right, r.Top), new PointF(r.Left, r.Bottom), new PointF(r.Right, r.Bottom) })
          g.FillEllipse(b, p.X - k / 2f, p.Y - k / 2f, k, k);
      string label = Single ? "Both lamps" : Names[i];
      Size ts = TextRenderer.MeasureText(label, UI.Bold);
      RectangleF chip = new RectangleF(r.X + UI.D(10), r.Y + UI.D(10), ts.Width + UI.D(14), ts.Height + UI.D(6));
      using (GraphicsPath p = UI.Round(chip, chip.Height / 2)) using (SolidBrush b = new SolidBrush(Color.FromArgb(220, UI.Bg))) g.FillPath(b, p);
      TextRenderer.DrawText(g, label, UI.Bold, Rectangle.Round(chip), UI.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
  }

  int Hit(int i, Point p) {
    RectangleF r = ToPx(Regions[i]);
    float t = UI.D(9);
    RectangleF outer = RectangleF.Inflate(r, t, t);
    if (!outer.Contains(p)) return 0;
    int e = 0;
    if (Math.Abs(p.X - r.Left) <= t) e |= 1;
    if (Math.Abs(p.Y - r.Top) <= t) e |= 2;
    if (Math.Abs(p.X - r.Right) <= t) e |= 4;
    if (Math.Abs(p.Y - r.Bottom) <= t) e |= 8;
    return e != 0 ? e : r.Contains(p) ? 15 : 0;
  }

  void Pick(Point p, out int which, out int e) {
    which = -1; e = 0;
    for (int i = 0; i <= (Single ? 0 : 1); i++) { int h = Hit(i, p); if (h != 0 && (which < 0 || h != 15)) { which = i; e = h; } }
  }

  protected override void OnMouseDown(MouseEventArgs m) {
    Pick(m.Location, out drag, out edge);
    if (drag >= 0) { grab = m.Location; start = Regions[drag]; Capture = true; }
    base.OnMouseDown(m);
  }

  protected override void OnMouseMove(MouseEventArgs m) {
    if (drag < 0) {
      int w, e; Pick(m.Location, out w, out e);
      Cursor = e == 15 ? Cursors.SizeAll : e == 3 || e == 12 ? Cursors.SizeNWSE : e == 6 || e == 9 ? Cursors.SizeNESW
        : (e & 5) != 0 ? Cursors.SizeWE : (e & 10) != 0 ? Cursors.SizeNS : Cursors.Default;
      return;
    }
    Rectangle s = Screen();
    float dx = (m.X - grab.X) / s.Width, dy = (m.Y - grab.Y) / s.Height, min = 0.08f;
    float l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
    if (edge == 15) {
      dx = Math.Max(-l, Math.Min(1 - r, dx)); dy = Math.Max(-t, Math.Min(1 - b, dy));
      l += dx; r += dx; t += dy; b += dy;
    } else {
      if ((edge & 1) != 0) l = Math.Max(0, Math.Min(r - min, l + dx));
      if ((edge & 4) != 0) r = Math.Min(1, Math.Max(l + min, r + dx));
      if ((edge & 2) != 0) t = Math.Max(0, Math.Min(b - min, t + dy));
      if ((edge & 8) != 0) b = Math.Min(1, Math.Max(t + min, b + dy));
    }
    Regions[drag] = RectangleF.FromLTRB(l, t, r, b);
    Invalidate();
  }

  protected override void OnMouseUp(MouseEventArgs m) {
    if (drag >= 0 && Changed != null) Changed(this, EventArgs.Empty);
    drag = -1; Capture = false;
    base.OnMouseUp(m);
  }
}

class NetList : ListBox {
  public NetList() {
    DrawMode = DrawMode.OwnerDrawFixed; ItemHeight = UI.D(42); BorderStyle = BorderStyle.None;
    BackColor = UI.Field; ForeColor = UI.Text; Font = UI.Body; IntegralHeight = false;
  }
  protected override void OnDrawItem(DrawItemEventArgs e) {
    if (e.Index < 0) return;
    Net n = (Net)Items[e.Index];
    Graphics g = e.Graphics;
    bool sel = (e.State & DrawItemState.Selected) != 0;
    using (SolidBrush b = new SolidBrush(sel ? UI.Sel : UI.Field)) g.FillRectangle(b, e.Bounds);
    using (Pen p = new Pen(UI.Line)) g.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
    Rectangle t = new Rectangle(e.Bounds.X + UI.D(12), e.Bounds.Y, e.Bounds.Width - UI.D(150), e.Bounds.Height);
    TextRenderer.DrawText(g, n.Ssid, UI.Body, t, UI.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    string meta = (n.Lock ? "Secured" : "Open") + " · " + UI.Signal(n.Rssi);
    Rectangle m = new Rectangle(e.Bounds.Right - UI.D(170), e.Bounds.Y, UI.D(120), e.Bounds.Height);
    TextRenderer.DrawText(g, meta, UI.Small, m, UI.Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
    int bars = n.Rssi > -55 ? 4 : n.Rssi > -67 ? 3 : n.Rssi > -78 ? 2 : 1, bw = UI.D(4), x = e.Bounds.Right - UI.D(40);
    for (int i = 0; i < 4; i++) {
      int h = UI.D(5 + 4 * i);
      using (SolidBrush b = new SolidBrush(i < bars ? UI.Text : UI.Line)) g.FillRectangle(b, x + i * (bw + UI.D(2)), e.Bounds.Y + e.Bounds.Height / 2 + UI.D(9) - h, bw, h);
    }
  }
}

class DarkForm : Form {
  [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
  public DarkForm() { BackColor = UI.Bg; ForeColor = UI.Text; Font = UI.Body; AutoScaleMode = AutoScaleMode.None; }
  protected override void OnHandleCreated(EventArgs e) {
    base.OnHandleCreated(e);
    int on = 1;
    try { DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { }  // dark title bar (Windows 10 2004+ / 11)
  }
  // Run work off the UI thread, then hand the result back to it.
  public void Async<T>(Func<T> work, Action<T> done, Action<Exception> fail) {
    ThreadPool.QueueUserWorkItem(delegate {
      T r = default(T); Exception err = null;
      try { r = work(); } catch (Exception ex) { err = ex; }
      try { BeginInvoke((MethodInvoker)delegate { if (err != null) fail(err); else done(r); }); } catch { }  // form closed meanwhile
    });
  }
}

class Prompt : DarkForm {
  readonly TextBox box = UI.Box();
  public static string Ask(IWin32Window owner, string title, string value) {
    using (Prompt p = new Prompt(title, value)) return p.ShowDialog(owner) == DialogResult.OK ? p.box.Text.Trim() : null;
  }
  Prompt(string title, string value) {
    Text = title; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
    StartPosition = FormStartPosition.CenterParent; ClientSize = new Size(UI.D(380), UI.D(150));
    Label l = UI.Label(title, UI.Bold, UI.Text); l.Location = new Point(UI.D(20), UI.D(18)); Controls.Add(l);
    box.Text = value; box.MaxLength = 20; box.SetBounds(UI.D(20), UI.D(50), UI.D(340), UI.D(30)); Controls.Add(box);
    Btn ok = new Btn("Save") { Primary = true }, cancel = new Btn("Cancel");
    ok.Location = new Point(UI.D(360) - ok.Width, UI.D(96)); cancel.Location = new Point(ok.Left - cancel.Width - UI.D(8), UI.D(96));
    ok.Click += delegate { DialogResult = DialogResult.OK; };
    cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
    Controls.Add(ok); Controls.Add(cancel);
    AcceptButton = null;
    box.KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) DialogResult = DialogResult.OK; if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel; };
  }
}

// Pick a 2.4 GHz network as the board sees it, type the password, connect. Works over WiFi (HTTP) or USB.
class WifiDialog : DarkForm {
  readonly Func<List<Net>> scan;
  readonly Func<string, string, Result> connect;
  readonly NetList list = new NetList();
  readonly TextBox ssid = UI.Box(), pass = UI.Box();
  readonly Label status;
  readonly Btn go = new Btn("Connect") { Primary = true }, rescan = new Btn("Rescan"), close = new Btn("Close");
  readonly Toggle show = new Toggle("Show");

  public WifiDialog(string title, string subtitle, Func<List<Net>> scan, Func<string, string, Result> connect) {
    this.scan = scan; this.connect = connect;
    Text = title; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
    StartPosition = FormStartPosition.CenterParent; ClientSize = new Size(UI.D(480), UI.D(600));
    int x = UI.D(24), w = UI.D(432), y = UI.D(20);
    Label t = UI.Label(title, UI.Big, UI.Text); t.Location = new Point(x, y); Controls.Add(t);
    Label st = UI.Wrap(subtitle, UI.Small, UI.Dim); st.SetBounds(x, y + UI.D(36), w, UI.D(36)); Controls.Add(st);
    y += UI.D(84);
    Label nl = UI.Label("NETWORKS THE BOARD CAN SEE (2.4 GHz)", UI.H2, UI.Dim); nl.Location = new Point(x, y + UI.D(10)); Controls.Add(nl);
    rescan.Size = new Size(UI.D(88), UI.D(32)); rescan.Location = new Point(x + w - rescan.Width, y); Controls.Add(rescan);
    y += UI.D(40);
    list.SetBounds(x, y, w, UI.D(210)); Controls.Add(list);
    y += UI.D(224);
    Label sl = UI.Label("Network name", UI.Small, UI.Dim); sl.Location = new Point(x, y); Controls.Add(sl);
    ssid.SetBounds(x, y + UI.D(22), w, UI.D(30)); ssid.MaxLength = 32; Controls.Add(ssid);
    y += UI.D(62);
    Label pl = UI.Label("Password", UI.Small, UI.Dim); pl.Location = new Point(x, y); Controls.Add(pl);
    pass.SetBounds(x, y + UI.D(22), w - UI.D(90), UI.D(30)); pass.UseSystemPasswordChar = true; pass.MaxLength = 63; Controls.Add(pass);
    show.BackColor = UI.Bg; show.Location = new Point(x + w - UI.D(80), y + UI.D(23)); Controls.Add(show);
    y += UI.D(64);
    status = UI.Wrap("", UI.Small, UI.Dim); status.SetBounds(x, y, w, UI.D(48)); Controls.Add(status);
    go.Location = new Point(x + w - go.Width, UI.D(600) - UI.D(56)); close.Location = new Point(go.Left - close.Width - UI.D(8), go.Top);
    Controls.Add(go); Controls.Add(close);

    list.SelectedIndexChanged += delegate { Net n = list.SelectedItem as Net; if (n != null) { ssid.Text = n.Ssid; pass.Focus(); } };
    show.Changed += delegate { pass.UseSystemPasswordChar = !show.Checked; };
    rescan.Click += delegate { Scan(); };
    close.Click += delegate { Close(); };
    go.Click += delegate { Connect(); };
    pass.KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Connect(); } };
    Shown += delegate { Scan(); };
  }

  void Busy(bool b) { go.Enabled = rescan.Enabled = list.Enabled = ssid.Enabled = pass.Enabled = !b; UseWaitCursor = b; }

  void Scan() {
    Busy(true); status.ForeColor = UI.Dim; status.Text = "Looking for networks…";
    Async(scan, delegate (List<Net> nets) {
      Busy(false);
      list.Items.Clear();
      foreach (Net n in nets) list.Items.Add(n);
      status.Text = nets.Count == 0 ? "No 2.4 GHz networks found. You can still type a network name." : "Pick your network and enter its password.";
    }, delegate (Exception ex) { Busy(false); Fail(ex.Message); });
  }

  void Connect() {
    string s = ssid.Text, p = pass.Text;
    if (s.Length == 0) { Fail("Pick or type a network name."); return; }
    if (p.Length > 0 && p.Length < 8) { Fail("WiFi passwords are at least 8 characters."); return; }
    Busy(true); status.ForeColor = UI.Dim; status.Text = "Connecting to " + s + "… (up to 20 seconds)";
    Async(delegate { return connect(s, p); }, delegate (Result r) {
      Busy(false);
      status.ForeColor = r.Ok ? UI.Ok : UI.Warn; status.Text = r.Message;
      if (r.Ok) { pass.Text = ""; go.Enabled = false; close.Text = "Done"; }
    }, delegate (Exception ex) { Busy(false); Fail(ex.Message); });
  }

  void Fail(string m) { status.ForeColor = UI.Warn; status.Text = m; }
}

// ======================= pages =======================
abstract class Page : Panel {
  protected readonly Hub hub;
  protected readonly Label title, sub;
  protected Page(Hub hub, string heading, string subtitle) {
    this.hub = hub;
    BackColor = UI.Bg; Dock = DockStyle.Fill; Padding = new Padding(UI.D(32), UI.D(26), UI.D(32), UI.D(24));
    SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    title = UI.Label(heading, UI.Title, UI.Text); sub = UI.Label(subtitle, UI.Body, UI.Dim);
    Controls.Add(title); Controls.Add(sub);
  }
  protected int Top0 { get { title.Location = new Point(Padding.Left, Padding.Top); sub.Location = new Point(Padding.Left + UI.D(2), title.Bottom + UI.D(2)); return sub.Bottom + UI.D(22); } }
  protected int Inner { get { return ClientSize.Width - Padding.Horizontal; } }
  protected bool Ready;  // OnLayout fires from the base constructor, before a page's own controls exist
  public abstract void Tick();  // ~3x a second while visible
}

class LampsPage : Page {
  readonly Card[] cards = new Card[2];
  readonly Orb[] orbs = new Orb[2];
  readonly Label[] names = new Label[2], infos = new Label[2];
  readonly Btn[] power = new Btn[2], wakes = new Btn[2];
  readonly Card controls = new Card();
  readonly List<Btn> modeBtns = new List<Btn>(), targetBtns = new List<Btn>(), swatches = new List<Btn>(), fxBtns = new List<Btn>(), levelBtns = new List<Btn>();
  readonly Label hModes, hColour, hFx, hLevel, levelHint;
  static readonly string[][] Modes = { new[] { "sync", "Screen" }, new[] { "colour", "Colour" }, new[] { "rainbow", "Rainbow" }, new[] { "party", "Party" }, new[] { "fx", "Effects" } };
  static readonly int[] Order = { 4, 8, 12, 16, 20, 5, 9, 13, 17, 21, 10, 6, 14, 18, 22, 7 };
  static readonly int[] Fx = { 11, 15, 19, 23 };
  static readonly string[] FxNames = { "Flash", "Strobe", "Fade", "Smooth" };
  int target = 2;  // 0 left, 1 right, 2 both
  int steps = -1;

  public LampsPage(Hub hub) : base(hub, "Lamps", "What your lamps are showing. Identify blinks a lamp so you can tell which is which.") {
    for (int i = 0; i < 2; i++) {
      int k = i;
      Card c = cards[i] = new Card();
      orbs[i] = c.Add(new Orb());
      names[i] = c.Add(UI.Label("", UI.Big, UI.Text));
      infos[i] = c.Add(UI.Wrap("", UI.Small, UI.Dim));
      Btn id = c.Add(new Btn("Identify")), ren = c.Add(new Btn("Rename"));
      power[i] = c.Add(new Btn("Turn off"));
      wakes[i] = c.Add(new Btn("Wake")); wakes[i].Size = new Size(UI.D(70), UI.D(28));   // lamp dark although the app says on: off, then on again
      wakes[i].Click += delegate { hub.Wake(k); };
      id.Click += delegate { hub.Cmd("identify=" + "ab"[k]); };
      ren.Click += delegate {
        string n = Prompt.Ask(FindForm(), "Rename lamp", hub.Names()[k]);
        if (!string.IsNullOrEmpty(n)) hub.ConfigAll((k == 0 ? "na=" : "nb=") + J.Q(n));
      };
      power[k].Click += delegate { hub.Cmd("lamp=" + "ab"[k] + "&power=" + (LampPower(k) ? 0 : 1)); };
      c.Tag = new Control[] { id, ren, power[i] };
      Controls.Add(c);
    }
    Controls.Add(controls);
    hModes = controls.Add(UI.Label("MODE", UI.H2, UI.Dim));
    foreach (string[] m in Modes) {
      string key = m[0];
      Btn b = controls.Add(new Btn(m[1]));
      b.Click += delegate {
        if (key == "sync") { hub.SyncMode(); if (!hub.SyncOn) { hub.SyncOn = true; hub.SaveSettings(); } }
        else hub.Cmd("mode=" + key);
      };
      modeBtns.Add(b);
    }
    hColour = controls.Add(UI.Label("COLOUR", UI.H2, UI.Dim));
    string[] tn = { "Left", "Right", "Both" };
    for (int i = 0; i < 3; i++) { int k = i; Btn b = controls.Add(new Btn(tn[i])); b.Size = new Size(UI.D(80), UI.D(32)); b.Click += delegate { target = k; Tick(); }; targetBtns.Add(b); }
    foreach (int c in Order) {
      int col = c;
      Btn b = controls.Add(new Btn("") { Swatch = Lamp.Shade[c] });
      b.Size = new Size(UI.D(34), UI.D(34));
      b.Click += delegate { hub.Cmd(LampArg() + "&c=" + col); };
      swatches.Add(b);
    }
    hFx = controls.Add(UI.Label("BUILT-IN EFFECTS", UI.H2, UI.Dim));
    for (int i = 0; i < 4; i++) { int n = Fx[i]; Btn b = controls.Add(new Btn(FxNames[i])); b.Click += delegate { hub.Cmd("fx=" + n); }; fxBtns.Add(b); }
    hLevel = controls.Add(UI.Label("BRIGHTNESS", UI.H2, UI.Dim));
    levelHint = controls.Add(UI.Label("", UI.Small, UI.Dim));
    Ready = true;
  }

  string LampArg() { return "lamp=" + (target == 2 ? "both" : "ab"[target].ToString()); }

  bool LampPower(int i) { return hub.PowerOff(i) != true; }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!Ready) return;
    int y = Top0, x = Padding.Left, w = Inner, gap = UI.D(16), cw = (w - gap) / 2, ch = UI.D(178);
    for (int i = 0; i < 2; i++) {
      Card c = cards[i];
      c.SetBounds(x + i * (cw + gap), y, cw, ch);
      int pad = UI.D(20), orb = UI.D(96);
      orbs[i].SetBounds(pad - UI.D(6), pad - UI.D(6), orb, orb);
      names[i].Location = new Point(pad + orb + UI.D(6), pad + UI.D(4));
      infos[i].SetBounds(pad + orb + UI.D(8), pad + UI.D(40), cw - orb - pad * 2 - UI.D(8), UI.D(44));
      int bx = pad;
      foreach (Control b in (Control[])c.Tag) { b.Location = new Point(bx, ch - pad - b.Height); bx = b.Right + UI.D(8); }
      wakes[i].Location = new Point(cw - pad - wakes[i].Width, pad - UI.D(2));
    }
    y += ch + gap;
    controls.SetBounds(x, y, w, UI.D(292));
    int px = UI.D(22), cy = UI.D(20);
    hModes.Location = new Point(px, cy); cy += UI.D(24);
    Row(modeBtns, px, cy); cy += UI.D(52);
    hColour.Location = new Point(px, cy + UI.D(8));
    Row(targetBtns, px + UI.D(90), cy); cy += UI.D(44);
    Row(swatches, px, cy, UI.D(6)); cy += UI.D(52);
    hFx.Location = new Point(px, cy); hLevel.Location = new Point(px + UI.D(420), cy); cy += UI.D(24);
    Row(fxBtns, px, cy);
    LayoutLevels();
  }

  static void Row(List<Btn> l, int x, int y) { Row(l, x, y, UI.D(8)); }
  static void Row(List<Btn> l, int x, int y, int gap) { foreach (Btn b in l) { b.Location = new Point(x, y); x = b.Right + gap; } }

  void LayoutLevels() {
    int x = UI.D(22) + UI.D(420), y = hLevel.Bottom + UI.D(9);
    foreach (Btn b in levelBtns) { b.SetBounds(x, y, UI.D(44), UI.D(36)); x = b.Right + UI.D(6); }
    levelHint.Location = new Point(UI.D(22) + UI.D(420), y + UI.D(42));
  }

  public override void Tick() {
    Dictionary<string, object> st = hub.AnyState();
    string[] n = hub.Names();
    for (int i = 0; i < 2; i++) {
      bool follows = hub.Single && i == 1;  // one IR LED: lamp b sees lamp a's commands
      int s = hub.Showing(follows ? 0 : i);
      int lvSteps = st == null ? 0 : Math.Max(2, J.Int(st, "steps"));
      float ring = lvSteps > 1 && J.Str(st, "mode") != "sync" ? J.Int(J.Lamp(st, i), "level") / (float)(lvSteps - 1) : -1;
      if (orbs[i].Button != s || orbs[i].Level != ring) { orbs[i].Button = s; orbs[i].Level = ring; orbs[i].Invalidate(); }
      names[i].Text = n[i];
      List<Board> by = hub.DrivenBy(i);
      bool? offFlag = hub.PowerOff(follows ? 0 : i);
      string what = offFlag == true ? "Switched off. Press Turn on." : s >= 0 ? "Showing " + Lamp.NameOf(s) : s == -1 ? "Dark" : "No live data";
      List<string> missing = hub.Missing();
      string who = follows ? "Follows " + n[0] + " (same IR LED)"
        : by.Count == 0 ? (missing.Count > 0 ? "Board " + string.Join(" and ", missing.ToArray()) + " isn't answering. Looking for it…" : "No board drives this lamp yet: set it on the Boards page.")
        : "Driven by " + string.Join(", ", by.ConvertAll(delegate (Board b) { return b.Label; }).ToArray());
      infos[i].Text = what + "\n" + who;
      power[i].Text = LampPower(i) ? "Turn off" : "Turn on";
      power[i].Enabled = st != null;
    }
    string mode = J.Str(st, "mode");
    for (int i = 0; i < Modes.Length; i++) { modeBtns[i].Select(Modes[i][0] == mode); modeBtns[i].Enabled = st != null; }
    if (hub.Single) target = 2;  // one IR LED: only the first lamp's commands are sent, and both lamps copy them
    for (int i = 0; i < 3; i++) { targetBtns[i].Select(target == i); targetBtns[i].Visible = !hub.Single; }
    Dictionary<string, object> tl = J.Lamp(st, target == 2 ? 0 : target);
    int colour = J.Int(tl, "colour");
    for (int i = 0; i < Order.Length; i++) { swatches[i].Select(mode == "colour" && colour == Order[i]); swatches[i].Enabled = st != null; }
    for (int i = 0; i < 4; i++) { fxBtns[i].Select(mode == "fx" && J.Int(st, "fx") == Fx[i]); fxBtns[i].Enabled = st != null; }
    int ns = st == null ? 3 : Math.Max(2, J.Int(st, "steps"));
    if (ns != steps) {
      steps = ns;
      foreach (Btn b in levelBtns) { controls.Controls.Remove(b); b.Dispose(); }
      levelBtns.Clear();
      for (int k = 0; k < ns; k++) { int lv = k; Btn b = controls.Add(new Btn((k + 1).ToString())); b.Click += delegate { hub.Cmd(LampArg() + "&lvl=" + lv); }; levelBtns.Add(b); }
      LayoutLevels();
    }
    int level = J.Int(tl, "level");
    for (int k = 0; k < levelBtns.Count; k++) { levelBtns[k].Select(mode != "sync" && level == k); levelBtns[k].Enabled = st != null && mode != "sync"; }
    levelHint.Text = st == null ? "No board found yet." : mode == "sync" ? "In Screen mode, brightness follows the screen." : "";
  }
}

class ScreenPage : Page {
  readonly RegionEditor editor = new RegionEditor();
  readonly Toggle single = new Toggle("Same colour on both lamps (one IR LED)");
  readonly List<Btn> presets = new List<Btn>();
  readonly Label hint;
  static readonly string[] PresetNames = { "Left | Right", "Outer edges", "Top | Bottom", "Centre" };
  static readonly RectangleF[][] PresetBoxes = {
    new[] { new RectangleF(0, 0, 0.5f, 1), new RectangleF(0.5f, 0, 0.5f, 1) },
    new[] { new RectangleF(0, 0, 0.25f, 1), new RectangleF(0.75f, 0, 0.25f, 1) },
    new[] { new RectangleF(0, 0, 1, 0.5f), new RectangleF(0, 0.5f, 1, 0.5f) },
    new[] { new RectangleF(0.2f, 0.15f, 0.3f, 0.7f), new RectangleF(0.5f, 0.15f, 0.3f, 0.7f) },
  };
  DateTime lastShot;

  public ScreenPage(Hub hub) : base(hub, "Screen area", "Drag a box to choose the part of the screen each lamp follows. Drag its edges to resize.") {
    single.BackColor = UI.Bg; single.Checked = hub.Single;
    single.Changed += delegate {
      hub.Single = single.Checked;
      if (single.Checked) hub.Regions[0] = new RectangleF(0, 0, 1, 1);
      else if (hub.Regions[0].Width > 0.9f) { hub.Regions[0] = PresetBoxes[0][0]; hub.Regions[1] = PresetBoxes[0][1]; }
      hub.SaveSettings(); Sync();
    };
    Controls.Add(single);
    Btn swap = new Btn("Swap lamps ⇄") { BackColor = UI.Bg };
    swap.Size = new Size(swap.Width, UI.D(32));
    swap.Click += delegate { RectangleF t = hub.Regions[0]; hub.Regions[0] = hub.Regions[1]; hub.Regions[1] = t; hub.SaveSettings(); Sync(); };
    presets.Add(swap); Controls.Add(swap);
    for (int i = 0; i < PresetNames.Length; i++) {
      int k = i;
      Btn b = new Btn(PresetNames[i]) { BackColor = UI.Bg };
      b.Size = new Size(b.Width, UI.D(32));
      b.Click += delegate { hub.Regions[0] = PresetBoxes[k][0]; hub.Regions[1] = PresetBoxes[k][1]; hub.SaveSettings(); Sync(); };
      presets.Add(b); Controls.Add(b);
    }
    editor.BackColor = UI.Bg;
    editor.Changed += delegate { hub.Regions[0] = editor.Regions[0]; hub.Regions[1] = editor.Regions[1]; hub.SaveSettings(); };
    Controls.Add(editor);
    hint = UI.Label("", UI.Small, UI.Dim); Controls.Add(hint);
    Sync();
    Ready = true;
  }

  void Sync() {
    editor.Regions[0] = hub.Regions[0]; editor.Regions[1] = hub.Regions[1]; editor.Single = hub.Single;
    foreach (Btn b in presets) b.Enabled = !hub.Single;
    hint.Text = hub.Single ? "One IR LED reaches both lamps, so they always show the same colour: drag the box to pick the area."
                           : "Each lamp has its own IR LED, so each can show a different colour.";
    editor.Invalidate();
  }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!Ready) return;
    int y = Top0, x = Padding.Left;
    single.Location = new Point(x, y + UI.D(2));
    int bx = x;
    foreach (Btn b in presets) { b.Location = new Point(bx, y + UI.D(42)); bx = b.Right + UI.D(8); }
    y += UI.D(90);
    hint.Location = new Point(x, ClientSize.Height - Padding.Bottom - hint.Height);
    editor.SetBounds(x, y, Inner, hint.Top - y - UI.D(10));
  }

  public override void Tick() {
    editor.Names = hub.Names();
    editor.Showing[0] = hub.Showing(0); editor.Showing[1] = hub.Single ? editor.Showing[0] : hub.Showing(1);
    if ((DateTime.Now - lastShot).TotalMilliseconds > 900) {
      lastShot = DateTime.Now;
      try {
        Bitmap old = editor.Shot;
        editor.Shot = ScreenSampler.Preview(UI.D(480), UI.D(270));
        if (old != null) old.Dispose();
      } catch { }
    }
    editor.Invalidate();
  }
}

class MusicPage : Page {
  readonly Card card = new Card();
  readonly Toggle music, pingpong;
  readonly Btn srcScreen, srcCover, calibrate, hotkeyBtn, resetBtn;
  readonly NumericUpDown stepsBox = new NumericUpDown { Minimum = BrightnessSteps.Min, Maximum = BrightnessSteps.Max };
  readonly Slider delay = new Slider { Minimum = 0, Maximum = 500 };
  readonly Label hSteps, hSource, hDelay, delayVal, calStatus, info, single, hHot;
  volatile bool calibrating;

  public MusicPage(Hub hub) : base(hub, "Music", "The screen picks the colour; the music picks the timing and strength. Lamp strength follows the system volume.") {
    Controls.Add(card);
    music = new Toggle("Music sync (flash to the beat)") { Checked = hub.MusicOn };
    music.Changed += delegate { hub.SetMusic(music.Checked); };
    pingpong = new Toggle("Ping-pong between the lamps") { Checked = hub.PingPong };
    pingpong.Changed += delegate { hub.PingPong = pingpong.Checked; hub.SaveSettings(); };
    card.Add(music); card.Add(pingpong);
    hSource = card.Add(UI.Label("COLOUR SOURCE", UI.H2, UI.Dim));
    srcScreen = card.Add(new Btn("Screen")); srcCover = card.Add(new Btn("Album cover"));
    srcScreen.Click += delegate { hub.UseCover = false; hub.SaveSettings(); };
    srcCover.Click += delegate { hub.UseCover = true; hub.SaveSettings(); };
    hDelay = card.Add(UI.Label("SOUND DELAY (Bluetooth lag)", UI.H2, UI.Dim));
    delay.Value = Math.Max(0, Math.Min(500, hub.SoundDelayMs)); delay.BackColor = UI.Card;
    delay.Changed += delegate { hub.SoundDelayMs = delay.Value; delayVal.Text = delay.Value + " ms"; };
    delay.Released += delegate { hub.SaveSettings(); };
    card.Controls.Add(delay);
    delayVal = card.Add(UI.Label(delay.Value + " ms", UI.Body, UI.Text));
    calibrate = card.Add(new Btn("Calibrate with mic"));
    calStatus = card.Add(UI.Wrap("Plays 3 clicks and listens with the laptop mic. Put the laptop near the speaker; keep the room quiet.", UI.Small, UI.Dim));
    calibrate.Click += delegate { Calibrate(); };
    hSteps = card.Add(UI.Label("BRIGHTNESS STEPS ON YOUR LAMP (music and screen)", UI.H2, UI.Dim));
    stepsBox.Value = hub.Steps; stepsBox.BackColor = UI.Card2; stepsBox.ForeColor = UI.Text; stepsBox.BorderStyle = BorderStyle.None; card.Controls.Add(stepsBox);
    stepsBox.ValueChanged += delegate { hub.SetSteps((int)stepsBox.Value); };
    resetBtn = card.Add(new Btn("Reset to darkest"));
    resetBtn.Click += delegate { hub.ResetDarkest(); };
    hHot = card.Add(UI.Label("HOTKEY (music on/off)", UI.H2, UI.Dim));
    hotkeyBtn = card.Add(new Btn(hub.Hotkey));
    hotkeyBtn.Click += delegate {
      string h = Prompt.Ask(FindForm(), "Hotkey (e.g. Ctrl+Alt+L)", hub.Hotkey);
      uint m, v;
      if (!string.IsNullOrEmpty(h) && HotkeyWindow.Parse(h, out m, out v)) { hub.Hotkey = h; hotkeyBtn.Text = h; hub.SaveSettings(); if (HotkeyChanged != null) HotkeyChanged(); }
    };
    single = card.Add(UI.Wrap("", UI.Small, UI.Warn));
    info = card.Add(UI.Wrap("", UI.Small, UI.Dim));
    Ready = true;
  }
  public event MethodInvoker HotkeyChanged;

  void Calibrate() {
    if (calibrating) return;
    calibrating = true; calibrate.Enabled = false; calStatus.ForeColor = UI.Dim; calStatus.Text = "Listening… (about 5 seconds)";
    System.Threading.ThreadPool.QueueUserWorkItem(delegate {
      double ms = double.NaN; string err = null;
      try { ms = DelayCalibrator.Measure(hub.MicId); } catch (Exception ex) { err = ex.Message; }
      try {
        BeginInvoke((MethodInvoker)delegate {
          calibrating = false; calibrate.Enabled = true;
          int v = DelayCalibrator.ToSliderMs(ms);
          if (v < 0) { calStatus.ForeColor = UI.Warn; calStatus.Text = err != null ? "Couldn't calibrate: " + err : "Didn't hear the clicks. Move the laptop closer to the speaker, check the mic isn't muted, and try again."; return; }
          delay.Value = v; hub.SoundDelayMs = v; hub.SaveSettings();
          calStatus.ForeColor = UI.Ok; calStatus.Text = "Sound takes " + (int)Math.Round(ms) + " ms to reach the room. Delay set to " + v + " ms.";
        });
      } catch { }
    });
  }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!Ready) return;
    card.SetBounds(Padding.Left, Top0, Inner, UI.D(560));
    int x = UI.D(24), y = UI.D(20);
    music.Location = new Point(x, y); pingpong.Location = new Point(x + UI.D(330), y); y += UI.D(48);
    hSource.Location = new Point(x, y); y += UI.D(24);
    srcScreen.Location = new Point(x, y); srcCover.Location = new Point(srcScreen.Right + UI.D(8), y); y += UI.D(56);
    hDelay.Location = new Point(x, y); y += UI.D(24);
    delay.SetBounds(x, y, UI.D(420), UI.D(32)); delayVal.Location = new Point(delay.Right + UI.D(12), y + UI.D(8));
    calibrate.Location = new Point(delayVal.Right + UI.D(30), y);
    y += UI.D(44);
    calStatus.SetBounds(x, y, card.Width - 2 * x, UI.D(40)); y += UI.D(50);
    hSteps.Location = new Point(x, y); y += UI.D(24);
    stepsBox.SetBounds(x, y, UI.D(70), UI.D(30)); resetBtn.Location = new Point(stepsBox.Right + UI.D(14), y - UI.D(6)); y += UI.D(44);
    hHot.Location = new Point(x, y); hotkeyBtn.Location = new Point(hHot.Right + UI.D(14), y - UI.D(10)); y += UI.D(40);
    single.SetBounds(x, y, card.Width - 2 * x, UI.D(40)); y += UI.D(46);
    info.SetBounds(x, y, card.Width - 2 * x, UI.D(70));
  }

  public override void Tick() {
    music.Checked = hub.MusicOn; pingpong.Checked = hub.PingPong;
    srcScreen.Select(!hub.UseCover); srcCover.Select(hub.UseCover);
    MusicEngine m = hub.Music;
    single.Text = hub.Single ? "One IR LED reaches both lamps, so left/right and ping-pong show the same on both. Add a second LED (GPIO27) to separate them." : "";
    if (!hub.MusicOn || m == null) { info.Text = "Music sync is off: the lamps follow the screen."; return; }
    string cov = hub.UseCover ? (m.HasCover ? "cover colours in use" : "no cover found, using the screen") : "";
    info.Text = (m.HasDevice ? (m.Active ? "Listening" : "Lamps follow the screen") : "No audio device: lamps follow the screen")
      + (m.Bpm.HasValue ? " · " + (int)Math.Round(m.Bpm.Value) + " BPM" : " · no steady beat") + " · " + m.State
      + " · volume " + (int)Math.Round(m.Volume * 100) + "%" + (cov.Length > 0 ? " · " + cov : "")
      + (m.SendFailures > 0 ? " · " + m.SendFailures + " sends failed (board unreachable?)" : "");
  }
}

class BoardsPage : Page {
  readonly Panel list = new Panel { BackColor = UI.Bg, AutoScroll = true };
  readonly Card add = new Card();
  readonly List<Btn> ports = new List<Btn>();
  string port;
  readonly Btn usb = new Btn("Set up WiFi over USB") { Primary = true }, refresh = new Btn("Refresh");
  readonly Label addText;
  string shown = null;

  public BoardsPage(Hub hub) : base(hub, "Boards", "ESP32 boards on your WiFi. Tell each one which lamp its IR LED points at.") {
    Controls.Add(list);
    Controls.Add(add);
    add.Add(UI.Label("Add a board", UI.Bold, UI.Text)).Location = new Point(UI.D(20), UI.D(16));
    addText = add.Add(UI.Wrap("Plug it into this laptop with USB, pick its COM port below and set its WiFi. Or join its \"LampHub-XXXX\" hotspot from your phone (password lampsetup) and pick your WiFi there.", UI.Small, UI.Dim));
    add.Add(refresh); add.Add(usb);
    refresh.Click += delegate { FillPorts(); };
    usb.Click += delegate { SetupUsb(); };
    FillPorts();
    Ready = true;
  }

  void FillPorts() {
    string[] names = SerialPort.GetPortNames();
    Array.Sort(names);
    foreach (Btn b in ports) { add.Controls.Remove(b); b.Dispose(); }
    ports.Clear();
    if (Array.IndexOf(names, port) < 0) port = names.Length > 0 ? names[names.Length - 1] : null;
    foreach (string n in names) {
      string name = n;
      Btn b = add.Add(new Btn(n));
      b.Width = Math.Max(UI.D(64), TextRenderer.MeasureText(n, UI.Body).Width + UI.D(22));
      b.Select(n == port);
      b.Click += delegate { port = name; foreach (Btn o in ports) o.Select(o == b); };
      ports.Add(b);
    }
    usb.Enabled = port != null;
    PerformLayout();
  }

  void SetupUsb() {
    string port = this.port;
    if (port == null) return;
    DarkForm owner = (DarkForm)FindForm();
    usb.Enabled = false;
    owner.Async(delegate {
      UsbBoard u = new UsbBoard(port);
      try { return new object[] { u, u.Info() }; } catch { u.Dispose(); throw; }
    }, delegate (object[] r) {
      usb.Enabled = true;
      UsbBoard u = (UsbBoard)r[0]; Dictionary<string, object> info = (Dictionary<string, object>)r[1];
      string now = J.Str(info, "ssid");
      using (u) using (WifiDialog d = new WifiDialog("Set up WiFi", "Board " + J.Str(info, "id") + " on " + port + (now.Length > 0 ? " · saved network: " + now : " · no WiFi set yet"), u.Scan, u.Connect))
        d.ShowDialog(owner);
    }, delegate (Exception ex) { usb.Enabled = true; MessageBox.Show(owner, ex.Message, "Set up WiFi over USB", MessageBoxButtons.OK, MessageBoxIcon.Warning); });
  }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!Ready) return;
    int y = Top0, x = Padding.Left, w = Inner, ah = UI.D(150);
    add.SetBounds(x, ClientSize.Height - Padding.Bottom - ah, w, ah);
    addText.SetBounds(UI.D(20), UI.D(44), w - UI.D(40), UI.D(40));
    int by = ah - UI.D(20) - UI.D(36);
    int px = UI.D(20);
    foreach (Btn b in ports) { b.Location = new Point(px, by); px = b.Right + UI.D(6); }
    usb.Location = new Point(w - UI.D(20) - usb.Width, by);
    refresh.Location = new Point(usb.Left - UI.D(8) - refresh.Width, by);
    list.SetBounds(x, y, w, add.Top - y - UI.D(16));
    StackCards();
  }

  void StackCards() {
    int y = 0;
    foreach (Control c in list.Controls) { c.SetBounds(0, y - list.VerticalScroll.Value, list.ClientSize.Width - UI.D(2), c.Height); y += c.Height + UI.D(12); }
  }

  public override void Tick() {
    List<Board> live = hub.Live();
    StringBuilder sig = new StringBuilder();
    foreach (Board b in live) {
      Dictionary<string, object> s = b.State;
      sig.Append(b.Ip + b.Id + b.V + b.Foreign + b.Drives + J.Str(s, "irpow") + J.Str(s, "bar") + J.Str(s, "ssid") + UI.Signal(J.Int(s, "rssi")) + string.Join("/", hub.Names()) + (s == null) + ";");
    }
    if (sig.ToString() == shown) return;  // rebuild only when something changed, so buttons don't flicker
    shown = sig.ToString();
    list.SuspendLayout();
    while (list.Controls.Count > 0) list.Controls[0].Dispose();
    if (live.Count == 0) {
      Label l = UI.Wrap("No boards found yet.\n\nCheck the board is powered and on the same WiFi as this laptop. When Windows asks, allow Lamp Sync on Private networks. A new board needs its WiFi set first: see \"Add a board\" below.", UI.Body, UI.Dim);
      l.Height = UI.D(120);
      list.Controls.Add(l);
    }
    foreach (Board b in live) list.Controls.Add(BoardCard(b));
    list.ResumeLayout();
    StackCards();
  }

  Card BoardCard(Board b) {
    Card c = new Card { Height = UI.D(240) };
    Dictionary<string, object> s = b.State;
    bool v2 = b.V >= 2;
    string[] names = hub.Names();
    c.Add(UI.Label(b.Label, UI.Big, UI.Text)).Location = new Point(UI.D(20), UI.D(14));
    string meta = !v2 ? "Old firmware (v1): flash lamp_hub v2 to set it up from here."
      : s == null ? b.Ip + " · reading details…"
      : b.Foreign ? (b.V < 4 ? "Old firmware (v" + b.V + "): flash v4 before this app can use it." : "Locked, and not by this laptop (see docs/access-control.md to reset).")
      : "WiFi " + J.Str(s, "ssid") + " · signal " + UI.Signal(J.Int(s, "rssi")).ToLower() + " · " + b.Ip + " · firmware v" + b.V;
    c.Add(UI.Label(meta, UI.Small, v2 && !b.Foreign ? UI.Dim : UI.Warn)).Location = new Point(UI.D(22), UI.D(50));
    c.Add(UI.Label("IR LED POINTS AT", UI.H2, UI.Dim)).Location = new Point(UI.D(22), UI.D(106));
    string[] opts = { "a", "b", "ab" };
    string[] labels = { names[0] + " · GPIO13", names[1] + " · GPIO27", "Both · GPIO13 + 27" };
    int x = UI.D(150);
    for (int i = 0; i < 3; i++) {
      string d = opts[i];
      Btn o = c.Add(new Btn(labels[i]));
      o.Size = new Size(Math.Max(UI.D(96), o.Width), UI.D(34)); o.Location = new Point(x, UI.D(96)); x = o.Right + UI.D(6);
      o.Select(b.Drives == d); o.Enabled = v2;
      o.Click += delegate { b.Drives = d; hub.Config(b, "drives=" + d); shown = null; };
    }
    // One LED for both lamps needs more power to reach across the room; two LEDs stay on Normal so each lamp sees only its own.
    c.Add(UI.Label("IR STRENGTH", UI.H2, UI.Dim)).Location = new Point(UI.D(22), UI.D(152));
    int[] pows = { 0, 2, 3 };
    string[] powNames = { "Normal", "Strong", "Max" };
    bool hasPow = J.Get(s, "irpow") != null;
    x = UI.D(150);
    for (int i = 0; i < 3; i++) {
      int pw = pows[i];
      Btn o = c.Add(new Btn(powNames[i]));
      o.Size = new Size(UI.D(96), UI.D(34)); o.Location = new Point(x, UI.D(142)); x = o.Right + UI.D(6);
      o.Select(hasPow && J.Int(s, "irpow") == pw); o.Enabled = hasPow;
      o.Click += delegate { s["irpow"] = pw; hub.Config(b, "irpow=" + pw); shown = null; };
    }
    c.Add(UI.Label("SOUNDBAR", UI.H2, UI.Dim)).Location = new Point(UI.D(22), UI.D(198));
    string[] barNames = { "None", "Samsung (AH59)", "Samsung (newer)" };
    bool hasBar = J.Get(s, "bar") != null;
    x = UI.D(150);
    for (int i = 0; i < 3; i++) {
      int n = i;
      Btn o = c.Add(new Btn(barNames[i]));
      o.Size = new Size(Math.Max(UI.D(96), o.Width), UI.D(34)); o.Location = new Point(x, UI.D(188)); x = o.Right + UI.D(6);
      o.Select(hasBar && J.Int(s, "bar") == n); o.Enabled = hasBar;
      o.Click += delegate { s["bar"] = n; hub.Config(b, "bar=" + n); shown = null; };
    }
    if (b.V >= 4 && !b.Foreign && b.Key != null)
      c.Add(UI.Label("Backup hotspot password: " + AccessStore.Sha256("hotspot|" + b.Key).Substring(0, 10) + "  (write it down)", UI.Small, UI.Dim)).Location = new Point(UI.D(22), UI.D(72));
    if (v2 && !hasPow) c.Add(UI.Label("Reflash the board to unlock this.", UI.Small, UI.Dim)).Location = new Point(x + UI.D(8), UI.D(150));
    Btn wifi = c.Add(new Btn("Change WiFi")), ident = c.Add(new Btn("Identify")), page = c.Add(new Btn("Phone page"));
    wifi.Enabled = ident.Enabled = v2;
    c.Layout += delegate {
      int r = c.Width - UI.D(20);
      foreach (Btn btn in new Btn[] { wifi, ident, page }) { btn.Location = new Point(r - btn.Width, UI.D(18)); r = btn.Left - UI.D(8); }
    };
    ident.Click += delegate { hub.Config(b, "identify=1"); };
    page.Click += delegate { try { Process.Start(b.Url + "/"); } catch { } };
    wifi.Click += delegate {
      using (WifiDialog d = new WifiDialog("Change WiFi", b.Label + (s != null ? " · now on " + J.Str(s, "ssid") : "") + ". It only switches if the new network accepts the password.",
        delegate { return Hub.ScanBoard(b); }, delegate (string ssid, string pass) { return Hub.ConnectBoard(b, ssid, pass); }))
        d.ShowDialog(FindForm());
    };
    return c;
  }
}

// ======================= window + tray =======================
class PhonePage : Page {
  readonly RemoteServer remote;
  readonly AccessStore access;
  readonly Card card = new Card();
  readonly Toggle enabled = new Toggle("Let other devices ask for access");
  readonly Label hLink, link, help, count;
  readonly Btn copy = new Btn("Copy link");
  string url = "";

  public PhonePage(Hub hub, RemoteServer remote, AccessStore access) : base(hub, "Phone", "Control the lamps from a phone or another PC. This laptop stays in charge: every device is approved on the Devices page.") {
    this.remote = remote; this.access = access;
    Controls.Add(card);
    enabled.Checked = remote.Enabled;
    enabled.Changed += delegate { remote.Enabled = enabled.Checked; };
    card.Add(enabled);
    hLink = card.Add(UI.Label("OPEN THIS ON THE PHONE (SAME WI-FI)", UI.H2, UI.Dim));
    link = card.Add(UI.Wrap("", UI.Bold, UI.Acc));
    card.Add(copy);
    copy.Click += delegate { if (url.Length > 0) { Clipboard.SetText(url); copy.Text = "Copied"; } };
    count = card.Add(UI.Wrap("", UI.Body, UI.Text));
    help = card.Add(UI.Wrap("On the phone, open the link, type a name and tap Ask for access. A 4-digit code appears there and on the Devices page here: approve only if they match. Nobody gets in from the link alone. On iPhone you can then tap Share, Add to Home Screen. The first time, Windows asks to allow Lamp Sync on private networks: choose Allow.", UI.Small, UI.Dim));
    Ready = true;
  }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!Ready) return;
    card.SetBounds(Padding.Left, Top0, Inner, UI.D(310));
    int x = UI.D(24), y = UI.D(22);
    enabled.Location = new Point(x, y); y += UI.D(54);
    hLink.Location = new Point(x, y); y += UI.D(26);
    link.SetBounds(x, y, card.Width - 2 * x, UI.D(30)); y += UI.D(36);
    copy.Location = new Point(x, y); y += UI.D(52);
    count.SetBounds(x, y, card.Width - 2 * x, UI.D(28)); y += UI.D(34);
    help.SetBounds(x, y, card.Width - 2 * x, UI.D(80));
  }

  public override void Tick() {
    List<string> ips = RemoteServer.Addresses();
    url = ips.Count > 0 ? remote.Link(ips[0]) : "";
    link.Text = remote.Error != null ? remote.Error : url.Length > 0 ? url : "No network found. Connect this PC to your Wi-Fi.";
    link.ForeColor = remote.Error != null ? UI.Warn : UI.Acc;
    if (copy.Text == "Copied" && (DateTime.Now.Second % 4 == 0)) copy.Text = "Copy link";
    copy.Enabled = url.Length > 0;
    List<Device> d = access.Devices(); int on = d.FindAll(delegate (Device x) { return x.Enabled; }).Count;
    count.Text = access.BlockAll ? "All other devices are blocked." : on + " approved · " + access.Pending(DateTime.UtcNow).Count + " waiting · " + remote.Refused + " turned away";
    enabled.Checked = remote.Enabled;
  }
}

class MainForm : DarkForm {
  readonly Hub hub;
  readonly Panel side = new Panel { Dock = DockStyle.Left, BackColor = UI.Side };
  readonly Panel content = new Panel { Dock = DockStyle.Fill, BackColor = UI.Bg };
  readonly Page[] pages;
  public readonly MusicPage musicPage;
  readonly HomePage home;
  public bool AtHome { get { return home.Visible; } }
  readonly DevicesPage devicesPage;
  readonly AccessStore access;
  readonly string[] navNames;
  readonly Btn[] nav;
  readonly Toggle sync = new Toggle("Screen sync"), startup = new Toggle("Start with Windows");
  readonly Label status;
  readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 300 };
  bool told;

  public MainForm(Hub hub, RemoteServer remote, AccessStore access) {
    this.hub = hub;
    Text = "Lamp Sync"; StartPosition = FormStartPosition.Manual;
    musicPage = new MusicPage(hub);
    devicesPage = new DevicesPage(hub, access, remote);
    pages = new Page[] { new LampsPage(hub), new ScreenPage(hub), musicPage, new ListenPage(hub), new BoardsPage(hub), devicesPage, new PhonePage(hub, remote, access) };
    navNames = new[] { "Lamps", "Screen area", "Music", "Voice & Sound", "Boards", "Devices", "Phone" };
    this.access = access;
    side.Width = UI.D(240);
    Btn back = new Btn("‹  Back to lamps") { BackColor = UI.Side, Nav = true, ForeColor = UI.Acc };
    back.SetBounds(UI.D(12), UI.D(24), UI.D(216), UI.D(38)); back.Click += delegate { ShowHome(); }; side.Controls.Add(back);
    nav = new Btn[pages.Length];
    for (int i = 0; i < pages.Length; i++) {
      int k = i;
      Btn b = nav[i] = new Btn(navNames[i]) { BackColor = UI.Side, Nav = true };
      b.SetBounds(UI.D(12), UI.D(84) + i * UI.D(42), UI.D(216), UI.D(38));
      b.Click += delegate { Show(k); };
      side.Controls.Add(b);
      content.Controls.Add(pages[i]);
    }
    sync.BackColor = startup.BackColor = UI.Side;
    sync.Checked = hub.SyncOn; startup.Checked = TrayApp.StartsWithWindows();
    sync.Changed += delegate { hub.SyncOn = sync.Checked; if (sync.Checked) hub.SyncMode(); hub.SaveSettings(); };
    startup.Changed += delegate { TrayApp.SetStartup(startup.Checked); };
    status = UI.Wrap("", UI.Small, UI.Dim);
    side.Controls.Add(sync); side.Controls.Add(startup); side.Controls.Add(status);
    side.Layout += delegate {
      int h = side.ClientSize.Height;
      status.SetBounds(UI.D(24), h - UI.D(70), UI.D(210), UI.D(52));
      startup.Location = new Point(UI.D(22), status.Top - UI.D(40));
      sync.Location = new Point(UI.D(22), startup.Top - UI.D(36));
    };
    side.Paint += delegate (object s, PaintEventArgs e) { using (Pen p = new Pen(Color.FromArgb(70, 255, 255, 255))) e.Graphics.DrawLine(p, side.Width - 1, 0, side.Width - 1, side.Height); };
    home = new HomePage(hub, access) { Visible = false };
    home.OpenSettings += delegate (int page) { Show(page); };
    home.AlertChanged += delegate { if (home.Visible) SizeHome(); };
    content.Controls.Add(home);
    Controls.Add(content); Controls.Add(side);
    timer.Tick += delegate { Tick(); };
    ShowHome();
  }

  void ShowHome() {
    foreach (Page p in pages) p.Visible = false;
    side.Visible = false; home.Visible = true;
    if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
    MaximizeBox = false; MinimumSize = Size.Empty;
    home.Tick();   // first: the alert it finds is part of the height
    ClientSize = new Size(UI.D(HomePage.W), UI.D(HomePage.H) + home.Extra);
    Rectangle a = Screen.FromControl(this).WorkingArea;   // bottom right, by the tray
    Location = new Point(a.Right - Width - UI.D(12), Math.Max(a.Top, a.Bottom - Height - UI.D(12)));
  }

  // An alert opens above the panel, so nothing already under the mouse moves.
  void SizeHome() {
    int h = UI.D(HomePage.H) + home.Extra, grow = h - ClientSize.Height;
    ClientSize = new Size(ClientSize.Width, h);
    Top = Math.Max(Screen.FromControl(this).WorkingArea.Top, Top - grow);
  }

  void Show(int k) {
    if (home.Visible) {
      home.Visible = false; side.Visible = true; MaximizeBox = true;
      ClientSize = new Size(UI.D(1060), UI.D(720)); MinimumSize = new Size(UI.D(980), UI.D(700));
      Rectangle a = Screen.FromControl(this).WorkingArea;
      Location = new Point(a.Left + Math.Max(0, (a.Width - Width) / 2), a.Top + Math.Max(0, (a.Height - Height) / 2));
    }
    for (int i = 0; i < pages.Length; i++) { pages[i].Visible = i == k; nav[i].Select(i == k); }
    pages[k].Tick();
  }

  void Tick() {
    if (!Visible || WindowState == FormWindowState.Minimized) return;
    if (home.Visible) home.Tick();
    foreach (Page p in pages) if (p.Visible) p.Tick();
    int waiting = access.Pending(DateTime.UtcNow).Count;   // a badge on Devices while somebody is asking
    string dn = waiting > 0 ? "Devices (" + waiting + ")" : "Devices";
    if (nav[5].Text != dn) nav[5].Text = dn;
    sync.Checked = hub.SyncOn;
    int n = hub.Live().Count;
    string e = hub.Error;
    status.ForeColor = e != null ? UI.Warn : n > 0 ? UI.Ok : UI.Dim;
    status.Text = e != null ? e : n == 0 ? "Looking for boards…" : n + (n == 1 ? " board online" : " boards online");
  }

  public void Bring() {
    Show(); if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
    Activate(); timer.Start(); Tick();
  }

  public void ShowDevices() { Bring(); Show(5); }

  protected override void OnFormClosing(FormClosingEventArgs e) {
    if (e.CloseReason == CloseReason.UserClosing) {  // keep syncing from the tray
      e.Cancel = true; Hide(); timer.Stop();
      ShowHome();   // the tray always opens the small panel
      if (!told && Closed2 != null) { told = true; Closed2(); }
    }
    base.OnFormClosing(e);
  }
  public event MethodInvoker Closed2;
}

class TrayApp : ApplicationContext {
  const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
  [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

  readonly Hub hub = new Hub();
  readonly NotifyIcon tray = new NotifyIcon();
  readonly MainForm form;
  readonly RemoteServer remote;
  readonly AccessStore access;
  readonly BoardLock boardLock;
  readonly ToolStripMenuItem syncItem;
  readonly System.Windows.Forms.Timer iconTimer = new System.Windows.Forms.Timer { Interval = 300 };
  int iconA = -3, iconB = -3;
  IntPtr iconHandle = IntPtr.Zero;

  public TrayApp(EventWaitHandle show, bool openWindow) {
    using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) UI.Init(g.DpiX / 96f);
    if (StartsWithWindows()) SetStartup(true);  // older versions registered without --tray
    access = Dpapi.Open(); hub.UseAccess(access);
    boardLock = new BoardLock(hub, access);
    remote = new RemoteServer(hub, access); remote.Start();
    form = new MainForm(hub, remote, access);
    IntPtr h = form.Handle;  // create the window now so other threads can BeginInvoke on it
    remote.Asked += delegate (PairRequest r) {   // a device is asking: tell the admin where to look
      try {
        form.BeginInvoke((MethodInvoker)delegate {
          tray.ShowBalloonTip(15000, "A device wants to control your lamps", r.Name + " (" + r.Ip + "), code " + r.Code + ". Click here to approve or deny.", ToolTipIcon.Warning);
          if (form.Visible && !form.AtHome) form.ShowDevices();   // the home screen shows the request itself
        });
      } catch { }
    };
    tray.BalloonTipClicked += delegate { form.ShowDevices(); };
    form.Closed2 += delegate { tray.ShowBalloonTip(3000, "Lamp Sync is still running", "Screen sync keeps going. Quit from this tray icon.", ToolTipIcon.Info); };

    ContextMenuStrip menu = new ContextMenuStrip();
    menu.Items.Add(new ToolStripMenuItem("Open Lamp Sync", null, delegate { form.Bring(); }) { Font = new Font(menu.Font, FontStyle.Bold) });
    syncItem = new ToolStripMenuItem("Screen sync", null, delegate { hub.SyncOn = !hub.SyncOn; if (hub.SyncOn) hub.SyncMode(); hub.SaveSettings(); });
    menu.Items.Add(syncItem);
    menu.Items.Add(new ToolStripSeparator());
    menu.Items.Add(new ToolStripMenuItem("Quit", null, delegate { Quit(); }));
    menu.Opening += delegate { syncItem.Checked = hub.SyncOn; };
    tray.ContextMenuStrip = menu;
    tray.MouseClick += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) form.Bring(); };
    tray.Visible = true;
    DrawIcon();
    iconTimer.Tick += delegate { DrawIcon(); };
    iconTimer.Start();

    Thread t = new Thread(delegate () { while (show.WaitOne()) try { form.BeginInvoke((MethodInvoker)form.Bring); } catch { } });
    t.IsBackground = true; t.Start();

    hotkey = new HotkeyWindow();
    hotkey.Pressed += delegate { hub.SetMusic(!hub.MusicOn); tray.ShowBalloonTip(1500, "Lamp Sync", hub.MusicOn ? "Music sync on" : "Music sync off", ToolTipIcon.None); };
    form.musicPage.HotkeyChanged += delegate { RegisterHotkey(); };
    RegisterHotkey();
    hub.Start();
    boardLock.Start();
    if (!hub.ChoiceSaved) { hub.SyncOn = true; hub.SetMusic(true, true); }   // no screen command yet: a board keeps the mode it was left in
    else if (hub.MusicOn) hub.SetMusic(true, hub.Auto);
    if (hub.VoiceOn || hub.LoudOn) hub.ApplyListen();
    if (openWindow) form.Bring();
  }

  readonly HotkeyWindow hotkey;
  void RegisterHotkey() { if (!hotkey.Register(hub.Hotkey)) hub.Error = "Hotkey " + hub.Hotkey + " is taken by another app. Pick another on the Music page."; }

  void DrawIcon() {
    int a = hub.Showing(0), b = hub.Single ? a : hub.Showing(1);
    if (!hub.SyncOn && a == -2) b = -2;
    if (a == iconA && b == iconB && iconHandle != IntPtr.Zero) return;
    iconA = a; iconB = b;
    using (Bitmap bm = new Bitmap(32, 32))
    using (Graphics g = Graphics.FromImage(bm)) {
      g.SmoothingMode = SmoothingMode.AntiAlias;
      using (SolidBrush ba = new SolidBrush(IconColour(a)), bb = new SolidBrush(IconColour(b))) {
        g.FillPie(ba, 2, 2, 28, 28, 90, 180);
        g.FillPie(bb, 2, 2, 28, 28, 270, 180);
      }
      using (Pen p = new Pen(Color.FromArgb(160, 128, 128, 128), 2)) g.DrawEllipse(p, 2, 2, 28, 28);
      IntPtr h = bm.GetHicon();
      Icon icon = Icon.FromHandle(h);
      tray.Icon = icon; form.Icon = icon;
      if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
      iconHandle = h;
    }
    string[] n = hub.Names();
    string t = "Lamp Sync: " + n[0] + " " + (a >= 0 ? Lamp.NameOf(a) : a == -1 ? "off" : "?") + ", " + n[1] + " " + (b >= 0 ? Lamp.NameOf(b) : b == -1 ? "off" : "?");
    tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
  }

  static Color IconColour(int b) {
    if (b == -2) return Color.FromArgb(90, 90, 90);
    if (b == -1) return Color.FromArgb(25, 25, 25);
    return UI.LampColour(b);
  }

  void Quit() {
    hub.Running = false;
    boardLock.Stop();
    if (hub.Music != null) hub.Music.Stop();
    if (hub.Ears != null) hub.Ears.Dispose();   // releases the microphone
    hotkey.Dispose();
    tray.Visible = false;
    if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
    ExitThread();
  }

  public static bool StartsWithWindows() {
    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("LampSync") != null;
  }

  public static void SetStartup(bool on) {
    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey)) {
      if (on) k.SetValue("LampSync", "\"" + Application.ExecutablePath + "\" --tray");
      else k.DeleteValue("LampSync", false);
    }
  }
}
