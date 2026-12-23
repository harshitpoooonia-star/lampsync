// The real lamp_hub.ino, compiled on the PC against firmware/test/host. Run with firmware/test/run.sh.
#include <Arduino.h>   // angle brackets: the small Arduino.h beside this file belongs to access_test.cpp
#include "../lamp_hub/lamp_hub.ino"

#include <algorithm>
#include <cstring>
#include <fstream>
#include <set>
#include <sstream>

// ---------- case runner ----------
static std::map<std::string, void (*)()> &cases() { static std::map<std::string, void (*)()> c; return c; }
struct Reg { Reg(const char *n, void (*f)()) { cases()[n] = f; } };
#define CASE(n) static void n(); static Reg n##_reg(#n, n); static void n()
struct Failure { int line; std::string detail; };
#define CHECK(c) do { if (!(c)) throw Failure{__LINE__, #c}; } while (0)
#define CHECKM(c, msg) do { if (!(c)) throw Failure{__LINE__, std::string(#c) + " | " + (msg)}; } while (0)
// passes while the bug is there; fails the day the spec's condition holds
#define FIXED_GAP(id, wanted) do { if (!(wanted)) throw Failure{__LINE__, id " is back: " #wanted}; } while (0)
#define KNOWN_GAP(id, wanted) do { if (wanted) throw Failure{__LINE__, id " looks fixed: " #wanted}; } while (0)

int main(int argc, char **argv) {
  std::string n = argc > 1 ? argv[1] : "--list";
  if (n == "--list") { for (auto &c : cases()) printf("%s\n", c.first.c_str()); return 0; }
  if (!cases().count(n)) { printf("FAIL %s 0 no such case\n", n.c_str()); return 1; }
  try { cases()[n](); }
  catch (const Failure &f) { printf("FAIL %s %d %s\n", n.c_str(), f.line, f.detail.c_str()); return 1; }
  printf("ok %s\n", n.c_str());
  return 0;
}

// ---------- the board on the bench ----------
typedef std::vector<std::pair<std::string, std::string>> Args;
static const char *IP = "192.168.1.50", *FAKE_PASS = "fake-pass-000";
static std::string key(int i) { return std::string(32, "0123456789abcdef"[i % 16]); }   // obviously fake keys
// what /admin/add takes for a token, computed from the SHA-256 stand-in and not by the code under test
static std::string sha(const std::string &s) {
  unsigned char d[32]; std::string h;
  mbedtls_md(mbedtls_md_info_from_type(MBEDTLS_MD_SHA256), (const unsigned char *)s.data(), s.size(), d);
  for (int c : d) { h += "0123456789abcdef"[c >> 4]; h += "0123456789abcdef"[c & 15]; }
  return h;
}

static void run(uint32_t ms) { uint64_t end = fake::us + ms * 1000ULL; while (fake::us < end) { loop(); fake::us += 1000; } }
static void quietIr() { fake::rises.clear(); fake::highUs.clear(); }

static void power() { WiFi.known["HomeNet"] = FAKE_PASS; fake::flash["ssid"] = "HomeNet"; fake::flash["pass"] = FAKE_PASS; setup(); }
// connected, calibrated and settled
static void up() { power(); run(4000); quietIr(); udp.out.clear(); Serial.out.clear(); }

// every global back to its power-on value; only flash survives
static void reboot() {
  lamps[0] = Lamp(); lamps[1] = Lamp(); DRIVE[0] = DRIVE[1] = true; lampName[0] = "Left"; lampName[1] = "Right"; boardId = "";
  mode = SYNC; acc = Access(); onResend = 30000; irPow = 0; bar = 0; fx = 23; steps = 3; speed = 4; lastSync = lastCycle = lastHello = 0; npeers = nextPeer = 0;
  savedSsid = savedPass = trySsid = tryPass = tryResult = serialLine = ""; setupMode = trying = tryBegun = wasUp = everUp = false;
  tryAt = lostAt = lastReconnect = lastRetry = restartAt = ledUntil = lastLed = 0;
  WiFi.st = WL_DISCONNECTED; MDNS.name = ""; fake::us = 0; setup();
}

struct Resp { int code; std::string body; };
static Resp http(const std::string &path, const Args &q = {}, int method = HTTP_GET, const std::string &host = IP, std::map<std::string, std::string> hdr = {}) {
  server.query = q; server.host = host; server.headers = hdr; server.request(path, method);
  return {server.code, server.body};
}
static void udpIn(const std::string &line, IPAddress from = IPAddress(192, 168, 1, 9)) { udp.in.push_back({from, PORT, line}); readUdp(); }
static void usb(const std::string &line) { for (char c : line + "\n") Serial.in.push_back(c); readSerial(); }
static bool has(const std::string &s, const std::string &part) { return s.find(part) != std::string::npos; }
static std::string repoFile(const char *path) {
  std::ifstream f(std::string(getenv("REPO")) + "/" + path); std::stringstream s; s << f.rdbuf(); CHECK(f.good()); return s.str();
}

// times the blue LED changes in this much board time
static int flips(uint32_t ms) {
  int n = 0, last = fake::pins[BLUE_LED];
  for (uint64_t end = fake::us + ms * 1000ULL; fake::us < end;) { run(1); n += fake::pins[BLUE_LED] != last; last = fake::pins[BLUE_LED]; }
  return n;
}

// ---------- NEC decoder: reads the pin edges, knows nothing about press() ----------
struct Frame { uint64_t start, end; int addr0, addr1, cmd, inv; };
static std::vector<Frame> frames(int lamp) {
  int pin = lamp ? 27 : 13;
  auto &r = fake::rises[pin];
  std::vector<std::pair<uint64_t, uint64_t>> marks;   // carrier bursts: {start, end}
  for (size_t i = 0; i < r.size(); i++) {
    if (marks.empty() || r[i] - r[i - 1] > 100) marks.push_back({r[i], r[i] + 26});
    else { CHECK(r[i] - r[i - 1] == 26); marks.back().second = r[i] + 26; }        // 38 kHz carrier
  }
  for (auto h : fake::highUs[pin]) CHECK(h == 9);                                   // a third of each period lit
  auto len = [&](size_t i) { return marks[i].second - marks[i].first; };
  auto space = [&](size_t i) { return marks[i + 1].first - marks[i].second; };
  auto near = [](uint64_t v, uint64_t want) { return v >= want && v <= want + 26; };
  CHECK(marks.size() % 34 == 0);                                                    // lead, 32 bits, stop
  std::vector<Frame> out;
  for (size_t m = 0; m < marks.size(); m += 34) {
    CHECK(near(len(m), 9000)); CHECK(space(m) == 4500);
    uint32_t bits = 0;
    for (int b = 0; b < 32; b++) {
      CHECK(near(len(m + 1 + b), 560));
      uint64_t s = space(m + 1 + b);
      CHECK(s == 560 || s == 1690);
      if (s == 1690) bits |= 1u << b;                                               // lowest bit first
    }
    CHECK(near(len(m + 33), 560));
    out.push_back({marks[m].first, marks[m + 33].second, (int)(bits & 255), (int)(bits >> 8 & 255), (int)(bits >> 16 & 255), (int)(bits >> 24)});
  }
  return out;
}
static std::vector<int> cmds(int lamp) { std::vector<int> v; for (auto &f : frames(lamp)) v.push_back(f.cmd); return v; }
static int count(int lamp, int cmd) { auto v = cmds(lamp); return std::count(v.begin(), v.end(), cmd); }

// the remote's buttons, stated here on their own: brighter, dimmer, off, on, white, 15 hues, 4 effects
static const std::set<int> COLOURS = {4, 5, 6, 7, 8, 9, 10, 12, 13, 14, 16, 17, 18, 20, 21, 22}, EFFECTS = {11, 15, 19, 23};
static bool isButton(int c) { return (c >= 0 && c <= 3) || COLOURS.count(c) || EFFECTS.count(c); }

// ---------- random input ----------
static std::string pick(std::mt19937 &r, const std::vector<std::string> &v) { return v[r() % v.size()]; }
static std::string randomToken(std::mt19937 &r) {
  std::string k = pick(r, {"a", "b", "lamp", "mode", "fx", "speed", "steps", "calib", "identify", "c", "power", "lvl", "", "x", "k"});
  std::string v = pick(r, {"a", "b", "both", "sync", "colour", "rainbow", "party", "fx", "", "-1", "0", "1", "7", "11", "23", "255", "256", "999999999999", "4,50,0", "22,100,1", "3,9,9", "7,,", "1"});
  if (r() % 3 == 0) v = std::to_string((int)(r() % 40) - 5);
  if (r() % 8 == 0) { v = ""; for (int n = r() % 9; n > 0; n--) v += (char)(1 + r() % 255); }
  return r() % 10 == 0 ? v + k : k + "=" + v;
}
static std::string randomLine(std::mt19937 &r) { std::string s; for (int n = r() % 6; n > 0; n--) s += randomToken(r) + " "; return s; }

