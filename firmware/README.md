# lamp_hub firmware (ESP32)

`lamp_hub/lamp_hub.ino` is the sketch that runs on each lamp board (ESP32, IR LED on GPIO13 and GPIO27). It was kept on the laptop only; it is here now so it can be reviewed and rebuilt.

**v3** adds:
- ON is re-sent every 30 s while a lamp should be on, so a lamp that missed its ON comes back by itself (`/config?onr=SECONDS`, 0 = never).
- The lock described in `../docs/access-control.md`.

## Build

1. Copy `lamp_hub/ota_secret.h.example` to `lamp_hub/ota_secret.h` and set the OTA password (the same one your current boards use, or the over-the-air upload will be refused). `ota_secret.h` is git-ignored.
2. Arduino IDE (ESP32 board package 3.x) or: `arduino-cli compile --fqbn esp32:esp32:esp32 firmware/lamp_hub`
3. Upload over USB, or over Wi-Fi with the OTA password.

## Test

The lock logic is plain C++ in `lamp_hub/access.h` and is tested without hardware:

    cd firmware/test && g++ -std=c++17 -I. -I../lamp_hub access_test.cpp -o access_test && ./access_test
