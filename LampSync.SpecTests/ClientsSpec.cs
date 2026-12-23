using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

// The phone web app, the board's page, the iPhone app and widget: what can be checked by comparing sources
// and by asking the real laptop server. The two pages themselves run in web/web_checks.js.
public class ClientsSpec {
  static readonly string Web = Repo.Read("web/index.html"), Page = Repo.Read("firmware/lamp_hub/page.h"), Ino = Repo.Read("firmware/lamp_hub/lamp_hub.ino"),
    Server = Repo.Read("Remote/RemoteServer.cs"), App = Repo.Read("ios/App/ContentView.swift"), Api = Repo.Read("ios/Shared/LampAPI.swift"),
    AppMain = Repo.Read("ios/App/LampSyncApp.swift"), Widget = Repo.Read("ios/Widget/LampWidget.swift"), Project = Repo.Read("ios/project.yml"),
    Voice = Repo.Read("Listen/VoiceCommands.cs");

  static string Cut(string text, string from, string to) {
    int a = text.IndexOf(from, StringComparison.Ordinal); KnownGap.Setup(a >= 0, "not found: " + from);
    int b = text.IndexOf(to, a + from.Length, StringComparison.Ordinal); KnownGap.Setup(b > a, "not found: " + to);
    return text.Substring(a + from.Length, b - a - from.Length);
  }
  static List<string> All(string text, string pattern) { return Regex.Matches(text.Replace("\r", ""), pattern).Cast<Match>().Select(m => m.Groups[1].Value).ToList(); }
  static List<int> Ints(string text, string pattern) { return All(text, pattern).Select(int.Parse).ToList(); }
  static List<string> Sorted(IEnumerable<string> s) { return s.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(); }

  // A real server, a real hub and a fake board, with one approved device.
  sealed class Laptop : IDisposable {
    public readonly Hub Hub = Make.Hub(); public readonly AccessStore Store = Make.Store(); public readonly FakeBoard Board; public readonly Phone Phone; public readonly Device Device;
    public Laptop(string boardState = null) {
      Hub.UseAccess(Store);
      Board = new FakeBoard(p => FakeBoard.Ok(p.StartsWith("/state") ? boardState ?? FakeBoard.OpenState : "ok"));
      Phone = new Phone(Hub, Store); Board.Join(Hub);
      string why; Device = Store.Approve(Store.Request("Phone", "10.0.0.2", DateTime.UtcNow, out why).Id, false, DateTime.UtcNow);
    }
    public KeyValuePair<int, string> Get(string path) { return Phone.Get(path, Device.Token); }
    public void Dispose() { Phone.Dispose(); Board.Dispose(); }
  }

  // ---------- the 15 hues and white, in six places ----------
  static readonly int[] Buttons = Lamp.HueButtons.Concat(new[] { Lamp.White }).ToArray();
  static string Hex(System.Drawing.Color c) { return string.Format("#{0:x2}{1:x2}{2:x2}", c.R, c.G, c.B); }
  static string IosColours() { return Cut(App.Replace("\r", ""), "private let colours: [(Int, Color)] = [", "\n\n"); }

  [Fact] public void SameButtonsInSameOrderEverywhere() {
    Assert.Equal(16, Buttons.Length);
    int white = int.Parse(Regex.Match(Ino, @"WHITE = (\d+)").Groups[1].Value);
    Assert.Equal(Buttons, Ints(Cut(Ino, "const int HUES[] = {", "}"), @"(\d+)").Concat(new[] { white }));
    Assert.Equal(Buttons, Ints(Cut(Page, "const ORDER=[", "]"), @"(\d+)"));
    Assert.Equal(Buttons, Ints(Cut(Page, "const SH={", "}"), @"(\d+):"));
    Assert.Equal(Buttons, Ints(Cut(Web, "const COLORS=[", "];"), @"\[(\d+),"));
    Assert.Equal(Buttons, Ints(IosColours(), @"\((\d+), "));
    Assert.Equal(Buttons, Ints(Cut(Voice, "ColourButtons = {", "}"), @"(\d+)"));
  }

