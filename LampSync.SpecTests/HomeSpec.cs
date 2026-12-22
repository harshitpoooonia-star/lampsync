using System;
using System.Collections.Generic;
using Xunit;

// The home screen's four choices, on the laptop and over the phone API.
public class HomeSpec {
  static Dictionary<string, object> Mode(string m) { return new Dictionary<string, object> { { "mode", m } }; }

  [Fact] public void EachChoiceSetsTheStreamAndSendsOneCommand() {
    Hub hub = Make.Hub();
    using (FakeBoard b = new FakeBoard()) {
      b.Join(hub);
      hub.SyncOn = false;
      hub.Choose("screen");
      Assert.True(hub.SyncOn && !hub.MusicOn && !hub.Auto);
      Assert.True(b.WaitFor("/cmd?mode=sync&lamp=both&power=1"));
      Assert.Equal("screen", hub.Choice(Mode("sync")));
      hub.Choose("colour");
      Assert.True(!hub.MusicOn && !hub.Auto);
      Assert.True(b.WaitFor("/cmd?mode=colour&lamp=both&power=1"));
      Assert.Equal("colour", hub.Choice(Mode("colour")));
      Assert.Equal("colour", hub.Choice(Mode("party")));
    }
  }

  [Fact] public void AutoAndMusicAreToldApartAndTurningMusicOffLeavesScreen() {
    Hub hub = Make.Hub();
    hub.MusicOn = true; hub.Auto = true;
    Assert.Equal("auto", hub.Choice(Mode("sync")));
    hub.Auto = false;
    Assert.Equal("music", hub.Choice(Mode("sync")));
    hub.SetMusic(false);
    Assert.Equal("screen", hub.Choice(Mode("sync")));
    Assert.False(hub.Auto);
    hub.SyncOn = false;
    Assert.Equal("", hub.Choice(Mode("sync")));
    Assert.Equal("Screen sync is off", hub.Doing(Mode("sync")));
  }

  [Fact] public void TheChoiceIsKeptAndALaptopThatNeverStoredOneSaysSo() {
    Hub hub = Make.Hub();
    hub.ChoiceSaved = false;
    hub.LoadSettings();                 // nothing on disk yet
    Assert.False(hub.ChoiceSaved);
    hub.MusicOn = hub.Auto = true;
    hub.SaveSettings();
    hub.Auto = false;
    hub.LoadSettings();
    Assert.True(hub.ChoiceSaved && hub.Auto);
  }

  [Fact] public void ThePhoneMayChooseOnlyWithControlRights() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); hub.UseAccess(store);
    using (Phone p = new Phone(hub, store)) {
      string why;
      Device full = store.Approve(store.Request("Phone", "10.0.0.2", DateTime.UtcNow, out why).Id, false, DateTime.UtcNow);
      Device view = store.Approve(store.Request("Tablet", "10.0.0.3", DateTime.UtcNow, out why).Id, true, DateTime.UtcNow);
      Assert.Equal(401, p.Get("/api/choice?v=screen").Key);
      Assert.Equal(403, p.Get("/api/choice?v=colour", view.Token).Key);
      KeyValuePair<int, string> bad = p.Get("/api/choice?v=anything", full.Token);
      Assert.Contains("Bad choice", bad.Value);
      KeyValuePair<int, string> ok = p.Get("/api/choice?v=screen", full.Token);
      Assert.Equal(200, ok.Key);
      Assert.Equal("screen", Phone.Json(ok.Value)["choice"]);
    }
  }
}
