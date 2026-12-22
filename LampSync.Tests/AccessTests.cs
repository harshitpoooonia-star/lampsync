using System;
using System.IO;
using System.Linq;
using Xunit;

public class AccessTests {
  static readonly DateTime T0 = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
  static string Tmp() { return Path.Combine(Path.GetTempPath(), "lampsync-test-" + Guid.NewGuid().ToString("N"), "access.dat"); }
  static Func<byte[], byte[]> Rot(int k) { return delegate (byte[] b) { return b.Select(delegate (byte x) { return (byte)(x + k); }).ToArray(); }; }   // stands in for DPAPI
  static AccessStore Open(string path) { return new AccessStore(path, Rot(7), Rot(-7)); }

  static Device Pair(AccessStore a, string name, string ip, DateTime now, bool viewOnly = false) {
    string why; PairRequest r = a.Request(name, ip, now, out why); Assert.NotNull(r);
    Device d = a.Approve(r.Id, viewOnly, now); Assert.NotNull(d);
    string tok; Assert.Equal("approved", a.Status(r.Id, now, out tok)); Assert.Equal(d.Token, tok);
    return d;
  }

  [Fact] public void NothingGetsInWithoutApproval() {
    AccessStore a = Open(Tmp()); string why;
    PairRequest r = a.Request("Phone", "192.168.1.30", T0, out why);
    Assert.Equal(4, r.Code.Length); string tok;
    Assert.Equal("pending", a.Status(r.Id, T0, out tok)); Assert.Null(tok);
    Assert.Null(a.Find("", T0)); Assert.Null(a.Find("0123456789abcdef0123456789abcdef", T0));
    Assert.Empty(a.BoardTokens());
  }

  [Fact] public void ApprovalHandsOverTheTokenOnceAndItWorks() {
    AccessStore a = Open(Tmp());
    Device d = Pair(a, "Harshit's iPhone", "192.168.1.30", T0);
    Assert.Equal(32, d.Token.Length);
    Assert.Equal(d.Id, a.Find(d.Token, T0.AddSeconds(5)).Id);
    Assert.Contains(AccessStore.Sha256(d.Token), a.BoardTokens());
    string tok, id = "x"; Assert.Equal("unknown", a.Status(id, T0, out tok));
  }

  [Fact] public void TheTokenIsNotHandedOutTwice() {
    AccessStore a = Open(Tmp()); string why, tok;
    PairRequest r = a.Request("Mac", "192.168.1.31", T0, out why); a.Approve(r.Id, false, T0);
    Assert.Equal("approved", a.Status(r.Id, T0, out tok)); Assert.NotNull(tok);
    Assert.Equal("unknown", a.Status(r.Id, T0, out tok)); Assert.Null(tok);
  }

  [Fact] public void DenyingOrWaitingTooLongNeverGivesAToken() {
    AccessStore a = Open(Tmp()); string why, tok;
    PairRequest r = a.Request("A", "192.168.1.40", T0, out why); Assert.True(a.Deny(r.Id));
    Assert.Equal("denied", a.Status(r.Id, T0, out tok));
    PairRequest s = a.Request("B", "192.168.1.41", T0, out why);
    Assert.Null(a.Approve(s.Id, false, T0 + AccessStore.RequestLife + TimeSpan.FromSeconds(1)));   // expired
    Assert.Empty(a.Devices());
  }

  [Fact] public void DisablingBlockingAndRemovingCutAccessAtOnce() {
    AccessStore a = Open(Tmp());
    Device d = Pair(a, "Phone", "192.168.1.30", T0);
    a.SetEnabled(d.Id, false); Assert.Null(a.Find(d.Token, T0)); Assert.DoesNotContain(AccessStore.Sha256(d.Token), a.BoardTokens());
    a.SetEnabled(d.Id, true); Assert.NotNull(a.Find(d.Token, T0));
    a.SetBlockAll(true); Assert.Null(a.Find(d.Token, T0)); Assert.Empty(a.BoardTokens());
    string why; Assert.Null(a.Request("New", "192.168.1.99", T0, out why)); Assert.NotNull(why);
    a.SetBlockAll(false); Assert.NotNull(a.Find(d.Token, T0));
    a.Remove(d.Id); Assert.Null(a.Find(d.Token, T0));
  }

  [Fact] public void TheVersionMovesWheneverTheTokensBoardsShouldAcceptChange() {
    AccessStore a = Open(Tmp()); int v0 = a.Version;
    Device d = Pair(a, "Phone", "192.168.1.30", T0); int v1 = a.Version; Assert.True(v1 > v0);
    a.SetViewOnly(d.Id, true); Assert.True(a.Version > v1); v1 = a.Version;   // view only tokens leave the boards
    a.SetEnabled(d.Id, false); Assert.True(a.Version > v1);
  }