  [Fact] public void WebColoursMatchTheLaptopAndVoiceNamesDifferOnlyByHyphen() {
    var web = Regex.Matches(Cut(Web, "const COLORS=[", "];"), @"\[(\d+),'(#\w+)','");
    Assert.Equal(16, web.Count);
    foreach (Match m in web) Assert.Equal(Hex(Lamp.Shade[int.Parse(m.Groups[1].Value)]), m.Groups[2].Value);
    Assert.Equal(Buttons.Select(b => Lamp.Name[b].Replace('-', ' ')), All(Cut(Voice, "ColourNames = {", "}"), "\"([^\"]+)\""));
    Assert.Equal(new[] { "red-orange" }, Lamp.Name.Values.Where(n => n.Contains("-")));
  }

  [Fact] public void BoardPageAndIphoneDrawTheirOwnShades() {
    var page = Regex.Matches(Cut(Page, "const SH={", "}"), @"(\d+):'(#\w+)'").Cast<Match>().ToDictionary(m => int.Parse(m.Groups[1].Value), m => m.Groups[2].Value);
    Assert.Equal(new[] { 7, 17 }, Buttons.Where(b => page[b] == Hex(Lamp.Shade[b])).OrderBy(x => x));
    var system = new List<int>();
    foreach (Match m in Regex.Matches(IosColours(), @"\((\d+), (?:\.(\w+)|Color\(red: ([\d.]+), green: ([\d.]+), blue: ([\d.]+)\))\)")) {
      int b = int.Parse(m.Groups[1].Value);
      if (m.Groups[2].Success) { system.Add(b); continue; }
      var want = Lamp.Shade[b]; int[] rgb = { want.R, want.G, want.B };
      for (int i = 0; i < 3; i++) Assert.True(Math.Abs(double.Parse(m.Groups[3 + i].Value, CultureInfo.InvariantCulture) - rgb[i] / 255.0) < 0.02, "button " + b);
    }
    Assert.Equal(new[] { 4, 12, 20, 5, 13, 6, 14, 22, 7 }, system);   // SwiftUI system colours, not the laptop's hex values
  }

  // ---------- paths and field names, read from both sides ----------
  static string SwitchList() { return "'pingpong'" + Cut(Web, "for(const k of['pingpong'", "]"); }
  static List<string> ServerPaths() { return Sorted(All(Server, "\"(/api/[a-z/]+)\"")); }
  static List<string> WebPaths() {
    return Sorted(All(Web, @"api\('(\w+)'").Concat(All(SwitchList(), @"'(\w+)'")).Select(c => "/api/" + c).Concat(All(Web, @"'(/api/[a-z][a-z/]*)[?']")));
  }
  static List<string> IosPaths() {
    var calls = All(App + Api + Widget, @"LampAPI\.call\(""(\w+)""").Concat(All(Api, @"try await call\(""(\w+)""")).Concat(All(App, @"row\(""[^\n]*, ""(\w+)""\)"));
    return Sorted(calls.Select(c => "/api/" + c));
  }

  [Fact] public void EveryPathAClientCallsIsOnTheServer() {
    Assert.Equal(new[] { "/api/choice", "/api/cmd", "/api/cover", "/api/pair", "/api/pair/status", "/api/pingpong", "/api/power", "/api/state" }, WebPaths());
    Assert.Equal(new[] { "/api/cmd", "/api/cover", "/api/music", "/api/pingpong", "/api/power", "/api/state", "/api/sync" }, IosPaths());
    Assert.Empty(WebPaths().Concat(IosPaths()).Except(ServerPaths()));
  }

