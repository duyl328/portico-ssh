use chrono::{DateTime, Duration, Utc};
use portico_protocol::{Host, HostSnapshot};

use crate::ai::host_dossier::is_profile_blank;

pub const DOSSIER_STALE_DAYS: i64 = 30;

/// Extracts the leading service identifier from a human/AI-annotated service label,
/// e.g. `"easytier (docker, 11010/tcp+udp)"` -> `"easytier"`.
pub fn leading_service_token(entry: &str) -> &str {
    let trimmed = entry.trim().trim_start_matches('/');
    trimmed
        .split(|c: char| c.is_ascii_whitespace() || matches!(c, '(' | ':' | ',' | ';'))
        .next()
        .unwrap_or("")
        .trim()
}

/// Returns true when a stored `key_services` entry matches a removal needle (exact match
/// or leading service token match, avoiding accidental partial-prefix collisions like `ng` -> `nginx`).
pub fn service_entry_matches(entry: &str, needle: &str) -> bool {
    let e = entry.trim().to_ascii_lowercase();
    let n = needle.trim().to_ascii_lowercase();
    if e.is_empty() || n.is_empty() {
        return false;
    }
    if e == n {
        return true;
    }
    let e_tok = leading_service_token(&e);
    let n_tok = leading_service_token(&n);
    !e_tok.is_empty() && e_tok == n_tok
}

/// Returns true when a stored `cautions` entry matches a removal needle (exact match, or
/// case-insensitive substring match for needles >= 6 chars).
pub fn caution_entry_matches(entry: &str, needle: &str) -> bool {
    let e = entry.trim().to_ascii_lowercase();
    let n = needle.trim().to_ascii_lowercase();
    if e.is_empty() || n.is_empty() {
        return false;
    }
    e == n || (n.chars().count() >= 6 && e.contains(&n))
}