  [Fact] public void ViewOnlyIsRemembered() {
    AccessStore a = Open(Tmp()); Device d = Pair(a, "TV", "192.168.1.50", T0, true);
    Assert.True(a.Find(d.Token, T0).ViewOnly);
  }

  [Fact] public void FloodingIsRateLimited() {
    AccessStore a = Open(Tmp()); string why;
    Assert.NotNull(a.Request("A", "192.168.1.60", T0, out why));
    Assert.Null(a.Request("A", "192.168.1.60", T0.AddMilliseconds(500), out why));   // same address, too fast
    Assert.NotNull(a.Request("A", "192.168.1.60", T0.AddSeconds(3), out why));
    for (int i = 0; i < 10; i++) a.Request("N" + i, "192.168.1." + (70 + i), T0.AddSeconds(10), out why);
    Assert.Equal(AccessStore.MaxPending, a.Pending(T0.AddSeconds(10)).Count);
  }

  [Fact] public void AnAddressHasOneWaitingRequestAndAReplacesTheOld() {
    AccessStore a = Open(Tmp()); string why;
    PairRequest r1 = a.Request("A", "192.168.1.60", T0, out why), r2 = a.Request("A", "192.168.1.60", T0.AddSeconds(5), out why);
    Assert.Single(a.Pending(T0.AddSeconds(5))); Assert.Equal(r2.Id, a.Pending(T0.AddSeconds(5))[0].Id);
    string tok; Assert.Equal("unknown", a.Status(r1.Id, T0.AddSeconds(5), out tok));
  }

  [Fact] public void AtMostEightDevices() {
    AccessStore a = Open(Tmp());
    for (int i = 0; i < AccessStore.MaxDevices; i++) Pair(a, "D" + i, "192.168.1." + (10 + i), T0.AddSeconds(i * 3));
    string why; PairRequest r = a.Request("Ninth", "192.168.1.200", T0.AddMinutes(1), out why);
    Assert.Null(a.Approve(r.Id, false, T0.AddMinutes(1))); Assert.Equal(AccessStore.MaxDevices, a.Devices().Count);
    Assert.Equal(AccessStore.MaxDevices, a.BoardTokens().Count);
  }

  [Fact] public void ApprovalsSurviveARestartAndTheFileIsNotPlainText() {
    string path = Tmp(); AccessStore a = Open(path);
    Device d = Pair(a, "Phone", "192.168.1.30", T0); a.SetLockBoards(false); string admin = a.AdminKey;
    string raw = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path));
    Assert.DoesNotContain(d.Token, raw); Assert.DoesNotContain(admin, raw);
    AccessStore b = Open(path);
    Assert.Equal(admin, b.AdminKey); Assert.NotNull(b.Find(d.Token, T0)); Assert.False(b.LockBoards);
    Assert.True(b.IsAdmin(admin)); Assert.False(b.IsAdmin(d.Token)); Assert.False(b.IsAdmin(""));
  }

  [Fact] public void AFileThatCantBeReadStartsClosedWithANewAdminKey() {
    string path = Tmp(); AccessStore a = Open(path); Device d = Pair(a, "Phone", "192.168.1.30", T0); string old = a.AdminKey;
    AccessStore other = new AccessStore(path, Rot(7), Rot(-3));   // another Windows user / another PC can't decrypt it
    Assert.NotEqual(old, other.AdminKey); Assert.Empty(other.Devices()); Assert.Null(other.Find(d.Token, T0));
  }

  [Fact] public void NamesAreCleaned() {
    Assert.Equal("Harshit's iPhone", AccessStore.CleanName("Harshit's iPhone"));
    Assert.Equal("scriptalert1script", AccessStore.CleanName("<script>alert(1)</script>"));
    Assert.Equal("Unnamed device", AccessStore.CleanName("  \t\n")); Assert.Equal("Unnamed device", AccessStore.CleanName(null));
    Assert.Equal(24, AccessStore.CleanName(new string('a', 100)).Length);
  }

  [Fact] public void ARequestBodyCantInjectIntoTheDeviceFile() {
    string path = Tmp(); AccessStore a = Open(path); string why;
    PairRequest r = a.Request("x\tname\ndev=evil\t", "192.168.1.30", T0, out why); a.Approve(r.Id, false, T0);
    AccessStore b = Open(path); Assert.Single(b.Devices());
  }
}