  [Fact] public void EveryStateFieldAClientReadsIsSent() {
    using (var l = new Laptop()) {
      var json = Phone.Json(l.Get("/api/state").Value);
      var lamp = (Dictionary<string, object>)((object[])json["lamps"])[0];
      var web = Sorted(All(Web, @"\bS\.(\w+)").Concat(All(SwitchList(), @"'(\w+)'")));
      Assert.Empty(web.Except(json.Keys));
      Assert.Equal(Sorted(lamp.Keys), Sorted(All(Web, @"\b(?:l|a|b|cur)\.(name|on|power|colour\w*|level|found)\b")));
      var top = All(Cut(Api, "struct LampState: Codable, Hashable {", "var anyOn"), @"var (\w+):");
      var inner = All(Cut(Api, "struct LampInfo: Codable, Hashable {", "}"), @"var (\w+):");
      Assert.Equal(Sorted(json.Keys.Where(k => k != "fx" && k != "choice" && k != "doing" && k != "soundbar" && k != "speaker")), Sorted(top));   // the iPhone does not read these
      Assert.Equal(Sorted(lamp.Keys.Where(k => k != "found")), Sorted(inner));
    }
  }

  [Fact] public void EveryFieldTheBoardPageReadsIsSent() {
    var sent = All(Cut(Ino, "String netsJson(int n)", "// ---------- WiFi:") + Cut(Ino, "void handleScan()", "void handleWifi()") + Cut(Ino, "void handleWifiStatus()", "void handleState()"), @"\\""(\w+)\\"":");
    var read = Sorted(All(Page, @"\b(?:S|l|n|r|st)\.(ssid|rssi|lock|nets|result|setup|sync|names|steps|mode|fx|speed|lamps|shown|on|at|power|colour|level)\b"));
    Assert.True(read.Count >= 16, string.Join(",", read));
    Assert.Empty(read.Except(sent));
    Assert.Empty(Sorted(All(Page, @"\bS(?:\.lamps\[\w+\])?\.(\w+)")).Except(sent));
  }

  // ---------- the laptop side of what the clients rely on ----------
  [Fact] public void EveryCommandAClientCanFormIsAccepted() {
    var cmds = new List<string> { "mode=sync", "mode=colour", "mode=rainbow", "mode=party", "mode=fx", "fx=11", "fx=15", "fx=19", "fx=23" };
    foreach (string t in new[] { "a", "b", "both" }) {
      foreach (int c in Buttons) cmds.Add("lamp=" + t + "&c=" + c);
      for (int lv = 0; lv < 10; lv++) cmds.Add("lamp=" + t + "&lvl=" + lv);
      cmds.Add("lamp=" + t + "&power=0"); cmds.Add("lamp=" + t + "&power=1");
    }
    using (var l = new Laptop()) foreach (string q in cmds) Assert.True(l.Get("/api/cmd?q=" + Uri.EscapeDataString(q)).Key == 200, q);
  }

  [Fact] public void ServerServesTheWebAppAndItsIcons() {
    using (var l = new Laptop()) {
      Assert.Contains("id=\"p-lamps\"", l.Phone.Get("/").Value);
      Assert.Equal("Lamp Sync", Phone.Json(l.Phone.Get("/manifest.webmanifest").Value)["name"]);
      Assert.Equal(200, l.Phone.Get("/icon.png").Key);
    }
  }

  [Fact] public void StepsComeFromTheBoardThenTheLaptop() {
    Hub hub = Make.Hub(); var server = new RemoteServer(hub, Make.Store());
    Assert.Equal(5, server.State()["steps"]);   // no board yet: the laptop's own setting
    using (var b = new FakeBoard(p => FakeBoard.Ok(p.StartsWith("/state") ? FakeBoard.OpenState.Replace("\"steps\":5", "\"steps\":3") : "ok"))) {
      b.Join(hub);
      Assert.Equal(3, server.State()["steps"]);   // what the board says
      Assert.True(b.WaitFor("/cmd?steps=5"), "the laptop did not push its step count");
    }
  }

