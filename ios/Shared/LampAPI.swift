import Foundation

/// Where the PC app lives. Shared with the widget through an App Group.
enum Pairing {
    static let group = "group.com.example.lampsync"   // keep in sync with project.yml
    static var defaults: UserDefaults { UserDefaults(suiteName: group) ?? .standard }

    static var host: String { defaults.string(forKey: "host") ?? "" }
    static var key: String { defaults.string(forKey: "key") ?? "" }
    static var isPaired: Bool { !host.isEmpty && !key.isEmpty }

    /// Accepts the link shown on the PC app's Phone page: http://192.168.1.20:8780/ (pair with the PC app first, see docs/access-control.md)
    @discardableResult
    static func pair(link: String) -> Bool {
        guard let url = URL(string: link.trimmingCharacters(in: .whitespacesAndNewlines)),
              let h = url.host,
              let k = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first(where: { $0.name == "k" })?.value
        else { return false }
        defaults.set("\(h):\(url.port ?? 8780)", forKey: "host")
        defaults.set(k, forKey: "key")
        return true
    }
}

struct LampInfo: Codable, Hashable {
    var name: String
    var on: Bool
    var power: Bool
    var colour: String
    var colourName: String
    var level: Int
}

struct LampState: Codable, Hashable {
    var online: Int
    var mode: String
    var steps: Int
    var single: Bool
    var sync: Bool
    var music: Bool
    var pingpong: Bool
    var cover: Bool
    var bpm: Double?
    var lamps: [LampInfo]

    var anyOn: Bool { lamps.contains { $0.on } }
    static let placeholder = LampState(online: 2, mode: "colour", steps: 5, single: false, sync: false, music: false, pingpong: false, cover: false, bpm: nil,
        lamps: [LampInfo(name: "Left", on: true, power: true, colour: "#8000ff", colourName: "purple", level: 3),
                LampInfo(name: "Right", on: true, power: true, colour: "#ff8000", colourName: "orange", level: 3)])
}

enum LampAPI {
    enum Failure: Error { case notPaired, unreachable, rejected }

    /// `call` is an API path such as "state", "power", "music", "cmd". `query` is the query string without the key.
    @discardableResult
    static func call(_ call: String, _ query: [String: String] = [:]) async throws -> LampState {
        guard Pairing.isPaired else { throw Failure.notPaired }
        var c = URLComponents()
        c.scheme = "http"; c.host = Pairing.host.split(separator: ":").first.map(String.init)
        c.port = Pairing.host.split(separator: ":").dropFirst().first.flatMap { Int($0) }
        c.path = "/api/\(call)"
        c.queryItems = [URLQueryItem(name: "k", value: Pairing.key)] + query.map { URLQueryItem(name: $0.key, value: $0.value) }
        guard let url = c.url else { throw Failure.unreachable }
        var req = URLRequest(url: url); req.timeoutInterval = 4
        do {
            let (data, resp) = try await URLSession.shared.data(for: req)
            guard (resp as? HTTPURLResponse)?.statusCode == 200 else { throw Failure.rejected }
            return try JSONDecoder().decode(LampState.self, from: data)
        } catch let e as Failure { throw e } catch { throw Failure.unreachable }
    }

    /// Lamp commands use the same query language as the board, e.g. "lamp=both&c=12".
    static func command(_ q: String) async throws -> LampState { try await call("cmd", ["q": q]) }
}

extension String {
    /// "#rrggbb" to RGB components 0...1
    var rgb: (r: Double, g: Double, b: Double) {
        let s = trimmingCharacters(in: CharacterSet(charactersIn: "#"))
        guard s.count == 6, let v = Int(s, radix: 16) else { return (0.17, 0.17, 0.18) }
        return (Double(v >> 16 & 255) / 255, Double(v >> 8 & 255) / 255, Double(v & 255) / 255)
    }
}
