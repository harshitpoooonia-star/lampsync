using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

// The admin page: this laptop decides which other devices may control the lamps. Requests from phones/Macs show up here with
// a 4-digit code that must match the code on the device; nothing is allowed until it is approved here.
class DevicesPage : Page {
  readonly AccessStore store;
  readonly RemoteServer remote;
  readonly Card top = new Card(), waiting = new Card(), approved = new Card();
  readonly Toggle blockAll = new Toggle("Block every other device"), lockBoards = new Toggle("Lock the lamp boards to approved devices");
  readonly Label boardsInfo, waitHead, devHead;
  List<PairRequest> pend = new List<PairRequest>();
  List<Device> devs = new List<Device>();
  string sig = "";

  public DevicesPage(Hub hub, AccessStore store, RemoteServer remote) : base(hub, "Devices", "This laptop is the admin. Nothing else can control your lamps until you approve it here.") {
    this.store = store; this.remote = remote;
    AutoScroll = true;
    Controls.Add(top); Controls.Add(waiting); Controls.Add(approved);
    blockAll.Checked = store.BlockAll; lockBoards.Checked = store.LockBoards;
    blockAll.Changed += delegate { store.SetBlockAll(blockAll.Checked); };
    lockBoards.Changed += delegate { store.SetLockBoards(lockBoards.Checked); };
    top.Add(blockAll); top.Add(lockBoards);
    boardsInfo = top.Add(UI.Wrap("", UI.Small, UI.Dim));
    waitHead = waiting.Add(UI.Label("WAITING FOR YOUR APPROVAL", UI.H2, UI.Dim));
    devHead = approved.Add(UI.Label("APPROVED DEVICES", UI.H2, UI.Dim));
    Ready = true;
  }

  public void Reload() { sig = ""; Tick(); }
  void Later() { if (IsHandleCreated) BeginInvoke((MethodInvoker)Reload); }   // a button must not be disposed inside its own click

  protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); if (Ready) Build(); }

  public override void Tick() {
    DateTime now = DateTime.UtcNow;
    List<PairRequest> p = store.Pending(now);
    List<Device> d = store.Devices();
    StringBuilder s = new StringBuilder();
    s.Append(store.BlockAll).Append(store.LockBoards);
    foreach (PairRequest r in p) s.Append('|').Append(r.Id);
    foreach (Device x in d) s.Append('|').Append(x.Id).Append(x.Enabled).Append(x.ViewOnly).Append(Ago(x, now));
    s.Append(BoardText());
    if (s.ToString() == sig) return;
    sig = s.ToString(); pend = p; devs = d;
    Build();
  }

  static string Ago(Device d, DateTime now) {
    if (d.LastSeen == DateTime.MinValue) return "never used";
    TimeSpan t = now - d.LastSeen;
    return t.TotalMinutes < 1 ? "in use now" : t.TotalHours < 1 ? "used " + (int)t.TotalMinutes + " min ago" : t.TotalDays < 1 ? "used " + (int)t.TotalHours + " h ago" : "used " + (int)t.TotalDays + " days ago";
  }

  string BoardText() {
    List<Board> live = hub.Live();
    if (live.Count == 0) return "No boards are online, so nothing can be locked or unlocked right now.";
    StringBuilder s = new StringBuilder();
    foreach (Board b in live) {
      string st = b.V < 4 ? "old firmware (v" + b.V + (b.Locked ? "): flash v4 before this app can use it" : "): answers anyone on your Wi-Fi")
        : b.State == null ? "checking…" : b.Foreign ? "locked, and not by this laptop (see docs/access-control.md to reset)" : b.Locked ? "locked: only approved devices" : store.LockBoards ? "locking…" : "open";
      s.Append(b.Label).Append(": ").Append(st).Append('\n');
    }
    return s.ToString().TrimEnd();
  }

  void Build() {
    SuspendLayout();
    int x = Padding.Left, w = Inner, y = Top0;
    int pad = UI.D(24);
    top.SetBounds(x, y, w, UI.D(190));
    blockAll.Location = new Point(pad, UI.D(18)); lockBoards.Location = new Point(pad, UI.D(60));
    boardsInfo.Text = BoardText();
    boardsInfo.SetBounds(pad, UI.D(104), w - 2 * pad, UI.D(76));
    y += top.Height + UI.D(16);

    // waiting requests
    ClearRows(waiting, waitHead);
    int rows = Math.Max(1, pend.Count);
    waiting.SetBounds(x, y, w, UI.D(64) + rows * UI.D(64));
    waitHead.Location = new Point(pad, UI.D(20));
    int ry = UI.D(48);
    if (pend.Count == 0) { Label none = waiting.Add(UI.Wrap("Nobody is asking. On a phone or Mac, open the Phone page's link or the Lamp Sync app and ask for access.", UI.Small, UI.Dim)); none.SetBounds(pad, ry + UI.D(4), w - 2 * pad, UI.D(40)); }
    foreach (PairRequest r in pend) {
      string id = r.Id;
      Label name = waiting.Add(UI.Label(r.Name, UI.Bold, UI.Text)); name.Location = new Point(pad, ry);
      Label who = waiting.Add(UI.Label(r.Ip, UI.Small, UI.Dim)); who.Location = new Point(pad, ry + UI.D(24));
      Label code = waiting.Add(UI.Label("code " + r.Code, UI.Big, UI.Acc)); code.Location = new Point(pad + UI.D(250), ry + UI.D(4));
      Btn yes = waiting.Add(new Btn("Approve")) , view = waiting.Add(new Btn("View only")), no = waiting.Add(new Btn("Deny"));
      no.Location = new Point(w - pad - no.Width, ry); view.Location = new Point(no.Left - UI.D(8) - view.Width, ry); yes.Location = new Point(view.Left - UI.D(8) - yes.Width, ry);
      yes.Primary = true;
      yes.Click += delegate { Approve(id, false); };
      view.Click += delegate { Approve(id, true); };
      no.Click += delegate { store.Deny(id); Later(); };
      ry += UI.D(64);
    }
    y += waiting.Height + UI.D(16);

    // approved devices
    ClearRows(approved, devHead);
    rows = Math.Max(1, devs.Count);
    approved.SetBounds(x, y, w, UI.D(64) + rows * UI.D(64));
    devHead.Location = new Point(pad, UI.D(20));
    ry = UI.D(48);
    if (devs.Count == 0) { Label none = approved.Add(UI.Wrap("No device is approved yet.", UI.Small, UI.Dim)); none.SetBounds(pad, ry + UI.D(4), w - 2 * pad, UI.D(24)); }
    DateTime now = DateTime.UtcNow;
    foreach (Device d in devs) {
      string id = d.Id; bool en = d.Enabled, vo = d.ViewOnly;
      Label name = approved.Add(UI.Label(d.Name, UI.Bold, en ? UI.Text : UI.Dim)); name.Location = new Point(pad, ry);
      Label sub = approved.Add(UI.Label((en ? (vo ? "view only" : "full control") : "disabled") + " · " + Ago(d, now), UI.Small, UI.Dim)); sub.Location = new Point(pad, ry + UI.D(24));
      Btn rm = approved.Add(new Btn("Remove")), rights = approved.Add(new Btn(vo ? "Allow control" : "View only")), on = approved.Add(new Btn(en ? "Disable" : "Enable"));
      rm.Location = new Point(w - pad - rm.Width, ry); rights.Location = new Point(rm.Left - UI.D(8) - rights.Width, ry); on.Location = new Point(rights.Left - UI.D(8) - on.Width, ry);
      on.Click += delegate { store.SetEnabled(id, !en); Later(); };
      rights.Click += delegate { store.SetViewOnly(id, !vo); Later(); };
      rm.Click += delegate {
        if (MessageBox.Show(FindForm(), "Remove " + d.Name + "? It will have to ask again and be approved here.", "Remove device", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) { store.Remove(id); Later(); }
      };
      ry += UI.D(64);
    }
    y += approved.Height + UI.D(24);
    AutoScrollMinSize = new Size(0, y);
    ResumeLayout();
  }

  static void ClearRows(Card c, Label keep) {
    for (int i = c.Controls.Count - 1; i >= 0; i--) { Control k = c.Controls[i]; if (k == keep) continue; c.Controls.RemoveAt(i); k.Dispose(); }
  }

  void Approve(string id, bool viewOnly) {
    Device d = store.Approve(id, viewOnly, DateTime.UtcNow);
    if (d == null) MessageBox.Show(FindForm(), "Couldn't approve: the request expired, or " + AccessStore.MaxDevices + " devices are already approved. Remove one first, or let the device ask again.", "Lamp Sync");
    Later();
  }
}
