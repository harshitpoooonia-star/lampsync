// Lamp Hub v4: drives IR RGB lamps over WiFi. Copy ota_secret.h.example to ota_secret.h and set your OTA password; nothing else to edit.
// New in v4:
//  - A locked board proves it holds the admin key (/state?n=<nonce>), so the laptop never has to send the key to find out.
//  - Device tokens are kept as SHA-256 hashes; tokens stored by v3 are converted at the first start.
//  - A long UDP packet no longer stops the board hearing UDP.
// New in v3 (unchanged below):
//  - Lock: the Lamp Sync laptop app can claim the board. A claimed board takes commands only from the admin key (the laptop)
//    and from device tokens the laptop approved (see ../../docs/access-control.md). An unclaimed board behaves as in v2.
//    Physical recovery: send "unlock" over USB serial (115200 baud).
//  - Open-loop IR means a missed ON leaves a lamp dark while the board believes it is on, so ON is re-sent now and then.
//    /config?onr=SECONDS changes the interval (default 30, 0 = never).
// Lamp Hub v2 (unchanged below): drives IR RGB lamps over WiFi.
//  - First boot (or WiFi gone): the board opens hotspot "LampHub-XXXX" (password lampsetup);
//    join it from a phone and pick your WiFi. Or set WiFi from the laptop app over USB.
//  - Laptop app streams screen colours here (UDP 4210) and configures the board over HTTP.
//  - Phone control page: http://lamps.local (board driving the left lamp) or http://lamps2.local.
#include <WiFi.h>
#include <WiFiUdp.h>
#include <WebServer.h>
#include <ESPmDNS.h>
#include <DNSServer.h>
#include <Preferences.h>
#include <ArduinoOTA.h>
#include "ota_secret.h"
#include "esp_mac.h"
#include "driver/gpio.h"
#include "access.h"

// IR LED (+) pin for the LEFT lamp and the RIGHT lamp. (-) goes to GND.
const gpio_num_t IR_PIN[2] = {GPIO_NUM_13, GPIO_NUM_27};
const char *SETUP_PASS = "lampsetup";
const int VERSION = 4;

const int BLUE_LED = 2, PORT = 4210, HELLO_PORT = 4211;
const uint8_t ADDR_LOW = 0x00, ADDR_HIGH = 0xEF;  // the lamp remote's NEC address
enum { BRIGHT_UP = 0, BRIGHT_DOWN = 1, OFF = 2, ON = 3, WHITE = 7 };
const int HUES[] = {4, 8, 12, 16, 20, 5, 9, 13, 17, 21, 10, 6, 14, 18, 22};  // rainbow order
const int NHUES = 15;
const uint32_t GAP = 130, RESEND = 2000, BRIGHT_GAP = 350, SYNC_TIMEOUT = 5000;

enum Mode { SYNC, COLOUR, RAINBOW, PARTY, FX };
const char *MODE_NAMES[] = {"sync", "colour", "rainbow", "party", "fx"};

struct Lamp {
  bool power = true;   // user on/off
  int colour = WHITE;  // colour-mode pick
  int level = 2;       // wanted brightness step outside sync
  int cycle = WHITE;   // rainbow / party colour
  int syncColour = WHITE, syncBright = -1;
  bool syncDark = false;
  // what we believe the lamp is doing right now
  bool isOn = false;
  int shown = -1, atLevel = -1, calib = 0, rainbow = 0;
  uint32_t lastPress = 0, lastBright = 0, identUntil = 0, lastOn = 0;
};

Lamp lamps[2];
bool DRIVE[2] = {true, true};          // which lamps this board's IR LEDs reach (saved, set from the app)
String lampName[2] = {"Left", "Right"};
String boardId;                         // last 4 hex digits of the MAC
Mode mode = SYNC;
Access acc;                             // who may command this board (access.h)
uint32_t onResend = 30000;              // ms between ON re-sends while a lamp should be on; 0 = never
int irPow = 0;  // IR LED drive: 0 normal (~5 mA, no crosstalk between two LEDs) .. 3 max (~40 mA, one LED reaching both lamps)
int fx = 23, steps = 3, speed = 4;
uint32_t lastSync = 0, lastCycle = 0, lastHello = 0;
struct Peer { String id; IPAddress ip; };
Peer peers[4];
int npeers = 0, nextPeer = 0;

// WiFi state
String savedSsid, savedPass, trySsid, tryPass, tryResult, serialLine;
bool setupMode = false, trying = false, tryBegun = false, wasUp = false, everUp = false;
uint32_t tryAt = 0, lostAt = 0, lastReconnect = 0, lastRetry = 0, restartAt = 0, ledUntil = 0, lastLed = 0;

