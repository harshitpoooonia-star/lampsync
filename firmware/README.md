# lamp_hub firmware (ESP32)

`lamp_hub/lamp_hub.ino` is the sketch that runs on each lamp board (ESP32, IR LED on GPIO13 and GPIO27). It was kept on the laptop only; it is here now so it can be reviewed and rebuilt.

**v4** adds:
- A locked board proves it holds the key when asked (`/state?n=NONCE`), so the laptop never sends the key to something that only says it is a lamp.
- Device tokens are kept as SHA-256 hashes. Tokens stored by v3 are converted at the first start, so approved devices keep working.
- A long UDP packet no longer stops the board hearing UDP.

**Soundbar:** a board can also press a Samsung soundbar's Power, Volume, Mute and (AH59 remotes only) Source. Pick the remote type on the app's Boards page (`/config?bar=0|1|2`); a Speaker card with a power switch then appears on the phone page and the Windows panel (`/cmd?spk=power|up|down|mute|source`). The codes come from public remote databases (Flipper-IRDB) and are not yet tested on a real bar. The same IR LED is used, so it has to be able to see the soundbar.

Builds on ESP32 board package 3.x and 4.x. **Flash every board to v4 first, then install the new laptop app.** A v4 board still works with the older app, except that the older app cannot add newly approved devices to it. A locked v3 board does not work with the new app until it is flashed.

**v3** adds:
- ON is re-sent every 30 s while a lamp should be on, so a lamp that missed its ON comes back by itself (`/config?onr=SECONDS`, 0 = never).
- The lock described in `../docs/access-control.md`.

## Build

1. Copy `lamp_hub/ota_secret.h.example` to `lamp_hub/ota_secret.h` and set the OTA password (the same one your current boards use, or the over-the-air upload will be refused). `ota_secret.h` is git-ignored.
2. Arduino IDE (ESP32 board package 3.x or 4.x) or: `arduino-cli compile --fqbn esp32:esp32:esp32 firmware/lamp_hub`
3. Upload over USB, or over Wi-Fi with the OTA password.

## Test

The lock logic is plain C++ in `lamp_hub/access.h` and is tested without hardware:

    cd firmware/test && g++ -std=c++17 -I. -Ihost -I../lamp_hub access_test.cpp -o access_test && ./access_test
