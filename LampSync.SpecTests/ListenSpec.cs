using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using Xunit;

// Checks for docs/spec/listen.md.
public class ListenSpec {
  // Mono ships no System.Speech, so ListenEngine could not even load. Stand in the few types it touches when no recogniser
  // is running. On Windows the real assembly loads first and this is never asked for.
  static Assembly speech;
  static ListenSpec() {
    AppDomain.CurrentDomain.AssemblyResolve += (o, a) => !a.Name.StartsWith("System.Speech,") ? null : speech ?? (speech = SpeechStandIn());
  }
  static Assembly SpeechStandIn() {
    AssemblyBuilder asm = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("System.Speech"), AssemblyBuilderAccess.Run);
    ModuleBuilder m = asm.DefineDynamicModule("System.Speech");
    Func<string, Type, TypeBuilder> type = (n, parent) => m.DefineType("System.Speech.Recognition." + n, TypeAttributes.Public, parent);
    Action<TypeBuilder, string, Type> property = (t, name, of) => {
      FieldBuilder f = t.DefineField(name + "Value", of, FieldAttributes.Public);
      ILGenerator il = t.DefineMethod("get_" + name, MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName, of, Type.EmptyTypes).GetILGenerator();
      il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, f); il.Emit(OpCodes.Ret);
    };
    type("SpeechRecognitionEngine", typeof(object)).CreateType();
    TypeBuilder phrase = type("RecognizedPhrase", typeof(object));
    property(phrase, "Text", typeof(string)); property(phrase, "Confidence", typeof(float));
    Type result = type("RecognitionResult", phrase.CreateType()).CreateType();
    TypeBuilder args = type("RecognitionEventArgs", typeof(EventArgs));
    property(args, "Result", result);
    type("SpeechRecognizedEventArgs", args.CreateType()).CreateType();
    return asm;
  }

  // Hands the engine one recognised phrase. False on Windows, where the real event classes cannot be built by hand.
  static bool Hear(ListenEngine e, string text, float confidence) {
    MethodInfo handler = typeof(ListenEngine).GetMethod("OnRecognized", BindingFlags.Instance | BindingFlags.NonPublic);
    Type argsType = handler.GetParameters()[1].ParameterType;
    if (speech == null) return false;
    object args = FormatterServices.GetUninitializedObject(argsType);
    Type resultType = argsType.BaseType.GetField("ResultValue").FieldType;
    object result = FormatterServices.GetUninitializedObject(resultType);
    resultType.BaseType.GetField("TextValue").SetValue(result, text);
    resultType.BaseType.GetField("ConfidenceValue").SetValue(result, confidence);
    argsType.BaseType.GetField("ResultValue").SetValue(args, result);
    handler.Invoke(e, new[] { null, args });
    return true;
  }

  static string[] Source(params string[] files) { return files.Select(f => Repo.Read(f)).ToArray(); }

  // ---- voice phrases ----
  static string Neutral(Random r) {   // a lamp name that says neither "left" nor "right"
    while (true) {
      string n = new string(Enumerable.Range(0, r.Next(1, 9)).Select(_ => "abcdefghijklmnopqrstuvwxyz "[r.Next(27)]).ToArray());
      if (!n.Contains("left") && !n.Contains("right")) return n;
    }
  }

  // What a phrase asks for, worked out from the words and the app's colour table, not from the parser.
  static string Expected(string phrase, string[] names) {
    string p = " " + phrase + " ";
    if (p.Contains(" party ")) return "mode=party";
    if (p.Contains(" rainbow ")) return "mode=rainbow";
    if (p.Contains(" screen ")) return "mode=sync&lamp=both&power=1";
    int lamp = 2;
    foreach (var side in new[] { new { Word = "left", Own = 0 }, new { Word = "right", Own = 1 } })
      if (p.Contains(" " + side.Word + " ")) {
        int named = Array.FindIndex(names, n => n.ToLowerInvariant() == side.Word);
        lamp = named >= 0 ? named : side.Own;
      }
    if (p.Contains(" brighter ") || p.Contains(" up ")) return "level+1 lamp" + lamp;
    if (p.Contains(" dimmer ") || p.Contains(" down ")) return "level-1 lamp" + lamp;
    string who = "lamp=" + (lamp == 2 ? "both" : lamp == 0 ? "a" : "b");
    var colour = Lamp.Name.Where(kv => p.EndsWith(" " + kv.Value.Replace('-', ' ') + " ")).OrderByDescending(kv => kv.Value.Length).FirstOrDefault();
    if (colour.Value != null) return who + "&c=" + colour.Key;
    return who + "&power=" + (p.Contains(" on ") ? 1 : 0);
  }

  [Fact] public void EveryPhraseActsOnTheLampAndColourItNames() {
    const int Seed = 5101, Iterations = 100;
    Random r = new Random(Seed); string[] phrases = VoiceCommands.Phrases();
    for (int i = 0; i < Iterations; i++) {
      string[][] pairs = { new[] { Neutral(r), Neutral(r) }, new[] { "Left", "Right" }, new[] { "Right", "Left" }, new[] { "Left", Neutral(r) }, new[] { Neutral(r), "Right" } };
      string[] names = pairs[r.Next(pairs.Length)];
      foreach (string p in phrases) {
        VoiceCommand c = VoiceCommands.Parse(p, names);
        string got = c == null ? "nothing" : c.Query ?? "level" + (c.LevelDelta > 0 ? "+1" : "-1") + " lamp" + c.Lamp;
        Assert.True(Expected(p, names) == got, "seed " + Seed + " iteration " + i + " names [" + names[0] + "|" + names[1] + "] phrase \"" + p + "\": wanted " + Expected(p, names) + ", got " + got);
      }
    }
  }

  [Fact] public void EveryColourNameIsAPhraseAndEveryLampColourCanBeSaid() {
    foreach (var kv in Lamp.Name) Assert.Contains("make it " + kv.Value.Replace('-', ' '), VoiceCommands.Phrases());
    Assert.Equal(Lamp.HueButtons.Length + 1, Lamp.Name.Count);
  }

  [Fact] public void WithoutACarrierWordNothingSwitchesOrColours() {
    const int Seed = 5102, Iterations = 10000;
    string[] words = ("the a it turn on off is was left right red orange amber yellow green cyan blue azure purple violet pink white spring sky light-hearted " +
      "set to make my your please now all up and of in that this go stop brighter dimmer").Split(' ');
    Random r = new Random(Seed); int checkedCount = 0;
    for (int i = 0; i < Iterations; i++) {
      string s = string.Join(" ", Enumerable.Range(0, r.Next(1, 7)).Select(_ => words[r.Next(words.Length)]).ToArray()).Replace("light-hearted", "lighthearted");
      if ((" " + s + " ").Contains(" make it ")) continue;   // "make it <colour>" is the one carrier without a lamp word
      checkedCount++;
      VoiceCommand c = VoiceCommands.Parse(s, new[] { "Left", "Right" });
      Assert.True(c == null || c.Query == null || (!c.Query.Contains("power=") && !c.Query.Contains("c=")), "seed " + Seed + " iteration " + i + ": \"" + s + "\" gave " + (c == null ? "" : c.Query));
    }
    Assert.True(checkedCount > Iterations / 2);
  }

  [Theory]
  [InlineData("right lamp off", "Bright", "Desk", "lamp=b&power=0")]
  [InlineData("left lamp off", "Desk", "Leftover", "lamp=a&power=0")]
  [InlineData("right lamp off", "Copyright", "Desk", "lamp=b&power=0")]
  public void ASideWordInsideALongerNameDoesNotCount(string said, string a, string b, string wanted) {
    KnownGap.Reproduces("F-LIS-01", () => Assert.Equal(wanted, VoiceCommands.Parse(said, new[] { a, b }).Query));
  }

  [Theory]
  [InlineData("Desk", "Left")]     // "left" is lamp b by name, and "right" falls back to lamp b too
  [InlineData("Right", "Shelf")]   // "right" is lamp a by name, and "left" falls back to lamp a too
  [InlineData("Left", "Left")]
  public void LeftAndRightReachDifferentLamps(string a, string b) {
    string[] names = { a, b };
    Action wanted = () => Assert.NotEqual(VoiceCommands.Parse("left lamp off", names).Query, VoiceCommands.Parse("right lamp off", names).Query);
    if (a == b) wanted();   // two equal names still split: "left" takes the first, "right" falls back to the second
    else KnownGap.Reproduces("F-LIS-02", wanted);
  }

  [Fact] public void VoiceScreenSyncStartsTheScreenStream() {
    Hub hub = Make.Hub(); hub.SyncOn = false;
    using (FakeBoard b = new FakeBoard()) using (ListenEngine e = new ListenEngine(hub)) {
      b.Join(hub);
      if (!Hear(e, "screen sync", 0.9f)) return;
      Assert.True(b.WaitFor("/cmd?mode=sync&lamp=both&power=1"));
      KnownGap.Reproduces("F-LIS-03", () => Assert.True(hub.SyncOn, "the board is in Screen mode but the screen stream is still off"));
    }
  }

  [Fact] public void OnlyAConfidentResultActs() {
    Hub hub = Make.Hub();
    using (FakeBoard b = new FakeBoard()) using (ListenEngine e = new ListenEngine(hub)) {
      b.Join(hub);
      if (!Hear(e, "lights off", 0.81f)) return;
      Assert.Equal("", e.Heard); Thread.Sleep(200); Assert.Empty(b.Seen("/cmd"));
      Hear(e, "lights off", 0.82f);
      Assert.True(b.WaitFor("/cmd?lamp=both&power=0")); Assert.Equal("Heard \"lights off\"", e.Heard);
    }
  }

  [Theory]
  [InlineData("brighter", "lamp=a&lvl=3", "lamp=b&lvl=2")]   // the board in OpenState has lamp a at level 2 and b at 1, of 5 steps
  [InlineData("left lamp dimmer", "lamp=a&lvl=1", null)]
  public void ABrightnessPhraseMovesEachLampOneStep(string said, string first, string second) {
    Hub hub = Make.Hub(); Priv.Set(hub, "Steps", 5);
    using (FakeBoard b = new FakeBoard()) using (ListenEngine e = new ListenEngine(hub)) {
      b.Join(hub);
      if (!Hear(e, said, 0.9f)) return;
      Assert.True(b.WaitFor("/cmd?" + first));
      if (second != null) Assert.True(b.WaitFor("/cmd?" + second));
      else { Thread.Sleep(200); Assert.Empty(b.Seen("/cmd?lamp=b")); }
    }
  }

  [Fact] public void BrightnessPhrasesDoNothingInScreenMode() {
    Hub hub = Make.Hub(); string sync = FakeBoard.OpenState.Replace("\"mode\":\"colour\"", "\"mode\":\"sync\"");
    using (FakeBoard b = new FakeBoard(p => FakeBoard.Ok(p.StartsWith("/state") ? sync : "ok"))) using (ListenEngine e = new ListenEngine(hub)) {
      b.Join(hub);
      if (!Hear(e, "brighter", 0.9f)) return;
      Assert.EndsWith(": brightness follows the screen in Screen mode", e.Heard); Thread.Sleep(200); Assert.Empty(b.Seen("/cmd"));
    }
  }

  [Fact] public void ABrightnessPhraseWithNoBoardSaysSo() {
    using (ListenEngine e = new ListenEngine(Make.Hub())) if (Hear(e, "dimmer", 0.9f)) Assert.Equal("Heard \"dimmer\": no board answered", e.Heard);
  }

  // ---- loud sounds ----
  static float Level(Random r) {
    int k = r.Next(12);
    return k == 0 ? float.NaN : k == 1 ? float.PositiveInfinity : k == 2 ? float.NegativeInfinity : k == 3 ? 0f
      : k == 4 ? (float)r.NextDouble() : k == 5 ? (float)(r.NextDouble() * 0.012) : (float)(0.001 + r.NextDouble() * 0.004);
  }

  [Fact] public void LoudDetectorKeepsItsCooldownAndMinimumAndRecovers() {
    const int Seed = 5103, Iterations = 300;
    Random r = new Random(Seed); int trips = 0;
    double min = Math.Pow(10, -38 / 20.0);
    for (int i = 0; i < Iterations; i++) {
      LoudDetector d = new LoudDetector { MarginDb = LoudDetector.MarginFor(r.Next(0, 101)) };
      double t = 0, last = -100;
      for (int k = 0; k < 600; k++) {
        float rms = Level(r); double s = r.Next(20) == 0 ? 0 : 0.01 + r.NextDouble() * 0.05; t += s;
        if (!d.Feed(rms, s)) continue;
        string at = "seed " + Seed + " iteration " + i + " block " + k + " rms " + rms + " at " + t;
        Assert.True(rms >= min - 1e-6, "tripped below -38 dBFS: " + at);
        Assert.True(t - last >= 1.5 - 1e-9, "tripped inside the cooldown: " + at);
        last = t; trips++;
      }
      for (int k = 0; k < 500; k++) d.Feed(0.003f, 0.02);   // 10 s of quiet
      Assert.True(d.Feed(0.9f, 0.02), "seed " + Seed + " iteration " + i + ": a clap after the noise did not trip");
    }
    Assert.True(trips > 100, "the random streams must actually trip the detector: " + trips);
  }

  static List<int> Trips(LoudDetector d, int seed) {
    Random r = new Random(seed); List<int> l = new List<int>();
    for (int k = 0; k < 3000; k++) d.Feed(0.003f, 0.0213);   // 60 s of quiet, so both detectors know the same room
    for (int k = 0; k < 2000; k++) if (d.Feed(r.Next(40) == 0 ? 0.5f : 0.003f, 0.0213)) l.Add(k);   // 0.0213 s: no block lands exactly on the 0.6 s or 1.5 s edges
    return l;
  }

  [Fact] public void LoudDetectorBehavesTheSameAfterALongRun() {
    const int Seed = 5104, Iterations = 20;
    for (int i = 0; i < Iterations; i++) {
      Random r = new Random(Seed + i); LoudDetector old = new LoudDetector();
      for (int k = 0; k < 50000; k++) old.Feed(0.2f + (float)r.NextDouble() * 0.3f, 0.02);   // 1,000 s of loud room
      List<int> fresh = Trips(new LoudDetector(), Seed + i);
      Assert.True(fresh.Count > 0 && fresh.SequenceEqual(Trips(old, Seed + i)), "seed " + Seed + " iteration " + i);
    }
  }

  [Fact] public void LoudDetectorStillTripsAfterTwoBillionBlocks() {
    KnownGap.Reproduces("F-LIS-05", () => {
      LoudDetector d = new LoudDetector(), control = new LoudDetector();
      Priv.Set(d, "filled", int.MaxValue);   // 2^31 blocks: months of continuous listening
      for (int k = 0; k < 200; k++) { d.Feed(0.003f, 0.02); control.Feed(0.003f, 0.02); }
      KnownGap.Setup(control.Feed(0.5f, 0.02), "a young detector hears this clap");
      Assert.True(d.Feed(0.5f, 0.02), "clap ignored");
    });
  }

  [Fact] public void SensitivityMapsToAMarginBetween34And8Decibels() {
    Assert.Equal(34, LoudDetector.MarginFor(0), 6); Assert.Equal(21, LoudDetector.MarginFor(50), 6); Assert.Equal(8, LoudDetector.MarginFor(100), 6);
    Assert.Equal(34, LoudDetector.MarginFor(-5), 6); Assert.Equal(8, LoudDetector.MarginFor(500), 6);
  }

  // ---- what a loud sound does ----
  [Fact] public void AClapHeardByTheEngineSwitchesTheLampsOff() {
    Hub hub = Make.Hub(); hub.LoudOn = true; hub.LoudToggle = true; hub.LoudSens = 50;
    using (FakeBoard b = new FakeBoard()) using (ListenEngine e = new ListenEngine(hub)) {
      b.Join(hub);
      float[] quiet = Enumerable.Repeat(0.003f, 960).ToArray(), clap = Enumerable.Repeat(0.5f, 960).ToArray();
      for (int i = 0; i < 100; i++) Priv.Call(e, "OnBlock", quiet, 960, 48000);
      Priv.Call(e, "OnBlock", clap, 960, 48000);
      Assert.True(b.WaitFor("/cmd?lamp=both&power=0"), "lamps are on, so a clap turns them off");
      Assert.Equal("Loud sound: lights off", e.Heard);
    }
  }

  [Fact] public void ALoudSoundTurnsDarkLampsOn() {
    Hub hub = Make.Hub(); hub.LoudToggle = true;
    string off = FakeBoard.OpenState.Replace("\"power\":true", "\"power\":false");
    using (FakeBoard b = new FakeBoard(p => FakeBoard.Ok(p.StartsWith("/state") ? off : "ok"))) using (ListenEngine e = new ListenEngine(hub)) {
      b.Join(hub);
      Priv.Call(e, "OnLoud");
      Assert.True(b.WaitFor("/cmd?lamp=both&power=1"));
    }
  }

  [Fact] public void RandomColourNeverRepeatsAndIsAlwaysAHue() {
    const int Iterations = 2000;
    Hub hub = Make.Hub(); hub.LoudToggle = false;
    using (ListenEngine e = new ListenEngine(hub)) {
      Priv.Set(e, "rnd", new Random(5105));
      int last = -1;
      for (int i = 0; i < Iterations; i++) {
        Priv.Call(e, "OnLoud");
        int now = (int)Priv.Get(e, "lastColour");
        Assert.True(now != last && Lamp.HueButtons.Contains(now), "seed 5105 iteration " + i + ": " + last + " then " + now);
        Assert.Equal("Loud sound: " + Lamp.NameOf(now), e.Heard);
        last = now;
      }
    }
  }

  [Fact] public void ALoudSoundWithinTwoSecondsOfACommandIsIgnored() {
    Hub hub = Make.Hub();
    using (ListenEngine e = new ListenEngine(hub)) {
      Priv.Set(e, "lastVoice", DateTime.Now.AddSeconds(-1)); Priv.Call(e, "OnLoud"); Assert.Equal("", e.Heard);
      Priv.Set(e, "lastVoice", DateTime.Now.AddSeconds(-3)); Priv.Call(e, "OnLoud"); Assert.NotEqual("", e.Heard);
    }
  }

  // ---- level meter ----
  [Fact] public void TheLevelStaysBetweenZeroAndOne() {
    const int Seed = 5106, Iterations = 3000;
    Random r = new Random(Seed);
    using (ListenEngine e = new ListenEngine(Make.Hub())) {
      float[] x = new float[64];
      for (int i = 0; i < Iterations; i++) {
        double scale = r.Next(10) == 0 ? 1e20 : r.Next(10) == 0 ? double.PositiveInfinity : 2;
        for (int k = 0; k < x.Length; k++) x[k] = (float)((r.NextDouble() + 0.001) * (r.Next(2) == 0 ? -1 : 1) * scale);
        Priv.Call(e, "OnBlock", x, r.Next(0, x.Length + 1), r.Next(2) == 0 ? 0 : 48000);
        Assert.True(e.Level >= 0 && e.Level <= 1, "seed " + Seed + " iteration " + i + " level " + e.Level);
      }
    }
  }

  [Fact] public void OneNaNSampleDoesNotPoisonTheLevel() {
    KnownGap.Reproduces("F-LIS-04", () => {
      using (ListenEngine e = new ListenEngine(Make.Hub())) {
        Priv.Call(e, "OnBlock", new[] { float.NaN }, 1, 48000);
        for (int i = 0; i < 100; i++) Priv.Call(e, "OnBlock", new float[480], 480, 48000);
        Assert.True(e.Level >= 0 && e.Level <= 1, "level is " + e.Level);
      }
    });
  }

  // ---- microphone to recogniser ----
  static float[] Noise(Random r, int n) {
    float[] x = new float[n];
    for (int i = 0; i < n; i++) x[i] = r.Next(50) == 0 ? (r.Next(2) == 0 ? float.NaN : float.PositiveInfinity) : (float)(r.NextDouble() * 4 - 2);
    return x;
  }

  [Fact] public void ResamplerLengthFollowsTheRateAndChunkingChangesNothing() {
    const int Seed = 5107, Iterations = 200;
    Random r = new Random(Seed);
    for (int i = 0; i < Iterations; i++) {
      int rate = i % 3 == 0 ? new[] { 16000, 44100, 48000, 96000 }[r.Next(4)] : r.Next(16000, 192001), n = r.Next(1, 20000);
      string at = "seed " + Seed + " iteration " + i + " rate " + rate + " samples " + n;
      float[] x = Noise(r, n), clean = x.Select(v => float.IsNaN(v) || float.IsInfinity(v) ? 0 : v).ToArray();
      short[] whole = new short[n + 16]; int m = new Resampler16k().Feed(x, n, rate, whole);
      Assert.True(m == (int)((long)n * 16000 / rate), "length " + m + ": " + at);
      List<short> parts = new List<short>(); Resampler16k rs = new Resampler16k(); short[] o = new short[n + 16];
      for (int done = 0; done < n;) {
        int c = Math.Min(n - done, r.Next(1, 700)); float[] piece = new float[c]; Array.Copy(x, done, piece, 0, c);
        int got = rs.Feed(piece, c, rate, o); parts.AddRange(o.Take(got)); done += c;
      }
      Assert.True(parts.SequenceEqual(whole.Take(m)), "chunked differs: " + at);
      short[] c2 = new short[n + 16]; new Resampler16k().Feed(clean, n, rate, c2);
      Assert.True(c2.SequenceEqual(whole), "a NaN or infinite sample must count as silence: " + at);
    }
  }

  [Fact] public void ResamplerGivesSixteenThousandASecondBelow16kHzToo() {
    KnownGap.Reproduces("F-LIS-06", () => Assert.InRange(new Resampler16k().Feed(new float[8000], 8000, 8000, new short[40000]), 15999, 16001));
  }

  [Fact] public void PipeKeepsOrderWithASlowReader() {
    const int Seed = 5108, Iterations = 20;
    for (int i = 0; i < Iterations; i++) {
      Random r = new Random(Seed + i), rr = new Random(Seed - i);
      PcmPipe p = new PcmPipe(1 << 16); const int Total = 4000; List<byte> got = new List<byte>();
      Thread t = new Thread(() => {
        byte[] b = new byte[512]; int n, reads = 0;
        while ((n = p.Read(b, 0, rr.Next(1, b.Length))) > 0) { got.AddRange(b.Take(n)); if (++reads % 8 == 0) Thread.Sleep(1); }
      });
      t.Start();
      for (int done = 0; done < Total;) {
        int c = Math.Min(Total - done, r.Next(1, 200));
        p.Write(Enumerable.Range(done, c).Select(v => (short)(v - 2000)).ToArray(), c); done += c;
      }
      p.Close();
      Assert.True(t.Join(3000), "reader not woken by Close, seed " + (Seed + i));
      Assert.True(got.SequenceEqual(Enumerable.Range(0, Total).SelectMany(v => BitConverter.GetBytes((short)(v - 2000)))), "bytes lost or reordered, seed " + (Seed + i));
    }
  }

  [Fact] public void PipeOverflowDropsTheOldestWholeSamples() {
    const int Seed = 5109, Iterations = 2000;
    Random r = new Random(Seed);
    for (int i = 0; i < Iterations; i++) {
      int cap = r.Next(1, 40) * 2; PcmPipe p = new PcmPipe(cap);
      List<short> waiting = new List<short>(); short next = 0; byte[] b = new byte[128];
      for (int step = 0; step < 20; step++) {
        if (r.Next(3) > 0 || waiting.Count == 0) {
          short[] s = new short[r.Next(1, 30)]; for (int k = 0; k < s.Length; k++) s[k] = (short)(next++ * 251);
          p.Write(s, s.Length); waiting.AddRange(s);
          if (waiting.Count > cap / 2) waiting.RemoveRange(0, waiting.Count - cap / 2);   // the rule: the newest samples survive
        } else {
          int size = r.Next(1, 40) * 2, n = p.Read(b, 0, size), take = Math.Min(size / 2, waiting.Count);
          string at = "seed " + Seed + " iteration " + i + " step " + step + " capacity " + cap;
          Assert.True(n == take * 2, "read " + n + " wanted " + take * 2 + ": " + at);
          for (int k = 0; k < take; k++) Assert.True(BitConverter.ToInt16(b, k * 2) == waiting[k], "sample " + k + ": " + at);
          waiting.RemoveRange(0, take);
        }
      }
    }
  }

  [Fact] public void CloseAlwaysWakesABlockedReader() {
    const int Iterations = 200;
    for (int i = 0; i < Iterations; i++) {
      PcmPipe p = new PcmPipe(32); int got = -1;
      Thread t = new Thread(() => got = p.Read(new byte[8], 0, 8)) { IsBackground = true }; t.Start();
      if (i % 2 == 0) Thread.Yield();
      p.Close();
      Assert.True(t.Join(2000) && got == 0, "iteration " + i);
      p.Write(new short[] { 1 }, 1); Assert.Equal(0, p.Read(new byte[8], 0, 8));
    }
  }

  [Fact] public void TheEngineFeedsTheRecogniserSixteenKilohertzMono() {
    using (ListenEngine e = new ListenEngine(Make.Hub())) {
      PcmPipe p = new PcmPipe(4096); Priv.Set(e, "pipe", p);
      Priv.Call(e, "OnBlock", Enumerable.Repeat(0.5f, 480).ToArray(), 480, 48000);
      byte[] b = new byte[4096]; Assert.Equal(320, p.Read(b, 0, b.Length));
      Assert.InRange((int)BitConverter.ToInt16(b, 0), 16382, 16384);
      Priv.Set(e, "pipe", null);
    }
  }

  [Fact] public void ARandomSetOfMicrophonesNeverYieldsABluetoothOne() {
    const int Seed = 5110, Iterations = 2000;
    Random r = new Random(Seed);
    for (int i = 0; i < Iterations; i++) {
      List<MicInfo> all = Enumerable.Range(0, r.Next(0, 6)).Select(k => new MicInfo { Id = "m" + k, Bluetooth = r.Next(2) == 0, IsDefault = r.Next(3) == 0 }).ToList();
      string saved = "m" + r.Next(6); bool any = all.Any(m => !m.Bluetooth);
      foreach (MicInfo m in new[] { Mics.Pick(all, saved), Mics.Next(all, saved) })
        Assert.True(any ? m != null && !m.Bluetooth : m == null, "seed " + Seed + " iteration " + i);
      MicInfo s = all.Find(m => m.Id == saved && !m.Bluetooth);
      if (s != null) Assert.Same(s, Mics.Pick(all, saved));
    }
  }

  // ---- switching on and off, and what the page shows ----
  [Fact] public void NothingIsCreatedWhileBothAreOff() {
    Hub hub = Make.Hub(); hub.ApplyListen();
    Assert.Null(hub.Ears);
  }

  [Fact] public void ListeningSettingsAreOffByDefaultAndSaved() {
    Hub fresh = Make.Hub(); Hub h = new Hub(); Priv.Set(h, "settingsPath", Priv.Get(fresh, "settingsPath"));
    Priv.Set(h, "VoiceOn", false);
    fresh.VoiceOn = true; fresh.LoudOn = true; fresh.LoudToggle = false; fresh.LoudSens = 77; fresh.MicId = "{mic}"; fresh.SaveSettings();
    h.LoadSettings();
    Assert.True(h.VoiceOn && h.LoudOn && !h.LoudToggle); Assert.Equal(77, h.LoudSens); Assert.Equal("{mic}", h.MicId);
    string hubSource = Repo.Read("LampSync.cs");
    Assert.Matches(@"volatile bool VoiceOn, LoudOn, LoudToggle = true\b", hubSource);   // no initialiser means off
  }

  [Fact] public void NoListeningCodeWritesOrSendsAudio() {
    foreach (string s in Source("Listen/ListenEngine.cs", "Listen/LoudDetector.cs", "Listen/MicRules.cs", "Listen/MicSource.cs", "Listen/PcmPipe.cs", "Listen/Resampler.cs", "Listen/VoiceCommands.cs", "Pages/ListenPage.cs", "Music/DelayCalibrator.cs"))
      Assert.DoesNotMatch(@"System\.Net|\bFile\.|FileStream|StreamWriter|WaveFileWriter|Socket|UdpClient|WebClient|HttpWebRequest", s);
    Assert.DoesNotContain("Heard", Repo.Read("Remote/RemoteServer.cs"));
  }

  [Fact] public void EveryProblemMessageIsShownInTheWarningColour() {
    string engine = Repo.Read("Listen/ListenEngine.cs"), page = Repo.Read("Pages/ListenPage.cs");
    string[] warn = Regex.Matches(page, "StartsWith\\(\"([^\"]+)\"\\)").Cast<Match>().Select(m => m.Groups[1].Value).ToArray();
    string[] problems = Regex.Matches(engine, "Status = (?:all\\.Count == 0 \\? )?\"([^\"]+)\"").Cast<Match>().Select(m => m.Groups[1].Value).Where(m => m != "Off").ToArray();
    foreach (string p in new[] { "Problem: ", "Couldn't list", "No microphone found.", "Windows is blocking", "Couldn't open", "Windows has no" })
      Assert.True(warn.Any(p.StartsWith) && problems.Any(m => m.StartsWith(p)), p);
    Assert.Contains("\"Only a Bluetooth", engine); Assert.Contains("Only a Bluetooth", warn);
    KnownGap.Reproduces("F-LIS-08", () => {
      foreach (string p in problems) Assert.True(warn.Any(p.StartsWith), "shown as normal text: " + p);
    });
  }

  [Fact] public void ADeadMicrophoneIsNotReportedAsListening() {
    KnownGap.Reproduces("F-LIS-07", () => {
      Hub hub = Make.Hub(); hub.LoudOn = true;
      using (ListenEngine e = new ListenEngine(hub)) {
        // the state after MicSource.Failed (an unplugged microphone): the source is still held and Status says it stopped
        Priv.Set(e, "mic", FormatterServices.GetUninitializedObject(typeof(MicSource)));
        e.Status = "Microphone stopped: device removed";
        Priv.Call(e, "ApplyNow");   // any later switch change does this
        string after = e.Status; Priv.Set(e, "mic", null);
        // The real event needs Windows, so a changed Failed handler also counts: whoever changes it must look at this test again.
        bool handlerOnlySetsText = Repo.Read("Listen/ListenEngine.cs").Contains("s.Failed += delegate (string why) { Status = \"Microphone stopped: \" + why; };");
        Assert.False(handlerOnlySetsText && after.StartsWith("Listening"), "says \"" + after + "\" with a dead microphone");
      }
    });
  }
}
