use std::path::PathBuf;

use chrono::Utc;
use portico_protocol::{Host, PortForwardKind, PortForwardRule};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::paths::atomic_write_file;
use crate::{CoreError, CoreResult};

const TUNNEL_STORE_VERSION: u32 = 1;

#[derive(Debug, Clone, Serialize, Deserialize)]
struct TunnelDocument {
    version: u32,
    rules: Vec<PortForwardRule>,
}

impl Default for TunnelDocument {
    fn default() -> Self {
        Self {
            version: TUNNEL_STORE_VERSION,
            rules: Vec::new(),
        }
    }
}

/// Persistent store for saved SSH port-forwarding rules (`-L`, `-R`, `-D`).
#[derive(Debug, Clone)]
pub struct TunnelRuleStore {
    path: PathBuf,
    doc: TunnelDocument,
}

impl TunnelRuleStore {
    pub fn load(path: PathBuf) -> CoreResult<Self> {
        if !path.exists() {
            return Ok(Self {
                path,
                doc: TunnelDocument::default(),
            });
        }
        let raw = std::fs::read_to_string(&path)?;
        let doc: TunnelDocument = serde_json::from_str(&raw)?;
        Ok(Self { path, doc })
    }

    pub fn list(&self) -> &[PortForwardRule] {
        &self.doc.rules
    }

    pub fn find(&self, id: Uuid) -> Option<&PortForwardRule> {
        self.doc.rules.iter().find(|r| r.id == id)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn add(
        &mut self,
        host: &Host,
        kind: PortForwardKind,
        label: String,
        bind_address: String,
        local_port: u16,
        remote_host: String,
        remote_port: u16,
        target_host_id: Option<Uuid>,
        auto_start: bool,
    ) -> CoreResult<PortForwardRule> {
        if local_port == 0 {
            return Err(CoreError::InvalidInput("local_port must be > 0".into()));
        }
        if matches!(kind, PortForwardKind::Local | PortForwardKind::Remote) && remote_port == 0 {
            return Err(CoreError::InvalidInput(
                "remote_port must be > 0 for local and remote forwards".into(),
            ));
        }

        let clean_bind = if bind_address.trim().is_empty() {
            "127.0.0.1".to_string()
        } else {
            bind_address.trim().to_string()
        };
        let clean_remote = if remote_host.trim().is_empty() {
            "127.0.0.1".to_string()
        } else {
            remote_host.trim().to_string()
        };
        let eff_remote_port = match kind {
            PortForwardKind::DynamicSocks5 => 0,
            _ => remote_port,
        };
        let clean_label = if label.trim().is_empty() {
            match kind {
                PortForwardKind::DynamicSocks5 => format!("{} · SOCKS5 :{}", host.name, local_port),
                PortForwardKind::Local => format!("{} :{} → :{}", host.name, eff_remote_port, local_port),
                PortForwardKind::Remote => format!("{} :{} ← :{}", host.name, eff_remote_port, local_port),
            }
        } else {
            label.trim().to_string()
        };

        // Prevent exact duplicate listening port rules of the same kind on the same host
        if self.doc.rules.iter().any(|r| {
            r.host_id == host.id
                && r.kind == kind
                && r.bind_address == clean_bind
                && r.local_port == local_port
                && r.remote_port == eff_remote_port
        }) {
            return Err(CoreError::AlreadyExists(format!(
                "port forward rule already exists for '{}' ({} {}:{})",
                host.name,
                kind.flag(),
                clean_bind,
                local_port
            )));
        }

        let rule = PortForwardRule {
            id: Uuid::new_v4(),
            host_id: host.id,
            host_name: host.name.clone(),
            kind,
            label: clean_label,
            bind_address: clean_bind,
            local_port,
            remote_host: clean_remote,
            remote_port: eff_remote_port,
            target_host_id,
            auto_start,
            created_at: Utc::now(),
        };
        self.doc.rules.push(rule.clone());
        self.save()?;
        Ok(rule)
    }

    pub fn remove(&mut self, id: Uuid) -> CoreResult<PortForwardRule> {
        let idx = self
            .doc
            .rules
            .iter()
            .position(|r| r.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("port forward rule '{id}'")))?;
        let removed = self.doc.rules.remove(idx);
        self.save()?;
        Ok(removed)
    }

    pub fn set_auto_start(&mut self, id: Uuid, auto_start: bool) -> CoreResult<PortForwardRule> {
        let rule = self
            .doc
            .rules
            .iter_mut()
            .find(|r| r.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("port forward rule '{id}'")))?;
        rule.auto_start = auto_start;
        let updated = rule.clone();
        self.save()?;
        Ok(updated)
    }

    fn save(&self) -> CoreResult<()> {
        let bytes = serde_json::to_vec_pretty(&self.doc)?;
        atomic_write_file(&self.path, &bytes, true)
    }
}

#[cfg(test)]
mod tests {
    use portico_protocol::{AuthRef, Endpoint, HostProfile, ProbePolicy};
    use tempfile::tempdir;

    use super::*;

    fn test_host() -> Host {
        let now = Utc::now();
        Host {
            id: Uuid::new_v4(),
            name: "lab-gpu".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", "10.0.0.5", 22, 0)],
            username: "dev".into(),
            auth: AuthRef::AgentOrDefault,
            fingerprint: None,
            proxy_jump: None,
            probe_policy: ProbePolicy::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: now,
            updated_at: now,
        }
    }

    #[test]
    fn persists_local_remote_and_socks5_rules() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("tunnels.json");
        let host = test_host();

        let mut store = TunnelRuleStore::load(path.clone()).unwrap();
        let socks = store
            .add(
                &host,
                PortForwardKind::DynamicSocks5,
                "Lab Proxy".into(),
                "127.0.0.1".into(),
                1080,
                "127.0.0.1".into(),
                0,
                None,
                true,
            )
            .unwrap();
        assert_eq!(socks.access_url(), "socks5h://127.0.0.1:1080");

        let local = store
            .add(
                &host,
                PortForwardKind::Local,
                "".into(),
                "127.0.0.1".into(),
                8080,
                "127.0.0.1".into(),
                8080,
                None,
                false,
            )
            .unwrap();
        assert_eq!(local.kind, PortForwardKind::Local);

        // Reload from disk and verify persistence
        let reloaded = TunnelRuleStore::load(path).unwrap();
        assert_eq!(reloaded.list().len(), 2);
        assert_eq!(reloaded.find(socks.id).unwrap().label, "Lab Proxy");

        let mut store2 = reloaded;
        let updated = store2.set_auto_start(local.id, true).unwrap();
        assert!(updated.auto_start);
        store2.remove(socks.id).unwrap();
        assert_eq!(store2.list().len(), 1);
    }
}
