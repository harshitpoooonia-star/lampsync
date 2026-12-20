import WidgetKit
import SwiftUI
import AppIntents

// Interactive widget (iOS 17+): the buttons run App Intents in place, no app launch. On iOS 26 the buttons and the accessory
// widgets pick up Liquid Glass from the system; the background is the lamps' own colours (content layer).

struct Entry: TimelineEntry { let date: Date; let state: LampState?; let reachable: Bool }

struct Provider: TimelineProvider {
    func placeholder(in context: Context) -> Entry { Entry(date: .now, state: .placeholder, reachable: true) }
    func getSnapshot(in context: Context, completion: @escaping (Entry) -> Void) { completion(Entry(date: .now, state: .placeholder, reachable: true)) }
    func getTimeline(in context: Context, completion: @escaping (Timeline<Entry>) -> Void) {
        Task {
            let s = try? await LampAPI.call("state")
            completion(Timeline(entries: [Entry(date: .now, state: s, reachable: s != nil)], policy: .after(.now.addingTimeInterval(5 * 60))))
        }
    }
}

struct PowerIntent: AppIntent {
    static var title: LocalizedStringResource = "Toggle lamps"
    static var openAppWhenRun = false
    @Parameter(title: "On") var on: Bool
    init() {}
    init(on: Bool) { self.on = on }
    func perform() async throws -> some IntentResult {
        try await LampAPI.call("power", ["on": on ? "1" : "0"])
        WidgetCenter.shared.reloadAllTimelines()
        return .result()
    }
}

struct MusicIntent: AppIntent {
    static var title: LocalizedStringResource = "Toggle music sync"
    @Parameter(title: "On") var on: Bool
    init() {}
    init(on: Bool) { self.on = on }
    func perform() async throws -> some IntentResult {
        try await LampAPI.call("music", ["on": on ? "1" : "0"])
        WidgetCenter.shared.reloadAllTimelines()
        return .result()
    }
}

struct LampWidgetView: View {
    @Environment(\.widgetFamily) private var family
    let entry: Entry

    var body: some View {
        switch family {
        case .accessoryCircular:
            Button(intent: PowerIntent(on: !(entry.state?.anyOn ?? false))) { Image(systemName: entry.state?.anyOn == true ? "lightbulb.fill" : "lightbulb") }
                .buttonStyle(.plain)
        default:
            home
        }
    }

    private var home: some View {
        let lamps = entry.state?.lamps ?? []
        return VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                ForEach(Array(lamps.enumerated()), id: \.offset) { _, l in
                    let c = l.colour.rgb
                    VStack(alignment: .leading, spacing: 4) {
                        RoundedRectangle(cornerRadius: 12, style: .continuous)
                            .fill(l.on ? Color(red: c.r, green: c.g, blue: c.b) : Color.white.opacity(0.14)).frame(height: family == .systemSmall ? 34 : 44)
                            .shadow(color: l.on ? Color(red: c.r, green: c.g, blue: c.b).opacity(0.7) : .clear, radius: 10)
                        Text(l.name).font(.caption.weight(.semibold)).lineLimit(1)
                    }.frame(maxWidth: .infinity)
                }
                if lamps.isEmpty { Text(entry.reachable ? "Pair in the app" : "PC offline").font(.footnote).foregroundStyle(.secondary) }
            }
            Spacer(minLength: 0)
            HStack(spacing: 8) {
                Button(intent: PowerIntent(on: !(entry.state?.anyOn ?? false))) {
                    Label(entry.state?.anyOn == true ? "Off" : "On", systemImage: "power").frame(maxWidth: .infinity)
                }
                if family != .systemSmall {
                    Button(intent: MusicIntent(on: !(entry.state?.music ?? false))) {
                        Label("Music", systemImage: entry.state?.music == true ? "music.note.list" : "music.note").frame(maxWidth: .infinity)
                    }.tint(entry.state?.music == true ? .green : nil)
                }
            }
            .buttonStyle(.borderedProminent).controlSize(.small).font(.footnote.weight(.semibold))
        }
        .padding(2)
    }
}

struct LampWidget: Widget {
    var body: some WidgetConfiguration {
        StaticConfiguration(kind: "LampWidget", provider: Provider()) { entry in
            LampWidgetView(entry: entry).containerBackground(for: .widget) {
                let a = entry.state?.lamps.first?.colour.rgb ?? (0.1, 0.1, 0.12), b = entry.state?.lamps.last?.colour.rgb ?? (0.1, 0.1, 0.12)
                LinearGradient(colors: [Color(red: a.0, green: a.1, blue: a.2).opacity(0.55), Color(red: b.0, green: b.1, blue: b.2).opacity(0.55)], startPoint: .topLeading, endPoint: .bottomTrailing)
                    .background(Color.black)
            }
        }
        .configurationDisplayName("Lamp Sync")
        .description("See your lamps and switch them or music sync on and off.")
        .supportedFamilies([.systemSmall, .systemMedium, .accessoryCircular])
    }
}

@main struct LampWidgetBundle: WidgetBundle { var body: some Widget { LampWidget() } }
