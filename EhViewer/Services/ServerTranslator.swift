import Foundation

/// Translation through the self-hosted server (Ollama serving SakuraLLM, OpenAI-compatible
/// `/v1/chat/completions`). Sakura's fixed format: a glossary header, then one line per bubble in,
/// one translated line per bubble out. Used for Japanese → Chinese; Traditional Chinese is
/// converted from the Simplified output on the phone.
nonisolated enum ServerTranslator {
    struct Settings: Sendable {
        let baseURL: URL
        let model: String
        let glossary: String
    }

    nonisolated enum Failure: LocalizedError {
        case unreachable(String)
        case http(Int, String)
        case badReply
        case lineCount(expected: Int, got: Int)

        var errorDescription: String? {
            switch self {
            case .unreachable(let why): return "Server unreachable (\(why))"
            case .http(let code, let body): return "Server error HTTP \(code)\(body.isEmpty ? "" : ": \(body)")"
            case .badReply: return "Unexpected reply from the server"
            case .lineCount(let e, let g): return "Server returned \(g) lines for \(e) bubbles"
            }
        }
        var isNetwork: Bool { if case .unreachable = self { return true }; return false }
    }

    static let defaultURL = "http://192.168.50.250:11434"
    static let defaultModel = "cortex-translate"

    /// Sakura's system prompt, verbatim from the model card (also built into the server alias).
    static let systemPrompt = "你是一个视觉小说翻译模型，可以通顺地使用给定的术语表以指定的风格将日文翻译成简体中文，并联系上下文正确使用人称代词，注意不要混淆使役态和被动态的主语和宾语，不要擅自添加原文中没有的特殊符号，也不要擅自增加或减少换行。"

    static var isEnabled: Bool {
        UserDefaults.standard.string(forKey: UDKey.translationEngine) == "server"
    }

    /// The server handles Japanese → Chinese (Simplified, or Traditional by conversion).
    static func handles(source: String, target: String) -> Bool {
        isEnabled && source.hasPrefix("ja") && target.hasPrefix("zh")
    }

    static func current() -> Settings? {
        let d = UserDefaults.standard
        let raw = (d.string(forKey: UDKey.translationServerURL) ?? defaultURL)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: raw.hasSuffix("/") ? String(raw.dropLast()) : raw),
              let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https",
              url.host != nil else { return nil }
        let model = (d.string(forKey: UDKey.translationServerModel) ?? defaultModel)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return Settings(baseURL: url, model: model.isEmpty ? defaultModel : model,
                        glossary: d.string(forKey: UDKey.translationGlossary) ?? "")
    }

    /// Quick check that the server answers (Ollama's GET /api/version). Away from home without the VPN
    /// a request to the LAN address just hangs, so this keeps pages from waiting on the full timeout.
    static func isReachable(_ s: Settings) async -> Bool {
        var req = URLRequest(url: s.baseURL.appendingPathComponent("api/version"))
        req.timeoutInterval = 3
        req.cachePolicy = .reloadIgnoringLocalCacheData
        guard let (_, response) = try? await URLSession.shared.data(for: req),
              let http = response as? HTTPURLResponse else { return false }
        return http.statusCode == 200
    }

    // MARK: - Request

    private static func userMessage(_ lines: [String], glossary: String, history: String?) -> String {
        let terms = glossary.split(whereSeparator: \.isNewline)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { $0.contains("->") }
            .joined(separator: "\n")
        var text = ""
        if let history, !history.isEmpty { text += "历史翻译：\(history)\n" }
        text += "参考以下术语表（可为空，格式为src->dst #备注）：\n\(terms)\n"
        text += "根据以上术语表的对应关系和备注，结合历史剧情和上下文，将下面的文本从日文翻译成简体中文：\n"
        text += lines.joined(separator: "\n")
        return text
    }

    private static func complete(_ s: Settings, user: String) async throws -> String {
        var req = URLRequest(url: s.baseURL.appendingPathComponent("v1/chat/completions"))
        req.httpMethod = "POST"
        req.timeoutInterval = 45  // first page after the server unloads the model takes ~7 s
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let body: [String: Any] = [
            "model": s.model,
            "stream": false,
            "temperature": 0.3,
            "top_p": 0.8,
            "messages": [
                ["role": "system", "content": systemPrompt],
                ["role": "user", "content": user],
            ],
        ]
        req.httpBody = try JSONSerialization.data(withJSONObject: body)

        let data: Data, response: URLResponse
        do {
            (data, response) = try await URLSession.shared.data(for: req)
        } catch let e as URLError {
            throw Failure.unreachable(e.code == .timedOut ? "timed out" : e.localizedDescription)
        }
        guard let http = response as? HTTPURLResponse else { throw Failure.badReply }
        guard http.statusCode == 200 else {
            throw Failure.http(http.statusCode, String(decoding: data.prefix(160), as: UTF8.self))
        }
        guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let choices = json["choices"] as? [[String: Any]],
              let message = choices.first?["message"] as? [String: Any],
              let content = message["content"] as? String else { throw Failure.badReply }
        return content
    }

    private static func lines(of reply: String) -> [String] {
        var text = reply
        // in case a thinking model is behind the alias
        while let open = text.range(of: "<think>"), let close = text.range(of: "</think>", range: open.upperBound..<text.endIndex) {
            text.removeSubrange(open.lowerBound..<close.upperBound)
        }
        return text.split(whereSeparator: \.isNewline)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
    }

    // MARK: - Translate

    /// One translation per bubble, same order (Simplified Chinese).
    /// Whole page with the previous page as context first; if the line count doesn't match,
    /// the page again without context, then bubble by bubble.
    static func translate(_ bubbles: [String], history: String?, settings s: Settings) async throws -> [String] {
        let input = bubbles.map {
            $0.replacingOccurrences(of: "\r", with: "").replacingOccurrences(of: "\n", with: "")
        }
        guard !input.isEmpty else { return [] }
        var attempts: [String?] = [nil]
        if let history, !history.isEmpty { attempts.insert(history, at: 0) }
        for h in attempts {
            let out = lines(of: try await complete(s, user: userMessage(input, glossary: s.glossary, history: h)))
            if out.count == input.count { return out }
            LogManager.shared.log("Translation", "server: \(out.count) lines for \(input.count) bubbles (history: \(h != nil))")
        }
        guard input.count > 1 else { throw Failure.lineCount(expected: input.count, got: 0) }
        var result: [String] = []
        for line in input {
            let out = lines(of: try await complete(s, user: userMessage([line], glossary: s.glossary, history: nil)))
            result.append(out.joined())
        }
        return result
    }

    /// Simplified → Traditional characters (ICU, character level)
    static func toTraditional(_ s: String) -> String {
        s.applyingTransform(StringTransform("Hans-Hant"), reverse: false) ?? s
    }
}