  [Fact] public void HostileLampNamesReachTheClientsUnchanged() {
    const string name = "<img src=x onerror=alert(document.cookie)> longer than a real board keeps";
    using (var l = new Laptop(FakeBoard.OpenState.Replace("\"Left\"", "\"" + name + "\""))) {
      var lamp = (Dictionary<string, object>)((object[])Phone.Json(l.Get("/api/state").Value)["lamps"])[0];
      Assert.Equal(name, lamp["name"]);
    }
  }

  [Fact] public void ModeSyncAloneTurnsScreenSyncOn() {
    using (var l = new Laptop()) {
      l.Hub.SyncOn = false;
      Assert.Equal(200, l.Get("/api/cmd?q=mode%3Dsync").Key);
      Assert.True(l.Hub.SyncOn);
      Assert.Equal(200, l.Get("/api/sync?on=1").Key);
      Assert.True(l.Hub.SyncOn);
    }
  }

  [Fact] public void DisabledAndViewOnlyAnswers() {
    using (var l = new Laptop()) {
      l.Store.SetViewOnly(l.Device.Id, true);
      Assert.Equal(200, l.Get("/api/state").Key);
      Assert.Equal(403, l.Get("/api/cmd?q=mode%3Dfx").Key);
      var power = l.Get("/api/power?on=1");
      Assert.Equal(403, power.Key); Assert.Contains("look but not control", power.Value);
      l.Store.SetEnabled(l.Device.Id, false);
      Assert.Equal(403, l.Get("/api/state").Key);
      l.Store.SetEnabled(l.Device.Id, true);
      Assert.Equal(200, l.Get("/api/state").Key);   // the same token works again
    }
  }

  // ---------- iPhone ----------
  [Fact] public void IosRequestShape() {
    Assert.Contains("c.path = \"/api/\\(call)\"", Api);
    Assert.Contains("URLQueryItem(name: \"k\", value: Pairing.key)", Api);
    Assert.Contains("req.timeoutInterval = 4", Api);
    using (var l = new Laptop()) Assert.Equal(200, l.Phone.Get("/api/state?k=" + l.Device.Token).Key);
  }

  [Fact] public void IosKeepsTheKeyInTheAppGroupBothTargetsDeclare() {
    string group = Regex.Match(Api, "static let group = \"([^\"]+)\"").Groups[1].Value;
    Assert.Equal(new[] { group, group }, All(Project, @"com\.apple\.security\.application-groups: \[([^\]]+)\]"));
    Assert.Contains("UserDefaults(suiteName: group)", Api);
    Assert.Contains("defaults.set(k, forKey: \"key\")", Api);
    Assert.Equal(2, All(Project, @"(NSAllowsLocalNetworking: true)").Count);
    Assert.Contains("NSLocalNetworkUsageDescription:", Project);
    Assert.Equal(new[] { "[App, Shared]", "[Widget, Shared]" }, All(Project, @"sources: (\[[^\]]+\])"));
    Assert.Contains("dependencies: [{ target: LampWidget }]", Project);
  }

  [Fact] public void IosScreensAreWiredAsSpecified() {
    Assert.Equal(new[] { "Lamps", "Sync", "PC" }, All(App, @"Tab\(""(\w+)"""));
    Assert.Contains("try? await Task.sleep(for: .seconds(1.5))", App);
    Assert.Equal(new[] { "sync", "colour", "rainbow", "party", "fx" }, All(Cut(App, "Picker(\"Mode\"", ".pickerStyle(.menu)"), @"tag\(""(\w+)""\)"));
    Assert.Equal(new[] { "sync", "music", "pingpong", "cover" }, All(App, @"row\(""[^\n]*, ""(\w+)""\)"));
  }