// ==================== infrared ====================
CASE(irc_nec_frame) {
  up();
  for (int b : {0, 1, 2, 3, 7, 4, 22, 11, 23, 0x55, 0xAA}) {
    quietIr(); uint64_t t = fake::us; press(0, b);
    auto f = frames(0);
    CHECKM(f.size() == 1 && f[0].addr0 == 0x00 && f[0].addr1 == 0xEF && f[0].cmd == b && f[0].inv == (~b & 255), std::to_string(b));
    CHECK(fake::us - t > 60000 && fake::us - t < 80000);
    CHECK(frames(1).empty() && fake::level[13] == 0);                               // left lamp's pin only, left dark
  }
  quietIr(); press(1, 3); CHECK(frames(0).empty() && cmds(1) == std::vector<int>{3});
}

CASE(irc_boot_sequence) {
  power(); run(4000);
  std::vector<int> want = {3, 1, 1, 1, 1, 1, 7, 7};      // ON, steps + 2 dimmer presses, white, then only re-sends
  for (int i = 0; i < 2; i++) { auto c = cmds(i); c.resize(want.size()); CHECK(c == want); CHECK(lamps[i].atLevel == 0 && lamps[i].level == 2); }
}

CASE(irc_gap_between_presses) {
  const int ITERATIONS = 900, SEED = 11;
  std::mt19937 r(SEED);
  up();
  uint64_t lastEnd[2] = {0, 0}; int seen = 0;
  for (int it = 0; it < ITERATIONS; it++) {
    std::string in;
    if (r() % 12 == 0) { in = "drives=" + pick(r, {"a", "b", "ab"}); http("/config", {{"drives", in.substr(7)}}); }
    else { in = randomLine(r); apply(String(in)); }
    uint32_t ms = r() % 3 ? r() % 200 : r() % 1500;
    if (r() % 60 == 0) ms = 40000;
    quietIr(); run(ms);
    for (int i = 0; i < 2; i++) for (auto &f : frames(i)) {
      std::string why = "seed " + std::to_string(SEED) + " iteration " + std::to_string(it) + " lamp " + std::to_string(i) + " button " + std::to_string(f.cmd) + " after " + in;
      CHECKM(DRIVE[i], why);
      CHECKM(isButton(f.cmd), why);
      CHECKM(!lastEnd[i] || f.start - lastEnd[i] >= 129000, why);                   // 130 ms on a whole-millisecond clock
      lastEnd[i] = f.end; seen++;
    }
  }
  CHECK(seen > 500);
}

CASE(irc_apply_random_bytes) {
  const int ITERATIONS = 20000, SEED = 12;
  std::mt19937 r(SEED);
  up();
  for (int it = 0; it < ITERATIONS; it++) {
    std::string in = randomLine(r);
    if (r() % 4 == 0) for (int n = r() % 60; n > 0; n--) in += (char)(1 + r() % 255);
    apply(String(in));
    std::string why = "seed " + std::to_string(SEED) + " iteration " + std::to_string(it) + " input " + in;
    CHECKM(mode >= SYNC && mode <= FX, why);
    CHECKM(speed >= 1 && speed <= 8, why);
    CHECKM(steps >= 2 && steps <= 10, why);
    CHECKM(EFFECTS.count(fx), why);
    for (auto &l : lamps) {
      CHECKM(COLOURS.count(l.colour) && COLOURS.count(l.syncColour), why);
      CHECKM(l.level >= 0 && l.level <= 9, why);
      CHECKM(l.syncBright >= -1 && l.syncBright <= 100, why);
    }
    if (it % 20 == 0) { quietIr(); run(r() % 300); for (int i = 0; i < 2; i++) for (int c : cmds(i)) CHECKM(isButton(c), why); }
  }
}

CASE(irc_colour_buttons) {
  up();
  std::vector<int> order = {4, 8, 12, 16, 20, 5, 9, 13, 17, 21, 10, 6, 14, 18, 22};
  CHECK(std::vector<int>(HUES, HUES + NHUES) == order);
  for (int c = -3; c < 40; c++) {
    apply("c=7"); apply(String("c=") + String(c));
    CHECKM(lamps[0].colour == (COLOURS.count(c) ? c : 7), std::to_string(c));
  }
  apply("c=7"); run(500);
  for (int c : order) { quietIr(); apply(String("c=") + String(c)); run(400); CHECKM(cmds(0) == std::vector<int>{c} && cmds(1) == std::vector<int>{c}, std::to_string(c)); }
  quietIr(); apply("lamp=b c=7"); run(400); CHECK(cmds(0).empty() && cmds(1) == std::vector<int>{7} && mode == COLOUR);
}

CASE(irc_off_on_and_resend) {
  up(); apply("c=4"); run(2000);
  quietIr(); run(6000);
  auto f = frames(0);
  CHECK(f.size() == 3 && f[0].cmd == 4 && f[2].cmd == 4);
  for (size_t i = 1; i < f.size(); i++) CHECK(f[i].start - f[i - 1].end >= 1999000 && f[i].start - f[i - 1].end < 2100000);
  quietIr(); apply("lamp=a power=0"); run(6000);
  auto off = cmds(0); CHECK(off.size() >= 3 && std::count(off.begin(), off.end(), 2) == (int)off.size());
  CHECK(!lamps[0].isOn && lamps[1].isOn);
  quietIr(); apply("lamp=a power=1"); run(600);
  CHECK((cmds(0) == std::vector<int>{3, 4}));                                       // ON, then the colour again
}

CASE(irc_on_resend_interval) {
  up(); apply("c=4"); run(500);
  quietIr(); run(65000);
  auto f = frames(0); std::vector<uint64_t> on;
  for (size_t i = 0; i < f.size(); i++) if (f[i].cmd == 3) { on.push_back(f[i].start); CHECK(i + 1 < f.size() && f[i + 1].cmd == 4); }
  CHECK(on.size() == 2 && on[1] - on[0] >= 30000000 && on[1] - on[0] < 30500000);
  CHECK(http("/config", {{"onr", "5"}}).code == 200);
  quietIr(); run(20000); CHECK(count(0, 3) >= 3 && count(0, 3) <= 4);
  http("/config", {{"onr", "0"}}); quietIr(); run(90000); CHECK(count(0, 3) == 0);
  http("/config", {{"onr", "9999"}}); CHECK(onResend == 600000 && fake::flash["onr"] == "600");
  http("/config", {{"onr", "-4"}}); CHECK(onResend == 0);
}

CASE(irc_brightness_one_step) {
  up(); apply("mode=colour steps=10 lvl=0"); run(4000); CHECK(lamps[0].atLevel == 0);
  quietIr(); apply("lvl=99"); CHECK(lamps[0].level == 9); run(6000);
  uint64_t last = 0; int ups = 0;
  for (auto &f : frames(0)) if (f.cmd == 0) { CHECK(!last || f.start - last >= 349000); last = f.start; ups++; }
  CHECK(ups == 9 && lamps[0].atLevel == 9);
  quietIr(); apply("lvl=6"); run(3000); CHECK(count(0, 1) == 3 && count(0, 0) == 0 && lamps[0].atLevel == 6);
}

CASE(irc_calibration) {
  up(); apply("mode=colour");
  for (int s = 2; s <= 10; s++) {
    quietIr(); apply(String("steps=") + String(s)); run(8000);
    CHECKM(count(0, 1) == s + 2 && count(1, 1) == s + 2, std::to_string(s));
    CHECK(lamps[0].atLevel == std::min(lamps[0].level, s - 1));
  }
  apply("steps=1"); CHECK(steps == 2); apply("steps=50"); CHECK(steps == 10);
  run(8000); quietIr(); apply("calib=1"); CHECK(lamps[0].atLevel == -1 && lamps[0].calib == 12); run(12000); CHECK(count(0, 1) == 12);
}

