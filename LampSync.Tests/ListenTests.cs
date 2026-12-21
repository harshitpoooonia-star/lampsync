using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using NAudio.Wave;
using Xunit;

public class VoiceTests {
  static readonly string[] Names = { "Left", "Right" };
  static readonly string[] Swapped = { "right", "left" };   // lamp a is the one the user called "right"

  [Theory]
  [InlineData("lights off", "lamp=both&power=0")]
  [InlineData("lights on", "lamp=both&power=1")]
  [InlineData("turn off the lamp", "lamp=both&power=0")]
  [InlineData("turn on the lights", "lamp=both&power=1")]
  [InlineData("make it blue", "lamp=both&c=6")]
  [InlineData("make it light blue", "lamp=both&c=10")]
  [InlineData("make it red orange", "lamp=both&c=8")]
  [InlineData("lights spring green", "lamp=both&c=9")]
  [InlineData("set the lights to white", "lamp=both&c=7")]
  [InlineData("left lamp red", "lamp=a&c=4")]
  [InlineData("right lamp off", "lamp=b&power=0")]
  [InlineData("party mode", "mode=party")]
  [InlineData("rainbow", "mode=rainbow")]
  [InlineData("screen sync", "mode=sync&lamp=both&power=1")]
  public void PhrasesBecomeCommands(string said, string query) { Assert.Equal(query, VoiceCommands.Parse(said, Names).Query); }

  [Theory]
  [InlineData("off")] [InlineData("blue")] [InlineData("turn it up")] [InlineData("on")] [InlineData("")] [InlineData("hello there")]
  public void BareWordsOverheardFromAVideoDoNothing(string said) { Assert.Null(VoiceCommands.Parse(said, Names)); }

  [Fact] public void LeftAndRightFollowTheNamesTheUserGaveTheLamps() {
    Assert.Equal("lamp=b&c=6", VoiceCommands.Parse("left lamp blue", Swapped).Query);
    Assert.Equal("lamp=a&power=0", VoiceCommands.Parse("right lamp off", Swapped).Query);
  }

  [Fact] public void BrighterAndDimmerAreLevelSteps() {
    VoiceCommand b = VoiceCommands.Parse("brighter", Names), d = VoiceCommands.Parse("left lamp dimmer", Names);
    Assert.Equal(1, b.LevelDelta); Assert.Equal(2, b.Lamp);
    Assert.Equal(-1, d.LevelDelta); Assert.Equal(0, d.Lamp);
  }

  [Fact] public void EveryPhraseTheRecogniserCanHearMeansSomething() {   // a phrase that is recognised but parses to nothing would be a dead command
    foreach (string p in VoiceCommands.Phrases()) Assert.True(VoiceCommands.Parse(p, Names) != null, "no meaning: " + p);
  }
}

public class LoudTests {
  const double Block = 0.02;
  static LoudDetector Warm(float floorRms) { LoudDetector d = new LoudDetector(); for (int i = 0; i < 150; i++) Assert.False(d.Feed(floorRms, Block)); return d; }

  [Fact] public void AClapAboveQuietRoomNoiseTripsOnce() {
    LoudDetector d = Warm(0.003f);
    Assert.True(d.Feed(0.5f, Block));
    for (int i = 0; i < 20; i++) Assert.False(d.Feed(0.3f, Block));   // the ring-out of the same clap: cooldown
  }

  [Fact] public void AClapTripsAgainAfterTheCooldown() {
    LoudDetector d = Warm(0.003f);
    Assert.True(d.Feed(0.5f, Block));
    for (int i = 0; i < 100; i++) d.Feed(0.003f, Block);   // 2 s of quiet
    Assert.True(d.Feed(0.5f, Block));
  }

  [Fact] public void MusicThatFadesInSlowlyNeverTrips() {
    LoudDetector d = Warm(0.003f);
    for (int i = 0; i < 400; i++) Assert.False(d.Feed(0.003f + 0.2f * i / 400f, Block));
  }

  [Fact] public void ASteadyLoudRoomIsNotABang() {
    LoudDetector d = Warm(0.2f);   // the floor is already loud: nothing is 21 dB above it
    for (int i = 0; i < 200; i++) Assert.False(d.Feed(0.2f, Block));
    Assert.False(d.Feed(0.9f, Block));
  }

