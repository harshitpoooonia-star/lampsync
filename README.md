# Lamp Sync

Screen and music sync for two bedside RGB lamps, driven by ESP32 boards that fire the lamps' IR codes.

| Part | Where | Notes |
|---|---|---|
| Windows app | `LampSync.cs`, `Music/` | WinForms, redesigned in Apple's iOS dark style: iOS switches and sliders, pill buttons, glass-edged cards |
| Phone control server | `Remote/` | Built into the Windows app, port 8780, no admin rights. Devices must ask for access and be approved on the PC (Devices page); see `docs/access-control.md` |
| iPhone web app | `web/` | Opens from the Phone page link; Share > Add to Home Screen. Liquid Glass tab bar, iOS controls |
| iPhone app + widget | `ios/` | SwiftUI, interactive Home/Lock Screen widget. Needs a Mac with Xcode 26 to build |

Build the Windows app with `dotnet build LampSync.csproj` (net48). Tests: `dotnet test LampSync.Tests`. See `SETUP.md`.

Design references: Apple Human Interface Guidelines (design principles, color, typography, materials, toggles, sliders, widgets, Liquid Glass).
Liquid Glass is used for floating controls only; content cards are plain fills. SF Symbols and SF Pro are licensed for Apple platforms only, so the web and Windows apps use their own icons and the system font stack.
