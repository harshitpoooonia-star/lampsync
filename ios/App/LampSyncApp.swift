import SwiftUI

@main
struct LampSyncApp: App {
    var body: some Scene {
        WindowGroup {
            ContentView()
                .onOpenURL { Pairing.pair(link: $0.absoluteString.replacingOccurrences(of: "lampsync://", with: "http://")) }
        }
    }
}
