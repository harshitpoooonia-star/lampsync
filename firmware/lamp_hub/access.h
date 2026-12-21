// Who may command this board. Pure logic (no WiFi, no flash): tested on a PC in firmware/test/access_test.cpp.
// An unclaimed board (no admin key) is open, as before. Once the laptop claims it, only the admin key and the device
// tokens the admin added are accepted, and only the admin key may change settings or the token list.
// Tokens are kept as SHA-256 hashes. The board proves it holds the admin key with HMAC-SHA256 (see lamp_hub.ino handleState).
#pragma once
#include <string>
#include "mbedtls/md.h"

const int MAXTOK = 8;   // device tokens a board keeps; keys, tokens, salts and nonces are 32 lowercase hex characters

struct Access {
  String admin;               // empty = open board
  String salt;                // what the laptop made the admin key from; empty = claimed by an older Lamp Sync
  String tok[MAXTOK];         // token hashes; empty slot = free

  bool locked() const { return admin.length() > 0; }

  static bool isHex(const String &s, unsigned len) {
    if (s.length() != len) return false;
    for (unsigned i = 0; i < len; i++) { char c = s[i]; if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false; }
    return true;
  }
  static bool isKey(const String &k) { return isHex(k, 32); }

  // compares every character, so the time taken doesn't say how much of a guess was right
  static bool same(const String &a, const String &b) {
    if (a.length() != b.length()) return false;
    unsigned char d = 0;
    for (unsigned i = 0; i < a.length(); i++) d |= (unsigned char)(a[i] ^ b[i]);
    return d == 0;
  }

  // for MACs and hashes: a failed one is "", which must never match
  static bool sameMac(const String &a, const String &b) { return a.length() == 64 && same(a, b); }

  // 64 hex characters, or "" if the library reports an error
  static String sha256(const std::string &in, unsigned char out[32]) {
    if (mbedtls_md(mbedtls_md_info_from_type(MBEDTLS_MD_SHA256), (const unsigned char *)in.data(), in.size(), out) != 0) return "";
    char hex[65];
    for (int i = 0; i < 32; i++) { hex[2 * i] = "0123456789abcdef"[out[i] >> 4]; hex[2 * i + 1] = "0123456789abcdef"[out[i] & 15]; }
    hex[64] = 0;
    return hex;
  }
  static String sha256(const String &s) { unsigned char d[32]; return sha256(std::string(s.c_str()), d); }

  // built from plain SHA-256: mbedtls_md_hmac is gone in ESP32 core 4.0. Keys over 64 characters are not needed.
  static String hmac(const String &key, const String &msg) {
    if (key.length() > 64) return "";
    std::string in(64, 0x36), out(64, 0x5c);
    for (unsigned i = 0; i < key.length(); i++) { in[i] ^= key[i]; out[i] ^= key[i]; }
    unsigned char d[32];
    if (!sha256(in + msg.c_str(), d).length()) return "";
    return sha256(out + std::string((const char *)d, 32), d);
  }

  // what to keep for a token read from flash: a raw token from before v4 becomes its hash
  static String stored(const String &t) { return isKey(t) ? sha256(t) : isHex(t, 64) ? t : String(""); }

  String proof(const String &nonce, const String &address) const { return locked() && isKey(nonce) ? hmac(admin, nonce + "|" + address) : String(""); }
  bool mayRead(const String &nonce, const String &a) const { return locked() && isKey(nonce) && sameMac(a, hmac(admin, "read|" + nonce)); }

  bool isAdmin(const String &k) const { return locked() && same(k, admin); }
  bool isUser(const String &k) const {
    if (!isKey(k)) return false;
    String h = sha256(k);
    bool hit = false;
    for (int i = 0; i < MAXTOK; i++) if (sameMac(h, tok[i])) hit = true;
    return hit;
  }
  bool allows(const String &k) const { return !locked() || isAdmin(k) || isUser(k); }

  bool claim(const String &k, const String &s = "") {   // only an open board can be claimed
    if (locked() || !isKey(k) || (s.length() && !isKey(s))) return false;
    admin = k; salt = s;
    for (int i = 0; i < MAXTOK; i++) tok[i] = "";
    return true;
  }
  void unlock() { admin = ""; salt = ""; for (int i = 0; i < MAXTOK; i++) tok[i] = ""; }

  int add(const String &t) {                    // t is a token's hash; 0 ok, 1 not a hash, 2 list full
    if (!isHex(t, 64)) return 1;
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

  String listJson() const {                     // first 8 characters of each hash: enough for the laptop to compare, not enough to use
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
