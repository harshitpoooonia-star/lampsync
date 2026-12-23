// The small panel the tray opens: two lamps, what they are doing, four choices. Everything rare is behind Settings.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

class LevelBar : Control {  // brightness as one segmented bar: click a segment
  public int Steps = 5, Level;
  public event Action<int> Picked;
  public LevelBar() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Cursor = Cursors.Hand; AccessibleName = "Brightness"; }
  protected override void OnMouseDown(MouseEventArgs e) { if (Picked != null) Picked(Math.Max(0, Math.Min(Steps - 1, e.X * Steps / Math.Max(1, Width)))); base.OnMouseDown(e); }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
    using (GraphicsPath p = UI.Round(new RectangleF(0, 0, Width - 1, Height - 1), UI.D(12))) g.SetClip(p);
    float w = (Width + UI.D(3)) / (float)Steps;
    for (int i = 0; i < Steps; i++) using (SolidBrush b = new SolidBrush(i <= Level ? UI.Text : UI.Card2)) g.FillRectangle(b, i * w, 0, w - UI.D(3), Height);
    g.ResetClip();
  }
}

class HomePage : Panel {
  public const int W = 400, H = 560;
  static readonly int[] Colours = { 4, 8, 12, 16, 20, 5, 9, 13, 17, 21, 10, 6, 14, 18, 22, 7 };
  static readonly string[][] Choices = { new[] { "auto", "Auto" }, new[] { "screen", "Screen" }, new[] { "music", "Music" }, new[] { "colour", "Colour" } };

  readonly Hub hub;
  readonly AccessStore access;
  readonly DateTime started = DateTime.Now;
  readonly Orb[] orbs = { new Orb(), new Orb() };
  readonly Label[] names = new Label[2];
  readonly Label doing = Centre(UI.Big, UI.Text);
  readonly List<Btn> choices = new List<Btn>(), swatches = new List<Btn>();
  readonly LevelBar levels = new LevelBar();
  readonly Btn effects = Link("Effects and more"), power = Link("All off"), settings = Link("Settings");
  // Soundbar: a switch like a lamp's, plus its remote's keys. Shown once a board has a soundbar set.
  static readonly string[][] SpeakerKeys = { new[] { "down", "Vol −" }, new[] { "mute", "Mute" }, new[] { "up", "Vol +" }, new[] { "source", "Source" } };
  readonly Toggle speaker = new Toggle("Speaker");
  readonly Btn flip = Link("Switch is wrong?");
  readonly List<Btn> keys = new List<Btn>();
  int speakerHeight;
  public int Extra { get { return AlertHeight + speakerHeight; } }
  readonly Card alert = new Card();
  readonly Label alertTitle, alertText;
  readonly Btn act = new Btn("Search") { Primary = true }, view = new Btn("View only"), deny = new Btn("Deny");
  Action onAct, onView, onDeny;
  int target = 2;  // 0 left, 1 right, 2 both
  bool ready;      // OnLayout fires while controls are still being added
  public int AlertHeight { get; private set; }
  public event Action<int> OpenSettings;   // page index in the main window's list
  public event MethodInvoker AlertChanged;

