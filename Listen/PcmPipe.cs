using System;
using System.IO;
using System.Threading;

// A stream the speech recogniser reads while the microphone thread writes. Read blocks until audio arrives
// (returning 0 would tell the recogniser the audio has ended); Close() releases it. Drops the oldest audio if the reader stalls.
public class PcmPipe : Stream {
  readonly byte[] ring; int head, count; bool closed;
  readonly object gate = new object();
  public PcmPipe(int bytes) { ring = new byte[bytes]; }

  public void Write(short[] s, int n) {
    lock (gate) {
      if (closed) return;
      for (int i = 0; i < n; i++) { Put((byte)(s[i] & 255)); Put((byte)((s[i] >> 8) & 255)); }
      Monitor.PulseAll(gate);
    }
  }
  void Put(byte b) {
    if (count == ring.Length) { head = (head + 1) % ring.Length; count--; }
    ring[(head + count) % ring.Length] = b; count++;
  }

  public override int Read(byte[] buffer, int offset, int size) {
    lock (gate) {
      while (count == 0 && !closed) Monitor.Wait(gate);
      int n = Math.Min(size, count);
      for (int i = 0; i < n; i++) { buffer[offset + i] = ring[head]; head = (head + 1) % ring.Length; }
      count -= n;
      return n;
    }
  }

  public override void Close() { lock (gate) { closed = true; Monitor.PulseAll(gate); } base.Close(); }
  public override bool CanRead { get { return true; } }
  public override bool CanSeek { get { return false; } }
  public override bool CanWrite { get { return false; } }
  public override long Length { get { throw new NotSupportedException(); } }
  public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
  public override void Flush() { }
  public override long Seek(long o, SeekOrigin r) { throw new NotSupportedException(); }
  public override void SetLength(long v) { throw new NotSupportedException(); }
  public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
}
