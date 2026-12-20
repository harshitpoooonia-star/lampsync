public static class VolumeCurve {
  // 0 volume still shows a calm 0.2; full volume is 1.
  public static float Intensity(float v) { if (!(v > 0)) v = 0; if (v > 1) v = 1; return 0.2f + 0.8f * v; }
}