  [Fact] public void NothingBelowTheAbsoluteMinimumTrips() {
    LoudDetector d = Warm(0.0001f);
    Assert.False(d.Feed(0.005f, Block));   // 35 dB above the floor but only -46 dBFS
  }

  [Fact] public void HigherSensitivityNeedsASmallerJump() {
    Assert.True(LoudDetector.MarginFor(100) < LoudDetector.MarginFor(50));
    Assert.True(LoudDetector.MarginFor(50) < LoudDetector.MarginFor(0));
  }
}

public class AudioPlumbingTests {
  [Fact] public void ResamplerGivesSixteenThousandSamplesPerSecond() {
    Resampler16k r = new Resampler16k(); float[] x = new float[48000]; short[] o = new short[20000];
    for (int i = 0; i < x.Length; i++) x[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * i / 48000.0));
    int n = r.Feed(x, 24000, 48000, o) + 0;
    short[] o2 = new short[20000]; int n2 = r.Feed(x, 24000, 48000, o2);   // the second half, same stream: the phase carries over
    Assert.InRange(n + n2, 15999, 16001);
    short peak = 0; for (int i = 0; i < n; i++) peak = (short)Math.Max(peak, o[i]);
    Assert.InRange((int)peak, 15000, 17000);
  }

  [Fact] public void ResamplerSurvivesNaNAndUnusualRates() {
    Resampler16k r = new Resampler16k(); short[] o = new short[100000];
    Assert.Equal(0, r.Feed(new float[10], 10, 0, o));
    float[] bad = { float.NaN, float.PositiveInfinity, 0.1f };
    r.Feed(bad, 3, 44100, o);
    Assert.InRange(r.Feed(new float[44100], 44100, 44100, o), 15990, 16010);
  }

  [Fact] public void PipeDeliversWhatWasWrittenAndWakesAReaderOnClose() {
    PcmPipe p = new PcmPipe(64);
    p.Write(new short[] { 1, 2, 258 }, 3);
    byte[] b = new byte[16]; int n = p.Read(b, 0, 16);
    Assert.Equal(6, n); Assert.Equal(new byte[] { 1, 0, 2, 0, 2, 1 }, new[] { b[0], b[1], b[2], b[3], b[4], b[5] });
    int got = -1; Thread t = new Thread(delegate () { got = p.Read(b, 0, 16); }); t.Start();
    Thread.Sleep(100); Assert.Equal(-1, got);   // blocked: no audio yet
    p.Close(); Assert.True(t.Join(2000)); Assert.Equal(0, got);
  }

  [Fact] public void PipeDropsTheOldestWhenTheReaderStalls() {
    PcmPipe p = new PcmPipe(8);
    p.Write(new short[] { 1, 2, 3, 4, 5, 6 }, 6);
    byte[] b = new byte[32]; int n = p.Read(b, 0, 32);
    Assert.Equal(8, n); Assert.Equal(3, b[0]); Assert.Equal(6, b[6]);
  }

  [Fact] public void StereoIsAveragedToMono() {
    float[] buf = new float[0]; WaveFormat f = new WaveFormat(48000, 16, 2);
    byte[] d = new byte[8];
    BitConverter.GetBytes((short)16384).CopyTo(d, 0); BitConverter.GetBytes((short)-16384).CopyTo(d, 2);
    BitConverter.GetBytes((short)16384).CopyTo(d, 4); BitConverter.GetBytes((short)16384).CopyTo(d, 6);
    Assert.Equal(2, MicSource.ToMono(d, 8, f, ref buf));
    Assert.Equal(0f, buf[0], 3); Assert.Equal(0.5f, buf[1], 3);
  }

  [Fact] public void FloatAndTwentyFourBitFormatsDecode() {
    float[] buf = new float[0];
    byte[] fl = BitConverter.GetBytes(0.25f);
    Assert.Equal(1, MicSource.ToMono(fl, 4, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1), ref buf)); Assert.Equal(0.25f, buf[0], 4);
    Assert.Equal(1, MicSource.ToMono(new byte[] { 0, 0, 0x40 }, 3, new WaveFormat(48000, 24, 1), ref buf)); Assert.Equal(0.5f, buf[0], 4);
    Assert.Equal(0, MicSource.ToMono(new byte[2], 2, new WaveFormat(48000, 16, 2), ref buf));   // less than one frame
  }
}

