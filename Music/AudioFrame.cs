public struct AudioFrame {
  public float Left, Right, Bass;  // all 0..1
  public AudioFrame(float l, float r, float b) { Left = l; Right = r; Bass = b; }
}
