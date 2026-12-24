use std::collections::HashMap;

use chrono::{DateTime, Duration, Utc};
use portico_protocol::{AgentHostDossierPatch, Host, HostProfile, HostSnapshot, WorkspaceProfile};
use uuid::Uuid;

use crate::ai::command_distiller::contains_sensitive_or_ephemeral;
use crate::telemetry::sanitize_detail;
use crate::{CoreError, CoreResult};

pub const DOSSIER_MAX_PURPOSE_CHARS: usize = 140;
pub const DOSSIER_MAX_ARCH_CHARS: usize = 1000;
pub const DOSSIER_MAX_ARCH_LINES: usize = 20;
pub const DOSSIER_MAX_NOTES_CHARS: usize = 500;
pub const DOSSIER_MAX_NOTES_LINES: usize = 10;
pub const DOSSIER_MAX_CAUTIONS: usize = 8;
pub const DOSSIER_MAX_CAUTION_CHARS: usize = 140;
pub const DOSSIER_MAX_SERVICES: usize = 12;
pub const DOSSIER_MAX_SERVICE_CHARS: usize = 64;
pub const DOSSIER_MAX_WORKSPACES: usize = 12;

const BLANK_HOST_EXPLORE_THRESHOLD: u32 = 3;
const DOSSIER_UPDATED_COOLDOWN_SECS: i64 = 300;
const DOSSIER_UPDATED_MIN_CALLS_GAP: u32 = 6;
const DOSSIER_UNACTED_COOLDOWN_SECS: i64 = 60;
const DOSSIER_UNACTED_MIN_CALLS_GAP: u32 = 3;
const MAX_TRACKED_KEYS: usize = 128;

/// High-signal "Information Growth Moments" (M1–M8) where an Agent likely learned durable
/// architectural, topology, service, software, project, or hardware-redline facts about a host.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DossierMomentKind {
    BlankHostExplored,
    NetworkGatewayChange,
    DockerStackChange,
    SystemServiceChange,
    SoftwareOrModelInstall,
    NewProjectDiscovered,
    HardwareOrEnvRedline,
    ConfigOrTroubleshootingMilestone,
}

impl DossierMomentKind {
    pub fn label(self) -> &'static str {
        match self {
            Self::BlankHostExplored => "blank host explored",
            Self::NetworkGatewayChange => "network/gateway/proxy topology change",
            Self::DockerStackChange => "Docker/container stack change",
            Self::SystemServiceChange => "system service/autostart change",
            Self::SoftwareOrModelInstall => "software/toolchain/model installation",
            Self::NewProjectDiscovered => "new project/workspace discovered",
            Self::HardwareOrEnvRedline => "hardware/resource/environment redline",
            Self::ConfigOrTroubleshootingMilestone => "key config or troubleshooting milestone",
        }
    }
}

/// Pure event descriptor fed into [`DossierSignalTracker`].
#[derive(Debug, Clone)]
pub struct DossierObservation<'a> {
    pub session_id: &'a str,
    pub host_id: Uuid,
    pub host_name: &'a str,
    pub action: &'a str,
    pub command_or_path: &'a str,
    pub output_summary: &'a str,
    pub workspace_root: Option<&'a str>,
    pub succeeded: bool,
    pub profile: &'a HostProfile,
}

#[derive(Debug, Default, Clone)]
struct SessionHostSignalState {
    explore_calls: u32,
    calls_since_hint: u32,
    last_hint_at: Option<DateTime<Utc>>,
    last_updated_at: Option<DateTime<Utc>>,
    had_recent_failure: bool,
    last_seen: Option<DateTime<Utc>>,
}

/// Cooldown-guarded detector surfacing concise `dossier_hint` nudges to AI Agents only on
/// high-signal information growth moments (M1–M8), staying completely silent on routine reads.
#[derive(Debug, Default)]
pub struct DossierSignalTracker {
    states: HashMap<(String, Uuid), SessionHostSignalState>,
}

impl DossierSignalTracker {
    pub fn new() -> Self {
        Self::default()
    }

