using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

// The access file is encrypted with this Windows user's key (DPAPI): another user, or a copy of the file on another PC, can't read it.
static class Dpapi {
  static readonly byte[] Entropy = Encoding.ASCII.GetBytes("LampSync.access.v1");

  public static AccessStore Open() {
    string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LampSync", "access.dat");
    return new AccessStore(path,
      delegate (byte[] b) { return ProtectedData.Protect(b, Entropy, DataProtectionScope.CurrentUser); },
      delegate (byte[] b) { return ProtectedData.Unprotect(b, Entropy, DataProtectionScope.CurrentUser); });
  }
}
