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

// A row of equal choices with the chosen one as a pill: the section tabs and the four modes.
class Segments : Control {
  public readonly string[] Items;
  public int Index = -1;
  public event Action<int> Picked;
  public Segments(string name, params string[] items) { Items = items; AccessibleName = name; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true); Cursor = Cursors.Hand; TabStop = true; }
  public void Select(int i) { if (Index != i) { Index = i; Invalidate(); } }
  void Pick(int i) { if (i >= 0 && i < Items.Length && Picked != null) Picked(i); }
  protected override void OnMouseDown(MouseEventArgs e) { Pick(e.X * Items.Length / Math.Max(1, Width)); base.OnMouseDown(e); }
  protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
  protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Left) Pick(Index - 1); else if (e.KeyCode == Keys.Right) Pick(Index + 1); base.OnKeyDown(e); }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
    using (GraphicsPath p = UI.Round(new RectangleF(0, 0, Width - 1, Height - 1), Height / 2f)) using (SolidBrush b = new SolidBrush(UI.Card)) g.FillPath(b, p);
    float w = Width / (float)Items.Length;
    for (int i = 0; i < Items.Length; i++) {
      RectangleF r = new RectangleF(i * w + UI.D(3), UI.D(3), w - UI.D(6), Height - UI.D(6) - 1);
      if (i == Index) using (GraphicsPath p = UI.Round(r, r.Height / 2)) using (SolidBrush b = new SolidBrush(UI.Hover)) g.FillPath(b, p);
      TextRenderer.DrawText(g, Items[i], i == Index ? UI.Bold : UI.Body, Rectangle.Round(r), i == Index ? UI.Text : UI.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
  }
}

// The lamp's 24-key remote as a wheel: its 15 hues around, white in the middle. What you click is exactly what the lamp can show.
class ColourWheel : Control {
  public int Selected = -1;              // lamp button
  public event Action<int> Picked;
  const float Hole = 0.52f;              // inner edge of the ring, as a share of the radius
  public ColourWheel() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true); Cursor = Cursors.Hand; TabStop = true; AccessibleName = "Colour wheel"; }
  public void Select(int button) { if (Selected != button) { Selected = button; AccessibleDescription = button < 0 ? "" : Lamp.NameOf(button); Invalidate(); } }

  // Red at the top, clockwise. -1 outside the wheel and in the gap around the white centre.
  public static int ButtonAt(float x, float y, float size) {
    float dx = x - size / 2, dy = y - size / 2, d = (float)Math.Sqrt(dx * dx + dy * dy) / (size / 2);
    if (d <= Hole - 0.08f) return Lamp.White;
    if (d < Hole || d > 1) return -1;
    int n = Lamp.HueButtons.Length;
    double turn = (Math.Atan2(dx, -dy) / (2 * Math.PI) + 1 + 0.5 / n) % 1;
    return Lamp.HueButtons[(int)(turn * n) % n];
  }

  protected override void OnMouseDown(MouseEventArgs e) { Focus(); int b = ButtonAt(e.X, e.Y, Math.Min(Width, Height)); if (b >= 0 && Picked != null) Picked(b); base.OnMouseDown(e); }
  protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
  protected override void OnKeyDown(KeyEventArgs e) {
    int step = e.KeyCode == Keys.Left ? -1 : e.KeyCode == Keys.Right ? 1 : 0;
    if (step != 0 && Picked != null) {
      int n = Lamp.HueButtons.Length + 1, i = Selected == Lamp.White ? n - 1 : Math.Max(0, Array.IndexOf(Lamp.HueButtons, Selected));
      i = (i + step + n) % n;
      Picked(i == n - 1 ? Lamp.White : Lamp.HueButtons[i]);
    }
    base.OnKeyDown(e);
  }

  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
    float size = Math.Min(Width, Height) - 1, sweep = 360f / Lamp.HueButtons.Length, ring = size / 2 * (1 - Hole), mid = size / 2 - ring / 2;
    for (int i = 0; i < Lamp.HueButtons.Length; i++) {
      int b = Lamp.HueButtons[i];
      bool on = b == Selected;
      // the chosen colour stands full width, the rest sit a little inside
      float w = on ? ring : ring - UI.D(12), rr = on ? mid : mid - UI.D(2);
      using (Pen p = new Pen(Lamp.Shade[b], w)) g.DrawArc(p, size / 2 - rr, size / 2 - rr, 2 * rr, 2 * rr, -90 - sweep / 2 + i * sweep + 0.8f, sweep - 1.6f);
    }
    float c = size / 2 * (Hole - 0.08f);
    using (SolidBrush w = new SolidBrush(Color.White)) g.FillEllipse(w, size / 2 - c, size / 2 - c, 2 * c, 2 * c);
    if (Selected >= 0) TextRenderer.DrawText(g, Lamp.NameOf(Selected), UI.Bold, new Rectangle(0, 0, (int)size, (int)size), Color.Black, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    if (Focused) ControlPaint.DrawFocusRectangle(g, new Rectangle(0, 0, Width, Height));
  }
  protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
  protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
}