  public HomePage(Hub hub, AccessStore access) {
    this.hub = hub; this.access = access;
    BackColor = UI.Bg; Dock = DockStyle.Fill;
    for (int i = 0; i < 2; i++) {
      int k = i;
      orbs[i].Cursor = Cursors.Hand;
      orbs[i].Click += delegate { if (hub.Choice(hub.AnyState()) == "colour" && !hub.Single) { target = target == k ? 2 : k; Tick(); } };
      names[i] = Centre(UI.Bold, UI.Text);
      Controls.Add(orbs[i]); Controls.Add(names[i]);
    }
    Controls.Add(doing);
    foreach (string[] c in Choices) {
      string key = c[0];
      Btn b = new Btn(c[1]);
      b.Click += delegate { target = 2; hub.Choose(key); Tick(); };
      choices.Add(b); Controls.Add(b);
    }
    foreach (int n in Colours) {
      int col = n;
      Btn b = new Btn("") { Swatch = Lamp.Shade[n], AccessibleName = Lamp.NameOf(n) };
      b.Click += delegate { hub.Cmd("lamp=" + (target == 2 ? "both" : "ab"[target].ToString()) + "&c=" + col); };
      swatches.Add(b); Controls.Add(b);
    }
    levels.Picked += delegate (int lv) { hub.Cmd("lamp=" + (target == 2 ? "both" : "ab"[target].ToString()) + "&lvl=" + lv); };
    effects.Click += delegate { Open(0); };
    settings.Click += delegate { Open(0); };
    power.Click += delegate { hub.Cmd("lamp=both&power=" + (AnyOn() ? 0 : 1)); };
    Controls.Add(levels); Controls.Add(effects); Controls.Add(power); Controls.Add(settings);

    speaker.AccessibleName = "Speaker power";
    speaker.Changed += delegate { hub.Cmd("spk=power"); Tick(); };
    flip.Click += delegate { hub.Cmd("spk=flip"); Tick(); };
    foreach (string[] k in SpeakerKeys) {
      string key = k[0];
      Btn b = new Btn(k[1]);
      b.Click += delegate { hub.Cmd("spk=" + key); };
      keys.Add(b); Controls.Add(b);
    }
    Controls.Add(speaker); Controls.Add(flip);

    alertTitle = alert.Add(UI.Wrap("", UI.Bold, UI.Text)); alertText = alert.Add(UI.Wrap("", UI.Small, UI.Dim));
    alertTitle.UseMnemonic = alertText.UseMnemonic = false;   // a device picks its own name
    alertTitle.AutoEllipsis = alertText.AutoEllipsis = true;
    alert.Add(act); alert.Add(view); alert.Add(deny);
    act.Click += delegate { if (onAct != null) onAct(); };
    view.Click += delegate { if (onView != null) onView(); };
    deny.Click += delegate { if (onDeny != null) onDeny(); };
    alert.Visible = false; Controls.Add(alert);
    ready = true;
  }

