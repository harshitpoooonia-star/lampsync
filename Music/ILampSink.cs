using System.Drawing;

// Where lamp commands go. lampIndex 0 = left, 1 = right; brightness 0..1.
public interface ILampSink { void Send(int lampIndex, Color color, float brightness); }

// Measured/assumed limits of the IR path (see docs/ir-measurements.md). Tuned by the calibrator at run time.
public static class IrBudget {
  public static double CommandsPerSecond = 8;  // assumption until measured on hardware
  public static double LagSeconds = 0.12;      // UDP + board + IR frame + lamp, assumption until measured
}
