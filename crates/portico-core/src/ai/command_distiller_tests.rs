use chrono::{Duration, Utc};
use portico_protocol::{
    CommandSuggestionAcceptRequest, CommandSuggestionExportRequest, CommandSuggestionStatus,
    RiskLevel,
};
use tempfile::tempdir;
use uuid::Uuid;

use super::*;
use crate::store::{CommandStore, UpsertSuggestionInput, compute_friction_score};

fn linux_bucket() -> CommandBucket {
    CommandBucket {
        host_id: Some(Uuid::nil()),
        host_name: Some("gpu-5090".into()),
        os_family: "Ubuntu 24.04 Linux".into(),
        workspace: Some("portico".into()),
    }
}

fn win_bucket() -> CommandBucket {
    CommandBucket {
        host_id: Some(Uuid::nil()),
        host_name: Some("主 windows".into()),
        os_family: "Windows 11 Pro".into(),
        workspace: Some("portico".into()),
    }
}

#[test]
fn clusters_similar_commands_into_identical_skeletons_with_inferred_params() {
    let b = linux_bucket();
    let d1 = distill_command("systemctl status nginx.service", &b).expect("distill 1");
    let d2 = distill_command("systemctl status caddy.service", &b).expect("distill 2");

    assert_eq!(d1.skeleton_template, "systemctl status {{service}}");
    assert_eq!(d1.skeleton_template, d2.skeleton_template);
    assert_eq!(d1.skeleton_hash, d2.skeleton_hash);
    assert_eq!(d1.track, CommandTrack::ReadOnlyAutoPromote);
    assert_eq!(d1.inferred_params.len(), 1);
    assert_eq!(d1.inferred_params[0].name, "service");
    assert_eq!(d1.inferred_params[0].default_value.as_deref(), Some("nginx.service"));

    // Windows build command parameterization
    let wb = win_bucket();
    let w1 = distill_command(
        r"dotnet build apps\windows\Portico.sln -c Release",
        &wb,
    )
    .expect("win dotnet build");
    let w2 = distill_command(
        r"dotnet build apps\windows\Other.sln -c Debug",
        &wb,
    )
    .expect("win dotnet debug");
    assert_eq!(w1.skeleton_template, "dotnet build {{path}} -c {{config}}");
    assert_eq!(w1.skeleton_hash, w2.skeleton_hash);
    assert_eq!(w1.track, CommandTrack::ControlledSuggestion(RiskLevel::Controlled));

    // Port & git ref parameterization
    let p1 = distill_command("curl -s http://127.0.0.1:8080/health", &b).expect("curl port");
    assert_eq!(p1.skeleton_template, "curl -s http://127.0.0.1:{{port}}/health");
    let g1 = distill_command("git checkout a1b2c3d", &b).expect("git ref");
    assert_eq!(g1.skeleton_template, "git checkout {{ref}}");
    assert_eq!(g1.track, CommandTrack::ControlledSuggestion(RiskLevel::Controlled));
}

#[test]
fn blocks_secrets_tokens_pem_and_ephemeral_paths_before_distillation() {
    let b = linux_bucket();
    for bad in [
        "curl -H 'Authorization: Bearer eyJhbGciOi.abc' http://127.0.0.1:8080",
        "mysql -u root password=supersecret db",
        "export API_KEY=sk-1234567890abcdef && ./run.sh",
        "grep ERROR /tmp/oneoff.log",
        "cat /var/tmp/scratch.txt",
        r"type C:\Users\me\AppData\Local\Temp\x.log",
        "echo '-----BEGIN OPENSSH PRIVATE KEY-----'",
        "ghp_1234567890abcdefghij curl https://api.github.com",
    ] {
        assert!(
            distill_command(bad, &b).is_none(),
            "expected secret/ephemeral command to be blocked: {bad}"
        );
    }
}

#[test]
fn safety_lock_routes_mutating_build_and_sudo_strictly_to_track_b() {
    let b = linux_bucket();
    let wb = win_bucket();

    for cmd in [
        "sudo systemctl restart nginx",
        "rm -rf ./dist/old",
        "docker restart my-web",
        "docker compose up -d api",
        "git push origin main",
        "cargo build --release",
    ] {
        let d = distill_command(cmd, &b).expect(cmd);
        assert!(
            matches!(d.track, CommandTrack::ControlledSuggestion(_)),
            "mutating/build/sudo command must NEVER be Track A: {cmd}"
        );
    }
    let sudo_d = distill_command("sudo systemctl restart nginx", &b).unwrap();
    assert_eq!(
        sudo_d.track,
        CommandTrack::ControlledSuggestion(RiskLevel::HighRisk)
    );

    let win_svc = distill_command("Restart-Service -Name Spooler", &wb).unwrap();
    assert_eq!(win_svc.skeleton_template, "Restart-Service -Name {{service}}");
    assert_eq!(
        win_svc.track,
        CommandTrack::ControlledSuggestion(RiskLevel::Controlled)
    );
}