class HomePage : Panel {
  public const int W = 400, H = 600;
  static readonly string[] Keys4 = { "auto", "screen", "music", "colour" };

  readonly Hub hub;
  readonly AccessStore access;
  readonly DateTime started = DateTime.Now;
  readonly Segments tabs = new Segments("Section", "Lamps", "Speaker", "RGB lights"), modes = new Segments("Lamps follow", "Auto", "Screen", "Music", "Colour");
  readonly Orb[] orbs = { new Orb(), new Orb() };
  readonly Label[] names = new Label[2];
  readonly Label doing = Centre(UI.Small, UI.Dim), forWhom = Centre(UI.Small, UI.Dim);
  readonly ColourWheel wheel = new ColourWheel();
  readonly LevelBar levels = new LevelBar();
  readonly Btn power = Link("All off"), settings = Link("Settings");
  // Soundbar: a switch like a lamp's, plus its remote's keys. Shown once a board has a soundbar set.
  static readonly string[][] SpeakerKeys = { new[] { "down", "Vol −" }, new[] { "mute", "Mute" }, new[] { "up", "Vol +" }, new[] { "source", "Source" } };
  readonly Toggle speaker = new Toggle("Soundbar power");
  readonly Btn flip = Link("Switch is wrong?");
  readonly List<Btn> keys = new List<Btn>();
  readonly Label noBar = Centre(UI.Body, UI.Dim), rgb = Centre(UI.Body, UI.Dim);
  public int Extra { get { return AlertHeight; } }
  readonly Card alert = new Card();
  readonly Label alertTitle, alertText;
  readonly Btn act = new Btn("Search") { Primary = true }, view = new Btn("View only"), deny = new Btn("Deny");
  Action onAct, onView, onDeny;
  int target = 2;  // 0 left, 1 right, 2 both
  int section;     // 0 lamps, 1 speaker, 2 rgb
  bool ready;      // OnLayout fires while controls are still being added
  public int AlertHeight { get; private set; }
  public event Action<int> OpenSettings;   // page index in the main window's list
  public event MethodInvoker AlertChanged;

  public HomePage(Hub hub, AccessStore access) {
    this.hub = hub; this.access = access;
    BackColor = UI.Bg; Dock = DockStyle.Fill;
    tabs.Index = 0;
    tabs.Picked += delegate (int i) { section = i; tabs.Select(i); Tick(); };
    Controls.Add(tabs);
    for (int i = 0; i < 2; i++) {
      int k = i;
      orbs[i].Cursor = Cursors.Hand;
      orbs[i].Click += delegate { if (!hub.Single) { target = target == k ? 2 : k; Tick(); } };
      names[i] = Centre(UI.Bold, UI.Text);
      Controls.Add(orbs[i]); Controls.Add(names[i]);
    }
    wheel.Picked += delegate (int c) { hub.Cmd("lamp=" + Target() + "&c=" + c); wheel.Select(c); };
    levels.Picked += delegate (int lv) { hub.Cmd("lamp=" + Target() + "&lvl=" + lv); };
    modes.Picked += delegate (int i) { if (Keys4[i] != "colour") target = 2; hub.Choose(Keys4[i]); Tick(); };
    settings.Click += delegate { Open(0); };
    power.Click += delegate { hub.Cmd("lamp=both&power=" + (AnyOn() ? 0 : 1)); };
    foreach (Control c in new Control[] { forWhom, wheel, levels, modes, doing, power, settings }) Controls.Add(c);

    speaker.AccessibleName = "Speaker power";
    speaker.Changed += delegate { hub.Cmd("spk=power"); Tick(); };
    flip.Click += delegate { hub.Cmd("spk=flip"); Tick(); };
    foreach (string[] k in SpeakerKeys) {
      string key = k[0];
      Btn b = new Btn(k[1]);
      b.Click += delegate { hub.Cmd("spk=" + key); };
      keys.Add(b); Controls.Add(b);
    }
    noBar.Text = "No soundbar set up yet.\nChoose one in Settings, under Boards.";
    rgb.Text = "No RGB lights yet.\nThey will show up here once added.";
    Controls.Add(speaker); Controls.Add(flip); Controls.Add(noBar); Controls.Add(rgb);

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
  string Target() { return target == 2 ? "both" : "ab"[target].ToString(); }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!ready) return;
    int pad = UI.D(20), w = ClientSize.Width - 2 * pad, top = AlertHeight;
    alert.SetBounds(pad, UI.D(12), w, Math.Max(0, AlertHeight - UI.D(12)));
    int bw = UI.D(96), by = alert.Height - UI.D(46);
    alertTitle.SetBounds(UI.D(16), UI.D(10), w - UI.D(32), UI.D(22));
    alertText.SetBounds(UI.D(16), UI.D(34), w - UI.D(32), UI.D(20));
    act.SetBounds(UI.D(12), by, bw, UI.D(34)); view.SetBounds(act.Right + UI.D(8), by, bw + UI.D(8), UI.D(34)); deny.SetBounds(view.Right + UI.D(8), by, bw - UI.D(16), UI.D(34));
    tabs.SetBounds(pad, top + UI.D(14), w, UI.D(38));