  [Fact] public void IosWidgetIsWiredAsSpecified() {
    Assert.Contains(".supportedFamilies([.systemSmall, .systemMedium, .accessoryCircular])", Widget);
    Assert.Contains("addingTimeInterval(5 * 60)", Widget);
    Assert.Contains("LampAPI.call(\"power\", [\"on\": on ? \"1\" : \"0\"])", Cut(Widget, "struct PowerIntent", "struct MusicIntent"));
    Assert.Contains("LampAPI.call(\"music\", [\"on\": on ? \"1\" : \"0\"])", Cut(Widget, "struct MusicIntent", "struct LampWidgetView"));
    Assert.Contains("if family != .systemSmall {", Widget);
  }

  [Fact] public void IosCanPairWithTheLaptopsLink() {
    var link = new Uri(new RemoteServer(Make.Hub(), Make.Store()).Link("192.168.1.20"));
    KnownGap.Reproduces("F-IOS-01", () => {
      bool needsKey = Api.Contains("$0.name == \"k\""), asks = (Api + App + AppMain).Contains("/api/pair") || (Api + App).Contains("call(\"pair");
      Assert.True(!needsKey || link.Query.Contains("k=") || asks, "the app wants ?k= in " + link + " and never calls /api/pair");
    });
  }

  [Fact] public void IosExtensionBundleIdSitsUnderTheApps() {
    // XcodeGen: a target without PRODUCT_BUNDLE_IDENTIFIER gets bundleIdPrefix + "." + target name
    string prefix = Regex.Match(Project, @"bundleIdPrefix: (\S+)").Groups[1].Value;
    Func<string, string> id = type => {
      var target = Regex.Match(Project.Replace("\r", ""), @"\n  (\w+):\n    type: " + type + @"\n((?:    .*\n)*)");
      KnownGap.Setup(prefix.Length > 0 && target.Success, "no " + type + " target in project.yml");
      var own = Regex.Match(target.Groups[2].Value, @"PRODUCT_BUNDLE_IDENTIFIER: ([\w.-]+)");
      return own.Success ? own.Groups[1].Value : prefix + "." + target.Groups[1].Value;
    };
    string app = id("application"), ext = id("app-extension");
    KnownGap.Reproduces("F-IOS-02", () => Assert.True(ext.StartsWith(app + "."), ext + " is not under " + app));
  }

  [Fact] public void IosModePickerTurnsScreenSyncOn() {
    string picker = Cut(App, "Picker(\"Mode\"", ".pickerStyle(.menu)");
    KnownGap.Reproduces("F-IOS-03", () => Assert.True(picker.Contains("toggle(\"sync\"") || picker.Contains("call(\"sync\""), "Screen only sends mode=sync"));
  }

  [Fact] public void IosBrightnessShowsTheChosenLamp() {
    string level = Regex.Match(App, @"BrightnessSlider\(steps: s\.steps, level: (.*?), disabled:").Groups[1].Value;
    KnownGap.Setup(level.Length > 0, "brightness slider not found");
    KnownGap.Reproduces("F-IOS-04", () => Assert.True(level.Contains("target"), "the slider always shows " + level));
  }

  [Fact] public void IosTellsARefusalFromABadKey() {
    string call = Cut(Api, "static func call(", "static func command(");
    KnownGap.Reproduces("F-IOS-05", () => Assert.True(call.Contains("403"), "403 and 400 are reported as a rejected key"));
  }

  [Fact] public void UnpairedWidgetSaysSo() {
    string provider = Cut(Widget, "struct Provider", "struct PowerIntent");
    KnownGap.Reproduces("F-IOS-06", () => Assert.True(provider.Contains("notPaired") || provider.Contains("isPaired"), "an unpaired widget is marked unreachable"));
  }

  [Fact] public void LampsyncLinksOpenTheApp() {
    Assert.Contains("\"lampsync://\"", AppMain);
    KnownGap.Reproduces("F-IOS-07", () => Assert.True(Project.Contains("CFBundleURLSchemes"), "no URL scheme is registered"));
  }
}