WiFiUDP udp;
WebServer server(80);
DNSServer dns;
Preferences prefs;

// ---------- IR (bit-banged 38 kHz NEC, same timing as the tested lamp_sync sketch) ----------
void carrier(gpio_num_t pin, uint32_t us) {
  uint32_t start = micros();
  while (micros() - start < us) {
    gpio_set_level(pin, 1); delayMicroseconds(9);
    gpio_set_level(pin, 0); delayMicroseconds(17);
  }
}
void quiet(gpio_num_t pin, uint32_t us) { gpio_set_level(pin, 0); delayMicroseconds(us); }
void sendByte(gpio_num_t pin, uint8_t b) {
  for (int i = 0; i < 8; i++) { carrier(pin, 560); quiet(pin, (b >> i) & 1 ? 1690 : 560); }
}
void sendNEC(gpio_num_t pin, uint8_t cmd) {
  carrier(pin, 9000); quiet(pin, 4500);
  sendByte(pin, ADDR_LOW); sendByte(pin, ADDR_HIGH); sendByte(pin, cmd); sendByte(pin, ~cmd);
  carrier(pin, 560); gpio_set_level(pin, 0);
}

// ---------- Samsung soundbar ----------
// Driven on both IR pins at once, so it works from whichever LED is wired and a bar that sees both gets one frame, not two.
int bar = 0;  // the soundbar this board controls: 0 none, 1 remotes AH59-... (36 bit), 2 newer ones (address 0x2C)
const char *BAR_KEYS[] = {"power", "up", "down", "mute", "source"};
const uint32_t BAR36[] = {0x00EF1, 0x0EE11, 0x01EE1, 0x08E71, 0x0AE51};
const uint8_t BAR32[] = {0x1E, 0x17, 0x16, 0x1F};

void mark(uint32_t us) {
  uint32_t start = micros();
  while (micros() - start < us) {
    for (gpio_num_t p : IR_PIN) gpio_set_level(p, 1);
    delayMicroseconds(9);
    for (gpio_num_t p : IR_PIN) gpio_set_level(p, 0);
    delayMicroseconds(17);
  }
}
void sendBits(uint32_t v, int n, bool msbFirst, uint32_t markUs, uint32_t one, uint32_t zero) {
  for (int i = 0; i < n; i++) { mark(markUs); delayMicroseconds((v >> (msbFirst ? n - 1 - i : i)) & 1 ? one : zero); }
}
void barPress(int key) {
  if (bar == 1) for (int r = 0; r < 2; r++) {  // the real remote sends the frame twice
    if (r) delayMicroseconds(55000);
    mark(4500); delayMicroseconds(4450);
    sendBits(0x0CF0, 16, true, 512, 1468, 490);
    mark(512); delayMicroseconds(4450);
    sendBits(BAR36[key], 20, true, 512, 1468, 490);
    mark(512);
  }
  if (bar == 2 && key < 4) {  // no known "source" code for the newer remotes
    uint8_t c = BAR32[key];
    mark(4500); delayMicroseconds(4500);
    for (uint8_t b : {(uint8_t)0x2C, (uint8_t)0x2C, c, (uint8_t)~c}) sendBits(b, 8, false, 560, 1690, 560);
    mark(560);
  }
  for (auto &l : lamps) l.lastPress = millis();  // leave a gap before the next lamp frame
}

// Every board tracks both lamps; only the lamps it DRIVEs get IR.
void press(int i, int button) {
  if (DRIVE[i]) sendNEC(IR_PIN[i], button);
  lamps[i].lastPress = millis();
}

// ---------- what each lamp should be doing ----------
bool syncLive() { return millis() - lastSync < SYNC_TIMEOUT; }

bool wantOn(Lamp &l) { return l.power && !(mode == SYNC && syncLive() && l.syncDark); }

int wantColour(Lamp &l) {
  switch (mode) {
    case SYNC: return l.syncColour;
    case COLOUR: return l.colour;
    case FX: return fx;
    default: return l.cycle;
  }
}

int wantLevel(Lamp &l) {
  if (mode != SYNC) return l.level;
  if (l.syncBright < 0 || l.atLevel < 0) return l.atLevel;
  float t = constrain((l.syncBright - 5) / 50.0f, 0.0f, 1.0f) * (steps - 1);
  if (t > l.atLevel + 0.7f) return l.atLevel + 1;
  if (t < l.atLevel - 0.7f) return l.atLevel - 1;
  return l.atLevel;
}