    for (int i = 0; i < 2; i++) {
      int cx = pad + w / 4 + i * w / 2, d = UI.D(84);
      orbs[i].SetBounds(cx - d / 2, top + UI.D(64), d, d);
      names[i].SetBounds(cx - w / 4, orbs[i].Bottom, w / 2, UI.D(22));
    }
    forWhom.SetBounds(pad, top + UI.D(174), w, UI.D(20));
    int size = UI.D(220);
    wheel.SetBounds((ClientSize.Width - size) / 2, top + UI.D(198), size, size);
    levels.SetBounds(pad, top + UI.D(434), w, UI.D(32));
    modes.SetBounds(pad, top + UI.D(478), w, UI.D(42));
    doing.SetBounds(pad, top + UI.D(524), w, UI.D(22));
    power.SetBounds(pad, top + UI.D(556), UI.D(100), UI.D(34));
    settings.SetBounds(pad + w - UI.D(100), top + UI.D(556), UI.D(100), UI.D(34));

    speaker.Location = new Point((ClientSize.Width - speaker.Width) / 2, top + UI.D(110));
    int kw = w / 3;
    for (int i = 0; i < 3; i++) keys[i].SetBounds(pad + i * kw + UI.D(3), top + UI.D(180), kw - UI.D(6), UI.D(72));
    keys[3].SetBounds(pad + kw + UI.D(3), top + UI.D(262), kw - UI.D(6), UI.D(48));
    flip.SetBounds((ClientSize.Width - UI.D(150)) / 2, top + UI.D(330), UI.D(150), UI.D(36));
    noBar.SetBounds(pad, top + UI.D(190), w, UI.D(60));
    rgb.SetBounds(pad, top + UI.D(190), w, UI.D(60));
  }

  public void Tick() {
    Dictionary<string, object> st = hub.AnyState();
    string choice = hub.Choice(st);
    if (hub.Single) target = 2;
    string[] n = hub.Names();
    bool lamps = section == 0;
    for (int i = 0; i < 2; i++) {
      int s = hub.Showing(hub.Single ? 0 : i);
      bool chosen = target == i;
      if (orbs[i].Button != s || orbs[i].Chosen != chosen) { orbs[i].Button = s; orbs[i].Chosen = chosen; orbs[i].Invalidate(); }
      names[i].Text = n[i];
      orbs[i].AccessibleName = n[i];
      orbs[i].Visible = names[i].Visible = lamps;
    }
    forWhom.Text = target == 2 ? "Colour for both lamps (tap a lamp for one)" : "Colour for the " + n[target] + " lamp";
    if (hub.Single) forWhom.Text = "Colour";
    doing.Text = hub.Doing(st);
    modes.Select(Array.IndexOf(Keys4, choice));
    Dictionary<string, object> l = hub.LampState(target == 2 ? 0 : target);
    // in Colour the wheel marks the picked colour; while following the screen or music, what the lamp shows right now
    wheel.Select(st == null ? -1 : choice == "colour" ? J.Int(l, "colour") : hub.Showing(target == 2 ? 0 : target));
    int steps = st == null ? hub.Steps : Math.Max(2, J.Int(st, "steps")), level = J.Int(l, "level");
    if (levels.Steps != steps || levels.Level != level) { levels.Steps = steps; levels.Level = level; levels.Invalidate(); }
    foreach (Control c in new Control[] { forWhom, wheel, modes, doing, power }) c.Visible = lamps;
    levels.Visible = lamps && choice == "colour";   // brightness follows the screen otherwise
    power.Text = AnyOn() ? "All off" : "All on";
    power.Enabled = st != null;
    Speaker();
    rgb.Visible = section == 2;
    Alert();
  }

  void Speaker() {
    int bar = hub.Soundbar();
    bool here = section == 1;
    speaker.Checked = hub.SpeakerOn;
    speaker.Visible = flip.Visible = here && bar > 0;
    foreach (Btn b in keys) b.Visible = here && bar > 0;
    keys[3].Visible = here && bar == 1;   // only the AH59 remotes have a known Source code
    noBar.Visible = here && bar == 0;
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
