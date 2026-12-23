# Lamp Sync setup

```
Lamp Sync app (laptop) ──WiFi──▶ ESP32 (lamp_hub v3) ──IR LED──▶ lamp(s)
phone browser          ──WiFi──▶ (each board drives the lamp its LED points at)
```

Each ESP32 needs only a USB phone charger. Nothing stays plugged into the laptop, and nothing in the code needs editing.

## 1. Place the boards and lamps (pick one)

| Setup | What you need | How |
|---|---|---|
| **One IR LED** (what you have now) | Nothing extra | Put one ESP32 between the lamps so its LED (on GPIO13) reaches both. In the app, set the board's *IR LED points at* to the first lamp (GPIO13) and turn on *Same colour on both lamps*. Both lamps show the same colour; everything else works. For range across the room, drive the LED with more current (a 2N2222 transistor and resistors). |
| **Two IR LEDs, two ESP32s** | A second IR LED (an old TV remote has one) | Put one board behind each lamp, each on its own charger. Each lamp can show its own colour. |
| **Two IR LEDs, one ESP32** | A second IR LED and thin 2-core wire | Run a wire along the skirting from the board to an LED by the other lamp. |

- Wiring: IR LED long leg (+) to the pin, short leg (-) to GND. The first LED goes on **GPIO13** (your current wiring); a second LED on the same board goes on **GPIO27**.
- Aim each LED at the front of its lamp's base, where the remote's receiver is, from about 5–30 cm away.

## 2. Flash each ESP32 (once)

1. Open `firmware/lamp_hub/lamp_hub.ino` in the Arduino IDE. Copy `ota_secret.h.example` to `ota_secret.h` and set your OTA password; nothing else needs editing.
2. Select the board "ESP32 Dev Module" and the board's COM port, then upload.

**Later updates can go over WiFi (no USB):**