void drive(int i) {
  Lamp &l = lamps[i];
  uint32_t now = millis();
  if (l.identUntil) {  // identify: blink off/on so the user can see which lamp this is
    if ((int32_t)(now - l.identUntil) < 0) {
      if (now - l.lastPress >= 350) { l.isOn = !l.isOn; press(i, l.isOn ? ON : OFF); if (l.isOn) l.lastOn = now; }
      return;
    }
    l.identUntil = 0; l.shown = -1;
  }
  if (now - l.lastPress < GAP) return;
  bool on = wantOn(l);
  if (on != l.isOn) { press(i, on ? ON : OFF); l.isOn = on; if (on) { l.shown = -1; l.lastOn = now; } return; }
  if (!on) { if (now - l.lastPress >= RESEND) press(i, OFF); return; }
  if (l.calib > 0) { press(i, BRIGHT_DOWN); if (--l.calib == 0) l.atLevel = 0; return; }
  // The IR link has no reply: a lamp that missed its ON (or lost power for a moment) stays dark while we believe it is on,
  // and colour presses don't wake it. So say ON again now and then; the colour that follows puts the lamp back as it was.
  if (onResend && mode != FX && now - l.lastOn >= onResend) { press(i, ON); l.lastOn = now; l.shown = -1; return; }
  int c = wantColour(l);
  if (c != l.shown) { press(i, c); l.shown = c; return; }
  int lv = constrain(wantLevel(l), 0, steps - 1);
  if (l.atLevel >= 0 && lv != l.atLevel && now - l.lastBright >= BRIGHT_GAP) {
    int up = lv > l.atLevel;
    press(i, up ? BRIGHT_UP : BRIGHT_DOWN);
    l.atLevel += up ? 1 : -1;
    l.lastBright = now;
    return;
  }
  if (mode != FX && now - l.lastPress >= RESEND) press(i, c);  // re-send in case the lamp missed it
}

void calibrate() { for (auto &l : lamps) { l.calib = steps + 2; l.atLevel = -1; } }

void cycleColours() {
  if (mode != RAINBOW && mode != PARTY) return;
  if (millis() - lastCycle < 1000UL / speed) return;
  lastCycle = millis();
  for (int i = 0; i < 2; i++) {
    Lamp &l = lamps[i];
    if (mode == RAINBOW) { l.rainbow = (l.rainbow + 1) % NHUES; l.cycle = HUES[(l.rainbow + i * 7) % NHUES]; }
    else { int c; do { c = HUES[random(NHUES)]; } while (c == l.cycle); l.cycle = c; }
  }
}

// ---------- commands: "key=value key=value ..." (lamp control only; names and WiFi have their own endpoints) ----------
// lamp=a|b|both picks which lamp the following c / power / lvl / identify apply to.
bool isColour(int c) { return c == WHITE || (c >= 4 && c <= 22 && c % 4 != 3); }

void save() {
  prefs.putUChar("mode", mode); prefs.putUChar("fx", fx); prefs.putUChar("steps", steps); prefs.putUChar("speed", speed);
  for (int i = 0; i < 2; i++) {
    String k = String(i);
    prefs.putUChar(("c" + k).c_str(), lamps[i].colour);
    prefs.putUChar(("l" + k).c_str(), lamps[i].level);
    prefs.putBool(("p" + k).c_str(), lamps[i].power);
  }
}

String driveStr() { return String(DRIVE[0] ? "a" : "") + (DRIVE[1] ? "b" : ""); }
const char *host() { return DRIVE[0] ? "lamps" : "lamps2"; }

void setIrPower() { for (int i = 0; i < 2; i++) gpio_set_drive_capability(IR_PIN[i], (gpio_drive_cap_t)irPow); }

void setDrive(int m) {
  DRIVE[0] = m & 1; DRIVE[1] = m & 2;
  for (auto &l : lamps) l.isOn = !wantOn(l);  // force a fresh ON/OFF + colour on the newly driven LED
  calibrate();
  if (wasUp) { MDNS.end(); MDNS.begin(host()); MDNS.addService("http", "tcp", 80); }
}

void saveAccess() {
  prefs.putString("salt", acc.salt);
  prefs.putString("adm", acc.admin);
  for (int i = 0; i < MAXTOK; i++) prefs.putString(("t" + String(i)).c_str(), acc.tok[i]);
}

