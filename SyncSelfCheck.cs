// Self-check for ScreenSampler's temporal logic, no screen or lamp needed.
// Build: csc -nologo -main:SelfCheck -r:System.Drawing.dll -r:System.Windows.Forms.dll -r:System.Web.Extensions.dll LampSync.cs SyncSelfCheck.cs
using System;

static class SelfCheck {
  const int Red = 4, Blue = 6;
  static double[] fb; static double fv, t;

  // frac of the screen is colour (r,g,b), the rest is grey at brightness `rest`.
  static void Frame(double frac, double r, double g, double b, double rest) {
    int n = Lamp.Hues.Length; fb = new double[n];
    double h, s, v; Lamp.Hsv(r, g, b, out h, out s, out v);
    double w = s * s * v * frac; int slot = Lamp.NearestSlot(h);
    if (s > 0) fb[slot] = w;
    fv = frac * v + (1 - frac) * rest;
  }

  static int Run(ScreenSampler s, int cur, int frames) {
    for (int i = 0; i < frames; i++) { t += 0.07; cur = s.Step(fb, fv, t, cur); }
    return cur;
  }

  static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) Environment.ExitCode = 1; }

  static void Main() {
    ScreenSampler s = new ScreenSampler(); t = 0;
    Frame(0.6, 1, 0, 0, 0.2); int cur = Run(s, -1, 5);
    Check(cur == Red, "steady red scene -> red");
    Frame(0.8, 0, 0, 1, 0.9); int flash = Run(s, cur, 1);
    Check(flash != Blue, "one-frame blue flash ignored");
    Frame(0.6, 1, 0, 0, 0.2); cur = Run(s, flash, 3);
    Check(cur == Red, "back to red after flash");
    Frame(0.6, 0, 0, 1, 0.2); Run(s, cur, 1); cur = Run(s, cur, 1);
    Check(cur == Blue, "hard cut to blue lands by the second frame");

    s = new ScreenSampler(); t = 0;
    Frame(1, 0.5, 0.5, 0.5, 0); cur = Run(s, -1, 3);
    Check(cur == Lamp.White, "grey scene -> white");

    s = new ScreenSampler(); t = 0;
    Frame(0.3, 0, 0, 0.08, 0); cur = Run(s, -1, 5);
    Check(cur == Blue, "dark night scene, 30% dim blue -> blue, not white");
    Check(!s.Dark, "dim scene is not 'black screen'");

    s = new ScreenSampler(); t = 0;
    Frame(0.6, 1, 0, 0, 0.2); Run(s, -1, 5);
    Frame(0, 0, 0, 0, 0.005); Run(s, Red, 4);
    Check(!s.Dark, "black for 0.28 s: lamp stays on (scene cut)");
    Run(s, Red, 6);
    Check(s.Dark, "black for 0.7 s: lamp goes off");
    Frame(0.6, 1, 0, 0, 0.2); Run(s, Red, 2);
    Check(!s.Dark, "picture back: lamp on again within 2 frames");

    // Half split: left half red, right half blue, in one 64x36 frame.
    int W = ScreenSampler.W, H = ScreenSampler.H, stride = W * 4, half = W / 2;
    byte[] px = new byte[stride * H];
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) {
      int i = y * stride + x * 4;  // BGRA
      if (x < half) px[i + 2] = 255; else px[i] = 255;
    }
    ScreenSampler l = new ScreenSampler(), r = new ScreenSampler();
    Check(l.Decide(px, stride, 0, half, -1, 0.1) == Red && r.Decide(px, stride, half, W, -1, 0.1) == Blue,
          "left half red -> left lamp red, right half blue -> right lamp blue");

    // Custom areas: top half green, bottom half blue; each lamp's box decides its colour.
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) {
      int i = y * stride + x * 4;
      px[i] = (byte)(y < H / 2 ? 0 : 255); px[i + 1] = (byte)(y < H / 2 ? 255 : 0); px[i + 2] = 0;
    }
    int x0, x1, y0, y1, Green = 5;
    Hub.Cells(new System.Drawing.RectangleF(0, 0, 1, 0.5f), out x0, out x1, out y0, out y1);
    int top = new ScreenSampler().Decide(px, stride, x0, x1, y0, y1, -1, 0.1);
    Hub.Cells(new System.Drawing.RectangleF(0, 0.5f, 1, 0.5f), out x0, out x1, out y0, out y1);
    int bottom = new ScreenSampler().Decide(px, stride, x0, x1, y0, y1, -1, 0.1);
    Check(top == Green && bottom == Blue, "top box green, bottom box blue");
    Hub.Cells(new System.Drawing.RectangleF(0.99f, 0.99f, 0.01f, 0.01f), out x0, out x1, out y0, out y1);
    Check(x1 > x0 && y1 > y0 && x1 <= W && y1 <= H, "a tiny box in the corner still covers at least one cell");
  }
}