CASE(irc_default_three_steps) {
  up(); CHECK(steps == 3 && lamps[0].level == 2);
  apply("mode=colour lvl=9"); run(2000); CHECK(lamps[0].atLevel == 2);                          // never above the third step until someone sends steps=
  quietIr(); apply("a=7,100,0 b=7,100,0"); run(2000); CHECK(count(0, 0) == 0 && lamps[0].atLevel == 2);
}

CASE(irc_sync_line) {
  up(); apply("lamp=both mode=sync");
  apply("a=4,55,0 b=22,5,0"); run(1500);
  CHECK(lamps[0].shown == 4 && lamps[1].shown == 22 && lamps[0].atLevel == 2 && lamps[1].atLevel == 0);
  apply("a=4,30,0"); run(800); CHECK(lamps[0].atLevel == 1);                        // 30% is the middle of 5..55
  apply("a=4,45,0"); run(800); CHECK(lamps[0].atLevel == 1);                        // 1.6 is within 0.7 of 1: stays
  for (const char *bad : {"a=11,50,0", "a=2,50,0", "a=4", "a=4,50"}) { apply(bad); CHECKM(lamps[0].syncColour == 4 && lamps[0].syncBright == 45, bad); }
  apply("a=4,500,0"); CHECK(lamps[0].syncBright == 100);
  quietIr(); apply("a=4,50,1"); run(400); CHECK(count(0, 2) == 1 && !lamps[0].isOn && lamps[1].isOn && lamps[0].power);
  run(4200); CHECK(!lamps[0].isOn && syncLive()); run(600); CHECK(lamps[0].isOn && !syncLive());   // 5 s without a line
  apply("c=7"); apply("a=4,50,1"); run(400); CHECK(lamps[0].isOn);                   // dark only counts in sync mode
}

CASE(irc_identify) {
  up();
  quietIr(); apply("identify=b"); run(2900);
  auto f = frames(1); CHECK(f.size() >= 7 && frames(0).size() <= 2);
  for (size_t i = 0; i < f.size(); i++) { CHECK(f[i].cmd == (i % 2 ? 3 : 2)); CHECK(!i || f[i].start - f[i - 1].end >= 349000); }
  run(1500); CHECK(lamps[1].isOn && lamps[1].shown == 7);                           // back to what it was
}

CASE(irc_fx_quiet) {
  up(); apply("mode=colour"); run(1500);
  for (int e : {11, 15, 19, 23}) {
    quietIr(); apply(String("fx=") + String(e)); run(65000);
    CHECKM(cmds(0) == std::vector<int>{e} && cmds(1) == std::vector<int>{e}, std::to_string(e));
    CHECK(mode == FX);
  }
  quietIr(); apply("fx=23"); run(1000); CHECK(cmds(0) == std::vector<int>{23});       // the same effect again is sent again
  apply("c=7"); apply("fx=12"); CHECK(mode == COLOUR && fx == 23);
}

CASE(irc_modes_and_cycle) {
  up();
  apply("mode=rainbow speed=4"); CHECK(mode == RAINBOW);
  std::vector<int> order(HUES, HUES + NHUES);
  auto at = [&](int c) { return (int)(std::find(order.begin(), order.end(), c) - order.begin()); };
  run(1000);
  for (int n = 0; n < 40; n++) {
    int before = at(lamps[0].cycle); uint32_t t = lastCycle; run(250);
    CHECK(lastCycle - t >= 250 && lastCycle - t <= 252);
    CHECK(at(lamps[0].cycle) == (before + 1) % 15 && at(lamps[1].cycle) == (at(lamps[0].cycle) + 7) % 15);
  }
  apply("mode=party speed=99"); CHECK(mode == PARTY && speed == 8);
  for (int n = 0; n < 100; n++) { int before = lamps[0].cycle; run(125); CHECK(lamps[0].cycle != before && at(lamps[0].cycle) < 15); }
  apply("speed=0"); CHECK(speed == 1);
  apply("mode=disco"); CHECK(mode == PARTY);
  apply("mode=colour"); CHECK(mode == COLOUR); int c = lamps[0].cycle; run(3000); CHECK(lamps[0].cycle == c);
}

CASE(irc_drives) {
  up(); CHECK(MDNS.name == "lamps");
  quietIr(); CHECK(http("/config", {{"drives", "b"}}).code == 200);
  CHECK(MDNS.name == "lamps2" && fake::flash["drive"] == "2");
  apply("c=4"); run(5000);
  CHECK(frames(0).empty() && count(1, 1) == 5 && count(1, 3) >= 1 && count(1, 4) >= 1);   // fresh ON, calibration, colour
  CHECK(lamps[0].shown == 4 && lamps[0].isOn && lamps[0].atLevel == 2);               // the other lamp is still tracked
  apply("lamp=a power=0"); run(500); CHECK(!lamps[0].isOn && frames(0).empty() && has(http("/state").body, "\"drives\":\"b\""));
  http("/config", {{"drives", "x"}}); CHECK(driveStr() == "b");
  http("/config", {{"drives", "ab"}}); CHECK(MDNS.name == "lamps" && driveStr() == "ab");
}

CASE(irc_ir_power) {
  up(); CHECK(fake::cap[13] == 0 && fake::cap[27] == 0);
  for (int v : {-1, 0, 1, 2, 3, 9}) {
    http("/config", {{"irpow", std::to_string(v)}});
    int want = v < 0 ? 0 : v > 3 ? 3 : v;
    CHECK(fake::cap[13] == want && fake::cap[27] == want && fake::flash["irpow"] == std::to_string(want));
  }
}

CASE(irc_clock_wrap) {
  power(); fake::us = (0x100000000ULL - 3000) * 1000; run(1500); quietIr();
  apply("c=4"); run(6000); CHECK(millis() < 100000);                                 // the clock has wrapped
  auto f = frames(0); CHECK(f.size() >= 3 && f.size() < 20);
  for (size_t i = 1; i < f.size(); i++) CHECK(f[i].start - f[i - 1].end >= 129000 && f[i].start - f[i - 1].end < 2100000);
  fake::us = (0x200000000ULL - 2000) * 1000; apply("mode=sync a=4,50,1"); run(4000); CHECK(!lamps[0].isOn); run(1500); CHECK(lamps[0].isOn);
  fake::us = (0x300000000ULL - 1000) * 1000; apply("mode=rainbow speed=4"); run(1000); int c = lamps[0].cycle; run(260); CHECK(lamps[0].cycle != c);
  apply("mode=colour");
  fake::us = (0x400000000ULL - 100) * 1000; startTry("Other", "fake-pass-111"); WiFi.known["Other"] = "fake-pass-111"; run(300); CHECK(trying && !tryBegun); run(400); CHECK(!trying && savedSsid == "Other");
}

// ==================== HTTP, UDP, serial ====================
CASE(brd_command_keys) {
  up();
  CHECK(http("/cmd", {{"lamp", "b"}, {"c", "4"}, {"lvl", "1"}}).code == 200 && server.body == "ok");
  CHECK(lamps[1].colour == 4 && lamps[1].level == 1 && lamps[0].colour == 7 && lamps[0].level == 2);
  http("/cmd", {{"lamp", "a"}, {"power", "0"}}); CHECK(!lamps[0].power && lamps[1].power);
  http("/cmd", {{"power", "1"}, {"mode", "rainbow"}, {"speed", "7"}}); CHECK(lamps[0].power && mode == RAINBOW && speed == 7);
  http("/cmd", {{"fx", "15"}}); CHECK(fx == 15 && mode == FX);
  http("/cmd", {{"steps", "4"}}); CHECK(steps == 4 && lamps[0].calib == 6);
  run(5000); http("/cmd", {{"calib", "1"}}); CHECK(lamps[0].calib == 6);
  http("/cmd", {{"identify", "a"}}); CHECK(lamps[0].identUntil && !lamps[1].identUntil);
  udpIn("a=4,50,0 b=8,50,0"); CHECK(lamps[0].syncColour == 4 && lamps[1].syncColour == 8 && syncLive());
}

CASE(brd_config_names_identify) {
  up();
  http("/config", {{"na", "  Desk  "}, {"nb", "abcdefghijklmnopqrstuvwxyz"}});
  CHECK(lampName[0] == "Desk" && lampName[1] == "abcdefghijklmnopqrst" && fake::flash["na"] == "Desk");
  http("/config", {{"na", "   "}, {"nb", ""}}); CHECK(lampName[0] == "Desk" && lampName[1].length() == 20);
  http("/config", {{"na", "a\"b\\c\nd"}}); CHECK(has(http("/state").body, "\"names\":[\"a\\\"b\\\\c d\""));
  http("/config", {{"drives", "a"}}); run(3000);
  CHECK(http("/config", {{"identify", "1"}}).code == 200 && lamps[0].identUntil && !lamps[1].identUntil);
  CHECK(flips(2000) >= 15);
}

