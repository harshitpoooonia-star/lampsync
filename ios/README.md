# Lamp Sync for iPhone (app + widget)

SwiftUI app and an interactive Home Screen / Lock Screen widget that talk to the Lamp Sync PC app over your home Wi-Fi.
The system tab bar, toolbar and buttons are Liquid Glass automatically when built with the iOS 26 SDK; the lamp cards are the content layer, as Apple's guidance asks.

**No Mac? Use the web app instead.** Open the link from the PC app's Phone page in Safari, then Share > Add to Home Screen. It has the same controls and the same look.
The widget below needs the native app, and the native app needs a Mac with Xcode 26.

## Build (Mac, Xcode 26, iPhone on iOS 26)
1. `brew install xcodegen && cd ios && xcodegen generate`
2. Open `LampSync.xcodeproj`, set your Team on both targets, change the bundle id prefix and the App Group (`group.com.example.lampsync`, in `project.yml`, both entitlements and `Shared/LampAPI.swift`).
3. Run on your iPhone. In the PC app open **Phone**, copy the link, paste it on the app's **PC** tab, tap Pair.
4. Long-press the Home Screen > + > Lamp Sync.

Not built or run yet: this was written without Xcode, so expect to fix small compile errors on first build.

## Access approval (new)

The PC app now only accepts devices its owner approves. This iOS app still expects a key in the pasted link, so it will get 401 until the pairing step in `docs/access-control.md` is added: `POST/GET /api/pair?name=` → show the 4-digit code → poll `/api/pair/status?id=` → store the returned token as `Pairing.key`. Port is 8780.
