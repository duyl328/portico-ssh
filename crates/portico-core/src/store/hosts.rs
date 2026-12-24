use std::path::PathBuf;

use chrono::Utc;
use portico_protocol::{
    AgentHostDossierPatch, AuthRef, CreateHostInput, Host, HostId, HostProfile,
    HostSecurityPolicy, HostTier, TransportMode, UpdateHostInput, UpdateHostProfileInput,
    WorkspaceProfile,
};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::paths::atomic_write_file;
use crate::{CoreError, CoreResult};

const STORE_VERSION: u32 = 1;

const fn default_store_version() -> u32 {
    STORE_VERSION
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct HostsDocument {
    #[serde(default = "default_store_version")]
    version: u32,
    #[serde(default)]
    hosts: Vec<Host>,
}

impl Default for HostsDocument {
    fn default() -> Self {
        Self {
            version: STORE_VERSION,
            hosts: Vec::new(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct HostStore {
    path: PathBuf,
    hosts: Vec<Host>,
}

impl HostStore {
    pub fn load(path: PathBuf) -> CoreResult<Self> {
        if !path.exists() {
            return Ok(Self {
                path,
                hosts: Vec::new(),
            });
        }
        let raw = std::fs::read_to_string(&path)?;
        let doc: HostsDocument = serde_json::from_str(&raw)?;
        Ok(Self {
            path,
            hosts: doc.hosts,
        })
    }

    pub fn list(&self) -> &[Host] {
        &self.hosts
    }

    pub fn len(&self) -> usize {
        self.hosts.len()
    }

    pub fn is_empty(&self) -> bool {
        self.hosts.is_empty()
    }

    /// Finds a host by UUID, exact/case-insensitive name, or alias.
    pub fn find(&self, query: &str) -> Option<&Host> {
        let trimmed = query.trim();
        if let Ok(id) = Uuid::parse_str(trimmed) {
            if let Some(host) = self.hosts.iter().find(|h| h.id == id) {
                return Some(host);
            }
        }
        let lower = trimmed.to_lowercase();
        self.hosts.iter().find(|h| {
            h.name.to_lowercase() == lower
                || h.alias
                    .as_deref()
                    .map(|a| a.to_lowercase() == lower)
                    .unwrap_or(false)
        })
    }

    pub fn get_by_id(&self, id: HostId) -> Option<&Host> {
        self.hosts.iter().find(|h| h.id == id)
    }

    /// Returns true when another managed host also configures the exact same `(address, port)`
    /// (e.g. home router and office router both on `192.168.8.1:22`).
    pub fn shares_endpoint_with_other(&self, host_id: HostId, address: &str, port: u16) -> bool {
        let needle = address.trim();
        self.hosts.iter().any(|h| {
            h.id != host_id
                && h.endpoints
                    .iter()
                    .any(|ep| ep.port == port && ep.address.trim().eq_ignore_ascii_case(needle))
        })
    }

    /// Explicitly updates a host's trusted SSH host-key fingerprint (e.g. after OS reinstall).
    pub fn trust_fingerprint(&mut self, query: &str, fingerprint: String) -> CoreResult<Host> {
        let fp = fingerprint.trim().to_string();
        if fp.is_empty() {
            return Err(CoreError::InvalidInput("fingerprint cannot be empty".into()));
        }
        let id = self
            .find(query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        host.fingerprint = Some(fp);
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    /// Clones an existing host's connection settings into a distinct managed host bound to a
    /// different SSH fingerprint — ideal when two separate networks share the same LAN IP
    /// (such as home and office routers both at `192.168.8.1`).
    pub fn clone_for_fingerprint(
        &mut self,
        source_query: &str,
        new_name: &str,
        fingerprint: String,
        group: Option<String>,
    ) -> CoreResult<Host> {
        let cleaned_name = new_name.trim().to_string();
        if cleaned_name.is_empty() {
            return Err(CoreError::InvalidInput("new host name cannot be empty".into()));
        }
        let fp = fingerprint.trim().to_string();
        if fp.is_empty() {
            return Err(CoreError::InvalidInput("fingerprint cannot be empty".into()));
        }
        if self.find(&cleaned_name).is_some() {
            return Err(CoreError::AlreadyExists(format!("host '{cleaned_name}'")));
        }
        let source = self
            .find(source_query)
            .cloned()
            .ok_or_else(|| CoreError::NotFound(format!("host '{source_query}'")))?;

        let now = Utc::now();
        let new_endpoints = source
            .endpoints
            .into_iter()
            .map(|mut ep| {
                ep.id = Uuid::new_v4();
                ep
            })
            .collect();
        let cloned = Host {
            id: Uuid::new_v4(),
            name: cleaned_name,
            alias: None,
            group: group
                .filter(|g| !g.trim().is_empty())
                .or(source.group),
            tags: source.tags,
            // A distinct SSH fingerprint represents a separate physical device at the same IP
            // (e.g. home vs. office router): do not inherit the source device's dedicated key or
            // machine-specific profile so the new device runs smart 4-tier auto-auth cleanly.
            profile: HostProfile::default(),
            endpoints: new_endpoints,
            username: source.username,
            auth: AuthRef::AgentOrDefault,
            proxy_jump: source.proxy_jump,
            fingerprint: Some(fp),
            probe_policy: source.probe_policy,
            tier: source.tier,
            transport_mode: source.transport_mode,
            security_policy: source.security_policy,
            created_at: now,
            updated_at: now,
        };
        self.hosts.push(cloned.clone());
        self.save()?;
        Ok(cloned)
    }

    pub fn add(&mut self, input: CreateHostInput) -> CoreResult<Host> {
        let name = input.name.trim().to_string();
        if name.is_empty() {
            return Err(CoreError::InvalidInput("host name cannot be empty".into()));
        }
        if input.endpoints.is_empty() {
            return Err(CoreError::InvalidInput(
                "host must have at least one endpoint".into(),
            ));
        }
        if self.find(&name).is_some() {
            return Err(CoreError::AlreadyExists(format!("host '{name}'")));
        }
        if let Some(ref alias) = input.alias {
            if !alias.trim().is_empty() && self.find(alias).is_some() {
                return Err(CoreError::AlreadyExists(format!("host alias '{alias}'")));
            }
        }
        crate::ssh::validate_transport_mode(&input.transport_mode)?;

        let now = Utc::now();
        let host = Host {
            id: Uuid::new_v4(),
            name,
            alias: input.alias.filter(|a| !a.trim().is_empty()),
            group: input.group.filter(|g| !g.trim().is_empty()),
            tags: normalize_tags(input.tags),
            profile: input.profile,
            endpoints: input.endpoints,
            username: if input.username.trim().is_empty() {
                default_username()
            } else {
                input.username.trim().to_string()
            },
            auth: input.auth,
            proxy_jump: input.proxy_jump.filter(|p| !p.trim().is_empty()),
            fingerprint: None,
            probe_policy: input.probe_policy,
            tier: input.tier,
            transport_mode: input.transport_mode,
            security_policy: sanitize_security_policy(input.security_policy),
            created_at: now,
            updated_at: now,
        };

        self.hosts.push(host.clone());
        self.save()?;
        Ok(host)
    }

    pub fn remove(&mut self, query: &str) -> CoreResult<Host> {
        let id = self
            .find(query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        let idx = self
            .hosts
            .iter()
            .position(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        let removed = self.hosts.remove(idx);
        self.save()?;
        Ok(removed)
    }

    /// Merges all unique endpoints (and missing profile metadata) from `source` into `target`,
    /// infers clean network labels for `"default"` endpoints, sorts LAN before VPN/Public,
    /// and removes the redundant `source` entry.
    pub fn merge(&mut self, target_query: &str, source_query: &str) -> CoreResult<(Host, HostId)> {
        let target_id = self
            .find(target_query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{target_query}'")))?;
        let source_id = self
            .find(source_query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{source_query}'")))?;

        if target_id == source_id {
            return Err(CoreError::InvalidInput(
                "cannot merge a host into itself".into(),
            ));
        }

        let source_idx = self
            .hosts
            .iter()
            .position(|h| h.id == source_id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{source_query}'")))?;
        let source = self.hosts.remove(source_idx);

        let (_, source_suffix_label) = crate::ssh_config::split_network_suffix(&source.name);

        let target = self
            .hosts
            .iter_mut()
            .find(|h| h.id == target_id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{target_query}'")))?;

        // Upgrade generic `"default"` labels on existing target endpoints to readable network labels
        let (_, target_suffix_label) = crate::ssh_config::split_network_suffix(&target.name);
        for ep in &mut target.endpoints {
            if ep.label.eq_ignore_ascii_case("default") || ep.label.trim().is_empty() {
                ep.label = target_suffix_label
                    .clone()
                    .unwrap_or_else(|| crate::ssh_config::infer_endpoint_label(&ep.address));
            }
        }

        for mut ep in source.endpoints {
            let dup = target
                .endpoints
                .iter()
                .any(|e| e.address.eq_ignore_ascii_case(&ep.address) && e.port == ep.port);
            if dup {
                continue;
            }
            if ep.label.eq_ignore_ascii_case("default") || ep.label.trim().is_empty() {
                ep.label = source_suffix_label
                    .clone()
                    .unwrap_or_else(|| crate::ssh_config::infer_endpoint_label(&ep.address));
            }
            ep.locked = false;
            target.endpoints.push(ep);
        }

        target
            .endpoints
            .sort_by_key(|e| crate::ssh_config::endpoint_label_priority(&e.label));
        for (idx, ep) in target.endpoints.iter_mut().enumerate() {
            ep.priority = idx as u16;
        }

        if target.profile.hardware.is_none() {
            target.profile.hardware = source.profile.hardware;
        }
        if target.profile.purpose.is_none() {
            target.profile.purpose = source.profile.purpose;
        }
        if target.profile.work_dir.is_none() {
            target.profile.work_dir = source.profile.work_dir;
        }
        if target.profile.notes.is_none() {
            target.profile.notes = source.profile.notes;
        }
        if target.fingerprint.is_none() {
            target.fingerprint = source.fingerprint;
        }
        for denied in source.security_policy.deny_paths {
            let trimmed = denied.trim();
            if !trimmed.is_empty()
                && !target
                    .security_policy
                    .deny_paths
                    .iter()
                    .any(|existing| existing == trimmed)
            {
                target.security_policy.deny_paths.push(trimmed.to_string());
            }
        }

        target.updated_at = Utc::now();
        let merged = target.clone();
        self.save()?;
        Ok((merged, source_id))
    }

    pub fn update(&mut self, input: UpdateHostInput) -> CoreResult<Host> {
        let id = self
            .find(&input.host)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", input.host)))?;

        if let Some(ref raw_name) = input.name {
            let trimmed = raw_name.trim();
            if trimmed.is_empty() {
                return Err(CoreError::InvalidInput("host name cannot be empty".into()));
            }
            if let Some(conflict) = self.find(trimmed) {
                if conflict.id != id {
                    return Err(CoreError::AlreadyExists(format!("host '{trimmed}'")));
                }
            }
        }

        if let Some(ref eps) = input.endpoints {
            if eps.is_empty() {
                return Err(CoreError::InvalidInput(
                    "host must have at least one endpoint".into(),
                ));
            }
        }
        if let Some(ref transport_mode) = input.transport_mode {
            crate::ssh::validate_transport_mode(transport_mode)?;
        }

        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", input.host)))?;

        if let Some(name) = input.name {
            host.name = name.trim().to_string();
        }
        if let Some(group) = input.group {
            host.group = non_empty_opt(group);
        }
        if let Some(tags) = input.tags {
            let mut cleaned = Vec::new();
            for raw in tags {
                let t = raw.trim();
                if !t.is_empty() && !cleaned.iter().any(|x: &String| x.eq_ignore_ascii_case(t)) {
                    cleaned.push(t.to_string());
                }
            }
            host.tags = cleaned;
        }
        if let Some(username) = input.username {
            let trimmed = username.trim();
            if !trimmed.is_empty() {
                host.username = trimmed.to_string();
            }
        }
        if let Some(endpoints) = input.endpoints {
            host.endpoints = endpoints;
        }
        if let Some(auth) = input.auth {
            host.auth = auth;
        }
        if let Some(proxy_jump) = input.proxy_jump {
            host.proxy_jump = non_empty_opt(proxy_jump);
        }
        if let Some(work_dir) = input.work_dir {
            host.profile.work_dir = non_empty_opt(work_dir);
        }
        if let Some(probe_policy) = input.probe_policy {
            host.probe_policy = probe_policy;
        }
        if let Some(tier) = input.tier {
            host.tier = tier;
        }
        if let Some(transport_mode) = input.transport_mode {
            host.transport_mode = transport_mode;
        }
        if let Some(security_policy) = input.security_policy {
            host.security_policy = sanitize_security_policy(security_policy);
        }

        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn list_by_tier(&self, tier: HostTier) -> Vec<&Host> {
        self.hosts.iter().filter(|h| h.tier == tier).collect()
    }

    pub fn set_tier(&mut self, query: &str, tier: HostTier) -> CoreResult<Host> {
        let id = self
            .find(query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        host.tier = tier;
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn set_security_policy(
        &mut self,
        query: &str,
        security_policy: HostSecurityPolicy,
    ) -> CoreResult<Host> {
        let id = self
            .find(query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        host.security_policy = sanitize_security_policy(security_policy);
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn set_transport_mode(
        &mut self,
        query: &str,
        transport_mode: TransportMode,
    ) -> CoreResult<Host> {
        crate::ssh::validate_transport_mode(&transport_mode)?;
        let id = self
            .find(query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        host.transport_mode = transport_mode;
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn update_profile(&mut self, input: UpdateHostProfileInput) -> CoreResult<Host> {
        let id = self
            .find(&input.host)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", input.host)))?;

        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", input.host)))?;

        if let Some(purpose) = input.purpose {
            host.profile.purpose = non_empty_opt(purpose);
            sync_human_lock(&mut host.profile.human_locked_fields, "purpose", host.profile.purpose.is_some());
        }
        if let Some(architecture) = input.architecture {
            host.profile.architecture = non_empty_opt(architecture);
            sync_human_lock(&mut host.profile.human_locked_fields, "architecture", host.profile.architecture.is_some());
        }
        if let Some(hardware) = input.hardware {
            host.profile.hardware = non_empty_opt(hardware);
            sync_human_lock(&mut host.profile.human_locked_fields, "hardware", host.profile.hardware.is_some());
        }
        if let Some(os_hint) = input.os_hint {
            host.profile.os_hint = non_empty_opt(os_hint);
            sync_human_lock(&mut host.profile.human_locked_fields, "os_hint", host.profile.os_hint.is_some());
        }
        if let Some(work_dir) = input.work_dir {
            host.profile.work_dir = non_empty_opt(work_dir);
            sync_human_lock(&mut host.profile.human_locked_fields, "work_dir", host.profile.work_dir.is_some());
        }
        if let Some(key_services) = input.key_services {
            host.profile.key_services = normalize_tags(key_services);
        }
        if let Some(notes) = input.notes {
            host.profile.notes = non_empty_opt(notes);
            sync_human_lock(&mut host.profile.human_locked_fields, "notes", host.profile.notes.is_some());
        }
        if let Some(cautions) = input.cautions {
            host.profile.cautions = cautions
                .into_iter()
                .map(|c| c.trim().to_string())
                .filter(|c| !c.is_empty())
                .collect();
        }
        if let Some(workspaces) = input.workspaces {
            host.profile.workspaces = workspaces;
        }
        host.profile.dossier_updated_at = Some(Utc::now());
        host.profile.dossier_updated_by = Some("human".into());
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    /// Merges an AI-submitted living host dossier patch while enforcing secret scrubbing,
    /// compact size budgets, and strict protection of human-locked fields.
    pub fn merge_agent_dossier(&mut self, raw_patch: AgentHostDossierPatch) -> CoreResult<Host> {
        let patch = crate::ai::sanitize_agent_dossier_patch(raw_patch)?;
        let id = self
            .find(&patch.host)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", patch.host)))?;

        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", patch.host)))?;

        let locked = |field: &str, current_is_some: bool| {
            current_is_some
                && host
                    .profile
                    .human_locked_fields
                    .iter()
                    .any(|f| f.eq_ignore_ascii_case(field))
        };

        if let Some(purpose) = patch.purpose {
            if !locked("purpose", host.profile.purpose.is_some()) {
                host.profile.purpose = Some(purpose);
            }
        }
        if let Some(arch) = patch.architecture {
            if !locked("architecture", host.profile.architecture.is_some()) {
                host.profile.architecture = Some(arch);
            }
        }
        if let Some(hw) = patch.hardware {
            if !locked("hardware", host.profile.hardware.is_some()) {
                host.profile.hardware = Some(hw);
            }
        }
        if let Some(os_hint) = patch.os_hint {
            if !locked("os_hint", host.profile.os_hint.is_some()) {
                host.profile.os_hint = Some(os_hint);
            }
        }
        if let Some(work_dir) = patch.work_dir {
            if !locked("work_dir", host.profile.work_dir.is_some()) {
                host.profile.work_dir = Some(work_dir);
            }
        }
        if let Some(notes) = patch.notes {
            if !locked("notes", host.profile.notes.is_some()) {
                host.profile.notes = Some(notes);
            }
        }
        if let Some(removals) = patch.remove_key_services {
            if !locked("key_services", !host.profile.key_services.is_empty()) {
                host.profile.key_services.retain(|existing| {
                    !removals
                        .iter()
                        .any(|needle| crate::ai::service_entry_matches(existing, needle))
                });
            }
        }
        if let Some(services) = patch.key_services {
            for svc in services {
                if let Some(existing) = host
                    .profile
                    .key_services
                    .iter_mut()
                    .find(|s| crate::ai::service_entry_matches(s, &svc))
                {
                    if !locked("key_services", true) {
                        *existing = svc;
                    }
                } else if host.profile.key_services.len()
                    < crate::ai::host_dossier::DOSSIER_MAX_SERVICES
                {
                    host.profile.key_services.push(svc);
                }
            }
        }
        if let Some(removals) = patch.remove_cautions {
            if !locked("cautions", !host.profile.cautions.is_empty()) {
                host.profile.cautions.retain(|existing| {
                    !removals
                        .iter()
                        .any(|needle| crate::ai::caution_entry_matches(existing, needle))
                });
            }
        }
        if let Some(cautions) = patch.cautions {
            for c in cautions {
                if !host
                    .profile
                    .cautions
                    .iter()
                    .any(|existing| existing.eq_ignore_ascii_case(&c))
                    && host.profile.cautions.len() < crate::ai::host_dossier::DOSSIER_MAX_CAUTIONS
                {
                    host.profile.cautions.push(c);
                }
            }
        }
        if let Some(workspaces) = patch.workspaces {
            for ws in workspaces {
                if let Some(existing) = host.profile.workspaces.iter_mut().find(|w| {
                    w.name.eq_ignore_ascii_case(&ws.name) || w.root.eq_ignore_ascii_case(&ws.root)
                }) {
                    existing.root = ws.root;
                    if ws.env_bootstrap.is_some() {
                        existing.env_bootstrap = ws.env_bootstrap;
                    }
                    if ws.build_cmd.is_some() {
                        existing.build_cmd = ws.build_cmd;
                    }
                    if ws.test_cmd.is_some() {
                        existing.test_cmd = ws.test_cmd;
                    }
                } else if host.profile.workspaces.len() < crate::ai::host_dossier::DOSSIER_MAX_WORKSPACES {
                    host.profile.workspaces.push(ws);
                }
            }
        }

        let now = Utc::now();
        host.profile.dossier_updated_at = Some(now);
        host.profile.dossier_updated_by = Some(
            patch
                .updated_by
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .unwrap_or("agent")
                .to_string(),
        );
        host.updated_at = now;
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn upsert_workspace(
        &mut self,
        host_query: &str,
        ws: WorkspaceProfile,
    ) -> CoreResult<Host> {
        let name = ws.name.trim().to_string();
        let root = ws.root.trim().to_string();
        if name.is_empty() || root.is_empty() {
            return Err(CoreError::InvalidInput(
                "workspace name and root cannot be empty".into(),
            ));
        }
        let id = self
            .find(host_query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{host_query}'")))?;
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{host_query}'")))?;

        let cleaned = WorkspaceProfile {
            name: name.clone(),
            root,
            env_bootstrap: ws.env_bootstrap.and_then(non_empty_opt),
            build_cmd: ws.build_cmd.and_then(non_empty_opt),
            test_cmd: ws.test_cmd.and_then(non_empty_opt),
        };
        if let Some(existing) = host
            .profile
            .workspaces
            .iter_mut()
            .find(|w| w.name.eq_ignore_ascii_case(&name))
        {
            *existing = cleaned;
        } else {
            host.profile.workspaces.push(cleaned);
        }
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn remove_workspace(&mut self, host_query: &str, workspace_name: &str) -> CoreResult<Host> {
        let id = self
            .find(host_query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{host_query}'")))?;
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{host_query}'")))?;

        let before = host.profile.workspaces.len();
        host.profile
            .workspaces
            .retain(|w| !w.name.eq_ignore_ascii_case(workspace_name.trim()));
        if host.profile.workspaces.len() == before {
            return Err(CoreError::NotFound(format!(
                "workspace '{workspace_name}' on host '{}'",
                host.name
            )));
        }
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn update_auth_and_fingerprint(
        &mut self,
        host_id: HostId,
        auth: Option<portico_protocol::AuthRef>,
        fingerprint: Option<String>,
    ) -> CoreResult<Host> {
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == host_id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{host_id}'")))?;
        if let Some(a) = auth {
            host.auth = a;
        }
        if let Some(fp) = fingerprint {
            host.fingerprint = Some(fp);
        }
        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn lock_endpoint(&mut self, query: &str, endpoint_label: Option<&str>) -> CoreResult<Host> {
        let id = self
            .find(query)
            .map(|h| h.id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;
        let host = self
            .hosts
            .iter_mut()
            .find(|h| h.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?;

        if let Some(label) = endpoint_label {
            let exists = host
                .endpoints
                .iter()
                .any(|e| e.label.eq_ignore_ascii_case(label));
            if !exists {
                return Err(CoreError::NotFound(format!(
                    "endpoint '{label}' on host '{}'",
                    host.name
                )));
            }
            for ep in &mut host.endpoints {
                ep.locked = ep.label.eq_ignore_ascii_case(label);
            }
        } else {
            for ep in &mut host.endpoints {
                ep.locked = false;
            }
        }

        host.updated_at = Utc::now();
        let updated = host.clone();
        self.save()?;
        Ok(updated)
    }

    /// Imports hosts skipping entries whose name or alias already exists.
    pub fn import_missing(&mut self, inputs: Vec<CreateHostInput>) -> CoreResult<(Vec<Host>, usize)> {
        let mut imported = Vec::new();
        let mut skipped = 0usize;

        for input in inputs {
            let dup_name = self.find(&input.name).is_some();
            let dup_alias = input
                .alias
                .as_deref()
                .map(|a| self.find(a).is_some())
                .unwrap_or(false);
            if dup_name || dup_alias || input.endpoints.is_empty() {
                skipped += 1;
                continue;
            }
            let now = Utc::now();
            let host = Host {
                id: Uuid::new_v4(),
                name: input.name.trim().to_string(),
                alias: input.alias.filter(|a| !a.trim().is_empty()),
                group: input.group.filter(|g| !g.trim().is_empty()),
                tags: normalize_tags(input.tags),
                profile: input.profile,
                endpoints: input.endpoints,
                username: if input.username.trim().is_empty() {
                    default_username()
                } else {
                    input.username.trim().to_string()
                },
                auth: input.auth,
                proxy_jump: input.proxy_jump.filter(|p| !p.trim().is_empty()),
                fingerprint: None,
                probe_policy: input.probe_policy,
                tier: input.tier,
                transport_mode: input.transport_mode,
                security_policy: sanitize_security_policy(input.security_policy),
                created_at: now,
                updated_at: now,
            };
            self.hosts.push(host.clone());
            imported.push(host);
        }

        if !imported.is_empty() {
            self.save()?;
        }
        Ok((imported, skipped))
    }

    /// Restores full `Host` records from an encrypted Portico migration backup,
    /// preserving original host UUIDs and `AuthRef::VaultSecret` bindings.
    pub fn import_backup_hosts(
        &mut self,
        incoming: Vec<Host>,
        merge: bool,
    ) -> CoreResult<(usize, usize)> {
        if !merge {
            let count = incoming.len();
            self.hosts = incoming;
            self.save()?;
            return Ok((count, 0));
        }

        let mut imported = 0usize;
        let mut skipped = 0usize;
        for host in incoming {
            let exists = self
                .hosts
                .iter()
                .any(|h| h.id == host.id || h.name.eq_ignore_ascii_case(&host.name));
            if exists {
                skipped += 1;
            } else {
                self.hosts.push(host);
                imported += 1;
            }
        }
        if imported > 0 {
            self.save()?;
        }
        Ok((imported, skipped))
    }

    fn save(&self) -> CoreResult<()> {
        let doc = HostsDocument {
            version: STORE_VERSION,
            hosts: self.hosts.clone(),
        };
        let bytes = serde_json::to_vec_pretty(&doc)?;
        atomic_write_file(&self.path, &bytes, true)
    }
}

fn normalize_tags(tags: Vec<String>) -> Vec<String> {
    let mut out = Vec::new();
    for tag in tags {
        let cleaned = tag.trim().to_string();
        if !cleaned.is_empty() && !out.contains(&cleaned) {
            out.push(cleaned);
        }
    }
    out
}

fn sanitize_security_policy(mut policy: HostSecurityPolicy) -> HostSecurityPolicy {
    policy.allowed_write_paths = normalize_tags(policy.allowed_write_paths);
    policy.deny_paths = normalize_tags(policy.deny_paths);
    policy.countdown_secs = policy.countdown_secs.map(|secs| secs.clamp(1, 60));
    policy
}

fn sync_human_lock(locks: &mut Vec<String>, field: &str, present: bool) {
    if present {
        if !locks.iter().any(|f| f.eq_ignore_ascii_case(field)) {
            locks.push(field.to_string());
        }
    } else {
        locks.retain(|f| !f.eq_ignore_ascii_case(field));
    }
}

fn non_empty_opt(val: String) -> Option<String> {
    let trimmed = val.trim();
    if trimmed.is_empty() {
        None
    } else {
        Some(trimmed.to_string())
    }
}

fn default_username() -> String {
    std::env::var("USER")
        .or_else(|_| std::env::var("USERNAME"))
        .unwrap_or_else(|_| "root".into())
}

#[cfg(test)]
mod tests {
    use portico_protocol::{Endpoint, HostProfile};
    use tempfile::tempdir;

    use super::*;

    #[test]
    fn host_crud_and_profile_update_persist() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("hosts.json");
        let mut store = HostStore::load(path.clone()).unwrap();

        let created = store
            .add(CreateHostInput {
                name: "Go2-03".into(),
                alias: Some("go2-03".into()),
                group: Some("lab".into()),
                tags: vec!["jetson".into(), "robot".into()],
                profile: HostProfile::default(),
                endpoints: vec![Endpoint::new("LAN", "192.168.123.15", 22, 0)],
                username: "unitree".into(),
                auth: Default::default(),
                proxy_jump: None,
                probe_policy: Default::default(),
                tier: Default::default(),
                transport_mode: Default::default(),
                security_policy: Default::default(),
            })
            .unwrap();

        assert_eq!(store.len(), 1);
        assert_eq!(store.find("go2-03").unwrap().id, created.id);

        let updated = store
            .update_profile(UpdateHostProfileInput {
                host: "Go2-03".into(),
                purpose: Some("Navigation testing robot dog".into()),
                architecture: Some("ROS2 Nav2 + LiDAR over eth0 static link".into()),
                hardware: Some("Jetson Nano 4GB".into()),
                os_hint: Some("Ubuntu 20.04".into()),
                work_dir: Some("/opt/dog_ws".into()),
                key_services: Some(vec!["nav2".into(), "lidar".into()]),
                notes: Some("Wired eth0 uses static IP".into()),
                cautions: Some(vec!["Do not trigger motor power without safety stand".into()]),
                workspaces: None,
            })
            .unwrap();
        assert_eq!(updated.profile.hardware.as_deref(), Some("Jetson Nano 4GB"));
        assert_eq!(
            updated.profile.architecture.as_deref(),
            Some("ROS2 Nav2 + LiDAR over eth0 static link")
        );
        assert_eq!(updated.profile.dossier_updated_by.as_deref(), Some("human"));
        assert!(updated.profile.human_locked_fields.contains(&"purpose".to_string()));
        assert!(updated.profile.human_locked_fields.contains(&"architecture".to_string()));
        assert_eq!(updated.profile.cautions.len(), 1);

        let updated = store
            .update(UpdateHostInput {
                host: created.id.to_string(),
                name: Some("Go2-03-Lab".into()),
                group: Some("robots".into()),
                tags: Some(vec!["gpu".into(), " GPU ".into(), "lab".into()]),
                username: Some("nvidia".into()),
                endpoints: Some(vec![
                    Endpoint::new("LAN", "192.168.123.20", 2222, 0),
                    Endpoint::new("VPN", "10.0.0.15", 22, 1),
                ]),
                auth: None,
                proxy_jump: None,
                work_dir: Some("/srv/app".into()),
                probe_policy: None,
                tier: None,
                transport_mode: None,
                security_policy: None,
            })
            .unwrap();
        assert_eq!(updated.name, "Go2-03-Lab");
        assert_eq!(updated.tags, vec!["gpu", "lab"]);
        assert_eq!(updated.username, "nvidia");
        assert_eq!(updated.endpoints.len(), 2);
        assert_eq!(updated.endpoints[0].port, 2222);

        let reloaded = HostStore::load(path).unwrap();
        assert_eq!(reloaded.len(), 1);
        assert_eq!(
            reloaded.find("Go2-03-Lab").unwrap().profile.work_dir.as_deref(),
            Some("/srv/app")
        );
        assert_eq!(reloaded.find("Go2-03-Lab").unwrap().endpoints[0].address, "192.168.123.20");

        let mut reloaded = reloaded;
        reloaded.remove("go2-03").unwrap();
        assert!(reloaded.is_empty());
    }

    #[test]
    fn isolates_same_ip_devices_via_clone_and_trust_fingerprint() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("hosts.json");
        let mut store = HostStore::load(path).unwrap();

        let home = store
            .add(CreateHostInput {
                name: "mt6000-home".into(),
                alias: None,
                group: Some("家里".into()),
                tags: vec!["router".into()],
                profile: HostProfile {
                    work_dir: Some("/root".into()),
                    cautions: vec!["home-router-only".into()],
                    ..HostProfile::default()
                },
                endpoints: vec![Endpoint::new("LAN", "192.168.8.1", 22, 0)],
                username: "root".into(),
                auth: portico_protocol::AuthRef::ExternalKeyFile {
                    path: "/Users/test/.ssh/id_ed25519_mt6000".into(),
                },
                proxy_jump: None,
                probe_policy: portico_protocol::ProbePolicy::default(),
                tier: Default::default(),
                transport_mode: Default::default(),
                security_policy: Default::default(),
            })
            .unwrap();
        let home = store
            .trust_fingerprint(&home.id.to_string(), "SHA256:home-fp".into())
            .unwrap();
        assert_eq!(home.fingerprint.as_deref(), Some("SHA256:home-fp"));
        assert!(!store.shares_endpoint_with_other(home.id, "192.168.8.1", 22));

        let office = store
            .clone_for_fingerprint(
                &home.id.to_string(),
                "mt6000-office",
                "SHA256:office-fp".into(),
                Some("公司内网".into()),
            )
            .unwrap();
        assert_eq!(office.fingerprint.as_deref(), Some("SHA256:office-fp"));
        assert_eq!(office.endpoints[0].address, "192.168.8.1");
        assert_eq!(office.auth, AuthRef::AgentOrDefault);
        assert!(office.profile.work_dir.is_none());
        assert!(office.profile.cautions.is_empty());
        assert_ne!(office.id, home.id);
        assert!(store.shares_endpoint_with_other(home.id, "192.168.8.1", 22));
        assert!(store.shares_endpoint_with_other(office.id, "192.168.8.1", 22));
    }

    #[test]
    fn persists_host_tier_security_policy_and_bastion_transport_and_upgrades_legacy_json() {
        use portico_protocol::BastionStep;

        let dir = tempdir().unwrap();
        let path = dir.path().join("hosts.json");

        // 1. Write a legacy hosts.json lacking tier, transport_mode, and security_policy.
        let legacy_id = Uuid::new_v4();
        let now = Utc::now().to_rfc3339();
        let legacy_json = serde_json::json!({
            "version": 1,
            "hosts": [{
                "id": legacy_id,
                "name": "legacy-prod",
                "alias": "lp",
                "group": "core",
                "tags": ["linux"],
                "endpoints": [{
                    "id": Uuid::new_v4(),
                    "label": "LAN",
                    "address": "10.0.1.10",
                    "port": 22
                }],
                "username": "ops",
                "created_at": now,
                "updated_at": now
            }]
        });
        std::fs::write(&path, serde_json::to_vec_pretty(&legacy_json).unwrap()).unwrap();

        let mut store = HostStore::load(path.clone()).unwrap();
        let loaded = store.find("legacy-prod").unwrap();
        assert_eq!(loaded.id, legacy_id);
        assert_eq!(loaded.tier, HostTier::Dev);
        assert_eq!(loaded.transport_mode, TransportMode::Exec);
        assert_eq!(loaded.security_policy, HostSecurityPolicy::default());

        // 2. Upgrade fields via dedicated setters and verify persistence across reload.
        store.set_tier("lp", HostTier::Prod).unwrap();
        store
            .set_security_policy(
                "legacy-prod",
                HostSecurityPolicy {
                    allowed_write_paths: vec![" /srv/app ".into(), "".into(), "/srv/app".into()],
                    deny_paths: vec![" /srv/app/secrets ".into()],
                    touch_id_sudo_enabled: true,
                    countdown_secs: Some(0), // sanitized to 1
                },
            )
            .unwrap();
        let bastion_mode = TransportMode::BastionShell {
            steps: vec![BastionStep {
                expect: "Select target:".into(),
                send: "prod-01".into(),
                send_newline: true,
                timeout_ms: 8_000,
            }],
            ready_prompt: Some("$ ".into()),
        };
        store
            .set_transport_mode("legacy-prod", bastion_mode.clone())
            .unwrap();

        let reloaded = HostStore::load(path).unwrap();
        assert_eq!(reloaded.list_by_tier(HostTier::Prod).len(), 1);
        let h = reloaded.get_by_id(legacy_id).unwrap();
        assert_eq!(h.name, "legacy-prod");
        assert_eq!(h.tier, HostTier::Prod);
        assert_eq!(h.transport_mode, bastion_mode);
        assert_eq!(h.security_policy.allowed_write_paths, vec!["/srv/app"]);
        assert_eq!(h.security_policy.deny_paths, vec!["/srv/app/secrets"]);
        assert!(h.security_policy.touch_id_sudo_enabled);
        assert_eq!(h.security_policy.countdown_secs, Some(1));
    }
}
