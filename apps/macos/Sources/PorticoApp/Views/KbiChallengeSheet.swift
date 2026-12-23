import SwiftUI

// MARK: - 2FA / OTP Keyboard-Interactive Form Validation

/// Validation failure produced by `KbiChallengeFormState.validate(now:)`.
enum KbiValidationError: Equatable, Sendable {
    case expired
    case responseCountMismatch
    case missingAnswer(promptIndex: Int, promptLabel: String)

    var localizedMessage: String {
        switch self {
        case .expired:
            return "该 2FA/OTP 验证请求已超时失效，请重新发起连接"
        case .responseCountMismatch:
            return "验证表单状态异常，请重试"
        case .missingAnswer(_, let promptLabel):
            return "请填写「\(promptLabel)」后再提交"
        }
    }
}

/// Pure, unit-testable form state for SSH `keyboard-interactive` 2FA/OTP challenges.
/// Secret answers are redacted from `description` and `debugDescription`.
struct KbiChallengeFormState: Equatable, Sendable, CustomStringConvertible, CustomDebugStringConvertible {
    let challenge: KbiChallengeModel
    var answers: [String]

    init(challenge: KbiChallengeModel, answers: [String]? = nil) {
        self.challenge = challenge
        if let answers, answers.count == challenge.prompts.count {
            self.answers = answers
        } else {
            self.answers = Array(repeating: "", count: challenge.prompts.count)
        }
    }

    var description: String {
        "KbiChallengeFormState(challenge_id: \(challenge.challenge_id), host: \(challenge.host_name), prompts: \(challenge.prompts.count))"
    }

    var debugDescription: String { description }

    func remainingSeconds(now: Date = Date()) -> Int? {
        guard let expires = SecurityPolicyDateParser.parse(challenge.expires_at) else {
            return nil
        }
        return max(0, Int(ceil(expires.timeIntervalSince(now))))
    }

    func validate(now: Date = Date()) -> KbiValidationError? {
        if challenge.isExpired(at: now) {
            return .expired
        }
        guard answers.count == challenge.prompts.count else {
            return .responseCountMismatch
        }
        for (idx, prompt) in challenge.prompts.enumerated() {
            let trimmed = answers[idx].trimmingCharacters(in: .whitespacesAndNewlines)
            if trimmed.isEmpty {
                let label = Self.cleanPromptLabel(prompt.prompt, index: idx)
                return .missingAnswer(promptIndex: idx, promptLabel: label)
            }
        }
        return nil
    }

    func canSubmit(now: Date = Date()) -> Bool {
        validate(now: now) == nil
    }

    /// Builds the `kbi.respond` payload, stripping accidental pasted line breaks while keeping answer contents intact.
    func buildReply(cancelled: Bool = false) -> KbiChallengeReplyModel {
        if cancelled {
            return KbiChallengeReplyModel(
                challenge_id: challenge.challenge_id,
                responses: [],
                cancelled: true
            )
        }
        let cleaned = answers.map { value in
            value.trimmingCharacters(in: CharacterSet.newlines)
        }
        return KbiChallengeReplyModel(
            challenge_id: challenge.challenge_id,
            responses: cleaned,
            cancelled: false
        )
    }

    mutating func wipeSecrets() {
        for idx in answers.indices {
            answers[idx] = ""
        }
    }

    static func cleanPromptLabel(_ raw: String, index: Int) -> String {
        let cleaned = raw
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: ":："))
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return cleaned.isEmpty ? "验证项 \(index + 1)" : cleaned
    }
}

// MARK: - Floating 2FA / OTP Challenge Sheet

/// Floating keyboard-interactive 2FA/OTP challenge card presented by `AiApprovalWindowController`.
/// Works seamlessly even when Portico runs headless in `.accessory` menu bar mode with no main window.
struct KbiChallengeSheet: View {
    @ObservedObject var store: AppStore
    let challenge: KbiChallengeModel
    var onFinished: (() -> Void)? = nil

