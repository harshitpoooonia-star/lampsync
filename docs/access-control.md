# Who can control your lamps

**The Windows laptop is the admin.** Nothing else (phone, Mac, web page, another PC) can control the lamps until you approve it on the laptop, and you can switch any device off again at any time.

## What you do

1. On a phone or Mac, open Lamp Sync (or the phone web app) and tap **Ask for access**. It shows a 4-digit code.
2. On the laptop, a notification appears. Open **Lamp Sync → Devices**. The same code is shown there. Approve only if the two codes match. **View only** lets a device look but not control.
3. In **Devices** you can disable, re-enable, restrict (view only) or remove any device, or flip **Block every other device** to shut everyone out at once.

## How it is enforced

Two layers, because the lamp boards also listen on the Wi-Fi by themselves:

**1. The laptop's phone-control server (port 8780).** Every call except asking to join needs a device token. A token exists only after you approved that device. Requests must come from the home network (private addresses or Tailscale), and a web page on another site cannot start a request (cross-site check). Asking is rate limited (one request per 2 s per address, 4 waiting at most), and a request expires after 5 minutes.

**2. The boards (firmware v3, `firmware/lamp_hub`).** The laptop *claims* each board with a random admin key. A claimed board:
- takes lamp commands only with the admin key or a device token the laptop added (`?k=...` on HTTP, `k=... ` as the first word of a UDP line);
- takes settings, Wi-Fi changes and token changes only with the admin key;
- shows strangers only `{"id":..,"v":3,"locked":true}` on `/state`, and a "this lamp is locked" page on `/`;
- never relays commands to the other board (a relay would carry the sender's key to whoever answers "hello").

The laptop keeps the boards' token lists equal to your approved devices (a few seconds after a change). Boards on v2 firmware have no lock; the Devices page says so.

Admin key and device list live in `%APPDATA%\LampSync\access.dat`, encrypted for your Windows user (DPAPI). Another Windows user or a copy on another PC can't read it.

## Recovering a locked board

If the laptop's `access.dat` is lost (new Windows install), the boards still hold the old admin key and the Devices page says *locked with another admin key*. Plug the board into USB, open a serial monitor at 115200 baud and send `unlock`. The board is open again and the laptop claims it with its new key. Physical access to the USB cable is what proves ownership.

## Limits you should know

- Traffic on the home Wi-Fi is plain HTTP/UDP. Someone who is on your Wi-Fi *and* captures traffic while you control the lamps from the laptop could read the admin key. The Wi-Fi password is the outer wall; use WPA2/WPA3 and a strong password.
- A board that is not yet claimed can be claimed by anyone on the network first. Claim happens within a few seconds of the laptop seeing the board, so that window is short, but it is why the first claim should be done on your own Wi-Fi.
- Approved devices can do everything the app can do except administer: no approving, no Wi-Fi changes, no renaming lamps or changing which lamp a board drives.

## For the Mac and iPhone apps (to implement)

After firmware v3 is flashed, the apps get HTTP 401 from the boards until they are approved. Each app needs a pairing step and must send its token on every board call.

1. **Find the laptop.** It listens on `http://<laptop-ip>:8780`. Ask the user for the address once (the Windows Phone page shows it) or find it with the laptop's hello: `GET /api/hello` answers `{"app":"Lamp Sync","pairing":true}`. Scan the /24 for port 8780 like the boards are scanned.
2. **Ask.** `GET /api/pair?name=<device name>` returns `{"id","code","expiresIn"}`. Show `code` to the user: "Approve on your laptop. Code 4821".
3. **Wait.** Poll `GET /api/pair/status?id=<id>` every 1.5 s. `status` is `pending`, `denied`, `unknown` (expired) or `approved` with `token` (32 hex characters, delivered once). Store the token in the Keychain.
4. **Use the token.** On every board call add `k=<token>`:
   - HTTP: `GET http://<board>/cmd?lamp=both&power=1&k=<token>`, `GET /state?k=<token>`.
   - UDP port 4210: prefix the line: `k=<token> a=4,50,0 b=4,50,0`.
5. **Send every command to every board** (the app already discovers both). Locked boards don't relay to each other.
6. **Handle the end.** HTTP 401 from a board, or `/state` answering only `{"locked":true}`, means the token was removed or disabled: delete it and go back to step 2. `/api/hello` with `"pairing":false` means the laptop is blocking new devices.

Alternatively the apps can call the laptop (`/api/cmd`, `/api/state` with header `x-key: <token>`), which works even for boards on v2 firmware and for view-only devices.

## Flashing firmware v3

See `firmware/README.md`.
