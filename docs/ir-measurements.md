# IR measurements and code facts

## Code facts (read from LampSync.cs, 2026-12-20)
- Single file, no csproj. Built with legacy `csc.exe` (.NET Framework 4, C# 5). See SETUP.md for the command.
- Send path: `Hub.Work()` samples the screen at ~10 Hz and calls `Hub.SendUdp("a=<btn>,<bright%>,<dark> b=<btn>,<bright%>,<dark>")` (UDP 4210, unicast to boards that said hello).
- Lamp addressing: `a` = lamp 0 = left, `b` = lamp 1 = right. A board's `drives` field says which lamps its IR LED reaches.
- The lamp is quantized: 15 hue buttons + white, and only 3 brightness steps. `ILampSink.Send(index, Color, brightness)` is mapped to the nearest hue button (`Lamp.NearestSlot`) and a brightness percent by `HubSink`.
- **Hardware today:** board EF48 (192.168.1.17) reports `drives:"a"`, i.e. ONE IR LED on GPIO13. Both lamps see the same commands. Stereo/ping-pong only shows on two lamps once a second IR LED (GPIO27) or second board exists. Until then the app runs in "Single" mode.

## Measurements (must be done on hardware)
| Item | Value | Status |
|---|---|---|
| IrBudget.CommandsPerSecond | 8 | **Assumption.** Not measured: the app sends 10/s today and the board re-sends every 2 s. Measure by filming the lamp (phone slow-mo) while sending N cmds/s and raising N until it misses. |
| IrBudget.LagSeconds | 0.12 | **Assumption.** Measure with the Calibrate button / slow-mo: time from UDP send to lamp change. |
Both are plain static fields in `Music/ILampSink.cs`; update them once measured.
