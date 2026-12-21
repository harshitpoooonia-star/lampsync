// Who may command this board. Pure logic (no WiFi, no flash): tested on a PC in firmware/test/access_test.cpp.
// An unclaimed board (no admin key) is open, as before. Once the laptop claims it, only the admin key and the device
// tokens the admin added are accepted, and only the admin key may change settings or the token list.
#pragma once

const int MAXTOK = 8;   // device tokens a board keeps; keys and tokens are 32 lowercase hex characters

struct Access {
  String admin;               // empty = open board
  String tok[MAXTOK];         // empty slot = free

  bool locked() const { return admin.length() > 0; }

  static bool isKey(const String &k) {
    if (k.length() != 32) return false;
    for (unsigned i = 0; i < 32; i++) { char c = k[i]; if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false; }
    return true;
  }

  // compares every character, so the time taken doesn't say how much of a guess was right
  static bool same(const String &a, const String &b) {
    if (a.length() != b.length()) return false;
    unsigned char d = 0;
    for (unsigned i = 0; i < a.length(); i++) d |= (unsigned char)(a[i] ^ b[i]);
    return d == 0;
  }

  bool isAdmin(const String &k) const { return locked() && same(k, admin); }
  bool isUser(const String &k) const {
    bool hit = false;
    for (int i = 0; i < MAXTOK; i++) if (tok[i].length() && same(k, tok[i])) hit = true;
    return hit;
  }
  bool allows(const String &k) const { return !locked() || isAdmin(k) || isUser(k); }

  bool claim(const String &k) {                 // only an open board can be claimed
    if (locked() || !isKey(k)) return false;
    admin = k;
    for (int i = 0; i < MAXTOK; i++) tok[i] = "";
    return true;
  }
  void unlock() { admin = ""; for (int i = 0; i < MAXTOK; i++) tok[i] = ""; }

  int add(const String &t) {                    // 0 ok, 1 not a token, 2 list full
    if (!isKey(t) || same(t, admin)) return 1;
    int freeSlot = -1;
    for (int i = 0; i < MAXTOK; i++) {
      if (same(tok[i], t)) return 0;
      if (!tok[i].length() && freeSlot < 0) freeSlot = i;
    }
    if (freeSlot < 0) return 2;
    tok[freeSlot] = t;
    return 0;
  }

  int del(const String &prefix) {               // removes tokens starting with prefix (at least 8 characters); returns how many
    if (prefix.length() < 8) return 0;
    int n = 0;
    for (int i = 0; i < MAXTOK; i++) if (tok[i].length() && tok[i].startsWith(prefix)) { tok[i] = ""; n++; }
    return n;
  }

  String listJson() const {                     // first 8 characters of each token: enough for the laptop to compare, not enough to use
    String j = "{\"tokens\":[";
    int c = 0;
    for (int i = 0; i < MAXTOK; i++) if (tok[i].length()) { if (c++) j += ","; j += "\""; j += tok[i].substring(0, 8); j += "\""; }
    j += "]}";
    return j;
  }

  // UDP lines carry the key as their first word: "k=<key> a=4,50,0 b=..."
  bool udpAllowed(const String &line) const {
    if (!locked()) return true;
    if (!line.startsWith("k=")) return false;
    int e = line.indexOf(' ');
    String k = line.substring(2, e < 0 ? line.length() : e);
    return isAdmin(k) || isUser(k);
  }
};
