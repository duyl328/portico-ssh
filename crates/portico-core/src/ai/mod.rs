pub mod activity;
pub mod compactor;
pub mod native_prompt;
pub mod policy;
pub mod remote_dev;
pub mod remote_dev_win;

pub use activity::AiActivityTracker;
pub use compactor::{
    CompactedOutput, OutputBufferStore, compact_output, compact_output_with_options, strip_ansi,
};
pub use native_prompt::{
    NativePromptDecision, build_handover_remote_command, command_likely_needs_password,
    format_prompt_message, prompt_approval_native,
};
pub use policy::{ApprovalQueue, ApprovalWaitOutcome, PolicyEvaluation, classify_command};
