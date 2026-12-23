# Lamp Sync spec

**Fixed since the pinned commit** (their tests are now normal regression tests; the rows below describe the old code): F-ACC-05, F-ACC-06, F-ACC-07, F-API-02, F-API-03, F-API-04, F-BRD-01, F-BRD-02, F-HUB-05, F-LIS-03, F-LIS-07, F-MUS-02, F-MUS-06, F-WEB-02, F-WEB-03, F-WEB-04, F-WIN-02, F-WIN-06.

Pinned commit: `a05722bf515845c38c67537a7d162449cda044b2` (firmware v4 and the app that goes with it). Every citation in this folder is `file:line` at that commit.

This says what the app and the board do today, one testable statement per row, and which check holds each one. Where the code falls short of what it should do, the row is a finding (`F-...`) with a test that reproduces it.

| Document | What it covers |
|---|---|
| [firmware.md](firmware.md) | The ESP32 board: infrared, network, setup, the lock |
| [access.md](access.md) | Who may control the lamps: approvals, tokens, board keys |
| [pc-api.md](pc-api.md) | The phone server inside the Windows app |
| [music.md](music.md) | Beat, volume and album colours |
| [hub.md](hub.md) | Screen sync, finding boards, sending, settings, USB |
| [windows.md](windows.md) | The Windows app's pages, tray and dialogs |
| [listen.md](listen.md) | Microphone, voice phrases, loud sounds |
| [clients.md](clients.md) | The phone web app, the board's own page, the iPhone app and widget |
| [coverage.md](coverage.md) | Generated: every file and every route, command and page, with its IDs |

## What to close first

Ranked by how many spec IDs each gap holds back. An ID counts when nothing here confirms it on the real thing, or when the gap defeats what it promises. An ID can sit under two gaps.

By harm the order is different. The four gaps that a device on your WiFi or a view only phone could use are closed in this version, and that counts only once both boards run v4 and the old app is gone. The most harmful open ones are F-BRD-01, which needs someone in radio range who can keep your WiFi away from a board for a minute, and F-API-02, which needs you to open a hostile website and then approve the request it makes.

| Rank | Gap | IDs | The check that closes it |
|---|---|---|---|
| 1 | These parts of the Windows app can only be checked by hand, and no result is written down. The rows are read from the code. | 43 | One sitting at the laptop: MT-WIN-01 to MT-WIN-11, MT-LIS-01, MT-LIS-03, MT-LIS-05, MT-MUS-01, MT-MUS-02, MT-MUS-03 and MT-MUS-05 |
| 2 | Infrared, WiFi, USB and screen capture are tested here against a fake board. No result on the real board and lamp is written down. No v4 board has been tried for real. | 27 | MT-BRD-01 to MT-BRD-05, MT-ACC-03, MT-ACC-04, MT-PAG-01 and MT-HUB-02 to MT-HUB-05 |
| 3 | The iPhone app cannot pair with the laptop, and Xcode should refuse to build its widget (F-IOS-01, F-IOS-02). | 11 | `IosCanPairWithTheLaptopsLink`, `IosExtensionBundleIdSitsUnderTheApps`, then MT-IOS-01 to MT-IOS-05 |
| 4 | Music flashes miss the beat and the command limit (F-MUS-01, F-MUS-02, F-MUS-05, F-MUS-06, F-MUS-07, F-MUS-10). | 8 | `NeverMoreThanEightSendsInAnySecond`, `CalibratedDelayPutsTheLampChangeOnTheSound`, `SilenceHandsBackAfter2sAndNoBeatIsFlashedAfterTheSound`, `NextBeatPredictionWithin30msAtAnyMoment`, `OneLedModeSpendsTheWholeBudgetOnWhatIsSent`, `FastTempoIsNotReadAtHalfSpeed` |
| 5 | Removing a device or switching phones off can come undone (F-ACC-05, F-ACC-07, F-API-03). | 6 | `OneFailedReadKeepsTheOldFile`, `ARemovalThatCannotBeSavedIsReported`, `SwitchingPhoneControlOffSurvivesARestart` |
| 6 | Screen mode chosen from the Movie scene, the iPhone or by voice leaves screen sync off, so the lamps freeze (F-WEB-02, F-IOS-03, F-LIS-03). One line in `Hub.Cmd` fixes all three, tried on a copy. The tests `webMovie` and `IosModePickerTurnsScreenSyncOn` can go then. | 3 | `ModeSyncAloneTurnsScreenSyncOn`, `VoiceScreenSyncStartsTheScreenStream` |