CASE(brd_state_fields) {
  up(); apply("c=4"); run(2000);
  CHECK(http("/state").code == 200);
  CHECK(server.body == "{\"id\":\"ABCD\",\"v\":4,\"drives\":\"ab\",\"names\":[\"Left\",\"Right\"],\"ssid\":\"HomeNet\",\"rssi\":-40,\"ip\":\"192.168.1.50\",\"setup\":false,\"irpow\":0,\"bar\":0,"
                       "\"mode\":\"colour\",\"fx\":23,\"steps\":3,\"speed\":4,\"onr\":30,\"locked\":false,\"sync\":false,\"lamps\":["
                       "{\"power\":true,\"on\":true,\"shown\":4,\"colour\":4,\"level\":2,\"at\":2},{\"power\":true,\"on\":true,\"shown\":4,\"colour\":4,\"level\":2,\"at\":2}]}");
}

CASE(brd_state_hides_password) {
  const int ITERATIONS = 1000, SEED = 13;
  std::mt19937 r(SEED);
  up();
  auto name = [&](int max) { std::string s; for (int n = r() % max; n > 0; n--) s += pick(r, {"a", "Z", "\"", "\\", "\n", "\t", ",", "}", "é", " ", "%s"}); return s; };
  for (int it = 0; it < ITERATIONS; it++) {
    std::string pass = "SECRETFAKE" + std::to_string(r()), ssid = name(30);
    fake::flash = {{"ssid", ssid}, {"pass", pass}, {"na", name(25)}, {"nb", name(25)}};
    load(); WiFi.cur = ssid; WiFi.nets = {{ssid, -50, 1}}; WiFi.st = r() % 2 ? WL_CONNECTED : WL_DISCONNECTED;
    Serial.out.clear(); usb("info"); usb("scan");
    std::string out = Serial.out + http("/state").body + http("/wifistatus").body + http("/scan").body + http("/scan").body + http("/").body;
    std::string why = "seed " + std::to_string(SEED) + " iteration " + std::to_string(it) + " ssid " + ssid;
    CHECKM(!has(out, "SECRETFAKE"), why);
    CHECKM(has(out, "INFO {"), why);
  }
}

CASE(brd_settings_survive_restart) {
  const int ITERATIONS = 500, SEED = 14;
  std::mt19937 r(SEED);
  up();
  auto snap = [] {
    std::string s = String(mode).std() + "/" + String(fx).std() + "/" + String(steps).std() + "/" + String(speed).std() + "/" + driveStr().std() + "/" + lampName[0].std() + "/" + lampName[1].std() + "/" +
                    String(irPow).std() + "/" + String(onResend).std() + "/" + savedSsid.std() + "/" + savedPass.std() + "/" + acc.admin.std() + "/" + acc.salt.std();
    for (auto &l : lamps) s += "/" + String(l.colour).std() + "," + String(l.level).std() + "," + String((int)l.power).std();
    if (acc.locked()) for (auto &t : acc.tok) s += "/" + t.std();   // an open board forgets tokens on restart
    return s;
  };
  std::vector<std::string> colours = {"4", "5", "6", "7", "8", "9", "10", "12", "13", "14", "16", "17", "18", "20", "21", "22"};
  for (int it = 0; it < ITERATIONS; it++) {
    Args admin = {{"k", key(1)}};
    for (int n = r() % 6 + 1; n > 0; n--) {
      int what = r() % 8;
      auto with = [&](const std::string &a, const std::string &v) { Args q = admin; q.push_back({a, v}); return q; };
      if (what == 0) http("/cmd", with(pick(r, {"mode"}), pick(r, {"sync", "colour", "rainbow", "party", "fx"})));
      else if (what == 1) http("/cmd", with(pick(r, {"fx", "speed", "steps"}), pick(r, {"0", "2", "8", "10", "11", "15", "19", "23"})));
      else if (what == 2) { Args q = with("lamp", pick(r, {"a", "b", "both"})); q.push_back({"c", pick(r, colours)}); q.push_back({"lvl", std::to_string(r() % 10)}); q.push_back({"power", pick(r, {"0", "1"})}); http("/cmd", q); }
      else if (what == 3) http("/config", with(pick(r, {"drives"}), pick(r, {"a", "b", "ab"})));
      else if (what == 4) http("/config", with(pick(r, {"na", "nb"}), "lamp " + std::to_string(r())));
      else if (what == 5) http("/config", with(pick(r, {"irpow", "onr"}), std::to_string(r() % 700)));
      else if (what == 6) http(pick(r, {"/admin/claim", "/admin/unlock"}), with("s", pick(r, {"", key(5), key(6)})));
      else http(pick(r, {"/admin/add", "/admin/del"}), with("t", sha(key(2 + r() % 12))));
    }
    std::string before = snap();
    reboot();
    CHECKM(snap() == before, "seed " + std::to_string(SEED) + " iteration " + std::to_string(it) + " before " + before + " after " + snap());
  }
}

CASE(brd_serial_lines) {
  up(); acc.claim(String(key(1))); saveAccess();
  usb("info"); CHECK(Serial.out.rfind("INFO {\"id\":\"ABCD\"", 0) == 0 && has(Serial.out, "\"locked\":true") && has(Serial.out, "\"lamps\":["));
  WiFi.nets = {{"", -20, 1}, {"Cafe\"", -30, 0}, {"Home", -50, 1}, {"Home", -70, 1}, {"Weak", -80, 1}};
  Serial.out.clear(); usb("scan\r");
  CHECK(Serial.out == "NETS [{\"ssid\":\"Cafe\\\"\",\"rssi\":-30,\"lock\":false},{\"ssid\":\"Home\",\"rssi\":-50,\"lock\":true},{\"ssid\":\"Weak\",\"rssi\":-80,\"lock\":true}]\n");
  Serial.out.clear(); usb("unlock"); CHECK(Serial.out == "UNLOCKED\n" && !acc.locked() && fake::flash["adm"] == "");
  Serial.out.clear(); usb("wifi\tOther\tfake-pass-111"); CHECK(Serial.out == "WIFI trying\n" && trying && trySsid == "Other" && tryPass == "fake-pass-111");
  Serial.out.clear(); WiFi.known["Other"] = "fake-pass-111"; run(1000); CHECK(has(Serial.out, "WIFI ok 192.168.1.50\n") && fake::flash["ssid"] == "Other");
  Serial.out.clear(); usb("wifi\t\tx"); usb("wifi"); usb("hello"); CHECK(Serial.out == "" && !trying);
}

CASE(brd_boot_and_ota) {
  power(); CHECK(has(Serial.out, "READY lamp_hub v4 id=ABCD\n") && WiFi.begun.back() == "HomeNet" && WiFi.modeNow == WIFI_STA);
  run(100); CHECK(MDNS.name == "lamps" && ArduinoOTA.begun == 1 && ArduinoOTA.host == "lamps" && ArduinoOTA.pass == OTA_PASS);
  CHECK(has(Serial.out, "IP 192.168.1.50  http://lamps.local\n"));
  WiFi.st = WL_DISCONNECTED; run(2000); WiFi.st = WL_CONNECTED; run(100); CHECK(ArduinoOTA.begun == 1);
  CHECK(has(repoFile("firmware/lamp_hub/ota_secret.h.example"), "#define OTA_PASS \"change-me\""));
  CHECK(has(repoFile("firmware/.gitignore"), "lamp_hub/ota_secret.h"));
}

CASE(brd_setup_hotspot_no_network) {
  setup();
  CHECK(setupMode && WiFi.apName == "LampHub-ABCD" && WiFi.apPass == "lampsetup" && WiFi.modeNow == WIFI_AP_STA && !WiFi.autoReconnect && dns.port == 53 && dns.domain == "*");
  run(300000); CHECK(WiFi.begun.empty());
}