#[test]
fn friction_radar_tracks_fail_fail_ok_and_ranks_higher_friction_first() {
    let mut radar = FrictionRadar::new();
    let now = Utc::now();
    let key = FrictionBucketKey::new(Some("sess-1"), Some("主 windows"), Some("portico"));

    radar.record_failure(
        key.clone(),
        "dotnet build apps\\windows\\Portico.sln -c Release",
        Some(1),
        "#< CLIXML ParserError: MissingEndQuote",
        now - Duration::seconds(90),
    );
    radar.record_failure(
        key.clone(),
        "dotnet build apps\\windows\\Portico.sln -c Release",
        Some(1),
        "CommandNotFoundException: dotnet",
        now - Duration::seconds(30),
    );
    // Unrelated older failure beyond 10 minutes should be pruned
    radar.record_failure(
        key.clone(),
        "dotnet build stale.sln -c Debug",
        Some(1),
        "ParserError",
        now - Duration::seconds(FRICTION_WINDOW_SECS + 60),
    );

    let m = radar.correlate_success(
        &key,
        "dotnet build apps\\windows\\Portico.sln -c Release",
        now,
    );
    assert_eq!(m.prevented_retries, 2);
    assert!(m.shell_friction_bonus >= 6); // (2+2+1) + (2+1) = 8
    assert_eq!(
        compute_friction_score(1, m.prevented_retries, m.shell_friction_bonus),
        1 + 3 * 2 + m.shell_friction_bonus
    );

    // Second correlation should not double-count consumed failures
    let m2 = radar.correlate_success(
        &key,
        "dotnet build apps\\windows\\Portico.sln -c Release",
        now + Duration::seconds(5),
    );
    assert_eq!(m2.prevented_retries, 0);
}

#[test]
fn suggestion_store_accept_dismiss_and_export_are_persistent_and_idempotent() {
    let dir = tempdir().unwrap();
    let path = dir.path().join("commands.json");
    let mut store = CommandStore::load(path.clone()).unwrap();

    let wb = win_bucket();
    let d_high = distill_command(r"dotnet build apps\windows\Portico.sln -c Release", &wb).unwrap();
    let d_low = distill_command("systemctl restart nginx", &linux_bucket()).unwrap();

    let s_low = store
        .upsert_suggestion(UpsertSuggestionInput {
            skeleton_hash: d_low.skeleton_hash.clone(),
            suggested_name: d_low.suggested_name.clone(),
            description: d_low.description.clone(),
            description_from_task: d_low.description_from_task,
            host_id: Some(Uuid::nil()),
            host_name: Some("gpu-5090".into()),
            os_family: "linux".into(),
            workspace: Some("portico".into()),
            skeleton_template: d_low.skeleton_template.clone(),
            inferred_params: d_low.inferred_params.clone(),
            inferred_risk: RiskLevel::Controlled,
            success_increment: 2,
            prevented_retries_increment: 0,
            shell_friction_bonus_increment: 0,
            sample_command: d_low.sanitized_sample.clone(),
        })
        .unwrap()
        .unwrap();

    let s_high = store
        .upsert_suggestion(UpsertSuggestionInput {
            skeleton_hash: d_high.skeleton_hash.clone(),
            suggested_name: d_high.suggested_name.clone(),
            description: d_high.description.clone(),
            description_from_task: d_high.description_from_task,
            host_id: Some(Uuid::nil()),
            host_name: Some("主 windows".into()),
            os_family: "windows".into(),
            workspace: Some("portico".into()),
            skeleton_template: d_high.skeleton_template.clone(),
            inferred_params: d_high.inferred_params.clone(),
            inferred_risk: RiskLevel::Controlled,
            success_increment: 1,
            prevented_retries_increment: 3,
            shell_friction_bonus_increment: 5,
            sample_command: d_high.sanitized_sample.clone(),
        })
        .unwrap()
        .unwrap();

    // Ordered by friction_score DESC
    let pending = store.list_suggestions(Some(CommandSuggestionStatus::Pending), None, None);
    assert_eq!(pending.len(), 2);
    assert_eq!(pending[0].id, s_high.id);
    assert_eq!(pending[0].friction_score, 1 + 3 * 3 + 5);
    assert_eq!(pending[1].id, s_low.id);

    // Export script auto-picks ps1 for windows and sh for linux
    let exported_ps1 = store
        .export_suggestion_script(CommandSuggestionExportRequest {
            id: s_high.id,
            shell: None,
            script_path: None,
        })
        .unwrap();
    assert_eq!(exported_ps1.shell, "ps1");
    assert!(exported_ps1.filename.ends_with(".ps1"));
    assert!(exported_ps1.script_content.contains("$ErrorActionPreference = 'Stop'"));
    assert!(exported_ps1.atomic_command.command_template.contains("powershell"));

    let exported_sh = store
        .export_suggestion_script(CommandSuggestionExportRequest {
            id: s_low.id,
            shell: None,
            script_path: None,
        })
        .unwrap();
    assert_eq!(exported_sh.shell, "sh");
    assert!(exported_sh.script_content.contains("set -euo pipefail"));

    // Accept s_high and verify idempotency
    let accepted1 = store
        .accept_suggestion(CommandSuggestionAcceptRequest {
            id: s_high.id,
            name: Some("win-build-portico".into()),
            description: Some("Windows Release 构建".into()),
            command_template: None,
            params: None,
            risk_level: Some(RiskLevel::Controlled),
            target_tags: Some(vec!["windows".into(), "host:主 windows".into()]),
        })
        .unwrap();
    assert_eq!(accepted1.suggestion.status, CommandSuggestionStatus::Accepted);
    assert_eq!(accepted1.command.name, "win-build-portico");
    let accepted2 = store
        .accept_suggestion(CommandSuggestionAcceptRequest {
            id: s_high.id,
            name: Some("ignored-second-name".into()),
            description: None,
            command_template: None,
            params: None,
            risk_level: None,
            target_tags: None,
        })
        .unwrap();
    assert_eq!(accepted2.command.id, accepted1.command.id);

    // Dismiss s_low and verify same skeleton_hash is suppressed forever
    let dismissed = store.dismiss_suggestion(s_low.id).unwrap();
    assert_eq!(dismissed.status, CommandSuggestionStatus::Dismissed);
    let suppressed = store
        .upsert_suggestion(UpsertSuggestionInput {
            skeleton_hash: d_low.skeleton_hash.clone(),
            suggested_name: d_low.suggested_name.clone(),
            description: d_low.description.clone(),
            description_from_task: d_low.description_from_task,
            host_id: Some(Uuid::nil()),
            host_name: Some("gpu-5090".into()),
            os_family: "linux".into(),
            workspace: Some("portico".into()),
            skeleton_template: d_low.skeleton_template.clone(),
            inferred_params: d_low.inferred_params.clone(),
            inferred_risk: RiskLevel::Controlled,
            success_increment: 5,
            prevented_retries_increment: 4,
            shell_friction_bonus_increment: 2,
            sample_command: d_low.sanitized_sample.clone(),
        })
        .unwrap();
    assert!(suppressed.is_none());

    // Reload from disk and verify persistence
    let reloaded = CommandStore::load(path).unwrap();
    assert!(reloaded.find_command("win-build-portico").is_some());
    assert!(reloaded.list_suggestions(Some(CommandSuggestionStatus::Pending), None, None).is_empty());
    assert_eq!(
        reloaded.list_suggestions(Some(CommandSuggestionStatus::Dismissed), None, None).len(),
        1
    );
}