    /// Evaluates one completed AI action and optionally returns a compact ~25-token hint
    /// encouraging the Agent to update the host's living dossier (`portico_update_host_dossier`).
    pub fn observe(&mut self, obs: &DossierObservation<'_>, now: DateTime<Utc>) -> Option<String> {
        let key = (obs.session_id.to_string(), obs.host_id);
        if self.states.len() >= MAX_TRACKED_KEYS && !self.states.contains_key(&key) {
            if let Some(oldest) = self
                .states
                .iter()
                .min_by_key(|(_, s)| s.last_seen)
                .map(|(k, _)| k.clone())
            {
                self.states.remove(&oldest);
            }
        }

        let st = self.states.entry(key).or_default();
        st.last_seen = Some(now);
        st.calls_since_hint = st.calls_since_hint.saturating_add(1);

        if !obs.succeeded {
            st.had_recent_failure = true;
            // M7: immediate redline detection on OOM / disk-full failures
            if detect_output_redline(obs.output_summary)
                && can_emit_hint(st, now, true)
            {
                return Some(record_and_format_hint(
                    st,
                    now,
                    obs.host_name,
                    DossierMomentKind::HardwareOrEnvRedline,
                    is_profile_blank(obs.profile),
                ));
            }
            return None;
        }

        let was_failing = st.had_recent_failure;
        st.had_recent_failure = false;

        let is_explore = matches!(
            obs.action,
            "inspect" | "service" | "services" | "fs_list" | "fs_read" | "fs_search" | "repo_status" | "exec"
        );
        if is_explore {
            st.explore_calls = st.explore_calls.saturating_add(1);
        }

        let moment = classify_information_growth_moment(obs, st.explore_calls, was_failing)?;
        let is_strong_followup = matches!(
            moment,
            DossierMomentKind::HardwareOrEnvRedline
                | DossierMomentKind::ConfigOrTroubleshootingMilestone
                | DossierMomentKind::DockerStackChange
                | DossierMomentKind::NetworkGatewayChange
        ) && matches!(obs.action, "fs_patch" | "fs_write" | "exec" | "exec_start");
        if !can_emit_hint(st, now, is_strong_followup) {
            return None;
        }
        Some(record_and_format_hint(
            st,
            now,
            obs.host_name,
            moment,
            is_profile_blank(obs.profile),
        ))
    }

    /// Resets pending signals and starts a full quiet cooldown once the Agent updates the host dossier.
    pub fn mark_updated(&mut self, session_id: Option<&str>, host_id: Uuid, now: DateTime<Utc>) {
        if let Some(sid) = session_id {
            if let Some(st) = self.states.get_mut(&(sid.to_string(), host_id)) {
                st.calls_since_hint = 0;
                st.last_hint_at = Some(now);
                st.last_updated_at = Some(now);
                st.had_recent_failure = false;
            }
        } else {
            for ((_, hid), st) in &mut self.states {
                if *hid == host_id {
                    st.calls_since_hint = 0;
                    st.last_hint_at = Some(now);
                    st.last_updated_at = Some(now);
                    st.had_recent_failure = false;
                }
            }
        }
    }
}

pub fn is_profile_blank(profile: &HostProfile) -> bool {
    profile.purpose.as_deref().map(str::trim).unwrap_or("").is_empty()
        && profile.architecture.as_deref().map(str::trim).unwrap_or("").is_empty()
        && profile.notes.as_deref().map(str::trim).unwrap_or("").is_empty()
}

