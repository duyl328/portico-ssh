pub mod agent;
pub mod auth_cascade;
pub mod auth_discovery;
pub mod bastion;
pub mod client;
pub mod client_auth;
pub mod endpoint;
pub mod enroll;
pub mod kbi_challenge;
pub mod proxy_jump;
pub mod socks5;
pub mod terminal;
pub mod tunnel;

pub use agent::{AskpassStore, IsolatedAgentRegistry};
pub use auth_cascade::{
    AuthenticatedCascade, CascadeFailure, CascadeOutcome, connect_ssh_with_cascade,
    connect_ssh_with_cascade_in_pool, connect_ssh_with_cascade_in_pool_with_kbi,
};
pub use auth_discovery::{
    AuthCandidatePlan, AuthCascadeOptions, MatchedCredential, build_auth_candidate_plan,
    discover_agent_sockets, score_key_relevance,
};
pub use bastion::{
    BastionShell, DEFAULT_BASTION_STEP_TIMEOUT_MS, MAX_BASTION_STEPS, SENTINEL_BEGIN_PREFIX,
    SENTINEL_END_PREFIX, SentinelFrame, build_sentinel_command, extract_partial_sentinel_output,
    generate_sentinel_nonce, parse_sentinel_output, validate_bastion_steps,
    validate_transport_mode,
};
pub use client::{
    ExecOutput, ResolvedAuth, SftpTransportMode, SshSessionPool, connect_and_exec,
    resolve_host_auth,
};
pub use client_auth::{PorticoClientHandler, connect_ssh_with_kbi};
pub use kbi_challenge::{
    DEFAULT_KBI_TIMEOUT, KbiAuthContext, KbiChallengeBroker, KbiChallengeWaiter, KbiPromptKind,
    KeyboardInteractiveAuthOutcome, MAX_KBI_ROUNDS, classify_kbi_prompt,
    drive_keyboard_interactive_auth,
};
pub use endpoint::{probe_endpoint, select_endpoint};
pub use enroll::{
    GeneratedKeyPair, enroll_ed25519_key, enroll_ed25519_key_on_handle,
    enroll_ed25519_key_on_handle_with_pool, enroll_ed25519_key_with_pool, generate_ed25519_key,
};
pub use proxy_jump::{
    BoxFuture, JumpHop, JumpResolver, JumpStream, ProxyJumpSpec, host_has_proxy_jump,
    parse_proxy_jump_specs, resolve_jump_chain_from_hosts,
};
pub use terminal::{
    SshAuthDirective, apply_auth_directive, build_ssh_args, build_ssh_args_full,
    build_ssh_args_with_options, build_ssh_args_with_policy, build_tmux_persistent_command,
    format_ssh_option_path, launch_external_terminal, launch_external_terminal_for_handover,
    sanitize_tmux_session_name,
};
pub use tunnel::TunnelManager;