#[test]
fn resolves_semantic_description_preferring_sanitized_task_and_falling_back_deterministically() {
    let b = linux_bucket();
    let wb = win_bucket();

    // 1. Explicit AI task wins
    let with_task = distill_command_with_task(
        r"dotnet build apps\windows\Portico.sln -c Release",
        &wb,
        Some("  构建 Windows Release 客户端并检查零警告  "),
    )
    .unwrap();
    assert!(with_task.description_from_task);
    assert_eq!(with_task.description, "构建 Windows Release 客户端并检查零警告");

    // 2. Secret-bearing task is rejected and falls back to deterministic semantic describer
    let secret_task = distill_command_with_task(
        "systemctl status nginx.service",
        &b,
        Some("使用 password=leak123 检查 nginx"),
    )
    .unwrap();
    assert!(!secret_task.description_from_task);
    assert!(!secret_task.description.contains("leak123"));
    assert_eq!(secret_task.description, "查看 systemd 服务 {{service}} 运行状态");

    // 3. Compound & common ops commands get readable Chinese descriptions with zero LLM cost
    let compound = distill_command("df -h / && free -h", &b).unwrap();
    assert_eq!(compound.description, "检查磁盘空间占用，并查看系统内存使用情况");

    let win_build = distill_command(r"dotnet build apps\windows\Portico.sln -c Release", &wb).unwrap();
    assert_eq!(win_build.description, "以 {{config}} 配置构建 .NET 项目（{{path}}）");
}

#[test]
fn command_store_load_upgrades_legacy_boilerplate_descriptions_preserving_user_notes() {
    let dir = tempdir().unwrap();
    let path = dir.path().join("commands.json");
    let legacy = r#"{
      "version": 1,
      "commands": [
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "name": "auto-docker-ps",
          "description": "自动沉淀（AI 已成功执行 3 次）",
          "risk_level": "read_only",
          "command_template": "docker ps -a",
          "params": [],
          "target_tags": ["auto"]
        },
        {
          "id": "22222222-2222-2222-2222-222222222222",
          "name": "custom-health",
          "description": "我手写的生产巡检说明",
          "risk_level": "read_only",
          "command_template": "docker ps -a",
          "params": [],
          "target_tags": []
        }
      ],
      "playbooks": [],
      "policy_rules": [],
      "suggestions": []
    }"#;
    std::fs::write(&path, legacy).unwrap();

    let store = CommandStore::load(path).unwrap();
    let cmds = store.list_commands();
    assert!(!cmds[0].description.starts_with("自动沉淀"));
    assert!(cmds[0].description.contains("Docker"));
    assert_eq!(cmds[1].description, "我手写的生产巡检说明");
}