pub fn classify_information_growth_moment(
    obs: &DossierObservation<'_>,
    explore_calls: u32,
    resolved_after_failure: bool,
) -> Option<DossierMomentKind> {
    let lower_cmd = obs.command_or_path.to_ascii_lowercase();
    let lower_out = obs.output_summary.to_ascii_lowercase();

    // M7: Hardware / resource / environment redline
    if detect_output_redline(&lower_out) {
        return Some(DossierMomentKind::HardwareOrEnvRedline);
    }

    // M2: Network / gateway / reverse proxy / VPN / firewall topology changes
    let is_write_or_exec = matches!(
        obs.action,
        "exec" | "exec_start" | "fs_patch" | "fs_write" | "tunnel_open"
    );
    if is_write_or_exec && matches_any(&lower_cmd, &[
        "nginx", "caddy", "caddyfile", "traefik", "haproxy", "3x-ui", "x-ui", "xray",
        "sing-box", "v2ray", "wireguard", "wg-quick", "tailscale", "iptables", "nftables",
        "ufw ", "firewall-cmd", "frps", "frpc", "certbot", "acme.sh", "/etc/nginx",
        "/etc/caddy", "/etc/haproxy", "/etc/wireguard",
    ]) {
        return Some(DossierMomentKind::NetworkGatewayChange);
    }

    // M3: Docker / container stack changes
    if is_write_or_exec && matches_any(&lower_cmd, &[
        "docker run", "docker build", "docker compose up", "docker compose down",
        "docker-compose up", "docker-compose down", "docker-compose.y", "compose.y",
        "dockerfile", "podman run", "podman compose",
    ]) {
        return Some(DossierMomentKind::DockerStackChange);
    }

    // M4: System service & autostart changes
    if is_write_or_exec && matches_any(&lower_cmd, &[
        "systemctl enable", "systemctl disable", "systemctl daemon-reload",
        "/etc/systemd/system", "launchctl load", "launchctl bootstrap", ".plist",
        "new-service", "set-service", "crontab", "/etc/cron", "supervisorctl update",
    ]) {
        return Some(DossierMomentKind::SystemServiceChange);
    }

    // M5: Software, toolchain, package, or model downloads & installs
    if matches!(obs.action, "exec" | "exec_start") && matches_any(&lower_cmd, &[
        "apt install", "apt-get install", "yum install", "dnf install", "pacman -s",
        "brew install", "winget install", "choco install", "pip install", "pip3 install",
        "uv pip install", "conda install", "npm install -g", "pnpm add -g",
        "cargo install", "git clone", "ollama pull", "huggingface-cli download",
        "wget ", "curl -o ", "curl -lo ", "curl -l -o ",
    ]) {
        return Some(DossierMomentKind::SoftwareOrModelInstall);
    }

    // M6: New project / workspace discovered
    if obs.action == "repo_status" {
        if let Some(root) = obs.workspace_root.map(str::trim).filter(|r| !r.is_empty()) {
            let known = obs
                .profile
                .workspaces
                .iter()
                .any(|w| w.root.trim().eq_ignore_ascii_case(root));
            if !known {
                return Some(DossierMomentKind::NewProjectDiscovered);
            }
        }
    }

    // M8: Key system config edits or recovery after troubleshooting failure
    if matches!(obs.action, "fs_patch" | "fs_write")
        && matches_any(&lower_cmd, &["/etc/", ".conf", ".service", ".toml", ".yaml", ".yml"])
    {
        return Some(DossierMomentKind::ConfigOrTroubleshootingMilestone);
    }
    if resolved_after_failure && matches!(obs.action, "exec" | "exec_start") {
        return Some(DossierMomentKind::ConfigOrTroubleshootingMilestone);
    }

    // M1: Blank host explored sufficiently to understand its role
    if is_profile_blank(obs.profile) && explore_calls >= BLANK_HOST_EXPLORE_THRESHOLD {
        return Some(DossierMomentKind::BlankHostExplored);
    }

    None
}

/// Inspects live probe telemetry to detect resource-constrained edge hardware (e.g. Jetson Nano,
/// Raspberry Pi, <= 8 GiB RAM ARM nodes) when the host dossier lacks cautions.
pub fn infer_edge_hardware_hint(host: &Host, snap: &HostSnapshot) -> Option<String> {
    if !host.profile.cautions.is_empty() {
        return None;
    }
    let ram_gib = snap
        .memory
        .as_ref()
        .map(|m| m.total_bytes as f64 / (1024.0 * 1024.0 * 1024.0));
    let arch_os = snap
        .system_info
        .as_ref()
        .map(|s| {
            format!(
                "{} {} {}",
                s.arch.as_deref().unwrap_or(""),
                s.os_name.as_deref().unwrap_or(""),
                s.cpu_model.as_deref().unwrap_or("")
            )
            .to_ascii_lowercase()
        })
        .unwrap_or_default();
    let is_arm_or_edge = matches_any(&arch_os, &["aarch64", "arm", "tegra", "jetson", "raspberry", "cortex"]);
    let low_ram = ram_gib.is_some_and(|g| g > 0.1 && g <= 8.5);
    if is_arm_or_edge && low_ram {
        return Some(format!(
            "Edge/low-RAM hardware detected ({:.1} GiB RAM). Avoid heavy on-device builds and record hardware constraints via `portico_update_host_dossier`.",
            ram_gib.unwrap_or(0.0)
        ));
    }
    None
}

