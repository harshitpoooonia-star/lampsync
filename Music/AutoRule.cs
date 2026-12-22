using System.Runtime.InteropServices;

// What "Auto" follows: sound moves the lamps with the beat; silence hands them back to the screen, and so does a full-screen film or game.
public static class AutoRule {
  // windowsState is SHQueryUserNotificationState's answer: 2 full-screen app, 3 full-screen game, 4 presentation.
  public static bool FollowSound(double quietFor, bool auto, int windowsState) {
    return quietFor < 2.0 && !(auto && windowsState >= 2 && windowsState <= 4);
  }

  [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
  public static int WindowsState() {
    try { int s; return SHQueryUserNotificationState(out s) == 0 ? s : 0; } catch { return 0; }
  }
}
