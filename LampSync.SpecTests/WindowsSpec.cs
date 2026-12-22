using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

// Checks for docs/spec/windows.md: the logic behind the pages that runs without opening a window, and source comparisons.
public class WindowsSpec {
  // The spec project has no WinForms reference, so window classes are looked up by name.
  static Type Page(string name) { return typeof(Lamp).Assembly.GetType(name, true); }
  const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
  static T Field<T>(Type t, string name) { return (T)t.GetField(name, Static).GetValue(null); }
  static string App { get { return Repo.Read("LampSync.cs"); } }

  [Fact] public void SignalStrengthWordsChangeAtTheThresholds() {
    for (int rssi = -127; rssi <= 0; rssi++)
      Assert.Equal(rssi >= -54 ? "Excellent" : rssi >= -66 ? "Good" : rssi >= -77 ? "Fair" : "Weak", UI.Signal(rssi));
  }

  [Fact] public void LastSeenTextFollowsTheAge() {
    DateTime now = new DateTime(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc);
    Func<double, string> ago = s => (string)Priv.CallStatic(Page("DevicesPage"), "Ago", new Device { LastSeen = now.AddSeconds(-s) }, now);
    Assert.Equal("never used", (string)Priv.CallStatic(Page("DevicesPage"), "Ago", new Device(), now));
    Assert.Equal("in use now", ago(59)); Assert.Equal("used 1 min ago", ago(60)); Assert.Equal("used 59 min ago", ago(3599));
    Assert.Equal("used 1 h ago", ago(3600)); Assert.Equal("used 23 h ago", ago(86399)); Assert.Equal("used 1 days ago", ago(86400)); Assert.Equal("used 9 days ago", ago(9.5 * 86400));
  }

  [Fact] public void TheLampsPageOffersEveryColourOnceAndFourEffects() {
    int[] order = Field<int[]>(Page("LampsPage"), "Order");
    Assert.Equal(Lamp.Shade.Keys.OrderBy(x => x), order.OrderBy(x => x)); Assert.Equal(16, order.Length);
    Assert.Equal(new[] { 11, 15, 19, 23 }, Field<int[]>(Page("LampsPage"), "Fx"));
    Assert.Equal(new[] { "Flash", "Strobe", "Fade", "Smooth" }, Field<string[]>(Page("LampsPage"), "FxNames"));
    Assert.Equal(new[] { "sync:Screen", "colour:Colour", "rainbow:Rainbow", "party:Party", "fx:Effects" }, Field<string[][]>(Page("LampsPage"), "Modes").Select(m => m[0] + ":" + m[1]));
  }

  [Fact] public void TheScreenPresetsAreTwoBoxesInsideTheScreen() {
    string[] names = Field<string[]>(Page("ScreenPage"), "PresetNames");
    RectangleF[][] boxes = Field<RectangleF[][]>(Page("ScreenPage"), "PresetBoxes");
    Assert.Equal(new[] { "Left | Right", "Outer edges", "Top | Bottom", "Centre" }, names); Assert.Equal(names.Length, boxes.Length);
    foreach (RectangleF[] pair in boxes) {
      Assert.Equal(2, pair.Length);
      foreach (RectangleF r in pair) Assert.True(r.Left >= 0 && r.Top >= 0 && r.Right <= 1.0001f && r.Bottom <= 1.0001f && r.Width >= 0.08f && r.Height >= 0.08f, r.ToString());
      Assert.False(RectangleF.Intersect(pair[0], pair[1]).Width > 0.001f && RectangleF.Intersect(pair[0], pair[1]).Height > 0.001f);
    }
  }

  [Fact] public void LampColoursAndTrayIconColoursComeFromTheLampTable() {
    Func<int, Color> icon = b => (Color)Priv.CallStatic(Page("TrayApp"), "IconColour", b);
    Assert.Equal(Color.FromArgb(90, 90, 90), icon(-2)); Assert.Equal(Color.FromArgb(25, 25, 25), icon(-1));
    foreach (var kv in Lamp.Shade) { Assert.Equal(kv.Value, icon(kv.Key)); Assert.Equal(kv.Value, UI.LampColour(kv.Key)); }
    Assert.Equal(UI.Line, UI.LampColour(99));
  }

  [Fact] public void SizesScaleWithTheDisplay() {
    float was = UI.Scale;
    try { UI.Scale = 1.5f; Assert.Equal(1590, UI.D(1060)); Assert.Equal(1080, UI.D(720)); UI.Scale = 1; Assert.Equal(980, UI.D(980)); }
    finally { UI.Scale = was; }
  }