/// Validates, scrubs, and clamps an [`AgentHostDossierPatch`] so secrets can never enter
/// `hosts.json` and per-host dossiers stay concise (<= 40 lines).
pub fn sanitize_agent_dossier_patch(mut patch: AgentHostDossierPatch) -> CoreResult<AgentHostDossierPatch> {
    patch.purpose = sanitize_opt_text(patch.purpose, DOSSIER_MAX_PURPOSE_CHARS, 2)?;
    patch.architecture = sanitize_opt_text(patch.architecture, DOSSIER_MAX_ARCH_CHARS, DOSSIER_MAX_ARCH_LINES)?;
    patch.hardware = sanitize_opt_text(patch.hardware, DOSSIER_MAX_PURPOSE_CHARS, 1)?;
    patch.os_hint = sanitize_opt_text(patch.os_hint, 100, 1)?;
    patch.work_dir = sanitize_opt_text(patch.work_dir, 260, 1)?;
    patch.notes = sanitize_opt_text(patch.notes, DOSSIER_MAX_NOTES_CHARS, DOSSIER_MAX_NOTES_LINES)?;

    patch.key_services = sanitize_string_list(
        patch.key_services,
        DOSSIER_MAX_SERVICE_CHARS,
        1,
        DOSSIER_MAX_SERVICES,
    )?;
    patch.remove_key_services = sanitize_string_list(
        patch.remove_key_services,
        DOSSIER_MAX_SERVICE_CHARS,
        1,
        DOSSIER_MAX_SERVICES,
    )?;
    patch.cautions = sanitize_string_list(
        patch.cautions,
        DOSSIER_MAX_CAUTION_CHARS,
        2,
        DOSSIER_MAX_CAUTIONS,
    )?;
    patch.remove_cautions = sanitize_string_list(
        patch.remove_cautions,
        DOSSIER_MAX_CAUTION_CHARS,
        2,
        DOSSIER_MAX_CAUTIONS,
    )?;

    if let Some(wss) = patch.workspaces {
        let mut clean = Vec::new();
        for ws in wss.into_iter().take(DOSSIER_MAX_WORKSPACES) {
            let name = sanitize_opt_text(Some(ws.name), 64, 1)?;
            let root = sanitize_opt_text(Some(ws.root), 260, 1)?;
            if let (Some(name), Some(root)) = (name, root) {
                clean.push(WorkspaceProfile {
                    name,
                    root,
                    env_bootstrap: sanitize_opt_text(ws.env_bootstrap, 240, 1)?,
                    build_cmd: sanitize_opt_text(ws.build_cmd, 240, 1)?,
                    test_cmd: sanitize_opt_text(ws.test_cmd, 240, 1)?,
                });
            }
        }
        patch.workspaces = Some(clean);
    }

    Ok(patch)
}

fn sanitize_string_list(
    items: Option<Vec<String>>,
    max_chars: usize,
    max_lines: usize,
    max_items: usize,
) -> CoreResult<Option<Vec<String>>> {
    let Some(list) = items else {
        return Ok(None);
    };
    let mut clean = Vec::new();
    for item in list {
        if let Some(v) = sanitize_opt_text(Some(item), max_chars, max_lines)? {
            if !clean.iter().any(|x: &String| x.eq_ignore_ascii_case(&v)) {
                clean.push(v);
            }
        }
        if clean.len() >= max_items {
            break;
        }
    }
    Ok(Some(clean))
}

fn sanitize_opt_text(
    input: Option<String>,
    max_chars: usize,
    max_lines: usize,
) -> CoreResult<Option<String>> {
    let Some(raw) = input else {
        return Ok(None);
    };
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Ok(None);
    }
    if contains_sensitive_or_ephemeral(trimmed) {
        return Err(CoreError::InvalidInput(
            "host dossier update rejected: never store passwords, tokens, private keys, or ephemeral temp paths".into(),
        ));
    }
    let mut lines: Vec<String> = trimmed
        .lines()
        .map(str::trim_end)
        .filter(|l| !l.trim().is_empty())
        .take(max_lines)
        .map(|line| {
            let scrubbed = sanitize_detail(line);
            scrubbed
        })
        .collect();
    if lines.iter().any(|l| l.contains("[REDACTED]") || l.contains("redacted private key")) {
        return Err(CoreError::InvalidInput(
            "host dossier update rejected: detected redacted credential material".into(),
        ));
    }
    let mut joined = lines.drain(..).collect::<Vec<_>>().join("\n");
    if joined.chars().count() > max_chars {
        let keep = max_chars.saturating_sub(1);
        let truncated: String = joined.chars().take(keep).collect();
        let clean = truncated.trim_end_matches(|c: char| c.is_whitespace() || matches!(c, ',' | ';' | ':' | '(' | '（' | '/'));
        joined = if clean.is_empty() {
            format!("{truncated}…")
        } else {
            format!("{clean}…")
        };
    }
    Ok(Some(joined))
}