| Rank | The IDs behind the count |
|---|---|
| 1 | LIS-03 LIS-07 LIS-09 LIS-29 MUS-20 MUS-31 MUS-35 MUS-38 WIN-02 WIN-03 WIN-05 WIN-06 WIN-07 WIN-09 WIN-11 WIN-12 WIN-13 WIN-14 WIN-15 WIN-16 WIN-17 WIN-20 WIN-21 WIN-25 WIN-30 WIN-32 WIN-35 WIN-36 WIN-37 WIN-38 WIN-40 WIN-41 WIN-45 WIN-47 WIN-48 WIN-50 WIN-51 WIN-52 WIN-55 WIN-60 WIN-61 WIN-62 WIN-63 |
| 2 | IRC-01 IRC-10 IRC-11 BRD-02 BRD-16 BRD-20 ACC-21 PAG-14 HUB-07 HUB-14 HUB-20 SCR-03 USB-01 USB-02 USB-03 USB-05 ACC-22 ACC-23 ACC-24 ACC-25 ACC-26 ACC-27 ACC-29 KEY-10 KEY-11 KEY-12 BRD-22 |
| 3 | IOS-10 IOS-11 IOS-12 IOS-13 IOS-14 IOS-15 IOS-16 IOS-17 IOS-18 IOS-19 IOS-20 |
| 4 | MUS-04 MUS-06 MUS-08 MUS-11 MUS-12 MUS-16 MUS-34 MUS-35 |
| 5 | ACC-08 ACC-09 ACC-10 ACC-12 API-02 WIN-55 |
| 6 | IOS-10 LIS-28 WEB-11 |

## What is proven and what is not

- The Windows app, its phone server, the music and voice engines and the board sketch all build and run on Linux. The tests drive those real classes, not copies.
- [coverage.md](coverage.md) has the exact counts. Rows marked "source check" only compare text in the code, which proves the line is there and not that it works.
- The manual steps have no recorded results. The app's windows and tray, sound capture, the screen, the microphone, infrared light, a real board and the iPhone app cannot run on Linux.
- The fix for long UDP packets (BRD-22) rests on reading the ESP32 network library and on a fake that behaves like it. MT-BRD-05 settles it on a real board.
- The real Windows classes were also run by hand against the real sketch over local sockets: the first claim, moving over from v3, a fake board passing questions on and a fake board taking over an address. That run is not part of this repository.
- What the lock does not protect against is listed in [access-control.md](../access-control.md) under "Limits you should know".
- F-IOS-02 comes from the naming rule of XcodeGen, not from a build.
- The Mac app and the newer iPhone app are not in this repository, so no row covers them.

### Suspected, not reproduced

- If music sync fails to start halfway, the next try may return at once and show it as on with no sound read. `Start` sets `run = true` before it creates the audio objects (`Music/MusicEngine.cs:26`).
- While screen sync runs, warnings such as "Hotkey is taken" and "Can't listen for boards" are probably wiped within a tenth of a second, because each good frame sets `Error = null` (`LampSync.cs:363`).

## Run the checks

```
python3 docs/spec/check.py              # every file, surface, ID and citation; needs git and Python 3
dotnet test LampSync.SpecTests          # the real app classes; on Linux or macOS it needs Mono
dotnet test LampSync.Tests              # the app's own unit tests
bash firmware/test/run.sh               # the real lamp_hub.ino on your computer, with a fake board; needs g++
node LampSync.SpecTests/web/web_checks.js   # the phone page and the board page in Chromium, about 2 minutes; needs Playwright
```

A finding's test passes while the bug exists and fails with "looks fixed" once it is gone. Then delete the `KnownGap` wrapper and it becomes a normal test.

## Out of scope

| File | Why |
|---|---|
| `.gitignore` | Repository housekeeping, no behaviour |
| `firmware/test/host/mbedtls/md.h` | A SHA-256 for the tests on a PC, checked by the known answers in `access_test.cpp` |
| `web/icon.png` | A picture; the row for the web manifest checks that it is served |
