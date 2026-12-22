import Foundation
import LocalAuthentication

/// Authentication mechanism used to verify the local macOS owner.
enum TouchIdAuthMethod: String, Equatable, Sendable {
    case biometrics
    case deviceOwnerFallback = "device_owner_fallback"
}

/// Structured outcome of a LocalAuthentication owner verification request.
enum TouchIdAuthResult: Equatable, Sendable {
    case authenticated(method: TouchIdAuthMethod)
    case cancelled
    case unavailable(reason: String)
    case failed(reason: String)

    var isAuthenticated: Bool {
        if case .authenticated = self {
            return true
        }
        return false
    }

    var usedMethod: TouchIdAuthMethod? {
        if case .authenticated(let method) = self {
            return method
        }
        return nil
    }
}

/// UI descriptor for the current Mac's biometric / local authentication capability.
struct TouchIdDescriptor: Equatable, Sendable {
    let icon: String
    let shortLabel: String
    let methodLabel: String
    let isBiometricAvailable: Bool
}

/// Testable abstraction over macOS LocalAuthentication (Touch ID with optional device-owner fallback).
protocol TouchIdAuthenticating: AnyObject {
    func descriptor() -> TouchIdDescriptor
    func authenticate(reason: String, allowDeviceOwnerFallback: Bool) async -> TouchIdAuthResult
}

extension TouchIdAuthenticating {
    func authenticate(reason: String) async -> TouchIdAuthResult {
        await authenticate(reason: reason, allowDeviceOwnerFallback: true)
    }
}

/// Production Touch ID authenticator backed by `LocalAuthentication.LAContext`.
///
/// Security invariants:
/// - Prefers `LAPolicy.deviceOwnerAuthenticationWithBiometrics`.
/// - Falls back to `LAPolicy.deviceOwnerAuthentication` only when explicitly permitted and the user
///   did not cancel the prompt.
/// - Fails closed (`.unavailable`) when macOS has no usable local authentication mechanism so
///   controlled `sudo` elevation is never silently bypassed.
final class LocalTouchIdAuthenticator: TouchIdAuthenticating {
    typealias ContextFactory = () -> LAContext

    private let contextFactory: ContextFactory

    init(contextFactory: @escaping ContextFactory = { LAContext() }) {
        self.contextFactory = contextFactory
    }

    func descriptor() -> TouchIdDescriptor {
        let context = contextFactory()
        var error: NSError?
        if context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &error) {
            switch context.biometryType {
            case .touchID:
                return TouchIdDescriptor(
                    icon: "touchid",
                    shortLabel: "Touch ID 批准",
                    methodLabel: "Touch ID",
                    isBiometricAvailable: true
                )
            case .faceID:
                return TouchIdDescriptor(
                    icon: "faceid",
                    shortLabel: "面容批准",
                    methodLabel: "Face ID",
                    isBiometricAvailable: true
                )
            case .opticID:
                return TouchIdDescriptor(
                    icon: "opticid",
                    shortLabel: "验证批准",
                    methodLabel: "Optic ID",
                    isBiometricAvailable: true
                )
            default:
                break
            }
        }
        return TouchIdDescriptor(
            icon: "lock.shield",
            shortLabel: "密码验证批准",
            methodLabel: "系统密码",
            isBiometricAvailable: false
        )
    }

    func authenticate(reason: String, allowDeviceOwnerFallback: Bool) async -> TouchIdAuthResult {
        let bioContext = contextFactory()
        var bioError: NSError?

        if bioContext.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &bioError) {
            let outcome = await evaluate(context: bioContext, policy: .deviceOwnerAuthenticationWithBiometrics, reason: reason)
            switch outcome {
            case .success:
                return .authenticated(method: .biometrics)
            case .failure(let error):
                if Self.isCancellation(error) {
                    return .cancelled
                }
                if allowDeviceOwnerFallback && Self.shouldFallbackToDeviceOwner(after: error) {
                    return await authenticateWithDeviceOwnerFallback(reason: reason)
                }
                return .failed(reason: error.localizedDescription)
            }
        }

        if allowDeviceOwnerFallback {
            return await authenticateWithDeviceOwnerFallback(reason: reason, priorError: bioError)
        }

        let reasonText = bioError?.localizedDescription ?? "Touch ID 或生物识别不可用"
        return .unavailable(reason: reasonText)
    }

    private func authenticateWithDeviceOwnerFallback(reason: String, priorError: NSError? = nil) async -> TouchIdAuthResult {
        let fallbackContext = contextFactory()
        var ownerError: NSError?
        guard fallbackContext.canEvaluatePolicy(.deviceOwnerAuthentication, error: &ownerError) else {
            let message = ownerError?.localizedDescription
                ?? priorError?.localizedDescription
                ?? "系统未配置可用的本地身份验证方式"
            return .unavailable(reason: message)
        }

        let outcome = await evaluate(context: fallbackContext, policy: .deviceOwnerAuthentication, reason: reason)
        switch outcome {
        case .success:
            return .authenticated(method: .deviceOwnerFallback)
        case .failure(let error):
            if Self.isCancellation(error) {
                return .cancelled
            }
            return .failed(reason: error.localizedDescription)
        }
    }

    private func evaluate(context: LAContext, policy: LAPolicy, reason: String) async -> Result<Void, Error> {
        await withCheckedContinuation { continuation in
            context.evaluatePolicy(policy, localizedReason: reason) { success, error in
                if success {
                    continuation.resume(returning: .success(()))
                } else {
                    let fallback = NSError(
                        domain: LAErrorDomain,
                        code: LAError.authenticationFailed.rawValue,
                        userInfo: [NSLocalizedDescriptionKey: "身份验证未通过"]
                    )
                    continuation.resume(returning: .failure(error ?? fallback))
                }
            }
        }
    }

    private static func isCancellation(_ error: Error) -> Bool {
        let nsError = error as NSError
        guard nsError.domain == LAErrorDomain,
              let code = LAError.Code(rawValue: nsError.code)
        else { return false }
        return code == .userCancel || code == .appCancel || code == .systemCancel
    }

    private static func shouldFallbackToDeviceOwner(after error: Error) -> Bool {
        let nsError = error as NSError
        guard nsError.domain == LAErrorDomain,
              let code = LAError.Code(rawValue: nsError.code)
        else { return false }
        switch code {
        case .userFallback, .biometryNotAvailable, .biometryNotEnrolled, .biometryLockout:
            return true
        default:
            return false
        }
    }
}
