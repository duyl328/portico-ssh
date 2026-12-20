pub mod agent;
pub mod ai;
pub mod error;
pub mod paths;
pub mod probe;
pub mod ssh;
pub mod ssh_config;
pub mod store;
pub mod telemetry;
pub mod vault;

pub use error::{CoreError, CoreResult};
pub use paths::AppPaths;
pub use probe::{parse_probe_output, probe_host_snapshot};
pub use ssh_config::{parse_ssh_config_file, parse_ssh_config_str};
pub use store::{CommandStore, HostStore};
pub use telemetry::TelemetryHub;
pub use vault::{SecretPayload, VaultManager};
