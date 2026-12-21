pub mod agent;
pub mod auth_cascade;
pub mod auth_discovery;
pub mod client;
pub mod endpoint;
pub mod enroll;
pub mod proxy_jump;
pub mod socks5;
pub mod terminal;
pub mod tunnel;

pub use agent::{AskpassStore, IsolatedAgentRegistry};
pub use auth_cascade::{
    AuthenticatedCascade, CascadeFailure, CascadeOutcome, connect_ssh_with_cascade,
    connect_ssh_with_cascade_in_pool,
};
pub use auth_discovery::{
    AuthCandidatePlan, AuthCascadeOptions, MatchedCredential, build_auth_candidate_plan,
    discover_agent_sockets, score_key_relevance,
};
pub use client::{
    ExecOutput, ResolvedAuth, SftpTransportMode, SshSessionPool, connect_and_exec,
    resolve_host_auth,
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
    build_ssh_args, build_ssh_args_with_options, build_ssh_args_with_policy,
    launch_external_terminal,
};
pub use tunnel::TunnelManager;
