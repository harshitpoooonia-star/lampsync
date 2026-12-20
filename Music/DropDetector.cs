using System;

public enum MusicState { Normal, Buildup, Drop }

// Buildup = the bass leaves while the music carries on; Drop = the bass comes back hard.
public class DropDetector {
  const double DropHold = 2.0, BuildupMax = 20, BuildupNeed = 0.8;
  double last = -1, bassS, bassL, ovS, ovL, lowSince = -1, buildStart, dropStart;
  public MusicState State { get; private set; }

  public MusicState Update(double bass, double overall, double nowSeconds) {
    double dt = last < 0 ? 0 : Math.Max(0, nowSeconds - last); last = nowSeconds;
    if (double.IsNaN(bass) || double.IsNaN(overall)) { bass = 0; overall = 0; }
    bassS = Ema(bassS, bass, dt, 0.3); bassL = Ema(bassL, bass, dt, 10);
    ovS = Ema(ovS, overall, dt, 0.3); ovL = Ema(ovL, overall, dt, 6);
    switch (State) {
      case MusicState.Normal:
        bool gone = bassL > 0.1 && bassS < 0.4 * bassL && ovS > 0.15;
        if (gone) { if (lowSince < 0) lowSince = nowSeconds; if (nowSeconds - lowSince >= BuildupNeed) { State = MusicState.Buildup; buildStart = nowSeconds; } }
        else lowSince = -1;
        break;
      case MusicState.Buildup:
        if (bassS > 0.7 * bassL && bassS > 0.15) { State = MusicState.Drop; dropStart = nowSeconds; }
        else if (nowSeconds - buildStart > BuildupMax || ovS < 0.05) { State = MusicState.Normal; lowSince = -1; }
        break;
      default:
        if (nowSeconds - dropStart >= DropHold) { State = MusicState.Normal; lowSince = -1; }
        break;
    }
    return State;
  }

  static double Ema(double cur, double x, double dt, double tau) { return dt <= 0 ? (cur == 0 ? x : cur) : cur + (1 - Math.Exp(-dt / tau)) * (x - cur); }
}
