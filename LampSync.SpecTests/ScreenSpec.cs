using System;
using System.Collections.Generic;
using System.Drawing;
using Xunit;

// Checks for docs/spec/hub.md: ScreenSampler and the colour buttons. No screen needed: frames are built in memory.
public class ScreenSpec {
  const int Seed = 4210, Frames = 100;
  static readonly int[] Buttons = { 4, 5, 6, 7, 8, 9, 10, 12, 13, 14, 16, 17, 18, 20, 21, 22 };
  const int W = 64, H = 36, Stride = W * 4;

  static byte[] Fill(Func<int, int, Color> at) {
    byte[] px = new byte[Stride * H];
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) {
      Color c = at(x, y); int i = y * Stride + x * 4;   // BGRA, as Grab() delivers
      px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255;
    }
    return px;
  }
  static byte[] Solid(Color c) { return Fill((x, y) => c); }
  static int See(ScreenSampler s, byte[] px, int cur, double now) { return s.Decide(px, Stride, 0, W, cur, now); }
  static Color Any(Random r) { return Color.FromArgb(r.Next(256), r.Next(256), r.Next(256)); }
  static double[] Bins(params double[] slotWeight) {
    double[] f = new double[Lamp.Hues.Length];
    for (int i = 0; i < slotWeight.Length; i += 2) f[(int)slotWeight[i]] = slotWeight[i + 1];
    return f;
  }
  static double[] RandomBins(Random r) {
    double[] f = new double[Lamp.Hues.Length];
    for (int k = r.Next(4); k > 0; k--) f[r.Next(f.Length)] = r.NextDouble() * r.NextDouble();
    return f;
  }
  // the hue rule, written again from the table: smallest angle on the circle, first entry wins a tie
  static int Nearest(double hue) {
    int best = 0; double bd = 999;
    for (int i = 0; i < Lamp.Hues.Length; i++) { double d = Math.Abs(((Lamp.Hues[i] - hue + 540) % 360) - 180); if (d < bd - 1e-9) { bd = d; best = i; } }
    return Lamp.HueButtons[best];
  }

  [Fact] public void SixteenButtonsWithTheirColoursAndNames() {
    string[] want = { "4 #FF0000 red", "8 #FF4000 red-orange", "12 #FF8000 orange", "16 #FFB000 amber", "20 #FFFF00 yellow", "5 #00FF00 green", "9 #00FF80 spring green",
      "13 #00FFFF cyan", "17 #00B0FF sky blue", "21 #0080FF azure", "10 #3050FF light blue", "6 #0000FF blue", "14 #8000FF purple", "18 #C000FF violet", "22 #FF00C0 pink", "7 #FFFFFF white" };
    List<string> got = new List<string>();
    foreach (int b in Lamp.HueButtons) got.Add(b + " #" + Lamp.Shade[b].R.ToString("X2") + Lamp.Shade[b].G.ToString("X2") + Lamp.Shade[b].B.ToString("X2") + " " + Lamp.NameOf(b));
    got.Add("7 #FFFFFF " + Lamp.NameOf(Lamp.White));
    Assert.Equal(want, got.ToArray());
    Assert.Equal(16, Lamp.Shade.Count); Assert.Equal("button 3", Lamp.NameOf(3));
    Assert.Equal(new double[] { 0, 15, 30, 41, 60, 120, 150, 180, 199, 210, 231, 240, 270, 285, 315 }, Lamp.Hues);
    Assert.Contains("bool isColour(int c) { return c == WHITE || (c >= 4 && c <= 22 && c % 4 != 3); }", Repo.Read("firmware/lamp_hub/lamp_hub.ino"));
    foreach (int b in Buttons) Assert.True(Lamp.Shade.ContainsKey(b), "button " + b);
  }

  [Fact] public void NearestButtonAgreesWithBruteForceForRandomColours() {
    const int N = 20000; Random r = new Random(Seed);
    for (int i = 0; i < N; i++) {
      Color c = Any(r);
      int max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
      double s = max == 0 ? 0 : (max - min) / (double)max;
      if (Math.Abs(s - 0.15) < 1e-9) continue;
      // Color.GetHue is float: skip hues that sit exactly between two table entries
      double h = c.GetHue(); if (Nearest(h - 0.001) != Nearest(h + 0.001)) continue;
      int want = s < 0.15 ? 7 : Nearest(h), got = HubSink.ButtonFor(c);
      Assert.True(want == got, "seed " + Seed + " iteration " + i + " colour " + c + ": want " + want + " got " + got);
    }
  }

  [Fact] public void OneColourScreenFollowsTheWeightedRuleForRandomColours() {
    const int N = 600; Random r = new Random(Seed);
    for (int i = 0; i < N; i++) {
      Color c = Any(r);
      double max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0, min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255.0;
      double s = max > 0 ? (max - min) / max : 0, chroma = s * s * max * Math.Max(1, 0.25 / Math.Max(max, 0.06));
      double h = c.GetHue(); if (Math.Abs(chroma - 0.03) < 1e-6 || Nearest(h - 0.001) != Nearest(h + 0.001)) continue;
      int want = chroma < 0.03 ? 7 : Nearest(h), got = See(new ScreenSampler(), Solid(c), -1, 0.1);
      Assert.True(want == got, "seed " + Seed + " iteration " + i + " colour " + c + ": want " + want + " got " + got);
    }
  }

  [Fact] public void EveryOutputIsAButtonForRandomFrames() {
    const int N = 20000; Random r = new Random(Seed);
    ScreenSampler s = new ScreenSampler(); double now = 0; int cur = -1;
    for (int i = 0; i < N; i++) {
      now += r.NextDouble() * 0.3; if (r.Next(10) == 0) cur = r.Next(-3, 40);
      cur = s.Step(RandomBins(r), r.NextDouble(), now, cur);
      Assert.True(Array.IndexOf(Buttons, cur) >= 0, "seed " + Seed + " iteration " + i + " gave " + cur);
    }
  }

  [Fact] public void ConstantPictureSettlesOnOneButtonAfterRandomHistory() {
    const int N = 2000; Random r = new Random(Seed);
    for (int i = 0; i < N; i++) {
      ScreenSampler s = new ScreenSampler(); double now = 0; int cur = -1;
      for (int k = 0; k < 10; k++) cur = s.Step(RandomBins(r), r.NextDouble(), now += 0.1, cur);
      double[] f = RandomBins(r); double v = r.NextDouble();
      for (int k = 0; k < 40; k++) cur = s.Step(f, v, now += 0.1, cur);   // 4 s to settle
      int held = cur;
      for (int k = 0; k < Frames; k++) { cur = s.Step(f, v, now += 0.1, cur); Assert.True(cur == held, "seed " + Seed + " iteration " + i + " frame " + k + ": " + held + " became " + cur); }
    }
  }

  [Fact] public void TwoNearlyEqualHuesNeverFlipWithinTenPercentNoise() {
    const int N = 500; Random r = new Random(Seed);
    for (int i = 0; i < N; i++) {
      int a = r.Next(Lamp.Hues.Length), b = (a + 1 + r.Next(Lamp.Hues.Length - 1)) % Lamp.Hues.Length;
      double w = 0.1 + r.NextDouble() * 0.4, now = 0; ScreenSampler s = new ScreenSampler(); int cur = -1, changes = 0;
      for (int k = 0; k <= Frames; k++) {
        int next = s.Step(Bins(a, w * (0.9 + 0.2 * r.NextDouble()), b, w * (0.9 + 0.2 * r.NextDouble())), 0.5, now += 0.1, cur);
        if (k > 0 && next != cur) changes++; cur = next;
      }
      Assert.True(changes == 0, "seed " + Seed + " iteration " + i + " slots " + a + "/" + b + " changed " + changes + " times");
    }
  }

  [Fact] public void PixelNoiseBetweenTwoHuesDoesNotFlip() {
    Random r = new Random(Seed); ScreenSampler s = new ScreenSampler(); double now = 0; int cur = -1, changes = 0;
    for (int k = 0; k <= Frames; k++) {   // hue 22.35 and 22.59 straddle the red-orange / orange boundary at 22.5
      int next = See(s, Fill((x, y) => Color.FromArgb(255, 95 + r.Next(2), 0)), cur, now += 0.1);
      if (k > 0 && next != cur) changes++; cur = next;
    }
    Assert.True(changes == 0, "seed " + Seed + " changed " + changes + " times in " + Frames);
  }

  [Fact] public void WholeFrameJitterBetweenTwoHuesFlickers() {
    KnownGap.Fixed("F-HUB-05", () => {
      Random r = new Random(Seed); ScreenSampler s = new ScreenSampler(); double now = 0; int cur = -1, changes = 0;
      for (int k = 0; k <= Frames; k++) {
        int next = See(s, Solid(Color.FromArgb(255, 95 + r.Next(2), 0)), cur, now += 0.1);
        if (k > 0 && next != cur) changes++; cur = next;
      }
      Assert.True(changes <= 2, "seed " + Seed + ": " + changes + " button changes in " + Frames + " frames");
    });
  }

  [Fact] public void HeldHueNeedsAQuarterMoreToLose() {
    ScreenSampler s = new ScreenSampler();
    Assert.Equal(4, s.Step(Bins(0, 0.2), 0.5, 1, -1));
    for (int k = 2; k < 40; k++) Assert.Equal(4, s.Step(Bins(0, 0.2, 5, 0.24), 0.5, k, 4));   // 1.2x: stays
    int cur = 4; for (int k = 40; k < 60; k++) cur = s.Step(Bins(0, 0.2, 5, 0.26), 0.5, k, cur);   // 1.3x: moves
    Assert.Equal(5, cur);
  }

  [Fact] public void WhiteThresholds() {
    Assert.Equal(7, new ScreenSampler().Step(Bins(0, 0.029), 0.5, 1, -1));
    Assert.Equal(4, new ScreenSampler().Step(Bins(0, 0.031), 0.5, 1, -1));
    Assert.Equal(7, new ScreenSampler().Step(Bins(0, 0.044), 0.5, 1, 7));   // leaving white takes 0.045
    Assert.Equal(4, new ScreenSampler().Step(Bins(0, 0.046), 0.5, 1, 7));
    Assert.Equal(4, new ScreenSampler().Step(Bins(0, 0.008), 0.02, 1, -1));   // dim scene: weight is boosted up to 0.25/0.06
    Assert.Equal(7, new ScreenSampler().Step(Bins(0, 0.007), 0.02, 1, -1));
  }

  [Fact] public void SteadyScenesAreSmoothedAndAOneFrameFlashIsIgnored() {
    ScreenSampler s = new ScreenSampler();
    s.Step(Bins(0, 0.3), 0.2, 1.0, -1);
    s.Step(Bins(0, 0.3), 0.4, 1.35, 4);   // one time constant: 63% of the way
    Assert.Equal(0.2 + 0.2 * (1 - Math.Exp(-1)), s.Brightness, 6);
    s = new ScreenSampler(); double t = 0; int cur = -1;
    for (int k = 0; k < 5; k++) cur = s.Step(Bins(0, 0.3), 0.3, t += 0.07, cur);
    cur = s.Step(Bins(11, 0.3), 0.9, t += 0.07, cur); Assert.Equal(4, cur);   // flash
    for (int k = 0; k < 3; k++) cur = s.Step(Bins(0, 0.3), 0.3, t += 0.07, cur);
    Assert.Equal(4, cur);
    cur = s.Step(Bins(11, 0.3), 0.3, t += 0.07, cur);
    cur = s.Step(Bins(11, 0.3), 0.3, t += 0.07, cur); Assert.Equal(6, cur);   // real cut: by the second frame
    Assert.Equal(0.3, s.Colourful, 6);
  }

  [Fact] public void BlackScreenTurnsDarkAfterHalfASecondAndRecoversAtOnce() {
    ScreenSampler s = new ScreenSampler(); byte[] black = Solid(Color.Black), grey5 = Solid(Color.FromArgb(9, 9, 9)), red = Solid(Color.Red);
    double t = 0; See(s, black, 4, t);
    while (t < 0.45) See(s, black, 4, t += 0.05);
    Assert.False(s.Dark);
    while (t < 0.6) See(s, black, 4, t += 0.05);
    Assert.True(s.Dark);
    for (int k = 0; k < 20; k++) See(s, grey5, 4, t += 0.1);   // 0.035: between 0.025 and 0.045, stays dark
    Assert.True(s.Dark);
    See(s, red, 4, t += 0.1); See(s, red, 4, t += 0.1); Assert.False(s.Dark);
    s = new ScreenSampler(); for (int k = 0; k < 20; k++) See(s, grey5, 4, k * 0.1);   // never dark from 0.035
    Assert.False(s.Dark);
  }

  [Fact] public void BlackBarsAreAveragedInNotCutOff() {
    ScreenSampler full = new ScreenSampler(), bars = new ScreenSampler();
    int a = See(full, Solid(Color.Blue), -1, 0.1), b = See(bars, Fill((x, y) => y < 9 || y >= 27 ? Color.Black : Color.Blue), -1, 0.1);
    Assert.Equal(6, a); Assert.Equal(6, b);
    Assert.Equal(full.Brightness / 2, bars.Brightness, 6); Assert.Equal(full.Colourful / 2, bars.Colourful, 6);
  }

  [Fact] public void AreasBecomeCellsAndAlwaysCoverAtLeastOne() {
    const int N = 20000; Random r = new Random(Seed); int x0, x1, y0, y1;
    Hub.Cells(new RectangleF(0.5f, 0, 0.5f, 1), out x0, out x1, out y0, out y1);
    Assert.Equal(new[] { 32, 64, 0, 36 }, new[] { x0, x1, y0, y1 });
    for (int i = 0; i < N; i++) {
      Func<float> f = () => r.Next(20) == 0 ? float.NaN : r.Next(20) == 0 ? 1e30f : (float)(r.NextDouble() * 4 - 2);
      RectangleF q = new RectangleF(f(), f(), f(), f());
      Hub.Cells(q, out x0, out x1, out y0, out y1);
      Assert.True(x0 >= 0 && x1 > x0 && x1 <= W && y0 >= 0 && y1 > y0 && y1 <= H, "seed " + Seed + " iteration " + i + " " + q);
    }
    byte[] px = Fill((x, y) => y < 18 ? Color.Lime : Color.Blue);
    Assert.Equal(5, new ScreenSampler().Decide(px, Stride, 0, W, 0, 18, -1, 0.1));
    Assert.Equal(6, new ScreenSampler().Decide(px, Stride, 0, W, 18, H, -1, 0.1));
  }

  [Fact] public void SyncSelfCheckIsInNoBuild() {
    foreach (string p in new[] { "LampSync.csproj", "LampSync.Tests/LampSync.Tests.csproj", "LampSync.SpecTests/App/LampSync.App.csproj" })
      Assert.DoesNotContain("SyncSelfCheck", Repo.Read(p));
    Assert.DoesNotContain("<Compile Include=\"*.cs\"", Repo.Read("LampSync.csproj"));
  }

  [Fact] public void ColourWheelClicksAndStillFrames() {
    Assert.Equal(Lamp.White, ColourWheel.ButtonAt(100, 100, 200));
    Assert.Equal(4, ColourWheel.ButtonAt(100, 10, 200));                       // red at the top
    Assert.Equal(Lamp.HueButtons[14], ColourWheel.ButtonAt(70, 15, 200));      // pink just before it
    Assert.Equal(-1, ColourWheel.ButtonAt(2, 2, 200));                         // outside
    Assert.Equal(-1, ColourWheel.ButtonAt(100, 100 - 48, 200));                // gap around the white centre
    Assert.True(Hub.Same(new byte[] { 1, 2 }, new byte[] { 1, 2 }));
    Assert.False(Hub.Same(new byte[] { 1, 2 }, new byte[] { 1, 3 })); Assert.False(Hub.Same(new byte[] { 1 }, null));
  }

  [Fact] public void CaptureIsThePrimaryScreenAt64By36TenTimesASecond() {
    Assert.Equal(W, ScreenSampler.W); Assert.Equal(H, ScreenSampler.H);
    string src = Repo.Read("LampSync.cs");
    Assert.Contains("Rectangle b = Screen.PrimaryScreen.Bounds;", src);
    Assert.Contains("if (now - lastSend >= 0.1 && !(MusicOn && Music != null && Music.Active))", src);
    Assert.Contains("System.Threading.Thread.Sleep(Math.Max(10, 100 - (int)", src);
    Assert.Contains("int n = Single ? 1 : 2;", src);
    Assert.Contains("ScreenSampler sa = samplers[0], sb = Single ? samplers[0] : samplers[1];", src);
  }
}
