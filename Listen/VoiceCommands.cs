using System;
using System.Collections.Generic;

public class VoiceCommand {
  public string Query;     // lamp_hub command such as "lamp=a&c=12"; null for a brightness step
  public int LevelDelta;   // +1 brighter / -1 dimmer: the caller turns it into lvl=n from the lamp's current level
  public int Lamp = 2;     // 0, 1, or 2 = both (for LevelDelta)
  public string Say;       // shown in the app: "Lights off"
}

// The phrases the speech recogniser listens for, and what each means. Only these phrases are ever recognised, so
// the parser below only has to read them, not understand free speech.
// Power and colour phrases must name the lights ("lights off", "make it blue"): a bare "off" or "blue" overheard
// from a video or a chat does nothing. That was the false-trigger bug in the first Mac/iPhone voice control.
public static class VoiceCommands {
  // spoken name, lamp button (Lamp.Shade in LampSync.cs)
  static readonly string[] ColourNames = { "red", "red orange", "orange", "amber", "yellow", "green", "spring green", "cyan", "sky blue", "azure", "light blue", "blue", "purple", "violet", "pink", "white" };
  static readonly int[] ColourButtons = { 4, 8, 12, 16, 20, 5, 9, 13, 17, 21, 10, 6, 14, 18, 22, 7 };

  public static string[] Phrases() {
    List<string> l = new List<string>();
    string[] things = { "lights", "the lights", "lamps", "the lamps", "lamp", "the lamp", "left lamp", "the left lamp", "right lamp", "the right lamp" };
    foreach (string t in things) {
      l.Add(t + " on"); l.Add(t + " off");
      l.Add("turn " + t + " on"); l.Add("turn " + t + " off");
      l.Add("turn on " + t); l.Add("turn off " + t);
      l.Add(t + " brighter"); l.Add(t + " dimmer");
    }
    string[] before = { "lights", "the lights", "lamps", "lamp", "left lamp", "right lamp", "make it", "make the lights", "set the lights to", "lights to" };
    foreach (string p in before) foreach (string c in ColourNames) l.Add(p + " " + c);
    l.AddRange(new[] { "brighter", "dimmer", "brightness up", "brightness down", "party", "party mode", "rainbow", "rainbow mode", "screen sync", "screen mode" });
    return l.ToArray();
  }

  static bool Has(string padded, string word) { return padded.Contains(" " + word + " "); }

  // names: the lamps' names as the boards report them (a lamp the user named "Left" is the one "left lamp" means).
  public static VoiceCommand Parse(string text, string[] names) {
    if (string.IsNullOrWhiteSpace(text)) return null;
    string t = " " + text.ToLowerInvariant().Replace('-', ' ').Trim() + " ";
    int lamp = Has(t, "left") ? Side("left", 0, names) : Has(t, "right") ? Side("right", 1, names) : 2;
    string who = lamp == 2 ? "lamp=both" : "lamp=" + "ab"[lamp];
    string whoSay = lamp == 2 ? "Lights" : (names != null && names.Length > lamp ? names[lamp] : "Lamp") + " lamp";
    bool carrier = Has(t, "lights") || Has(t, "light") || Has(t, "lamps") || Has(t, "lamp");

    if (Has(t, "brighter") || Has(t, "brighten") || (Has(t, "brightness") && Has(t, "up"))) return new VoiceCommand { LevelDelta = 1, Lamp = lamp, Say = whoSay + " brighter" };
    if (Has(t, "dimmer") || Has(t, "dim") || (Has(t, "brightness") && Has(t, "down"))) return new VoiceCommand { LevelDelta = -1, Lamp = lamp, Say = whoSay + " dimmer" };
    if (Has(t, "party")) return new VoiceCommand { Query = "mode=party", Say = "Party" };
    if (Has(t, "rainbow")) return new VoiceCommand { Query = "mode=rainbow", Say = "Rainbow" };
    if (Has(t, "screen")) return new VoiceCommand { Query = "mode=sync&lamp=both&power=1", Say = "Screen sync" };

    int best = -1;   // longest colour name first, so "light blue" is not read as "blue"
    for (int i = 0; i < ColourNames.Length; i++)
      if (t.Contains(" " + ColourNames[i] + " ") && (best < 0 || ColourNames[i].Length > ColourNames[best].Length)) best = i;
    if (best >= 0 && (carrier || Has(t, "make it"))) return new VoiceCommand { Query = who + "&c=" + ColourButtons[best], Say = whoSay + " " + ColourNames[best] };

    bool on = Has(t, "on"), off = Has(t, "off");
    if (carrier && on != off) return new VoiceCommand { Query = who + "&power=" + (on ? 1 : 0), Say = whoSay + (on ? " on" : " off") };
    return null;
  }

  // "left"/"right" mean the lamp the user named that way; else lamp 0 / lamp 1.
  static int Side(string word, int fallback, string[] names) {
    if (names != null) for (int i = 0; i < names.Length && i < 2; i++) if (names[i] != null && names[i].ToLowerInvariant().Contains(word)) return i;
    return fallback;
  }
}