CASE(brd_hotspot_timers) {
  fake::flash["ssid"] = "HomeNet"; fake::flash["pass"] = FAKE_PASS; setup();   // saved but out of range
  run(14900); CHECK(!setupMode); run(200); CHECK(setupMode);
  WiFi.begun.clear(); WiFi.stations = 1; run(300000); CHECK(WiFi.begun.empty());     // someone is on the hotspot
  WiFi.stations = 0; run(1000); CHECK(WiFi.begun.size() == 1);
  run(119000); CHECK(WiFi.begun.size() == 1); run(3000); CHECK(WiFi.begun.size() == 2);
  WiFi.known["HomeNet"] = FAKE_PASS; run(122000); CHECK(restartAt && !fake::restarts); run(5100); CHECK(fake::restarts > 0);
}

CASE(brd_wifi_lost) {
  up();
  WiFi.st = WL_DISCONNECTED; run(9900); CHECK(WiFi.reconnects == 0); run(200); CHECK(WiFi.reconnects == 1);
  run(49500); CHECK(!setupMode && WiFi.reconnects == 5); run(600); CHECK(setupMode);
}

CASE(brd_switch_network) {
  up(); WiFi.begun.clear();
  CHECK(http("/wifi", {{"ssid", "Nope"}, {"pass", "fake-pass-222"}}, HTTP_POST).body == "trying");
  run(400); CHECK(WiFi.begun.empty()); run(200); CHECK(WiFi.begun.back() == "Nope");
  CHECK(has(http("/wifistatus").body, "{\"trying\":true,\"result\":\"\"}"));
  run(15200); CHECK(has(Serial.out, "WIFI fail\n")); CHECK(!trying && WiFi.begun.back() == "HomeNet" && WiFi.status() == WL_CONNECTED);
  CHECK(http("/wifistatus").body == "{\"trying\":false,\"result\":\"fail\"}" && fake::flash["ssid"] == "HomeNet");
  WiFi.known["Other"] = "";                                                          // an open network
  http("/wifi", {{"ssid", "Other"}, {"pass", ""}}, HTTP_POST); run(700);
  CHECK(fake::flash["ssid"] == "Other" && fake::flash["pass"] == "" && http("/wifistatus").body == "{\"trying\":false,\"result\":\"ok 192.168.1.50\"}" && !restartAt);
  for (auto bad : std::vector<std::pair<std::string, std::string>>{{"", "fake-pass-222"}, {std::string(33, 'n'), ""}, {"n", "1234567"}, {"n", std::string(64, 'p')}})
    CHECK(http("/wifi", {{"ssid", bad.first}, {"pass", bad.second}}, HTTP_POST).code == 400 && !trying);
  CHECK(http("/wifi", {{"ssid", std::string(32, 'n')}, {"pass", std::string(63, 'p')}}, HTTP_POST).code == 200);
  CHECK(http("/wifi", {{"ssid", "n"}}, HTTP_GET).code == 404);
}

CASE(brd_scan_route) {
  up(); WiFi.nets = {{"Home", -50, 1}};
  CHECK(http("/scan").code == 200 && server.body == "{\"scanning\":true}");
  CHECK(http("/scan").body == "{\"nets\":[{\"ssid\":\"Home\",\"rssi\":-50,\"lock\":true}]}");
}

CASE(brd_root_and_not_found) {
  up();
  CHECK(http("/").code == 200 && server.body == PAGE && server.type == "text/html");
  acc.claim(String(key(1))); CHECK(http("/").body == LOCKED_PAGE && has(server.body, "This lamp is locked"));
  CHECK(http("/generate_204").code == 404 && server.body == "not found");
  startSetupMode();
  CHECK(http("/generate_204").code == 302 && server.sent["Location"] == "http://192.168.4.1/");
  CHECK(http("/").body == PAGE);
}

CASE(brd_host_and_origin) {
  up();
  std::vector<Args> none = {{}};
  auto ok = [&](const std::string &host, std::map<std::string, std::string> h = {}) { return http("/cmd", {{"c", "4"}}, HTTP_GET, host, h).code; };
  CHECK(ok(IP) == 200 && ok("lamps.local") == 200 && ok("LAMPS.local:80") == 200);
  CHECK(ok(IP, {{"Origin", std::string("http://") + IP}, {"Referer", std::string("http://") + IP + "/x?y=1"}}) == 200);
  apply("c=7"); auto flash = fake::flash;
  for (const char *h : {"evil.example", "lamps2.local", "192.168.4.1", "192.168.1.5", ""}) CHECKM(ok(h) == 403, h);
  CHECK(ok(IP, {{"Origin", "http://evil.example"}}) == 403);
  CHECK(ok(IP, {{"Referer", "https://evil.example/lamps.local"}}) == 403);
  CHECK(ok(IP, {{"Origin", "null"}}) == 403);
  for (const char *p : {"/cmd", "/config", "/wifi", "/admin/claim", "/admin/unlock", "/admin/add", "/admin/del", "/admin/list"})
    CHECKM(http(p, {{"k", key(1)}, {"c", "4"}, {"drives", "a"}, {"ssid", "x"}, {"t", key(2)}}, HTTP_POST, "evil.example").code == 403, p);
  CHECK(fake::flash == flash && !trying && !acc.locked() && lamps[0].colour == 7);
  for (const char *p : {"/state", "/scan", "/wifistatus", "/"}) CHECKM(http(p, {}, HTTP_GET, "evil.example").code == 200, p);   // reading is not checked
  startSetupMode(); CHECK(ok("192.168.4.1") == 200);
}

CASE(brd_hello_and_peers) {
  up(); udp.out.clear(); run(10000);
  CHECK(udp.out.size() == 10);
  for (size_t i = 0; i < udp.out.size(); i++) {
    CHECK(udp.out[i].data == "hello id=ABCD v=4 drives=ab locked=0" && udp.out[i].ip.toString() == "255.255.255.255" && udp.out[i].port == (i % 2 ? 4210 : 4211));
  }
  udpIn("hello id=ABCD v=3", IPAddress(192, 168, 1, 50)); CHECK(npeers == 0);       // its own broadcast
  udpIn("hello id=1111 v=3", IPAddress(192, 168, 1, 21)); udpIn("hello id=1111 v=3", IPAddress(192, 168, 1, 22));
  CHECK(npeers == 1 && peers[0].ip.toString() == "192.168.1.22");
  udpIn("hello", IPAddress(192, 168, 1, 23)); CHECK(npeers == 2 && peers[1].id == "192.168.1.23");
  udp.out.clear(); http("/cmd", {{"k", key(3)}, {"lamp", "a"}, {"power", "0"}});
  CHECK(udp.out.size() == 2 && udp.out[0].data == "lamp=a power=0 " && udp.out[0].port == 4210 && udp.out[0].ip.toString() == "192.168.1.22");
  udp.out.clear(); udpIn("lamp=a power=1"); CHECK(udp.out.empty() && lamps[0].power);  // UDP commands are not passed on
  acc.claim(String(key(1))); udp.out.clear(); http("/cmd", {{"k", key(1)}, {"power", "0"}}); CHECK(udp.out.empty() && !lamps[0].power);
  udp.out.clear(); lastHello = 0; hello(); CHECK(udp.out[0].data == "hello id=ABCD v=4 drives=ab locked=1");
}

CASE(brd_blink) {
  up(); CHECK(flips(5000) == 0 && fake::pins[BLUE_LED] == LOW);
  WiFi.st = WL_DISCONNECTED; int n = flips(5000); CHECK(n >= 19 && n <= 21);
  startSetupMode(); n = flips(5000); CHECK(n >= 9 && n <= 11);
}

