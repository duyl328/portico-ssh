pub mod activity;
pub mod attribution;
pub mod command_distiller;
pub mod command_intent;
pub mod compactor;
pub mod dossier_drift;
pub mod friction_radar;
pub mod host_dossier;
pub mod native_prompt;
pub mod network_policy;
pub mod policy;
pub mod policy_matrix;
pub mod remote_dev;
pub mod remote_dev_win;
pub mod sudo_exec;
pub mod win_shell_compat;

pub use activity::AiActivityTracker;
pub use attribution::{
    CallerAttribution, agent_display_name, derive_session_label, detect_caller_attribution,
    detect_caller_attribution_from_env, normalize_agent_kind,
};
pub use command_distiller::{
    CommandBucket, CommandTrack, DistilledCommand, FRICTION_WINDOW_SECS, FrictionBucketKey,
    FrictionMatch, FrictionRadar, classify_distill_track, contains_sensitive_or_ephemeral,
    distill_command, distill_command_with_task, normalize_os_family, score_shell_friction,
};
pub use command_intent::{
    describe_skeleton_deterministically, resolve_command_description, sanitize_task_intent,
};
pub use dossier_drift::{
    caution_entry_matches, detect_dossier_drift, leading_service_token, service_entry_matches,
};
pub use host_dossier::{
    DossierMomentKind, DossierObservation, DossierSignalTracker, infer_edge_hardware_hint,
    is_profile_blank, sanitize_agent_dossier_patch,
};
pub use compactor::{
    CompactedOutput, OutputBufferStore, compact_output, compact_output_with_options, strip_ansi,
};
pub use native_prompt::{
    NativePromptDecision, build_handover_remote_command, build_tracked_handover_remote_command,
    command_likely_needs_password,
    format_prompt_message, prompt_approval_native,
};
pub use policy::{ApprovalQueue, ApprovalWaitOutcome, PolicyEvaluation, classify_command};
pub use policy_matrix::{
    DEFAULT_COUNTDOWN_SECS, JitGrantRegistry, PolicyActionKind, PolicyContext, PolicyDecision,
    check_write_path, default_tier_effect, evaluate_policy, extract_write_paths_from_command,
    is_protected_system_path, normalize_posix_path, scope_matches_host,
};
pub use sudo_exec::{
    SudoElevationMode, build_stdin_sudo_command, command_requires_sudo, redact_sensitive_text,
    resolve_sudo_elevation_mode, strip_leading_sudo,
};
