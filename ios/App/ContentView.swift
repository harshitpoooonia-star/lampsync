import SwiftUI
import WidgetKit

/// Liquid Glass lives in the functional layer only: the tab bar, toolbar and buttons are system components (glass automatically
/// on iOS 26). The lamp cards and settings rows are the content layer, so they use plain fills, not glass.
struct ContentView: View {
    @State private var model = LampModel()

    var body: some View {
        TabView {
            Tab("Lamps", systemImage: "lightbulb.2.fill") { NavigationStack { LampsView(model: model) } }
            Tab("Sync", systemImage: "arrow.triangle.2.circlepath") { NavigationStack { SyncView(model: model) } }
            Tab("PC", systemImage: "desktopcomputer") { NavigationStack { PairingView(model: model) } }
        }
        .task { await model.poll() }
    }
}

@MainActor @Observable
final class LampModel {
    var state: LampState?
    var error: String?
    var target = "both"

    func poll() async {
        while !Task.isCancelled {
            await refresh()
            try? await Task.sleep(for: .seconds(1.5))
        }
    }
    func refresh() async { await run { try await LampAPI.call("state") } }
    func send(_ q: String) async { await run { try await LampAPI.command(q) } }
    func toggle(_ call: String, _ on: Bool) async { await run { try await LampAPI.call(call, ["on": on ? "1" : "0"]) } }
    private func run(_ f: () async throws -> LampState) async {
        do { state = try await f(); error = nil; WidgetCenter.shared.reloadAllTimelines() }
        catch LampAPI.Failure.notPaired { error = "Pair with your PC first (PC tab)." }
        catch LampAPI.Failure.rejected { error = "The PC rejected the key. Pair again." }
        catch { error = "Can't reach your PC. Is Lamp Sync running and on the same Wi-Fi?" }
    }
}

struct LampsView: View {
    var model: LampModel
    private let colours: [(Int, Color)] = [(4, .red), (8, Color(red: 1, green: 0.25, blue: 0)), (12, .orange), (16, Color(red: 1, green: 0.69, blue: 0)), (20, .yellow),
        (5, .green), (9, Color(red: 0, green: 1, blue: 0.5)), (13, .cyan), (17, Color(red: 0, green: 0.69, blue: 1)), (21, Color(red: 0, green: 0.5, blue: 1)),
        (10, Color(red: 0.19, green: 0.31, blue: 1)), (6, .blue), (14, .purple), (18, Color(red: 0.75, green: 0, blue: 1)), (22, .pink), (7, .white)]

    var body: some View {
        List {
            if let e = model.error { Section { Label(e, systemImage: "exclamationmark.triangle.fill").foregroundStyle(.orange) } }
            if let s = model.state {
                Section {
                    HStack(spacing: 12) {
                        ForEach(Array(s.lamps.enumerated()), id: \.offset) { i, l in
                            LampCard(lamp: l) { Task { await model.send("lamp=\("ab"[i])&power=\(l.power ? 0 : 1)") } }
                        }
                    }
                    .listRowInsets(.init()).listRowBackground(Color.clear)
                }
                Section("Mode") {
                    Picker("Mode", selection: Binding(get: { s.mode }, set: { m in Task { await model.send("mode=\(m)") } })) {
                        Text("Screen").tag("sync"); Text("Colour").tag("colour"); Text("Rainbow").tag("rainbow"); Text("Party").tag("party"); Text("Effects").tag("fx")
                    }.pickerStyle(.menu)
                    if !s.single {
                        Picker("Lamp", selection: Bindable(model).target) { Text("Left").tag("a"); Text("Right").tag("b"); Text("Both").tag("both") }.pickerStyle(.segmented)
                    }
                }
                Section("Colour") {
                    LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 12), count: 8), spacing: 12) {
                        ForEach(colours, id: \.0) { c in
                            Button { Task { await model.send("lamp=\(model.target)&c=\(c.0)") } } label: {
                                Circle().fill(c.1).frame(height: 30).overlay(Circle().strokeBorder(.white.opacity(0.35), lineWidth: 0.5))
                            }.buttonStyle(.plain).accessibilityLabel("Colour \(c.0)")
                        }
                    }.padding(.vertical, 6)
                }
                Section("Brightness") {
                    BrightnessSlider(steps: s.steps, level: s.lamps.first?.level ?? 0, disabled: s.mode == "sync") { lv in
                        Task { await model.send("lamp=\(model.target)&lvl=\(lv)") }
                    }
                    if s.mode == "sync" { Text("In Screen mode, brightness follows your screen.").font(.footnote).foregroundStyle(.secondary) }
                }
            } else if model.error == nil {
                ProgressView().frame(maxWidth: .infinity).listRowBackground(Color.clear)
            }
        }
        .navigationTitle("Lamp Sync")
        .toolbar {
            ToolbarItem(placement: .topBarTrailing) {
                if let s = model.state {
                    Button(s.anyOn ? "All off" : "All on", systemImage: "power") { Task { try? await LampAPI.call("power", ["on": s.anyOn ? "0" : "1"]); await model.refresh() } }
                }
            }
        }
    }
}