1. Compile in `firmware/lamp_hub` (`arduino-cli compile --fqbn esp32:esp32:esp32 --output-dir build .`).
2. Push the result by IP with `espota.exe` (in `%LOCALAPPDATA%\Arduino15\packages\esp32\hardware\esp32\<version>\tools\`): `espota.exe -i <board IP> -a <password> -f build\lamp_hub.ino.bin`. The password is `OTA_PASS` in `lamp_hub/ota_secret.h`; keep that file private and out of this document.
3. Wait about 15 s, then open `http://<board IP>/state` to confirm the board is back. Its settings are kept.

Notes:
- espota needs the board to connect back to the laptop, so the home network must be set to **Private** in Windows, and a firewall rule that allows `espota.exe` inbound on the Private profile must exist (create it once, in an admin PowerShell).
- `arduino-cli upload` can't find the board over the network because OTA mDNS is switched off (the board uses its own `lamps.local` name). Use `espota.exe` with the IP instead.

## 3. Connect each board to WiFi

The board only works on **2.4 GHz** WiFi. Pick either way:

- **From the laptop, over USB:** in Lamp Sync → **Boards** → *Add a board*, pick the board's COM port, then click **Set up WiFi over USB**. Choose your network from the list the board sees, then type the password.
- **From your phone:** a board with no WiFi opens a hotspot called **LampHub-XXXX** (password `lampsetup` on a new board; a claimed board has its own, shown on the Boards page, so write it down). Join it; the setup page opens by itself, or go to http://192.168.4.1. Pick your network and type the password.

The board saves a network only after it has connected to it. If your WiFi goes down for a minute, the board opens its hotspot again and keeps retrying your network every 2 minutes.

The blue LED blinks fast while connecting and slowly while the hotspot is open. It stays dark once connected.

## 4. The Lamp Sync app

Run `Lamp Sync.exe`. If Windows Firewall asks, allow it on **Private networks**: the app needs this to find the boards.

- **Lamps:**
  - Each lamp's live colour.
  - **Identify** blinks a lamp so you can tell which one it is.
  - **Rename** a lamp, and turn it on or off.
  - Modes: Screen, Colour, Rainbow, Party and Effects.
  - Colours for the left lamp, the right lamp or both.
  - Brightness.
- **Screen area:** a live picture of your screen with one box per lamp. Drag a box to choose what that lamp follows, and drag its edges to resize it. There are presets for Left | Right, Outer edges, Top | Bottom and Centre. Turn on **Same colour on both lamps (one IR LED)** while you have a single LED.
- **Boards:**
  - Every board on your WiFi, with its network, signal strength and firmware version.
  - **IR LED points at**: tell each board which lamp its LED reaches. The first lamp is the LED on GPIO13, the second is GPIO27. With one board and one LED, choose the GPIO13 lamp. *Both* is only for one board with two LEDs wired.
  - **Change WiFi**: moves a board to another network from the list it can see. It only switches if the new password works; otherwise it goes back.
  - **Identify** blinks the board's blue LED and its lamps.
  - **IR strength** (Normal / Strong / Max): how hard the board drives its LED pin. Use **Strong** when the far lamp misses commands; try **Max** only if Strong isn't enough. Moving the board nearer the lamps also helps.
- **Sidebar:** Screen sync on/off and Start with Windows.

Closing the window keeps screen sync running in the tray. Click the tray icon to reopen the window; Quit is in the tray icon's menu.

## 5. Phone

Open **http://lamps.local**. With two boards, the board for the second lamp is **http://lamps2.local**. If neither loads (some Android phones), use the board's IP address from the Boards page. A locked board serves no controls: open the link on the app's Phone page, ask for access and approve it on the laptop.

## Behaviour in Screen mode

- Each lamp follows the dominant colour of its screen area.
- If an area stays black for 0.5 s (a video fade or loading screen), that lamp turns off. It turns back on when the picture returns.
- Brightness steps up and down with the screen. The default is 5 steps.
- If brightness ever gets out of step, use **Reset to darkest** on the Music page.

## Troubleshooting

- **No boards found:**
  - Check that the laptop and the boards are on the same WiFi, and that you allowed the firewall prompt.
  - Some routers block devices from talking to each other ("AP/client isolation"); turn that off.
- **"Old firmware (v1)" on the Boards page:** flash `lamp_hub` again (step 2).
- **USB setup says "No answer":** close the Arduino IDE's serial monitor; it holds the port.
- **One lamp changes when the other should:** that lamp is seeing the wrong IR LED. Move each LED closer to its own lamp, or shade it with a small tube of tape.
- **Lamps miss some commands:**
  - The IR signal is generated in software, and WiFi activity can disturb its timing.
  - Commands are re-sent every 2 s, which hides most misses. If it's bad, move the LED closer to the lamp.
- **Lamps go black during Netflix, Prime and similar sites:**
  - Protected video captures as a black screen.
  - Turn off "hardware acceleration" in the browser's settings.
  - YouTube and local video files aren't affected.
- **Tests (no hardware):** `dotnet test LampSync.Tests` (music, listening and access tests).
- **Rebuild the app:** `dotnet build LampSync.csproj -c Release -o build`. The result is `build\Lamp Sync.exe`; keep the NAudio DLLs next to it. The old single-file `csc` build no longer works, because the music layer uses NAudio and Windows media APIs.
- **Self-check** (`SyncSelfCheck.cs`) still targets the old build and is not wired to the new one yet.

## 6. Music sync

Music page → turn on **Music sync** (or press Ctrl+Alt+L from anywhere). The screen still picks the colour, the music picks timing and strength: lamps flash on the beat, white flash on a drop, and brightness follows the system volume. With no sound playing, the lamps go back to screen sync.
- **Sound delay**: a Bluetooth speaker plays about 150-300 ms late. Raise the slider until flashes land on the beat, or press **Calibrate with mic**.
- **Album cover**: take colours from the now-playing cover (Spotify, YouTube in a browser).
- Left/right and ping-pong need two IR LEDs; with one, both lamps do the same.

### Brightness steps
The lamp only has relative brighter/dimmer buttons, so the board tracks a level 0..steps-1 and presses one button per 350 ms to reach it. The app keeps the board's `steps` (default 5, 2-10, saved as `steps=` in tray.txt, edited on the Music page) and sends percents that land exactly on a level (`Music/BrightnessSteps.cs`). Changing steps, or "Reset to darkest", makes the board press dimmer to get a known level 0. The old default of 3 was the firmware's own default; no firmware change was needed.