  static Label Centre(Font f, Color c) { Label l = UI.Wrap("", f, c); l.TextAlign = ContentAlignment.MiddleCenter; l.UseMnemonic = false; return l; }
  static Btn Link(string text) { return new Btn(text) { Nav = true, ForeColor = UI.Acc }; }
  void Open(int page) { if (OpenSettings != null) OpenSettings(page); }
  bool AnyOn() { return hub.PowerOff(0) != true || (!hub.Single && hub.PowerOff(1) != true); }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!ready) return;
    int pad = UI.D(20), w = ClientSize.Width - 2 * pad, top = AlertHeight;
    alert.SetBounds(pad, UI.D(12), w, Math.Max(0, AlertHeight - UI.D(12)));
    int bw = UI.D(96), by = alert.Height - UI.D(46);
    alertTitle.SetBounds(UI.D(16), UI.D(10), w - UI.D(32), UI.D(22));
    alertText.SetBounds(UI.D(16), UI.D(34), w - UI.D(32), UI.D(20));
    act.SetBounds(UI.D(12), by, bw, UI.D(34)); view.SetBounds(act.Right + UI.D(8), by, bw + UI.D(8), UI.D(34)); deny.SetBounds(view.Right + UI.D(8), by, bw - UI.D(16), UI.D(34));
    for (int i = 0; i < 2; i++) {
      int cx = pad + w / 4 + i * w / 2, d = UI.D(128);
      orbs[i].SetBounds(cx - d / 2, top + UI.D(18), d, d);
      names[i].SetBounds(cx - w / 4, orbs[i].Bottom + UI.D(2), w / 2, UI.D(24));
    }
    doing.SetBounds(pad, top + UI.D(182), w, UI.D(34));
    int cell = w / 8;
    for (int i = 0; i < swatches.Count; i++) swatches[i].SetBounds(pad + i % 8 * cell, top + UI.D(232) + i / 8 * UI.D(44), cell, UI.D(40));
    levels.SetBounds(pad, top + UI.D(330), w, UI.D(36));
    effects.SetBounds(pad, top + UI.D(378), UI.D(200), UI.D(36));
    int sw = w / 4;
    for (int i = 0; i < choices.Count; i++) choices[i].SetBounds(pad + i * sw, top + UI.D(440), sw - UI.D(4), UI.D(44));
    power.SetBounds(pad, top + UI.D(508), UI.D(100), UI.D(36));
    settings.SetBounds(pad + w - UI.D(100), top + UI.D(508), UI.D(100), UI.D(36));
    speaker.Location = new Point(pad, top + UI.D(560));
    flip.SetBounds(pad + w - UI.D(150), top + UI.D(557), UI.D(150), UI.D(36));
    for (int i = 0; i < keys.Count; i++) keys[i].SetBounds(pad + i * (w / 4), top + UI.D(602), w / 4 - UI.D(4), UI.D(40));
  }

  public void Tick() {
    Dictionary<string, object> st = hub.AnyState();
    string choice = hub.Choice(st);
    bool colour = choice == "colour" && st != null;
    if (!colour || hub.Single) target = 2;
    string[] n = hub.Names();
    for (int i = 0; i < 2; i++) {
      int s = hub.Showing(hub.Single ? 0 : i);
      bool chosen = colour && target == i;
      if (orbs[i].Button != s || orbs[i].Chosen != chosen) { orbs[i].Button = s; orbs[i].Chosen = chosen; orbs[i].Invalidate(); }
      names[i].Text = n[i];
      orbs[i].AccessibleName = n[i];
    }
    doing.Text = hub.Doing(st);
    for (int i = 0; i < choices.Count; i++) choices[i].Select(Choices[i][0] == choice);
    Dictionary<string, object> l = J.Lamp(st, target == 2 ? 0 : target);
    int c = J.Int(l, "colour");
    for (int i = 0; i < swatches.Count; i++) { swatches[i].Visible = colour; swatches[i].Select(c == Colours[i]); }
    int steps = st == null ? hub.Steps : Math.Max(2, J.Int(st, "steps")), level = J.Int(l, "level");
    if (levels.Steps != steps || levels.Level != level) { levels.Steps = steps; levels.Level = level; levels.Invalidate(); }
    levels.Visible = effects.Visible = colour;
    power.Text = AnyOn() ? "All off" : "All on";
    power.Enabled = st != null;
    Speaker();
    Alert();
  }

  void Speaker() {
    int bar = hub.Soundbar();
    speaker.Checked = hub.SpeakerOn;
    speaker.Visible = flip.Visible = bar > 0;
    foreach (Btn b in keys) b.Visible = bar > 0;
    keys[3].Visible = bar == 1;   // only the AH59 remotes have a known Source code
    int h = bar > 0 ? UI.D(96) : 0;
    if (speakerHeight == h) return;
    speakerHeight = h;
    if (AlertChanged != null) AlertChanged();   // the window grows or shrinks to fit
  }

  // Only speaks up when there is something to decide or fix.
  void Alert() {
    List<PairRequest> waiting = access.Pending(DateTime.UtcNow);
    if (waiting.Count > 0) {
      PairRequest r = waiting[0];
      string id = r.Id;
      Say(r.Name + " wants access", "Code " + r.Code + "  ·  " + r.Ip, "Allow", delegate { Approve(id, false); });
      onView = delegate { Approve(id, true); }; onDeny = delegate { access.Deny(id); Tick(); };
      view.Visible = deny.Visible = true;
      return;
    }
    view.Visible = deny.Visible = false;
    if (access.LoadError != null) { Say("Something needs a look", access.LoadError, "Settings", delegate { Open(0); }); return; }
    if (access.SaveError != null) { Say("Something needs a look", access.SaveError, "Settings", delegate { Open(0); }); return; }
    if (hub.Error != null) { Say("Something needs a look", hub.Error, "Settings", delegate { Open(0); }); return; }
    foreach (Board b in hub.Live())
      if (b.Foreign || (b.Locked && b.V < 4)) { Say("A board can't be used", "Open Boards to see why.", "Open", delegate { Open(4); }); return; }
    if ((DateTime.Now - started).TotalSeconds > 15) {   // give the boards time to say hello
      string[] n = hub.Names();
      for (int i = 0; i < (hub.Single ? 1 : 2); i++)
        if (hub.DrivenBy(i).Count == 0) { Say(hub.Live().Count == 0 ? "Lamps not found" : n[i] + " lamp not found", "Check that it has power.", "Search", delegate { hub.Search(); }); return; }
    }
    SetAlert(0);
  }

  void Say(string title, string text, string button, Action click) {
    alertTitle.Text = title; alertText.Text = text; act.Text = button; onAct = click;
    SetAlert(UI.D(118));
  }

  void SetAlert(int h) {
    if (AlertHeight == h) return;
    AlertHeight = h; alert.Visible = h > 0;
    if (AlertChanged != null) AlertChanged();
    PerformLayout();
  }

  void Approve(string id, bool viewOnly) {
    if (access.Approve(id, viewOnly, DateTime.UtcNow) == null) MessageBox.Show(FindForm(), "Couldn't approve: the request expired, or " + AccessStore.MaxDevices + " devices are already approved. Remove one first, or let the device ask again.", "Lamp Sync");
    Tick();
  }
}