// ==================== the lock ====================
CASE(key_model_random_requests) {
  const int ITERATIONS = 6000, SEED = 15;
  std::mt19937 r(SEED);
  up();
  std::string admin, salt; std::vector<std::string> tok;                              // the model: tok holds raw tokens, the board their hashes
  std::vector<std::string> pool = {"", "short", "ABCDEF0123456789ABCDEF0123456789", std::string(32, '1').substr(0, 31)};
  for (int i = 0; i < 12; i++) pool.push_back(key(i));
  pool.push_back(std::string(31, '2') + "3");                                        // shares 8 characters with key(2)
  auto valid = [](const std::string &k) { return k.size() == 32 && k.find_first_not_of("0123456789abcdef") == std::string::npos; };
  auto user = [&](const std::string &k) { return std::find(tok.begin(), tok.end(), k) != tok.end(); };
  std::map<std::string, std::string> H;                                               // hashes of the pool's tokens, made once by the stand-in
  for (auto &x : pool) if (valid(x)) H[x] = sha(x);
  for (int it = 0; it < ITERATIONS; it++) {
    // lean towards the real keys so that accepted requests happen too
    std::string k = !admin.empty() && r() % 3 == 0 ? admin : !tok.empty() && r() % 3 == 0 ? tok[r() % tok.size()] : pick(r, pool), t = pick(r, pool);
    bool locked = !admin.empty(), isAdmin = locked && k == admin, any = !locked || isAdmin || user(k), owner = !locked || isAdmin;
    int op = r() % 12;
    if (op == 2 && r() % 4) op = 1;                                                  // unlock rarely
    std::string why = "seed " + std::to_string(SEED) + " iteration " + std::to_string(it) + " op " + std::to_string(op) + " key " + k + " arg " + t + " locked " + std::to_string(locked);
    auto flash = fake::flash; std::string state = stateJson().std(); bool wasTrying = trying;
    int code = 0, want = 0; bool may = false;
    if (op == 0) {
      std::string s = pick(r, {"", key(13), key(14), "short", std::string(32, 'G')});
      code = http("/admin/claim", {{"k", k}, {"s", s}}).code; want = locked ? 403 : valid(k) && (s.empty() || valid(s)) ? 200 : 400; may = want == 200; if (may) { admin = k; salt = s; tok.clear(); }
    }
    else if (op == 1) {
      bool bad = !valid(t) || r() % 5 == 0;                                           // now and then the token itself, not its hash
      code = http("/admin/add", {{"k", k}, {"t", bad ? t : H[t]}}).code;
      want = !owner ? 401 : bad ? 400 : user(t) ? 200 : tok.size() >= 8 ? 507 : 200; may = want == 200; if (may && !user(t)) tok.push_back(t);
    }
    else if (op == 2) { code = http("/admin/unlock", {{"k", k}}).code; want = owner ? 200 : 401; may = owner; if (may) { admin = salt = ""; tok.clear(); } }
    else if (op == 3) {
      std::string p = (valid(t) ? H[t] : t).substr(0, r() % 3 ? 8 : r() % 10);
      auto res = http("/admin/del", {{"k", k}, {"t", p}}); code = res.code; want = owner ? 200 : 401; may = owner;
      if (may) { size_t n = tok.size(); if (p.size() >= 8) tok.erase(std::remove_if(tok.begin(), tok.end(), [&](const std::string &x) { return H[x].rfind(p, 0) == 0; }), tok.end()); CHECKM(res.body == std::to_string(n - tok.size()), why); }
    }
    else if (op == 4) {
      auto res = http("/admin/list", {{"k", k}}); code = res.code; want = owner ? 200 : 401;
      if (owner) for (auto &x : tok) CHECKM(has(res.body, "\"" + H[x].substr(0, 8) + "\"") && !has(res.body, H[x]) && !has(res.body, x), why);
    }
    else if (op == 5) { code = http("/cmd", {{"k", k}, {"c", pick(r, {"4", "8", "12"})}, {"power", pick(r, {"0", "1"})}}).code; want = any ? 200 : 401; may = any; }
    else if (op == 6) {
      std::string what = pick(r, {"drives", "irpow", "na", "nb", "onr"}), v = what == "drives" ? pick(r, {"a", "b", "ab"}) : std::to_string(r() % 4);
      code = http("/config", {{"k", k}, {what, v}}).code; want = owner ? 200 : 401; may = owner;
    }
    else if (op == 7) { code = http("/config", {{"k", k}, {"identify", "1"}}).code; want = any ? 200 : 401; may = any; }
    else if (op == 8) { code = http("/wifi", {{"k", k}, {"ssid", "HomeNet"}, {"pass", FAKE_PASS}}, HTTP_POST).code; want = owner ? 200 : 401; may = owner; }
    else if (op == 9) { auto res = http("/state", {{"k", k}}); code = res.code; want = 200; CHECKM(any == has(res.body, "\"lamps\""), why); if (!any) CHECKM(res.body == "{\"id\":\"ABCD\",\"v\":4,\"locked\":true}", why); }
    else if (op == 10) { code = http(pick(r, {"/scan", "/wifistatus"}), {{"k", k}}).code; want = owner ? 200 : 401; may = false; }
    else {
      std::string pre = r() % 5 ? "k=" + k + " " : pick(r, {"", "x k=" + k + " ", "K=" + k + " "});
      bool pass = !locked || (pre.rfind("k=", 0) == 0 && any);
      udpIn(pre + "c=" + pick(r, {"4", "8", "12"}) + " power=" + pick(r, {"0", "1"})); may = pass;
    }
    CHECKM(code == want, why + " got " + std::to_string(code));
    if (!may) CHECKM(fake::flash == flash && stateJson().std() == state && trying == wasTrying, why);
    CHECKM(acc.locked() == !admin.empty(), why);
    CHECKM(acc.salt.std() == salt && fake::flash["salt"] == salt, why);
    for (int i = 0; i < 8; i++) CHECKM(fake::flash["t" + std::to_string(i)].size() != 32, why);   // no raw token in flash
    for (auto &x : pool) CHECKM(acc.allows(String(x)) == (admin.empty() || x == admin || user(x)), why + " probe " + x);
    trying = false; tryBegun = false;
  }
}

CASE(key_claim_open_board_once) {
  up(); apply("c=4");
  CHECK(!acc.locked() && http("/cmd", {{"c", "8"}}).code == 200);                    // open until claimed
  for (auto &bad : {std::string(""), std::string("short"), std::string(32, 'A'), std::string(32, 'g'), std::string(33, '1')})
    CHECKM(http("/admin/claim", {{"k", bad}}).code == 400 && !acc.locked(), bad);
  http("/admin/add", {{"t", sha(key(2))}});
  CHECK(acc.allows(String(key(2))) && acc.isUser(String(key(2))));
  CHECK(http("/admin/claim", {{"k", key(1)}}).code == 200 && acc.isAdmin(String(key(1))) && !acc.allows(String(key(2))));
  CHECK(http("/admin/claim", {{"k", key(3)}}).code == 403 && !acc.isAdmin(String(key(3))));
  CHECK(fake::flash["adm"] == key(1));
}

CASE(key_add_token_limits) {
  up(); http("/admin/claim", {{"k", key(1)}});
  auto add = [](const std::string &t) { return http("/admin/add", {{"k", key(1)}, {"t", t}}).code; };
  CHECK(add("nope") == 400 && add(key(2)) == 400 && add(sha(key(2)).substr(0, 63)) == 400 && add(sha(key(2)) + "0") == 400 && add(std::string(64, 'A')) == 400);
  for (int i = 2; i < 10; i++) CHECK(add(sha(key(i))) == 200);
  CHECK(add(sha(key(2))) == 200 && add(sha(key(10))) == 507 && !acc.allows(String(key(10))));
}

CASE(key_del_and_list) {
  up(); http("/admin/claim", {{"k", key(1)}}); http("/admin/add", {{"k", key(1)}, {"t", sha(key(2))}}); http("/admin/add", {{"k", key(1)}, {"t", sha(key(3))}});
  std::string two = sha(key(2)).substr(0, 8), three = sha(key(3)).substr(0, 8);
  CHECK(http("/admin/list", {{"k", key(1)}}).body == "{\"tokens\":[\"" + two + "\",\"" + three + "\"]}");
  CHECK(http("/admin/del", {{"k", key(1)}, {"t", two.substr(0, 7)}}).body == "0" && acc.allows(String(key(2))));
  CHECK(http("/admin/del", {{"k", key(1)}, {"t", two}}).body == "1" && !acc.allows(String(key(2))) && acc.allows(String(key(3))));
}

CASE(key_unlock) {
  up(); http("/admin/claim", {{"k", key(1)}}); http("/admin/add", {{"k", key(1)}, {"t", sha(key(2))}});
  CHECK(http("/admin/unlock", {{"k", key(2)}}).code == 401 && acc.locked());
  CHECK(http("/admin/unlock", {{"k", key(1)}}).code == 200 && !acc.locked() && acc.tok[0] == "" && fake::flash["adm"] == "" && fake::flash["t0"] == "");
}