void load() {
  mode = (Mode)constrain(prefs.getUChar("mode", SYNC), 0, 4);
  fx = prefs.getUChar("fx", 23); steps = prefs.getUChar("steps", 3); speed = prefs.getUChar("speed", 4);
  for (int i = 0; i < 2; i++) {
    String k = String(i);
    lamps[i].colour = prefs.getUChar(("c" + k).c_str(), WHITE);
    lamps[i].level = prefs.getUChar(("l" + k).c_str(), steps - 1);
    lamps[i].power = prefs.getBool(("p" + k).c_str(), true);
  }
  int m = prefs.getUChar("drive", 3);
  DRIVE[0] = m & 1; DRIVE[1] = m & 2;
  lampName[0] = prefs.getString("na", "Left"); lampName[1] = prefs.getString("nb", "Right");
  irPow = constrain(prefs.getUChar("irpow", 0), 0, 3);
  bar = constrain(prefs.getUChar("bar", 0), 0, 2);
  savedSsid = prefs.getString("ssid", ""); savedPass = prefs.getString("pass", "");
  onResend = constrain((int)prefs.getUShort("onr", 30), 0, 600) * 1000UL;
  acc.admin = prefs.getString("adm", "");
  acc.salt = prefs.getString("salt", "");
  if (!Access::isKey(acc.salt)) acc.salt = "";
  bool moved = false;
  for (int i = 0; i < MAXTOK; i++) {
    String t = prefs.getString(("t" + String(i)).c_str(), "");
    acc.tok[i] = Access::stored(t);
    moved |= acc.tok[i] != t;
  }
  if (!Access::isKey(acc.admin)) acc.unlock();   // anything that isn't a valid key means "open"
  if (moved) saveAccess();                       // raw tokens don't stay in flash
}

void applySync(int i, const String &v) {  // "colour,bright%,dark"
  int a = v.indexOf(','), b = v.indexOf(',', a + 1);
  if (a < 0 || b < 0) return;
  int c = v.substring(0, a).toInt();
  if (!isColour(c)) return;
  lamps[i].syncColour = c;
  lamps[i].syncBright = constrain(v.substring(a + 1, b).toInt(), 0, 100);
  lamps[i].syncDark = v.substring(b + 1).toInt() != 0;
}

void apply(const String &text, bool owner = true) {   // owner: may change settings (steps, calib)
  int mask = 3;
  bool changed = false;
  int pos = 0;
  while (pos < (int)text.length()) {
    int end = text.indexOf(' ', pos); if (end < 0) end = text.length();
    String tok = text.substring(pos, end); pos = end + 1;
    int eq = tok.indexOf('='); if (eq <= 0) continue;
    String k = tok.substring(0, eq), v = tok.substring(eq + 1);
    int n = v.toInt();
    if (k == "a") { applySync(0, v); lastSync = millis(); }
    else if (k == "b") { applySync(1, v); lastSync = millis(); }
    else if (k == "lamp") mask = v == "a" ? 1 : v == "b" ? 2 : 3;
    else if (k == "mode") { for (int m = 0; m < 5; m++) if (v == MODE_NAMES[m]) mode = (Mode)m; changed = true; }
    else if (k == "fx" && (n == 11 || n == 15 || n == 19 || n == 23)) { fx = n; mode = FX; for (auto &l : lamps) l.shown = -1; changed = true; }
    else if (k == "spk") { for (int b = 0; b < 5; b++) if (v == BAR_KEYS[b]) barPress(b); }
    else if (k == "speed") { speed = constrain(n, 1, 8); changed = true; }
    else if (k == "steps" && owner) { steps = constrain(n, 2, 10); calibrate(); changed = true; }
    else if (k == "calib" && owner) calibrate();
    else if (k == "identify") { int m = v == "a" ? 1 : v == "b" ? 2 : 3; for (int i = 0; i < 2; i++) if (m & (1 << i)) lamps[i].identUntil = millis() + 3000; }
    else for (int i = 0; i < 2; i++) {
      if (!(mask & (1 << i))) continue;
      if (k == "c" && isColour(n)) { lamps[i].colour = n; mode = COLOUR; changed = true; }
      else if (k == "power") { lamps[i].power = n != 0; changed = true; }
      else if (k == "lvl") { lamps[i].level = constrain(n, 0, steps - 1); changed = true; }
    }
  }
  if (changed) save();
}

// ---------- JSON ----------
String js(const String &s) {
  String o = "\"";
  for (unsigned i = 0; i < s.length(); i++) {
    char c = s[i];
    if (c == '"' || c == '\\') { o += '\\'; o += c; }
    else if ((uint8_t)c < 0x20) o += ' ';
    else o += c;
  }
  return o + "\"";
}

String netsJson(int n) {  // one entry per network name (strongest access point), strongest first
  String j = "[";
  int count = 0;
  for (int i = 0; i < n; i++) {
    String s = WiFi.SSID(i);
    if (!s.length()) continue;
    bool dup = false;
    for (int k = 0; k < n && !dup; k++)
      if (k != i && WiFi.SSID(k) == s && (WiFi.RSSI(k) > WiFi.RSSI(i) || (WiFi.RSSI(k) == WiFi.RSSI(i) && k < i))) dup = true;
    if (dup) continue;
    j += String(count++ ? "," : "") + "{\"ssid\":" + js(s) + ",\"rssi\":" + WiFi.RSSI(i) +
         ",\"lock\":" + (WiFi.encryptionType(i) != WIFI_AUTH_OPEN ? "true" : "false") + "}";
  }
  return j + "]";
}

