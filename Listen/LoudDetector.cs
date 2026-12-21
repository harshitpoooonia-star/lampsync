using System;

// Spots a sudden loud sound (a clap, a shout, a bang) in a stream of microphone levels.
// It trips only when the level (1) jumps well above the room's own noise floor and (2) rose quickly out of the last few
// blocks. Speech and steady music, which rise slowly or stay loud, don't trip it. Then it waits a cooldown.
public class LoudDetector {
  public double MarginDb = 21;          // how far above the noise floor counts as loud
  public double MinDb = -38;            // never trip below this level (dBFS), whatever the floor
  public double CooldownSec = 1.5;
  const int Recent = 5;

  readonly double[] last = new double[Recent];
  int idx, filled;
  double floor = double.NaN, now, lastTrip = -100;

  public double FloorDb { get { return double.IsNaN(floor) ? -60 : floor; } }

  // sensitivity 0..100 (100 = trips on small sounds) -> margin in dB: 34 dB at 0, 21 at 50, 8 at 100
  public static double MarginFor(int sensitivity) { return 34 - 0.26 * Math.Max(0, Math.Min(100, sensitivity)); }

  // rms: 0..1 level of one block; seconds: how long the block was. Returns true when a loud sound starts.
  public bool Feed(float rms, double seconds) {
    now += seconds;
    double db = 20 * Math.Log10(Math.Max(rms, 1e-5));
    if (double.IsNaN(floor)) floor = db;
    double before = 0; int n = Math.Min(filled, Recent);
    for (int i = 0; i < n; i++) before += last[i];
    before = n > 0 ? before / n : db;
    last[idx] = db; idx = (idx + 1) % Recent; filled++;

    bool trip = filled > Recent && now > 1.0 && db >= MinDb && db - floor >= MarginDb && db - before >= MarginDb * 0.6 && now - lastTrip >= CooldownSec;
    if (trip) lastTrip = now;
    if (now - lastTrip > 0.6) {   // the floor follows the room: quickly down, slowly up, and not while a bang rings out
      double tau = db < floor ? 0.3 : 8.0;
      floor += (db - floor) * (1 - Math.Exp(-seconds / tau));
    }
    return trip;
  }
}