CASE(key_admin_only_routes) {
  up(); http("/admin/claim", {{"k", key(1)}}); http("/admin/add", {{"k", key(1)}, {"t", sha(key(2))}});
  auto flash = fake::flash;
  std::vector<std::pair<std::string, Args>> admin = {
    {"/config", {{"drives", "a"}}}, {"/config", {{"irpow", "3"}}}, {"/config", {{"na", "x"}}}, {"/config", {{"nb", "x"}}}, {"/config", {{"onr", "5"}}},
    {"/wifi", {{"ssid", "x"}}}, {"/scan", {}}, {"/wifistatus", {}}, {"/admin/list", {}}, {"/admin/add", {{"t", sha(key(3))}}}, {"/admin/del", {{"t", sha(key(2)).substr(0, 8)}}}, {"/admin/unlock", {}}};
  for (auto &c : admin) for (auto &k : {std::string(""), key(2), key(4)}) {
    Args q = c.second; q.push_back({"k", k});
    CHECKM(http(c.first, q, HTTP_POST).code == 401, c.first + " " + k);
  }
  CHECK(fake::flash == flash && !trying);
  for (auto &c : {"/cmd", "/config"}) {
    Args q = {{"k", key(2)}, {"identify", "1"}}; CHECKM(http(c, q).code == 200, c);
    q[0].second = key(4); CHECKM(http(c, q).code == 401, c);
  }
}

CASE(key_state_to_stranger) {
  up(); http("/admin/claim", {{"k", key(1)}}); http("/admin/add", {{"k", key(1)}, {"t", sha(key(2))}});
  for (auto &k : {std::string(""), key(4), key(1).substr(0, 8)}) CHECKM(http("/state", {{"k", k}}).body == "{\"id\":\"ABCD\",\"v\":4,\"locked\":true}" && server.code == 200, k);
  for (auto &k : {key(1), key(2)}) CHECKM(has(http("/state", {{"k", k}}).body, "\"lamps\":["), k);
}

CASE(key_udp_needs_valid_key) {
  up(); apply("c=7"); http("/admin/claim", {{"k", key(1)}}); http("/admin/add", {{"k", key(1)}, {"t", sha(key(2))}});
  for (auto &pre : {std::string(""), "k=" + key(4) + " ", std::string("k= "), "x k=" + key(1) + " ", "K=" + key(1) + " "}) { udpIn(pre + "c=4"); CHECKM(lamps[0].colour == 7, pre); }
  udpIn("k=" + key(1) + " c=4"); CHECK(lamps[0].colour == 4);
  udpIn("k=" + key(2) + " c=8"); CHECK(lamps[0].colour == 8);
}

// ---------- v4: proof, hashed tokens, salt ----------
// fake key, salt and nonce from the lock protocol; the MACs are over them and the address, computed outside the board
static const std::string K = "9976e325c27172d1c6f60e353400b114", SALT = "0f1e2d3c4b5a69788796a5b4c3d2e1f0", NONCE = "a0a1a2a3a4a5a6a7a8a9aaabacadaeaf";
static const std::string PROOF = "fed3555a418fb53b40b8421281b13aacdc0d044b11a1299a3980878ff78933fe", PROOF_AP = "f927efdb0d74b11eb655f9576ba4dfaa0350b4149f14916a4dc7ab9e1103c016";
static const std::string READ = "33b1dcbdf38a352decc8e894a5ecebd70cd4e44a2002ad126f1f68ad06a41d27", STRANGER = "{\"id\":\"ABCD\",\"v\":4,\"locked\":true}";
static std::string proved(const std::string &salt, const std::string &proof) { return STRANGER.substr(0, STRANGER.size() - 1) + ",\"salt\":\"" + salt + "\",\"proof\":\"" + proof + "\"}"; }
static void claimK(const std::string &salt = SALT) { CHECK(http("/admin/claim", {{"k", K}, {"s", salt}}).code == 200); }

CASE(brd_stranger_nonce_gets_proof) {
  up(); CHECK(http("/state", {{"n", NONCE}}).body == http("/state").body && !has(server.body, "proof") && !has(server.body, "salt"));   // open board
  claimK();
  CHECK(http("/state", {{"n", NONCE}}).body == proved(SALT, PROOF) && server.code == 200);
  CHECK(http("/state", {{"n", NONCE}}, HTTP_GET, std::string(IP) + ":80").body == proved(SALT, PROOF));
  CHECK(http("/state").body == STRANGER);
  for (auto &n : {std::string(""), std::string("short"), std::string(32, 'A'), std::string(32, 'g'), NONCE + "0", NONCE.substr(1)}) CHECKM(http("/state", {{"n", n}}).body == STRANGER, n);
  std::string full = http("/state", {{"k", K}, {"n", NONCE}}).body, end = ",\"salt\":\"" + SALT + "\",\"proof\":\"" + PROOF + "\"}";
  CHECK(has(full, "\"lamps\":[") && full.size() > end.size() && full.substr(full.size() - end.size()) == end);
  CHECK(!has(http("/state", {{"k", K}}).body, "proof"));
  http("/admin/unlock", {{"k", K}}); claimK("");
  CHECK(http("/state", {{"n", NONCE}}).body == proved("", PROOF));                    // claimed without a salt
  startSetupMode(); CHECK(http("/state", {{"n", NONCE}}, HTTP_GET, "192.168.4.1").body == proved("", PROOF_AP));
}

CASE(brd_proof_only_for_own_address) {
  up(); claimK();
  for (const char *h : {"192.168.1.17", "lamps.local", "lamps2.local", "192.168.4.1", "evil.example", ""}) CHECKM(http("/state", {{"n", NONCE}}, HTTP_GET, h).body == STRANGER, h);
}

CASE(brd_a_reads_only) {
  up(); apply("c=7"); claimK();
  CHECK(has(http("/state", {{"n", NONCE}, {"a", READ}}).body, "\"lamps\":["));
  std::string other(NONCE.rbegin(), NONCE.rend());
  for (auto &q : std::vector<Args>{{{"n", other}, {"a", READ}}, {{"a", READ}}, {{"n", NONCE}, {"a", READ.substr(0, 63)}}, {{"n", NONCE}, {"a", ""}}, {{"n", NONCE}, {"a", PROOF}}, {{"k", READ}}, {{"k", NONCE}}})
    CHECK(!has(http("/state", q).body, "\"lamps\""));
  auto flash = fake::flash;
  for (const char *p : {"/cmd", "/config", "/wifi", "/scan", "/wifistatus", "/admin/claim", "/admin/unlock", "/admin/add", "/admin/del", "/admin/list"})
    for (auto &k : {std::string(""), READ, NONCE}) {
      int code = http(p, {{"k", k}, {"n", NONCE}, {"a", READ}, {"c", "4"}, {"drives", "a"}, {"ssid", "x"}, {"t", sha(key(2))}}, HTTP_POST).code;
      CHECKM(code == (std::string(p) == "/admin/claim" ? 403 : 401), std::string(p) + " " + k);
    }
  for (auto &line : {"k=" + READ + " c=4", "k=" + NONCE + " c=4", "a=" + READ + " c=4", "n=" + NONCE + " a=" + READ + " c=4"}) { udpIn(line); CHECKM(lamps[0].colour == 7, line); }
  CHECK(fake::flash == flash && !trying && acc.locked() && lamps[0].colour == 7);
}

CASE(brd_old_flash_tokens_hashed) {
  const std::string hash2 = "0d6ba19b62531ccb0deb8804313eca283c69560f66f1b7b8a2c1592ae8c35c6b";   // known answer for key(2)
  fake::flash = {{"adm", key(1)}, {"t0", key(2)}, {"t3", sha(key(3))}, {"t5", "junk"}};
  up();
  CHECK(fake::flash["t0"] == hash2 && fake::flash["t3"] == sha(key(3)) && fake::flash["t5"] == "" && fake::flash["adm"] == key(1) && fake::flash["salt"] == "");
  for (auto &k : {key(1), key(2), key(3)}) CHECKM(http("/cmd", {{"k", k}, {"c", "4"}}).code == 200, k);
  CHECK(http("/cmd", {{"k", hash2}, {"c", "4"}}).code == 401);
  udpIn("k=" + key(2) + " c=8"); CHECK(lamps[0].colour == 8);
  CHECK(has(http("/state", {{"n", NONCE}}).body, "\"salt\":\"\""));
  auto flash = fake::flash; reboot(); CHECK(fake::flash == flash && acc.allows(String(key(2))));
}

