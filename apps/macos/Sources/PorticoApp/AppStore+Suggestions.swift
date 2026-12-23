import Foundation

/// RPC helpers for Track-B controlled command suggestions (`cmd.suggestion_*`).
extension AppStore {
    private func callSuggestionRpc<T: Decodable & Sendable>(
        _ method: String,
        params: [String: Any]
    ) async throws -> T {
        if let interceptor = securityPolicyState.rpcInterceptor {
            let data = try await interceptor(method, params)
            return try JSONDecoder().decode(T.self, from: data)
        }
        return try await client.call(method, params: params)
    }

    func refreshCommandSuggestions() async {
        let params: [String: Any] = ["status": "pending"]
        if let list: [CommandSuggestionModel] = try? await callSuggestionRpc(
            "cmd.suggestion_list",
            params: params
        ), list != commandSuggestions {
            commandSuggestions = list
        }
    }

    func acceptCommandSuggestion(
        id: String,
        name: String,
        description: String,
        riskLevel: String,
        template: String,
        params: [AtomicParamSpecModel],
        tags: [String]
    ) async -> String? {
        let paramPayloads: [[String: Any]] = params.map { p in
            var dict: [String: Any] = [
                "name": p.name,
                "description": p.description,
                "required": p.required
            ]
            if let def = p.default_value, !def.isEmpty {
                dict["default_value"] = def
            }
            return dict
        }
        let payload: [String: Any] = [
            "id": id,
            "name": name,
            "description": description,
            "risk_level": riskLevel,
            "command_template": template,
            "params": paramPayloads,
            "target_tags": tags
        ]
        do {
            let res: CommandSuggestionAcceptResultModel = try await callSuggestionRpc(
                "cmd.suggestion_accept",
                params: payload
            )
            commandSuggestions.removeAll { $0.id == id }
            await refreshCommandsAndPolicies()
            showToast("已确认固化为原子指令「\(res.command.name)」")
            return nil
        } catch {
            return error.localizedDescription
        }
    }

    func dismissCommandSuggestion(_ id: String) async {
        do {
            let _: CommandSuggestionModel = try await callSuggestionRpc(
                "cmd.suggestion_dismiss",
                params: ["id": id]
            )
            commandSuggestions.removeAll { $0.id == id }
            showToast("已忽略该建议，同骨架命令将不再重复提醒")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func exportCommandSuggestionScript(
        _ id: String,
        shell: String? = nil
    ) async -> CommandSuggestionExportResultModel? {
        var payload: [String: Any] = ["id": id]
        if let shell, !shell.isEmpty {
            payload["shell"] = shell
        }
        do {
            return try await callSuggestionRpc("cmd.suggestion_export_script", params: payload)
        } catch {
            errorMessage = error.localizedDescription
            return nil
        }
    }
}
