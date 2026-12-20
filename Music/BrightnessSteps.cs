using System;

// The lamp has no absolute brightness: the board presses brighter/dimmer one step at a time (>=350 ms apart).
// The board turns the UDP percent into a level with t = (pct-5)/50*(steps-1), so we send the percent that lands exactly on a level.
public static class BrightnessSteps {
  public const int Default = 5, Min = 2, Max = 10;
  public static int Clamp(int steps) { return Math.Max(Min, Math.Min(Max, steps)); }
  public static int Level(float b01, int steps) {
    steps = Clamp(steps);
    if (!(b01 > 0)) b01 = 0; if (b01 > 1) b01 = 1;
    return (int)Math.Round(b01 * (steps - 1));
  }
  public static int Percent(float b01, int steps) {
    steps = Clamp(steps);
    return 5 + (int)Math.Round(50.0 * Level(b01, steps) / (steps - 1));
  }
}