CASE(brd_claim_salt) {
  up(); auto flash = fake::flash;
  for (auto &bad : {std::string("short"), SALT.substr(1), SALT + "0", std::string(32, 'A'), std::string(32, 'g')})
    CHECKM(http("/admin/claim", {{"k", K}, {"s", bad}}).code == 400 && !acc.locked() && fake::flash == flash, bad);
  claimK(); CHECK(fake::flash["salt"] == SALT);
  reboot(); run(4000); CHECK(acc.salt == String(SALT) && http("/state", {{"n", NONCE}}).body == proved(SALT, PROOF));
  CHECK(http("/admin/unlock", {{"k", K}}).code == 200 && acc.salt == "" && fake::flash["salt"] == "");
  claimK(); usb("unlock"); CHECK(acc.salt == "" && fake::flash["salt"] == "");
  CHECK(http("/admin/claim", {{"k", K}}).code == 200 && fake::flash["salt"] == "");   // an older laptop sends no salt
  fake::flash["salt"] = "junk"; reboot(); CHECK(acc.locked() && acc.salt == "");
}

// ==================== findings ====================
CASE(brd_gap_hotspot_wifi_change) {
  up(); acc.claim(String(key(1))); saveAccess();
  WiFi.st = WL_DISCONNECTED; run(61000);
  CHECK(WiFi.status() != WL_CONNECTED && acc.locked());
  FIXED_GAP("F-BRD-01", WiFi.apPass != "lampsetup" && WiFi.apPass.length() == 10);
  WiFi.known["NewRouter"] = "fake-pass-333"; WiFi.begun.clear();
  // the setup page sends no key
  CHECK(http("/wifi", {{"ssid", "NewRouter"}, {"pass", "fake-pass-333"}}, HTTP_POST, "192.168.4.1").code == 200);
  run(1000);
  CHECK(std::count(WiFi.begun.begin(), WiFi.begun.end(), "NewRouter"));
}

CASE(brd_hotspot_opened_before_the_claim_still_needs_the_key) {
  up(); WiFi.st = WL_DISCONNECTED; run(61000);
  CHECK(WiFi.apPass == "lampsetup");
  acc.claim(String(key(1))); WiFi.begun.clear();
  CHECK(http("/wifi", {{"ssid", "Stranger"}, {"pass", "fake-pass-333"}}, HTTP_POST, "192.168.4.1").code == 401);
}

CASE(brd_gap_token_changes_steps) {
  up(); acc.claim(String(key(1))); acc.add(String(sha(key(2))));
  CHECK(http("/cmd", {{"k", key(2)}, {"power", "1"}}).code == 200 && steps == 3 && lamps[0].calib == 0);   // the phone may control lamps
  http("/cmd", {{"k", key(2)}, {"steps", "10"}, {"calib", "1"}});
  bool viaHttp = steps != 3 || lamps[0].calib != 0;
  udpIn("k=" + key(2) + " steps=9 calib=1");
  bool viaUdp = steps == 9 || lamps[0].calib != 0;
  FIXED_GAP("F-BRD-02", !viaHttp && !viaUdp);
}

CASE(brd_gap_fake_hellos_evict_peer) {
  up();
  udpIn("hello id=REAL v=3", IPAddress(192, 168, 1, 21));
  udpIn("hello id=F001", IPAddress(192, 168, 1, 66)); udpIn("hello id=F002", IPAddress(192, 168, 1, 66));
  udpIn("hello id=F003", IPAddress(192, 168, 1, 66)); udpIn("hello id=F004", IPAddress(192, 168, 1, 66));
  udp.out.clear(); http("/cmd", {{"power", "0"}});
  bool real = false; for (auto &p : udp.out) real |= p.ip.toString() == "192.168.1.21";
  KNOWN_GAP("F-BRD-03", real);
}

CASE(brd_udp_long_packet_then_next) {
  up(); http("/admin/claim", {{"k", key(1)}});
  udpIn("k=" + key(1) + " c=8"); CHECK(lamps[0].colour == 8);
  udpIn(std::string(256, 'x'), IPAddress(192, 168, 1, 66));                           // a stranger, no key
  udp.out.clear(); run(4000);
  CHECK(!udp.out.empty() && udp.out[0].data.rfind("hello id=ABCD", 0) == 0);          // it still looks online
  udpIn("k=" + key(1) + " c=4");
  CHECK(lamps[0].colour == 4);
}

CASE(brd_gap_long_udp_line_cut) {
  up(); apply("steps=10"); apply("lvl=5");
  std::string tail = " lvl=9", line(256 - tail.size(), 'x');                          // byte 256 is the "9", so "lvl=" arrives
  CHECK(lamps[0].level == 5);
  udpIn(line + tail);
  KNOWN_GAP("F-BRD-04", lamps[0].level == 5 || lamps[0].level == 9);
}

CASE(brd_gap_flash_values_unchecked) {
  fake::flash = {{"fx", "0"}, {"steps", "0"}, {"speed", "0"}, {"c0", "255"}, {"mode", "4"}};
  power();
  // no loop() here: in rainbow or party mode cycleColours would divide by that speed
  KNOWN_GAP("F-BRD-05", speed >= 1 && speed <= 8 && steps >= 2 && steps <= 10 && EFFECTS.count(fx) && COLOURS.count(lamps[0].colour));
}

CASE(brd_gap_led_after_24_days) {
  up(); fake::us = (0x80000000ULL + 5000) * 1000; run(100);
  int n = flips(2000);
  CHECK(WiFi.status() == WL_CONNECTED);
  KNOWN_GAP("F-BRD-06", n == 0);
}

CASE(brd_gap_sync_returns_after_49_days) {
  up(); apply("a=4,50,1 b=4,50,1"); run(8000); CHECK(lamps[0].isOn);
  fake::us = (uint64_t)(lastSync + 0x100000000ULL + 1000) * 1000; run(500);
  KNOWN_GAP("F-BRD-07", !syncLive() && lamps[0].isOn);
}

CASE(brd_gap_name_cut_mid_character) {
  up(); std::string name; for (int i = 0; i < 7; i++) name += "\xE0\xA4\xB2";          // seven 3-byte letters
  http("/config", {{"na", name}});
  std::string got = lampName[0].std();                                               // refused, or cut between letters
  KNOWN_GAP("F-BRD-08", got == "Left" || (name.rfind(got, 0) == 0 && got.size() % 3 == 0));
}

CASE(brd_gap_measurements_doc_stale) {
  std::string d = repoFile("docs/ir-measurements.md");
  CHECK(!repoFile("LampSync.csproj").empty() && has(repoFile("Music/BrightnessSteps.cs"), "Default = 5"));
  KNOWN_GAP("F-BRD-09", !has(d, "no csproj") && !has(d, "only 3 brightness steps"));
}

CASE(brd_gap_stored_level_above_steps) {
  up(); apply("mode=colour steps=10"); apply("lvl=8"); apply("steps=3");
  run(5000); CHECK(lamps[0].atLevel == 2);
  KNOWN_GAP("F-BRD-10", lamps[0].level <= 2);
}

// Soundbar: decodes the pin edges back into bits (mark then space; a long space after a 1 is 1.4-1.7 ms).
static std::string barBits(int pin) {
  auto &r = fake::rises[pin];
  std::string bits;
  for (size_t i = 1; i < r.size(); i++) {
    uint64_t space = r[i] - r[i - 1];
    if (space <= 100) continue;
    if (space < 2500) bits += space > 1000 ? '1' : '0';
    else if (space < 10000) bits += '|';
    else bits += '/';
  }
  return bits;
}
CASE(soundbar_sends_on_both_pins_only_when_set) {
  up(); http("/cmd", {{"spk", "power"}}); CHECK(barBits(13).find("0000110011110000") == std::string::npos);
  http("/config", {{"bar", "1"}}); quietIr(); http("/cmd", {{"spk", "power"}});
  std::string one = "|0000110011110000|00000000111011110001";
  CHECKM(barBits(13) == one + "/" + one, barBits(13)); CHECK(barBits(27) == barBits(13));
  quietIr(); http("/cmd", {{"spk", "source"}});
  CHECKM(barBits(27).find("|00001010111001010001") != std::string::npos, barBits(27));
  http("/config", {{"bar", "2"}}); quietIr(); http("/cmd", {{"spk", "source"}}); CHECK(barBits(27).find('0') == std::string::npos);
  quietIr(); http("/cmd", {{"spk", "up"}});
  CHECKM(barBits(27) == "|00110100001101001110100000010111", barBits(27));   // 2C 2C 17 E8, low bit first
}
CASE(soundbar_setting_survives_reboot_and_is_not_relayed) {
  up(); http("/config", {{"bar", "2"}}); reboot(); CHECK(has(stateJson().c_str(), "\"bar\":2"));
  up(); udpIn("hello id=AAAA v=4 drives=a locked=0"); udp.out.clear(); http("/cmd", {{"spk", "power"}}); CHECK(udp.out.empty());
}