  [Fact] public void TheSidebarListsSevenPagesAndTheBadgeGoesOnDevices() {
    string[] nav = Regex.Matches(Regex.Match(App, @"navNames = new\[\] \{([^}]*)\}").Groups[1].Value, "\"([^\"]+)\"").Cast<Match>().Select(m => m.Groups[1].Value).ToArray();
    Assert.Equal(new[] { "Lamps", "Screen area", "Music", "Voice & Sound", "Boards", "Devices", "Phone" }, nav);
    Assert.Equal("Devices", nav[5]); Assert.Contains("nav[5].Text = dn", App); Assert.Contains("Bring(); Show(5);", App);
  }

  [Fact] public void ButtonsSwitchesAndSlidersTakeKeys() {
    KnownGap.Reproduces("F-WIN-02", () => {
      foreach (Type t in new[] { Page("Btn"), Page("Toggle"), Page("Slider") })
        Assert.True(t.BaseType.Name == "ButtonBase" || t.BaseType.Name == "TrackBar" || t.BaseType.Name == "CheckBox" ||
          t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Any(m => m.Name == "OnKeyDown" || m.Name == "OnKeyUp" || m.Name == "OnKeyPress" || m.Name == "ProcessCmdKey" || m.Name == "ProcessDialogKey"), t.Name + " cannot be worked with the keyboard");
    });
  }

  [Fact] public void ColourDotsHaveANameForScreenReaders() {
    KnownGap.Reproduces("F-WIN-03", () => Assert.True(!App.Contains("new Btn(\"\") { Swatch") || App.Contains("AccessibleName"), "the colour dots are unnamed buttons"));
  }

  [Fact] public void HighContrastIsHonoured() {
    KnownGap.Reproduces("F-WIN-04", () => Assert.Matches("HighContrast|SystemColors", App + Repo.Read("Pages/DevicesPage.cs") + Repo.Read("Pages/ListenPage.cs")));
  }

  [Fact] public void TheBoardsPagePhonePageButtonWorksOnALockedBoard() {
    string ino = Repo.Read("firmware/lamp_hub/lamp_hub.ino");
    KnownGap.Reproduces("F-WIN-05", () => Assert.False(
      ino.Contains("acc.locked() && !setupMode ? LOCKED_PAGE : PAGE") && App.Contains("Process.Start(b.Url + \"/\")") && Make.Store().LockBoards,
      "boards are locked by default, and a locked board answers this button with its \"This lamp is locked\" page"));
  }

  // SETUP.md against the code. Each claim is its own case, so fixing one of them is noticed.
  [Theory]
  [InlineData("firmware")] [InlineData("folder")] [InlineData("secret")] [InlineData("approval")] [InlineData("steps")] [InlineData("recalibrate")] [InlineData("tests")]
  public void SetupGuideMatchesTheApp(string claim) {
    string setup = Repo.Read("SETUP.md"), ino = Repo.Read("firmware/lamp_hub/lamp_hub.ino");
    bool recalibrate = Repo.Read("web/index.html").Contains("Recalibrate");
    Assert.Contains("const int VERSION = 4;", ino); Assert.Equal(5, BrightnessSteps.Default);
    KnownGap.Reproduces("F-WIN-06", () => {
      if (claim == "firmware") Assert.DoesNotContain("lamp_hub v2", setup);
      else if (claim == "folder") Assert.DoesNotContain("Documents/Arduino", setup);
      else if (claim == "secret") Assert.False(ino.Contains("ota_secret.h.example") && setup.Contains("There is nothing to edit"));
      else if (claim == "approval") Assert.Contains("approve", setup.ToLowerInvariant());
      else if (claim == "steps") Assert.DoesNotContain("only 3 steps", setup);
      else if (claim == "recalibrate") Assert.True(recalibrate || !setup.Contains("Recalibrate on the phone page"));
      else Assert.DoesNotContain("(29 tests for the music layer)", setup);
    });
  }

  [Fact] public void TheExistingTestsBuildThePureListeningCode() {
    string csproj = Repo.Read("LampSync.Tests/LampSync.Tests.csproj");
    Assert.Contains(@"<Compile Include=""..\Listen\*.cs"" Exclude=""..\Listen\ListenEngine.cs""", csproj);
  }
}