String stateJson() {  // never includes the WiFi password
  bool up = WiFi.status() == WL_CONNECTED;
  String j = "{\"id\":" + js(boardId) + ",\"v\":" + VERSION + ",\"drives\":" + js(driveStr()) +
             ",\"names\":[" + js(lampName[0]) + "," + js(lampName[1]) + "]" +
             ",\"ssid\":" + js(up ? WiFi.SSID() : savedSsid) + ",\"rssi\":" + (up ? WiFi.RSSI() : 0) +
             ",\"ip\":" + js(up ? WiFi.localIP().toString() : String("")) + ",\"setup\":" + (setupMode ? "true" : "false") + ",\"irpow\":" + irPow + ",\"bar\":" + bar +
             ",\"mode\":\"" + MODE_NAMES[mode] + "\",\"fx\":" + fx + ",\"steps\":" + steps +
             ",\"speed\":" + speed + ",\"onr\":" + (onResend / 1000) + ",\"locked\":" + (acc.locked() ? "true" : "false") +
             ",\"sync\":" + (syncLive() ? "true" : "false") + ",\"lamps\":[";
  for (int i = 0; i < 2; i++) {
    Lamp &l = lamps[i];
    j += String(i ? "," : "") + "{\"power\":" + (l.power ? "true" : "false") + ",\"on\":" + (l.isOn ? "true" : "false") +
         ",\"shown\":" + l.shown + ",\"colour\":" + l.colour + ",\"level\":" + l.level + ",\"at\":" + l.atLevel + "}";
  }
  return j + "]}";
}

// ---------- WiFi: saved network, hotspot setup mode, switching networks without stranding the board ----------
void startTry(const String &s, const String &p) {
  trySsid = s; tryPass = p; trying = true; tryBegun = false; tryAt = millis() + 500; tryResult = "";  // let the HTTP reply leave first
}

void tryStep() {
  uint32_t now = millis();
  if (!tryBegun) {
    if ((int32_t)(now - tryAt) < 0) return;
    WiFi.disconnect();
    WiFi.begin(trySsid.c_str(), tryPass.c_str());
    tryBegun = true; tryAt = now;
    return;
  }
  if (WiFi.status() == WL_CONNECTED) {  // only a network that worked gets saved
    savedSsid = trySsid; savedPass = tryPass;
    prefs.putString("ssid", savedSsid); prefs.putString("pass", savedPass);
    trying = false; tryResult = "ok " + WiFi.localIP().toString();
    Serial.println("WIFI " + tryResult);
    if (setupMode) restartAt = now + 5000;  // leave hotspot mode cleanly once the page has seen "ok"
    return;
  }
  if (now - tryAt > 15000) {
    trying = false; tryResult = "fail";
    Serial.println("WIFI fail");
    WiFi.disconnect();
    if (!setupMode && savedSsid.length()) WiFi.begin(savedSsid.c_str(), savedPass.c_str());  // back to the old network
    lostAt = now;
  }
}

bool apPrivate = false;  // the open hotspot has this board's own password, so whoever joined it is the owner

void startSetupMode() {
  setupMode = true;
  apPrivate = acc.locked();
  WiFi.setAutoReconnect(false);  // a STA hunting for a missing network hops channels and drops phones off the hotspot
  WiFi.disconnect();
  WiFi.mode(WIFI_AP_STA);
  // a claimed board gets its own hotspot password (the laptop's Boards page shows it); only an open one keeps the public default
  String pass = acc.locked() ? Access::sha256("hotspot|" + acc.admin).substring(0, 10) : String(SETUP_PASS);
  WiFi.softAP(("LampHub-" + boardId).c_str(), pass.c_str());
  dns.start(53, "*", WiFi.softAPIP());
  lastRetry = millis();
  Serial.println("SETUP hotspot LampHub-" + boardId + " (password " + pass + "), open http://192.168.4.1");
}

void network() {
  uint32_t now = millis();
  bool up = WiFi.status() == WL_CONNECTED;
  if (up && !wasUp) {
    everUp = true; lostAt = 0;
    MDNS.end(); MDNS.begin(host()); MDNS.addService("http", "tcp", 80);
    static bool otaUp = false;  // wireless firmware updates (password in ota_secret.h)
    if (!otaUp) { ArduinoOTA.setHostname(host()); ArduinoOTA.setPassword(OTA_PASS); ArduinoOTA.setMdnsEnabled(false); ArduinoOTA.begin(); otaUp = true; }
    Serial.println("IP " + WiFi.localIP().toString() + "  http://" + host() + ".local");
  }
  wasUp = up;
  if (setupMode) dns.processNextRequest();
  if (trying) { tryStep(); return; }
  if (setupMode) {  // retry the saved network now and then, when nobody is using the hotspot (router was just rebooting?)
    if (savedSsid.length() && WiFi.softAPgetStationNum() == 0 && now - lastRetry > 120000) { lastRetry = now; startTry(savedSsid, savedPass); }
    return;
  }
  if (up) return;
  if (!lostAt) lostAt = now;
  if (now - lostAt > 10000 && now - lastReconnect > 10000) { WiFi.reconnect(); lastReconnect = now; }
  if (now - lostAt > (everUp ? 60000UL : 15000UL)) startSetupMode();
}