    @State private var formState: KbiChallengeFormState
    @State private var isSubmitting = false
    @State private var errorText: String?
    @FocusState private var focusedPromptIndex: Int?

    init(store: AppStore, challenge: KbiChallengeModel, onFinished: (() -> Void)? = nil) {
        self.store = store
        self.challenge = challenge
        self.onFinished = onFinished
        _formState = State(initialValue: KbiChallengeFormState(challenge: challenge))
    }

    var body: some View {
        TimelineView(.periodic(from: .now, by: 1.0)) { context in
            let now = context.date
            let remaining = formState.remainingSeconds(now: now)
            let isExpired = challenge.isExpired(at: now)

            VStack(alignment: .leading, spacing: 11) {
                headerRow(remainingSeconds: remaining, isExpired: isExpired)

                if !challenge.name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                    || !challenge.instructions.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                {
                    instructionsBox
                }

                promptsSection(isExpired: isExpired)

                if let activeError = displayedError(isExpired: isExpired) {
                    HStack(alignment: .top, spacing: 6) {
                        Image(systemName: "exclamationmark.circle.fill")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.danger)
                            .padding(.top, 1)
                        Text(activeError)
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.danger)
                            .lineLimit(3)
                    }
                    .padding(.horizontal, 9)
                    .padding(.vertical, 6)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                }

                footerRow(isExpired: isExpired)
            }
            .padding(14)
            .frame(width: 404)
            .background(PorticoTheme.modalBg, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .strokeBorder(
                        isExpired ? PorticoTheme.danger.opacity(0.45) : PorticoTheme.healthy.opacity(0.42),
                        lineWidth: 1
                    )
            )
        }
        .accessibilityIdentifier("portico-sheet-kbi")
        .onAppear {
            if !challenge.prompts.isEmpty {
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) {
                    focusedPromptIndex = 0
                }
            }
        }
        .onChange(of: challenge.challenge_id) { _, _ in
            formState = KbiChallengeFormState(challenge: challenge)
            errorText = nil
            isSubmitting = false
            if !challenge.prompts.isEmpty {
                focusedPromptIndex = 0
            }
        }
    }

    // MARK: - Subviews

    private func headerRow(remainingSeconds: Int?, isExpired: Bool) -> some View {
        HStack(spacing: 7) {
            HStack(spacing: 4) {
                Image(systemName: "key.viewfinder")
                    .font(.system(size: 10.5, weight: .semibold))
                Text("2FA / OTP")
                    .font(.system(size: 10, weight: .bold, design: .monospaced))
            }
            .foregroundStyle(isExpired ? PorticoTheme.danger : PorticoTheme.healthy)
            .padding(.horizontal, 7)
            .padding(.vertical, 2.5)
            .background(
                isExpired ? PorticoTheme.dangerSoft : PorticoTheme.healthy.opacity(0.14),
                in: RoundedRectangle(cornerRadius: 5, style: .continuous)
            )

            VStack(alignment: .leading, spacing: 1) {
                Text(challenge.host_name)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(1)
                if !challenge.username.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    Text("用户: \(challenge.username)")
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
            }

            Spacer(minLength: 4)

            if let secs = remainingSeconds {
                Text(isExpired ? "已超时" : "\(secs)s")
                    .font(.system(size: 10.5, weight: .semibold, design: .monospaced))
                    .monospacedDigit()
                    .foregroundStyle(
                        isExpired ? PorticoTheme.danger : (secs <= 15 ? PorticoTheme.warn : PorticoTheme.textSecondary)
                    )
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 2.5)
                    .background(PorticoTheme.subBg, in: Capsule())
            }

            Button {
                Task { await cancelChallenge() }
            } label: {
                Image(systemName: "xmark")
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 22, height: 22)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("取消验证")
            .disabled(isSubmitting)
        }
    }

    private var instructionsBox: some View {
        VStack(alignment: .leading, spacing: 3) {
            let trimmedName = challenge.name.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmedName.isEmpty {
                Text(trimmedName)
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
            }
            let trimmedInstructions = challenge.instructions.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmedInstructions.isEmpty {
                Text(trimmedInstructions)
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 7)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    private func promptsSection(isExpired: Bool) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            if challenge.prompts.isEmpty {
                Text("远端服务器请求确认此次键盘交互式身份验证，无需输入附加字段。")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
            } else {
                ForEach(Array(challenge.prompts.enumerated()), id: \.offset) { idx, prompt in
                    VStack(alignment: .leading, spacing: 4) {
                        Text(KbiChallengeFormState.cleanPromptLabel(prompt.prompt, index: idx))
                            .font(.system(size: 11.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)

                        promptField(index: idx, echo: prompt.echo, isExpired: isExpired)
                    }
                }
            }
        }
    }

    @ViewBuilder
    private func promptField(index: Int, echo: Bool, isExpired: Bool) -> some View {
        let binding = Binding<String>(
            get: { index < formState.answers.count ? formState.answers[index] : "" },
            set: { newValue in
                if index < formState.answers.count {
                    formState.answers[index] = newValue
                }
                errorText = nil
            }
        )

        if echo {
            TextField("输入验证码或回答", text: binding)
                .porticoInputField(height: 34)
                .font(.system(size: 13, design: .monospaced))
                .focused($focusedPromptIndex, equals: index)
                .disabled(isSubmitting || isExpired)
                .onSubmit { handleSubmitKey(from: index) }
        } else {
            SecureField("输入 2FA / OTP 验证码或口令", text: binding)
                .porticoInputField(height: 34)
                .font(.system(size: 13, design: .monospaced))
                .focused($focusedPromptIndex, equals: index)
                .disabled(isSubmitting || isExpired)
                .onSubmit { handleSubmitKey(from: index) }
        }
    }

    private func footerRow(isExpired: Bool) -> some View {
        HStack(spacing: 8) {
            Button("取消验证") {
                Task { await cancelChallenge() }
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            .disabled(isSubmitting)

            Spacer()

            Button {
                Task { await submitChallenge() }
            } label: {
                HStack(spacing: 5) {
                    if isSubmitting {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: "checkmark.shield.fill")
                            .font(.system(size: 11, weight: .semibold))
                    }
                    Text(challenge.prompts.isEmpty ? "确认继续" : "提交验证")
                }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            .keyboardShortcut(.defaultAction)
            .disabled(isSubmitting || isExpired)
        }
    }

    // MARK: - Actions

    private func displayedError(isExpired: Bool) -> String? {
        if isExpired {
            return KbiValidationError.expired.localizedMessage
        }
        return errorText
    }

    private func handleSubmitKey(from index: Int) {
        if index + 1 < challenge.prompts.count {
            focusedPromptIndex = index + 1
        } else {
            Task { await submitChallenge() }
        }
    }

    private func submitChallenge() async {
        guard !isSubmitting else { return }
        if let validationError = formState.validate() {
            errorText = validationError.localizedMessage
            if case .missingAnswer(let idx, _) = validationError {
                focusedPromptIndex = idx
            }
            return
        }

        isSubmitting = true
        errorText = nil
        let reply = formState.buildReply(cancelled: false)
        defer { isSubmitting = false }

        do {
            _ = try await store.respondToKbiChallenge(
                challengeId: reply.challenge_id,
                responses: reply.responses,
                cancelled: false
            )
            formState.wipeSecrets()
            store.showToast("已提交「\(challenge.host_name)」的 2FA/OTP 验证")
            onFinished?()
        } catch {
            errorText = error.localizedDescription
        }
    }

    private func cancelChallenge() async {
        guard !isSubmitting else { return }
        isSubmitting = true
        errorText = nil
        defer { isSubmitting = false }

        do {
            _ = try await store.respondToKbiChallenge(
                challengeId: challenge.challenge_id,
                responses: [],
                cancelled: true
            )
        } catch {
            try? await store.cancelKbiChallenge(challengeId: challenge.challenge_id)
        }
        formState.wipeSecrets()
        onFinished?()
    }
}