fn detect_output_redline(lower_out: &str) -> bool {
    matches_any(lower_out, &[
        "out of memory",
        "cannot allocate memory",
        "oom-killer",
        "no space left on device",
        "killed\n",
        "memoryerror",
    ])
}

fn can_emit_hint(st: &SessionHostSignalState, now: DateTime<Utc>, strong_followup: bool) -> bool {
    let Some(prev) = st.last_hint_at else {
        return true;
    };
    let elapsed = now.signed_duration_since(prev);
    let was_updated_since_hint = st
        .last_updated_at
        .is_some_and(|u| u >= prev);

    if was_updated_since_hint {
        // After the Agent actually saved the dossier, stay quiet for the full cooldown window.
        elapsed >= Duration::seconds(DOSSIER_UPDATED_COOLDOWN_SECS)
            && st.calls_since_hint >= DOSSIER_UPDATED_MIN_CALLS_GAP
    } else if strong_followup {
        // Mid-task hint went unacted and a concrete config/docker/recovery milestone just landed:
        // allow a single wrap-up reminder once enough time OR steps have passed.
        elapsed >= Duration::seconds(DOSSIER_UNACTED_COOLDOWN_SECS)
            || st.calls_since_hint >= DOSSIER_UNACTED_MIN_CALLS_GAP
    } else {
        elapsed >= Duration::seconds(DOSSIER_UNACTED_COOLDOWN_SECS)
            && st.calls_since_hint >= DOSSIER_UNACTED_MIN_CALLS_GAP
    }
}

fn record_and_format_hint(
    st: &mut SessionHostSignalState,
    now: DateTime<Utc>,
    host_name: &str,
    moment: DossierMomentKind,
    profile_blank: bool,
) -> String {
    st.last_hint_at = Some(now);
    st.calls_since_hint = 0;
    if profile_blank {
        format!(
            "[Before final reply · Host Dossier] '{host_name}' has no saved dossier yet ({}). Before replying to the user, call `portico_update_host_dossier` (local-only metadata, safe in read-only audits) to record its role, architecture/paths, key services, or pitfalls (<=40 lines, no secrets).",
            moment.label()
        )
    } else {
        format!(
            "[Before final reply · Host Dossier · {}] If this changed '{host_name}' architecture, services, paths, or revealed a pitfall, call `portico_update_host_dossier` before replying (local-only metadata; <=40 lines, no secrets).",
            moment.label()
        )
    }
}