void blink() {
  uint32_t now = millis();
  uint32_t period = (int32_t)(now - ledUntil) < 0 ? 100 : setupMode ? 500 : WiFi.status() != WL_CONNECTED ? 250 : 0;
  if (!period) { digitalWrite(BLUE_LED, LOW); return; }  // dark once connected: no light in a dark room
  if (now - lastLed >= period) { lastLed = now; digitalWrite(BLUE_LED, !digitalRead(BLUE_LED)); }
}

// USB setup from the laptop app. Lines: "scan" | "info" | "wifi<TAB>name<TAB>password"
void readSerial() {
  while (Serial.available()) {
    char c = Serial.read();
    if (c != '\n') { if (c != '\r' && serialLine.length() < 200) serialLine += c; continue; }
    String s = serialLine; serialLine = "";
    if (s == "scan") { int n = WiFi.scanNetworks(); Serial.println("NETS " + netsJson(n)); WiFi.scanDelete(); }
    else if (s == "info") Serial.println("INFO " + stateJson());
    else if (s == "unlock") { acc.unlock(); saveAccess(); Serial.println("UNLOCKED"); }   // whoever holds the USB cable owns the board
    else if (s.startsWith("wifi\t")) {
      int t = s.indexOf('\t', 5);
      if (t > 5) { startTry(s.substring(5, t), s.substring(t + 1)); Serial.println("WIFI trying"); }
    }
  }
}

// ---------- network: UDP + HTTP ----------
void sendUdp(IPAddress ip, int port, const String &s) {
  udp.beginPacket(ip, port); udp.write((const uint8_t *)s.c_str(), s.length()); udp.endPacket();
}

void readUdp() {
  int len;
  while ((len = udp.parsePacket()) > 0) {
    char buf[256];
    int n = udp.read(buf, sizeof(buf) - 1); buf[n > 0 ? n : 0] = 0;
    while (udp.available()) udp.read();   // an unread tail blocks every later packet
    String s(buf);
    if (s.startsWith("hello")) {  // another board: remember it so phone commands reach its lamp
      int a = s.indexOf("id="), b = s.indexOf(' ', a);
      String id = a < 0 ? udp.remoteIP().toString() : s.substring(a + 3, b < 0 ? s.length() : b);
      if (id == boardId) continue;
      int k = -1;
      for (int i = 0; i < npeers; i++) if (peers[i].id == id) k = i;
      if (k < 0) { k = npeers < 4 ? npeers++ : nextPeer; nextPeer = (nextPeer + 1) % 4; }  // full: replace the oldest
      peers[k].id = id; peers[k].ip = udp.remoteIP();  // a board's address can change after a router restart
    } else if (acc.udpAllowed(s)) apply(s, !acc.locked() || s.startsWith("k=" + acc.admin + " "));   // a locked board drops lines without a valid key
  }
}

void hello() {
  if (millis() - lastHello < 2000) return;
  lastHello = millis();
  String s = "hello id=" + boardId + " v=" + VERSION + " drives=" + driveStr() + " locked=" + (acc.locked() ? 1 : 0);
  IPAddress all(255, 255, 255, 255);
  sendUdp(all, HELLO_PORT, s);  // laptop app listens here
  sendUdp(all, PORT, s);        // other boards
}

#include "page.h"

// Blocks other websites (and DNS rebinding) from driving the board through the user's browser:
// the Host must be this board's own name or address, and any Origin/Referer must be that same host.
String hostOnly(String v) {
  int s = v.indexOf("//"); if (s >= 0) v = v.substring(s + 2);
  int e = v.indexOf('/'); if (e >= 0) v = v.substring(0, e);
  int c = v.indexOf(':'); if (c >= 0) v = v.substring(0, c);
  v.toLowerCase();
  return v;
}

bool ownAddress(const String &h) { return h == WiFi.localIP().toString() || (setupMode && h == "192.168.4.1"); }