public class MicChoiceTests {
  static MicInfo M(string id, bool bt, bool def) { return new MicInfo { Id = id, Name = id, Bluetooth = bt, IsDefault = def }; }

  [Fact] public void BluetoothMicrophonesAreRecognised() {
    Assert.True(MicRules.LooksBluetooth("BTHHFENUM", "Headset"));
    Assert.True(MicRules.LooksBluetooth("", "JBL Flip Hands-Free"));
    Assert.True(MicRules.LooksBluetooth(null, "AirPods Pro"));
    Assert.False(MicRules.LooksBluetooth("HDAUDIO", "Microphone Array (Realtek)"));
    Assert.False(MicRules.LooksBluetooth("USB", "Blue Yeti"));   // "blue" alone is not Bluetooth
  }

  [Fact] public void ABluetoothMicIsNeverPickedEvenWhenItIsTheDefaultOrTheSavedChoice() {
    List<MicInfo> all = new List<MicInfo> { M("bt", true, true), M("array", false, false), M("usb", false, false) };
    Assert.Equal("array", Mics.Pick(all, "").Id);
    Assert.Equal("usb", Mics.Pick(all, "usb").Id);
    Assert.Equal("array", Mics.Pick(all, "bt").Id);
    Assert.Null(Mics.Pick(new List<MicInfo> { M("bt", true, true) }, "bt"));
    Assert.Null(Mics.Pick(new List<MicInfo>(), ""));
  }

  [Fact] public void ChangeCyclesThroughNonBluetoothMicsOnly() {
    List<MicInfo> all = new List<MicInfo> { M("a", false, true), M("bt", true, false), M("b", false, false) };
    Assert.Equal("b", Mics.Next(all, "a").Id); Assert.Equal("a", Mics.Next(all, "b").Id);
    Assert.Null(Mics.Next(new List<MicInfo> { M("bt", true, false) }, ""));
  }
}

public class SubnetTests {
  static IPAddress P(string s) { return IPAddress.Parse(s); }

  [Fact] public void SweepsTheLaptopsOwnSlash24WithoutItself() {
    List<string> h = Subnet.Candidates(new[] { P("192.168.1.5") }, new[] { P("255.255.255.0") });
    Assert.Equal(253, h.Count);
    Assert.Contains("192.168.1.9", h); Assert.Contains("192.168.1.10", h);
    Assert.DoesNotContain("192.168.1.5", h); Assert.DoesNotContain("192.168.1.0", h); Assert.DoesNotContain("192.168.1.255", h);
  }

  [Fact] public void ANarrowerMaskIsRespectedAndPublicAddressesAreNeverSwept() {
    List<string> h = Subnet.Candidates(new[] { P("10.0.0.5"), P("8.8.8.8") }, new[] { P("255.255.255.128"), P("255.255.255.0") });
    Assert.Equal(125, h.Count); Assert.DoesNotContain("10.0.0.200", h);
    Assert.Empty(Subnet.Candidates(new[] { P("8.8.8.8") }, new[] { P("255.255.255.0") }));
  }

  [Fact] public void TwoInterfacesOnOneNetworkAreNotSweptTwice() {
    List<string> h = Subnet.Candidates(new[] { P("192.168.1.5"), P("192.168.1.6") }, new[] { P("255.255.255.0"), P("255.255.255.0") });
    Assert.Equal(new HashSet<string>(h).Count, h.Count);
  }

  [Fact] public void OnlyTheLocalNetworkMayTalkToTheLaptopsLampServer() {
    Assert.True(Subnet.IsLocal(P("192.168.1.20"))); Assert.True(Subnet.IsLocal(P("10.1.2.3"))); Assert.True(Subnet.IsLocal(P("172.20.0.4")));
    Assert.True(Subnet.IsLocal(P("127.0.0.1"))); Assert.True(Subnet.IsLocal(P("100.100.1.1"))); Assert.True(Subnet.IsLocal(P("::ffff:192.168.1.2")));
    Assert.False(Subnet.IsLocal(P("8.8.8.8"))); Assert.False(Subnet.IsLocal(P("100.1.1.1"))); Assert.False(Subnet.IsLocal(P("172.32.0.1")));
  }
}