fn matches_any(haystack: &str, needles: &[&str]) -> bool {
    needles.iter().any(|n| haystack.contains(n))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detects_all_high_signal_moments_and_stays_silent_on_routine_reads() {
        let mut tracker = DossierSignalTracker::new();
        let now = Utc::now();
        let host_id = Uuid::new_v4();
        let populated = HostProfile {
            purpose: Some("US proxy VPS".into()),
            ..Default::default()
        };

        // Routine read on populated host stays completely silent
        let routine = DossierObservation {
            session_id: "s1",
            host_id,
            host_name: "us-vps",
            action: "exec",
            command_or_path: "df -h / && free -h",
            output_summary: "exit=0",
            workspace_root: None,
            succeeded: true,
            profile: &populated,
        };
        assert!(tracker.observe(&routine, now).is_none());

        // M2: Nginx/Caddy/3x-ui gateway change triggers dossier hint
        let gw = DossierObservation {
            command_or_path: "systemctl reload nginx && caddy validate --config /etc/caddy/Caddyfile",
            ..routine.clone()
        };
        let hint = tracker.observe(&gw, now).expect("M2 gateway hint");
        assert!(hint.contains("network/gateway/proxy"));
        assert!(hint.contains("portico_update_host_dossier"));

        // Cooldown prevents noisy back-to-back nudges
        let docker = DossierObservation {
            command_or_path: "docker compose up -d",
            ..routine.clone()
        };
        assert!(tracker.observe(&docker, now + Duration::seconds(10)).is_none());

        // After cooldown + gap, M3 Docker stack change fires
        for i in 0..6 {
            let _ = tracker.observe(&routine, now + Duration::seconds(400 + i));
        }
        let hint_m3 = tracker
            .observe(&docker, now + Duration::seconds(410))
            .expect("M3 docker hint after cooldown");
        assert!(hint_m3.contains("Docker/container"));

        // M5: Software / model install on a new host fires immediately
        let install = DossierObservation {
            host_id: Uuid::new_v4(),
            host_name: "gpu-5090",
            command_or_path: "ollama pull qwen2.5-coder:32b",
            ..routine.clone()
        };
        let hint_m5 = tracker.observe(&install, now).expect("M5 install hint");
        assert!(hint_m5.contains("software/toolchain/model"));

        // M1: Blank host explored >= 3 times triggers onboarding hint
        let blank = HostProfile::default();
        let blank_id = Uuid::new_v4();
        let blank_obs = DossierObservation {
            host_id: blank_id,
            host_name: "new-box",
            action: "fs_list",
            command_or_path: "/srv",
            profile: &blank,
            ..routine
        };
        assert!(tracker.observe(&blank_obs, now).is_none());
        assert!(tracker.observe(&blank_obs, now).is_none());
        let hint_m1 = tracker.observe(&blank_obs, now).expect("M1 blank host hint");
        assert!(hint_m1.contains("blank host explored"));
        assert!(hint_m1.contains("Before final reply"));

        // Unacted mid-task hint: immediate follow-up is suppressed, but a config patch 70s later re-reminds!
        let compose_patch = DossierObservation {
            host_id: blank_id,
            host_name: "new-box",
            action: "fs_patch",
            command_or_path: "/Users/ops/docker/navidrome/docker-compose.yml",
            output_summary: "patched",
            workspace_root: None,
            succeeded: true,
            profile: &blank,
            session_id: "s1",
        };
        assert!(tracker.observe(&compose_patch, now + Duration::seconds(10)).is_none());
        let followup = tracker
            .observe(&compose_patch, now + Duration::seconds(70))
            .expect("unacted hint should allow wrap-up reminder after 60s on config patch");
        assert!(followup.contains("Before final reply"));

        // Once Agent calls mark_updated, full 5-minute quiet cooldown applies even on strong milestones!
        tracker.mark_updated(Some("s1"), blank_id, now + Duration::seconds(75));
        assert!(
            tracker
                .observe(&compose_patch, now + Duration::seconds(180))
                .is_none(),
            "post-update cooldown must stay quiet for 5 minutes"
        );
    }

    #[test]
    fn rejects_secret_material_and_clamps_long_dossier_patches() {
        let bad = AgentHostDossierPatch {
            host: "us-vps".into(),
            architecture: Some("token=sk-1234567890abcdef".into()),
            ..Default::default()
        };
        assert!(sanitize_agent_dossier_patch(bad).is_err());

        let long_arch = (0..50).map(|i| format!("line {i}: topology note")).collect::<Vec<_>>().join("\n");
        let ok = sanitize_agent_dossier_patch(AgentHostDossierPatch {
            host: "us-vps".into(),
            purpose: Some("US edge gateway (Nginx + Caddy + 3x-ui)".into()),
            architecture: Some(long_arch),
            key_services: Some(vec![
                "easytier (cobotact-internal, 10.126.126.1/24, subnet proxy 192.168.8.0/24->10.126.127.0/24)".into(),
            ]),
            cautions: Some(vec!["Do not bind 443 outside Nginx".into()]),
            ..Default::default()
        })
        .unwrap();
        assert!(ok.architecture.unwrap().lines().count() <= DOSSIER_MAX_ARCH_LINES);
        let svc = &ok.key_services.unwrap()[0];
        assert!(svc.chars().count() <= DOSSIER_MAX_SERVICE_CHARS);
        assert!(svc.ends_with('…'), "truncated service should end with ellipsis: {svc}");
    }
}