bool allowed() {
  String me = hostOnly(server.hostHeader());
  bool ours = ownAddress(me) || me == String(host()) + ".local";
  for (const char *h : {"Origin", "Referer"}) {
    String v = server.header(h);
    if (v.length() && hostOnly(v) != me) ours = false;
  }
  if (!ours) server.send(403, "text/plain", "Only the lamp page or the Lamp Sync app can do this.");
  return ours;
}

// A locked board answers only to the admin key (the laptop) or a device token the laptop approved; the key travels as ?k=
bool authorize(bool adminOnly) {
  if (!acc.locked()) return true;
  String k = server.arg("k");
  if (adminOnly ? acc.isAdmin(k) : acc.allows(k)) return true;
  server.send(401, "text/plain", adminOnly ? "Only the laptop running Lamp Sync can do this." : "Locked: approve this device in Lamp Sync on the laptop first.");
  return false;
}

void handleCmd() {
  if (!allowed() || !authorize(false)) return;
  String s;
  for (int i = 0; i < server.args(); i++) { if (server.argName(i) == "k") continue; s += server.argName(i) + "=" + server.arg(i) + " "; }
  apply(s, !acc.locked() || acc.isAdmin(server.arg("k")));
  if (!acc.locked() && !server.hasArg("spk")) for (int i = 0; i < npeers; i++) sendUdp(peers[i].ip, PORT, s);  // keep the other board in step. A locked board never relays: whoever answers "hello" would receive the sender's key.
  server.send(200, "text/plain", "ok");
}

String cleanName(String s) { s.trim(); return s.substring(0, 20); }

void handleConfig() {  // this board only: which lamps it drives, lamp names, blink to identify
  bool settings = server.hasArg("drives") || server.hasArg("irpow") || server.hasArg("na") || server.hasArg("nb") || server.hasArg("onr") || server.hasArg("bar");
  if (!allowed() || !authorize(settings)) return;   // approved devices may identify a lamp; the rest is the admin's
  if (server.hasArg("onr")) { int sec = constrain(server.arg("onr").toInt(), 0, 600); onResend = sec * 1000UL; prefs.putUShort("onr", sec); }
  if (server.hasArg("drives")) {
    String d = server.arg("drives");
    int m = (d.indexOf('a') >= 0 ? 1 : 0) | (d.indexOf('b') >= 0 ? 2 : 0);
    if (m) { prefs.putUChar("drive", m); setDrive(m); }
  }
  if (server.hasArg("irpow")) { irPow = constrain(server.arg("irpow").toInt(), 0, 3); prefs.putUChar("irpow", irPow); setIrPower(); }
  if (server.hasArg("bar")) { bar = constrain(server.arg("bar").toInt(), 0, 2); prefs.putUChar("bar", bar); }
  for (int i = 0; i < 2; i++) {
    const char *k = i ? "nb" : "na";
    if (server.hasArg(k) && cleanName(server.arg(k)).length()) { lampName[i] = cleanName(server.arg(k)); prefs.putString(k, lampName[i]); }
  }
  if (server.hasArg("identify")) {
    ledUntil = millis() + 4000;
    for (int i = 0; i < 2; i++) if (DRIVE[i]) lamps[i].identUntil = millis() + 3000;
  }
  server.send(200, "text/plain", "ok");
}

void handleScan() {  // async so IR and HTTP keep running; call again until "nets" appears
  if (!setupMode && !authorize(true)) return;
  int n = WiFi.scanComplete();
  if (n == WIFI_SCAN_FAILED) { WiFi.scanNetworks(true); n = WIFI_SCAN_RUNNING; }
  if (n == WIFI_SCAN_RUNNING) { server.send(200, "application/json", "{\"scanning\":true}"); return; }
  String j = "{\"nets\":" + netsJson(n) + "}";
  WiFi.scanDelete();
  server.send(200, "application/json", j);
}

void handleWifi() {
  if (!allowed()) return;
  // the setup page has no key: on a private hotspot (and off every other network) the hotspot password is the proof
  if (!(setupMode && apPrivate && WiFi.status() != WL_CONNECTED) && !authorize(true)) return;
  String s = server.arg("ssid"), p = server.arg("pass");
  if (!s.length() || s.length() > 32) { server.send(400, "text/plain", "Network name must be 1-32 characters."); return; }
  if (p.length() > 63 || (p.length() && p.length() < 8)) { server.send(400, "text/plain", "WiFi passwords are 8-63 characters (or empty for an open network)."); return; }
  startTry(s, p);
  server.send(200, "text/plain", "trying");
}

void handleWifiStatus() {
  if (!setupMode && !authorize(true)) return;
  server.send(200, "application/json", String("{\"trying\":") + (trying ? "true" : "false") + ",\"result\":" + js(tryResult) + "}");
}