struct LampCard: View {
    let lamp: LampInfo
    let toggle: () -> Void
    var body: some View {
        let c = lamp.colour.rgb, tint = Color(red: c.r, green: c.g, blue: c.b)
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                RoundedRectangle(cornerRadius: 16, style: .continuous).fill(lamp.on ? tint : Color(.tertiarySystemFill)).frame(width: 52, height: 52)
                    .shadow(color: lamp.on ? tint.opacity(0.7) : .clear, radius: 14)
                Spacer()
                Toggle("\(lamp.name) power", isOn: Binding(get: { lamp.power }, set: { _ in toggle() })).labelsHidden()
            }
            Text(lamp.name).font(.headline)
            Text(lamp.on ? lamp.colourName.capitalized : "Off").font(.subheadline).foregroundStyle(.secondary)
        }
        .padding(16).frame(maxWidth: .infinity, alignment: .leading)
        .background(Color(.secondarySystemGroupedBackground), in: RoundedRectangle(cornerRadius: 22, style: .continuous))
    }
}

struct BrightnessSlider: View {
    let steps: Int, level: Int, disabled: Bool, set: (Int) -> Void
    @State private var value = 0.0
    var body: some View {
        HStack {
            Image(systemName: "sun.min.fill").foregroundStyle(.secondary)
            Slider(value: $value, in: 0...Double(max(1, steps - 1)), step: 1) { editing in if !editing { set(Int(value)) } }
            Image(systemName: "sun.max.fill").foregroundStyle(.secondary)
        }
        .disabled(disabled).onAppear { value = Double(level) }.onChange(of: level) { _, n in value = Double(n) }
    }
}

struct SyncView: View {
    var model: LampModel
    var body: some View {
        List {
            if let s = model.state {
                Section {
                    row("Screen sync", "Lamps follow the colours on your PC screen", s.sync, "sync")
                    row("Music sync", s.music && s.bpm != nil ? "\(Int(s.bpm!)) BPM" : "Flash to the beat of what your PC plays", s.music, "music")
                    row("Ping-pong", "Alternate beats between the two lamps", s.pingpong, "pingpong")
                    row("Album-art colours", "Use the cover of the playing song", s.cover, "cover")
                } footer: { Text("Stereo, beat detection and screen areas are set up in the PC app.") }
            }
        }.navigationTitle("Sync")
    }
    private func row(_ title: String, _ sub: String, _ on: Bool, _ call: String) -> some View {
        Toggle(isOn: Binding(get: { on }, set: { v in Task { await model.toggle(call, v) } })) {
            VStack(alignment: .leading) { Text(title); Text(sub).font(.footnote).foregroundStyle(.secondary) }
        }
    }
}

struct PairingView: View {
    var model: LampModel
    @State private var link = ""
    @State private var note = ""
    var body: some View {
        Form {
            Section {
                TextField("http://192.168.1.20:8765/?k=…", text: $link).textInputAutocapitalization(.never).autocorrectionDisabled().keyboardType(.URL)
                Button("Pair") {
                    note = Pairing.pair(link: link) ? "Paired." : "That doesn't look like the link from the PC app."
                    Task { await model.refresh() }
                }.buttonStyle(.glassProminent)
            } header: { Text("PC link") } footer: { Text("In the PC app, open the Phone page and copy the link. Paste it here once; the widget uses it too. \(note)") }
            if Pairing.isPaired { Section("Paired with") { Text(Pairing.host) } }
        }.navigationTitle("PC")
    }
}

private extension String { subscript(i: Int) -> Character { self[index(startIndex, offsetBy: i)] } }
