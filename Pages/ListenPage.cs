using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

// Level bar for the microphone.
class Meter : Control {
  public float Value;
  public Meter() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Height = UI.D(10); }
  protected override void OnPaint(PaintEventArgs e) {
    Graphics g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
    using (GraphicsPath p = UI.Round(new RectangleF(0, 0, Width - 1, Height - 1), Height / 2f)) using (SolidBrush b = new SolidBrush(UI.Hover)) g.FillPath(b, p);
    float w = Math.Max(0, Math.Min(1, Value)) * (Width - 1);
    if (w > Height) using (GraphicsPath p = UI.Round(new RectangleF(0, 0, w, Height - 1), Height / 2f)) using (SolidBrush b = new SolidBrush(UI.Ok)) g.FillPath(b, p);
  }
}

// Voice control and loud-sound reaction. Both are off until switched on here; the microphone is open only while one is on.
class ListenPage : Page {
  readonly Card card = new Card();
  readonly Toggle voice = new Toggle("Voice control"), loud = new Toggle("React to loud sounds (claps, bangs)");
  readonly Label hVoice, hLoud, hSens, sensVal, hMic, micName, hLevel, status, heard, help;
  readonly Slider sens = new Slider { Minimum = 0, Maximum = 100 };
  readonly Btn modeToggle = new Btn("Lights on / off"), modeColour = new Btn("Random colour"), change = new Btn("Change");
  readonly Meter meter = new Meter();

  public ListenPage(Hub hub) : base(hub, "Voice & Sound", "Say what you want, or clap. Off until you turn it on, and the microphone is closed whenever both are off.") {
    Controls.Add(card);
    voice.Checked = hub.VoiceOn; loud.Checked = hub.LoudOn;
    voice.Changed += delegate { hub.VoiceOn = voice.Checked; hub.ApplyListen(); };
    loud.Changed += delegate { hub.LoudOn = loud.Checked; hub.ApplyListen(); };
    card.Add(voice); card.Add(loud);
    hVoice = card.Add(UI.Label("VOICE COMMANDS", UI.H2, UI.Dim));
    help = card.Add(UI.Wrap("Try: \"lights on\", \"lights off\", \"make it blue\", \"left lamp red\", \"brighter\", \"dimmer\", \"party mode\", \"rainbow\", \"screen sync\". Only phrases like these are recognised, and a bare \"off\" or \"blue\" from a video does nothing.", UI.Small, UI.Dim));
    hLoud = card.Add(UI.Label("WHEN IT HEARS A LOUD SOUND", UI.H2, UI.Dim));
    card.Add(modeToggle); card.Add(modeColour);
    modeToggle.Click += delegate { hub.LoudToggle = true; hub.SaveSettings(); };
    modeColour.Click += delegate { hub.LoudToggle = false; hub.SaveSettings(); };
    hSens = card.Add(UI.Label("SENSITIVITY", UI.H2, UI.Dim));
    Slider sv = sens; sv.Value = hub.LoudSens; sv.BackColor = UI.Card;
    sens.Changed += delegate { int v = ((Slider)sens).Value; hub.LoudSens = v; sensVal.Text = v.ToString(); };
    sens.Released += delegate { hub.SaveSettings(); };
    card.Controls.Add(sens);
    sensVal = card.Add(UI.Label(hub.LoudSens.ToString(), UI.Body, UI.Text));
    hMic = card.Add(UI.Label("MICROPHONE", UI.H2, UI.Dim));
    micName = card.Add(UI.Wrap("", UI.Body, UI.Text));
    card.Add(change);
    change.Click += delegate {
      ThreadPool.QueueUserWorkItem(delegate {
        try {
          ListenEngine e = hub.Ears;
          MicInfo n = Mics.Next(Mics.List(), e != null && e.OpenId.Length > 0 ? e.OpenId : hub.MicId);
          if (n == null) return;
          hub.MicId = n.Id; hub.ApplyListen();
        } catch { }
      });
    };
    hLevel = card.Add(UI.Label("LEVEL", UI.H2, UI.Dim));
    card.Controls.Add(meter); meter.BackColor = UI.Card;
    status = card.Add(UI.Wrap("", UI.Body, UI.Text));
    heard = card.Add(UI.Wrap("", UI.Body, UI.Acc));
    Ready = true;
  }

  protected override void OnLayout(LayoutEventArgs e) {
    base.OnLayout(e);
    if (!Ready) return;
    card.SetBounds(Padding.Left, Top0, Inner, UI.D(540));
    int x = UI.D(24), y = UI.D(20), w = card.Width - 2 * x;
    voice.Location = new Point(x, y); y += UI.D(40);
    help.SetBounds(x + UI.D(2), y, w, UI.D(56)); y += UI.D(62);
    loud.Location = new Point(x, y); y += UI.D(44);
    hLoud.Location = new Point(x, y); y += UI.D(24);
    modeToggle.Location = new Point(x, y); modeColour.Location = new Point(modeToggle.Right + UI.D(8), y); y += UI.D(52);
    hSens.Location = new Point(x, y); y += UI.D(24);
    sens.SetBounds(x, y, UI.D(380), UI.D(32)); sensVal.Location = new Point(sens.Right + UI.D(12), y + UI.D(8)); y += UI.D(46);
    hMic.Location = new Point(x, y); y += UI.D(24);
    micName.SetBounds(x, y + UI.D(4), UI.D(520), UI.D(26)); change.Location = new Point(micName.Right + UI.D(8), y - UI.D(2)); y += UI.D(46);
    hLevel.Location = new Point(x, y); y += UI.D(22);
    meter.SetBounds(x, y, UI.D(520), UI.D(10)); y += UI.D(26);
    status.SetBounds(x, y, w, UI.D(44)); y += UI.D(46);
    heard.SetBounds(x, y, w, UI.D(30));
  }

  public override void Tick() {
    voice.Checked = hub.VoiceOn; loud.Checked = hub.LoudOn;
    modeToggle.Select(hub.LoudToggle); modeColour.Select(!hub.LoudToggle);
    ListenEngine e = hub.Ears;
    bool open = e != null && e.MicOpen;
    micName.Text = open ? e.MicName : "Picked when you turn something on";
    meter.Value = open ? e.Level : 0; meter.Invalidate();
    status.Text = e == null ? "Off. The microphone is closed." : e.Status;
    status.ForeColor = status.Text.StartsWith("Problem") || status.Text.StartsWith("Couldn't") || status.Text.StartsWith("Only a Bluetooth") || status.Text.StartsWith("Windows") || status.Text.StartsWith("No ") ? UI.Warn : UI.Text;
    heard.Text = e == null ? "" : e.Heard;
  }
}