// n asks a locked board to prove it holds the key, for the address it was called on; a = HMAC(key, "read|" + n) reads the state
void handleState() {
  String n = server.arg("n"), me = hostOnly(server.hostHeader());
  String j = acc.allows(server.arg("k")) || acc.mayRead(n, server.arg("a")) ? stateJson()
             : "{\"id\":" + js(boardId) + ",\"v\":" + VERSION + ",\"locked\":true}";   // strangers learn only that it is here and locked
  // only its own numeric address is signed, so a fake board can't pass the question on to a real one
  if (acc.locked() && Access::isKey(n) && ownAddress(me))
    j = j.substring(0, j.length() - 1) + ",\"salt\":\"" + acc.salt + "\",\"proof\":\"" + acc.proof(n, me) + "\"}";
  server.send(200, "application/json", j);
}

// ---- lock management: the laptop's admin key only (claiming needs the board to be open) ----
void handleClaim() {
  if (!allowed()) return;
  if (acc.locked()) { server.send(403, "text/plain", "Already locked."); return; }
  if (!acc.claim(server.arg("k"), server.arg("s"))) { server.send(400, "text/plain", "Not a valid key or salt."); return; }
  saveAccess();
  server.send(200, "text/plain", "locked");
}
void handleUnlock() { if (!allowed() || !authorize(true)) return; acc.unlock(); saveAccess(); server.send(200, "text/plain", "open"); }
void handleAdd() {
  if (!allowed() || !authorize(true)) return;
  int r = acc.add(server.arg("t"));
  if (r == 1) { server.send(400, "text/plain", "Not a valid token."); return; }
  if (r == 2) { server.send(507, "text/plain", "Token list is full."); return; }
  saveAccess(); server.send(200, "text/plain", "ok");
}
void handleDel() { if (!allowed() || !authorize(true)) return; int n = acc.del(server.arg("t")); if (n) saveAccess(); server.send(200, "text/plain", String(n)); }
void handleList() { if (!allowed() || !authorize(true)) return; server.send(200, "application/json", acc.listJson()); }

const char LOCKED_PAGE[] PROGMEM = "<!doctype html><meta name=viewport content='width=device-width,initial-scale=1'><body style='font:17px system-ui;background:#000;color:#fff;text-align:center;padding:40px'><h2>This lamp is locked</h2><p>It takes commands only from devices approved in Lamp Sync on the laptop.</p>";

void setup() {
  Serial.begin(115200);
  pinMode(BLUE_LED, OUTPUT);
  for (int i = 0; i < 2; i++) {
    gpio_reset_pin(IR_PIN[i]);
    gpio_set_direction(IR_PIN[i], GPIO_MODE_OUTPUT);
    gpio_set_level(IR_PIN[i], 0);
  }
  uint8_t mac[6]; esp_read_mac(mac, ESP_MAC_WIFI_STA);
  char id[5]; snprintf(id, sizeof(id), "%02X%02X", mac[4], mac[5]); boardId = id;
  prefs.begin("lamphub", false);
  load();
  calibrate();
  setIrPower();
  Serial.println("READY lamp_hub v" + String(VERSION) + " id=" + boardId);

  WiFi.mode(WIFI_STA);
  WiFi.setSleep(false);  // otherwise broadcasts arrive up to a few hundred ms late
  if (savedSsid.length()) WiFi.begin(savedSsid.c_str(), savedPass.c_str());
  else startSetupMode();
  udp.begin(PORT);
  server.on("/", [] { server.send_P(200, "text/html", acc.locked() && !setupMode ? LOCKED_PAGE : PAGE); });
  server.on("/cmd", handleCmd);
  server.on("/state", handleState);
  server.on("/admin/claim", handleClaim);
  server.on("/admin/unlock", handleUnlock);
  server.on("/admin/add", handleAdd);
  server.on("/admin/del", handleDel);
  server.on("/admin/list", handleList);
  server.on("/config", handleConfig);
  server.on("/scan", handleScan);
  server.on("/wifi", HTTP_POST, handleWifi);
  server.on("/wifistatus", handleWifiStatus);
  server.onNotFound([] {  // hotspot mode: send phones' "is there internet?" checks to the setup page
    if (setupMode) { server.sendHeader("Location", "http://192.168.4.1/"); server.send(302, "text/plain", ""); }
    else server.send(404, "text/plain", "not found");
  });
  const char *hdrs[] = {"Origin", "Referer"};
  server.collectHeaders(hdrs, 2);
  server.begin();
}

void loop() {
  ArduinoOTA.handle();
  server.handleClient();
  readUdp();
  readSerial();
  network();
  blink();
  hello();
  cycleColours();
  drive(0);
  server.handleClient();
  readUdp();
  drive(1);
  if (restartAt && (int32_t)(millis() - restartAt) >= 0) ESP.restart();
}