/// Zero-SSH drift detector comparing a host's stored living dossier against live probe telemetry.
/// Returns a concise `action_hint` only when concrete divergence (stopped/missing tracked container,
/// newly running untracked container, or >30d staleness) is detected.
pub fn detect_dossier_drift(
    host: &Host,
    snap: &HostSnapshot,
    now: DateTime<Utc>,
) -> Option<String> {
    if is_profile_blank(&host.profile) || !snap.reachable || snap.error.is_some() {
        return None;
    }

    let mut reasons: Vec<String> = Vec::new();

    if !snap.containers.is_empty() {
        let mut stopped_or_missing: Vec<String> = Vec::new();
        for svc in &host.profile.key_services {
            let tok = leading_service_token(svc);
            if tok.len() < 2 {
                continue;
            }
            let lower_svc = svc.to_ascii_lowercase();
            let matching_container = snap.containers.iter().find(|c| {
                let cname = c.name.trim().trim_start_matches('/');
                cname.eq_ignore_ascii_case(tok)
                    || cname.to_ascii_lowercase().contains(&tok.to_ascii_lowercase())
            });
            if let Some(c) = matching_container {
                if c.state != "running" {
                    stopped_or_missing.push(format!("{tok} ({})", c.state));
                }
            } else if lower_svc.contains("docker") || lower_svc.contains("container") {
                stopped_or_missing.push(format!("{tok} (missing)"));
            }
        }
        if !stopped_or_missing.is_empty() {
            stopped_or_missing.truncate(3);
            reasons.push(format!("stopped/missing: {}", stopped_or_missing.join(", ")));
        }

        let corpus = format!(
            "{} {} {} {}",
            host.profile.purpose.as_deref().unwrap_or(""),
            host.profile.architecture.as_deref().unwrap_or(""),
            host.profile.notes.as_deref().unwrap_or(""),
            host.profile.key_services.join(" ")
        )
        .to_ascii_lowercase();

        let mut untracked_running: Vec<String> = Vec::new();
        for c in &snap.containers {
            if c.state != "running" {
                continue;
            }
            let cname = c.name.trim().trim_start_matches('/');
            if cname.len() < 2 {
                continue;
            }
            let lower_name = cname.to_ascii_lowercase();
            let base_name = lower_name
                .split(['-', '_'])
                .next()
                .unwrap_or(&lower_name);
            let known = corpus.contains(&lower_name)
                || (base_name.len() >= 4 && corpus.contains(base_name));
            if !known {
                untracked_running.push(cname.to_string());
                if untracked_running.len() >= 3 {
                    break;
                }
            }
        }
        if !untracked_running.is_empty() {
            reasons.push(format!("untracked running: {}", untracked_running.join(", ")));
        }
    }

    if let Some(updated_at) = host.profile.dossier_updated_at {
        let age = now.signed_duration_since(updated_at);
        if age >= Duration::days(DOSSIER_STALE_DAYS) {
            reasons.push(format!("last updated {}d ago", age.num_days()));
        }
    }

    if reasons.is_empty() {
        return None;
    }

    Some(format!(
        "[Dossier Drift] '{}' dossier may be stale ({}). Verify live state and prune/update via `portico_update_host_dossier` (supports `remove_key_services`/`remove_cautions`).",
        host.name,
        reasons.join("; ")
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use portico_protocol::{ContainerSummary, HostProfile};

    fn sample_host(profile: HostProfile) -> Host {
        Host {
            id: uuid::Uuid::new_v4(),
            name: "aliyun-hz".into(),
            alias: None,
            group: None,
            tags: vec![],
            profile,
            endpoints: vec![],
            username: "root".into(),
            auth: Default::default(),
            proxy_jump: None,
            fingerprint: None,
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: Utc::now(),
            updated_at: Utc::now(),
        }
    }

    fn container(name: &str, state: &str) -> ContainerSummary {
        ContainerSummary {
            id: name.into(),
            name: name.into(),
            image: "img:latest".into(),
            state: state.into(),
            status: state.into(),
            ports: None,
            cpu_percent: None,
            memory_used_bytes: None,
            memory_limit_bytes: None,
            memory_percent: None,
            net_io: None,
            block_io: None,
        }
    }

    fn sample_snap(host_id: uuid::Uuid, containers: Vec<ContainerSummary>) -> HostSnapshot {
        HostSnapshot {
            host_id,
            reachable: true,
            active_endpoint: None,
            system_info: None,
            cpu_percent: None,
            memory: None,
            disks: vec![],
            gpus: vec![],
            network: None,
            containers,
            docker_error: None,
            error: None,
            auth_guidance: None,
            auto_bound_label: None,
            sampled_at: Utc::now(),
        }
    }

    #[test]
    fn no_false_positives_for_systemd_services_or_matching_running_containers() {
        let now = Utc::now();
        let host = sample_host(HostProfile {
            purpose: Some("Hangzhou relay VPS".into()),
            key_services: vec![
                "nginx (80/443/14533 -> Navidrome)".into(),
                "derper (33445/tcp)".into(),
                "easytier (docker, 11010/tcp+udp)".into(),
            ],
            dossier_updated_at: Some(now - Duration::days(2)),
            ..Default::default()
        });
        let snap = sample_snap(host.id, vec![container("easytier", "running")]);
        assert!(detect_dossier_drift(&host, &snap, now).is_none());
    }

    #[test]
    fn detects_stopped_removed_new_containers_and_stale_age() {
        let now = Utc::now();
        let host = sample_host(HostProfile {
            purpose: Some("Hangzhou relay VPS".into()),
            key_services: vec![
                "easytier (docker, 11010/tcp+udp)".into(),
                "navidrome (docker, 4533)".into(),
            ],
            dossier_updated_at: Some(now - Duration::days(45)),
            ..Default::default()
        });
        let snap = sample_snap(
            host.id,
            vec![
                container("navidrome", "exited"),
                container("caddy-edge", "running"),
            ],
        );
        let hint = detect_dossier_drift(&host, &snap, now).expect("expected drift hint");
        assert!(hint.contains("easytier (missing)"), "hint={hint}");
        assert!(hint.contains("navidrome (exited)"), "hint={hint}");
        assert!(hint.contains("untracked running: caddy-edge"), "hint={hint}");
        assert!(hint.contains("last updated 45d ago"), "hint={hint}");
        assert!(hint.contains("remove_key_services"), "hint={hint}");
    }

    #[test]
    fn service_and_caution_matchers_are_accurate_without_over_matching() {
        assert!(service_entry_matches("easytier (docker, 11010/tcp+udp)", "easytier"));
        assert!(service_entry_matches("nginx (80/443)", "NGINX"));
        assert!(!service_entry_matches("nginx (80/443)", "ng"));
        assert!(caution_entry_matches(
            "Do not bind-mount SQLite on Docker Desktop VirtioFS",
            "VirtioFS"
        ));
        assert!(!caution_entry_matches("Do not reboot", "do"));
    }
}
