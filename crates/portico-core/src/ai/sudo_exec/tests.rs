use chrono::Utc;
use portico_protocol::{
    AuthRef, Endpoint, Host, HostProfile, HostSecurityPolicy, HostTier, ProbePolicy, TransportMode,
};
use uuid::Uuid;

use super::rewrite::{SUDO_NONCE_PREFIX, SUDO_NONCE_SUFFIX};
use super::*;

fn sample_host(touch_id_sudo_enabled: bool) -> Host {
    let now = Utc::now();
    Host {
        id: Uuid::new_v4(),
        name: "prod-web".into(),
        alias: None,
        group: None,
        tags: Vec::new(),
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("LAN", "10.0.0.5", 22, 0)],
        username: "ops".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        fingerprint: None,
        probe_policy: ProbePolicy::default(),
        tier: HostTier::Prod,
        transport_mode: TransportMode::Exec,
        security_policy: HostSecurityPolicy {
            touch_id_sudo_enabled,
            ..HostSecurityPolicy::default()
        },
        created_at: now,
        updated_at: now,
    }
}

#[test]
fn detects_sudo_and_privilege_escalation_without_false_positives() {
    assert!(command_requires_sudo("sudo systemctl restart nginx"));
    assert!(command_requires_sudo(
        "DEBIAN_FRONTEND=noninteractive /usr/bin/sudo apt update"
    ));
    assert!(command_requires_sudo("ls -la && doas rcctl restart httpd"));
    assert!(command_requires_sudo("echo ok; su - root"));
    assert!(!command_requires_sudo("echo sudo_is_an_argument"));
    assert!(!command_requires_sudo("grep sudo /var/log/auth.log"));
}

#[test]
fn rewrites_sudo_for_stdin_pipe_and_redacts_secret() {
    assert_eq!(
        build_stdin_sudo_command("sudo systemctl restart nginx"),
        "sudo -S -p '' systemctl restart nginx"
    );
    assert_eq!(
        redact_sensitive_text("sorry, super-secret-pw failed", "super-secret-pw"),
        "sorry, [REDACTED] failed"
    );
}

#[test]
fn rewrites_sudo_command_with_random_nonce_and_preserves_target_flags_and_quotes() {
    let nonce = "__PORTICO_SUDO_PROMPT_0123456789abcdef0123456789abcdef__:";

    let basic = rewrite_sudo_command_with_nonce("sudo systemctl restart nginx", nonce).unwrap();
    assert_eq!(
        basic.rewritten_command,
        format!("sudo -S -p '{nonce}' systemctl restart nginx")
    );
    assert_eq!(basic.prompt_nonce, nonce);

    let with_env = rewrite_sudo_command_with_nonce(
        "DEBIAN_FRONTEND=noninteractive /usr/bin/sudo -E mkdir -p /srv/app/logs",
        nonce,
    )
    .unwrap();
    assert_eq!(
        with_env.rewritten_command,
        format!(
            "DEBIAN_FRONTEND=noninteractive /usr/bin/sudo -S -p '{nonce}' -E mkdir -p /srv/app/logs"
        )
    );

    let strip_conflicts = rewrite_sudo_command_with_nonce(
        "sudo -SE -p 'Old Prompt:' --prompt=Evil: --stdin -u www-data sh -c 'echo \"hi\"'",
        nonce,
    )
    .unwrap();
    assert_eq!(
        strip_conflicts.rewritten_command,
        format!("sudo -S -p '{nonce}' -E -u www-data sh -c 'echo \"hi\"'")
    );

    let clustered_p =
        rewrite_sudo_command_with_nonce("sudo -Ep 'Custom:' id", nonce).unwrap();
    assert_eq!(
        clustered_p.rewritten_command,
        format!("sudo -S -p '{nonce}' -E id")
    );

    let chained =
        rewrite_sudo_command_with_nonce("cd /srv/app && sudo -u root -- ls -p /srv/app", nonce)
            .unwrap();
    assert_eq!(
        chained.rewritten_command,
        format!("cd /srv/app && sudo -S -p '{nonce}' -u root -- ls -p /srv/app")
    );

    let before_pipe =
        rewrite_sudo_command_with_nonce("sudo journalctl -u nginx -n 20 | grep error", nonce)
            .unwrap();
    assert_eq!(
        before_pipe.rewritten_command,
        format!("sudo -S -p '{nonce}' journalctl -u nginx -n 20 | grep error")
    );

    assert!(matches!(
        rewrite_sudo_command_with_nonce("echo data | sudo tee /srv/app/out", nonce),
        Err(CoreError::InvalidInput(_))
    ));
    assert!(matches!(
        rewrite_sudo_command_with_nonce("doas rcctl restart httpd", nonce),
        Err(CoreError::InvalidInput(_))
    ));
    assert!(matches!(
        rewrite_sudo_command_with_nonce("sudo", nonce),
        Err(CoreError::InvalidInput(_))
    ));

    let p1 = prepare_sudo_command("sudo id").unwrap();
    let p2 = prepare_sudo_command("sudo id").unwrap();
    assert_ne!(p1.prompt_nonce, p2.prompt_nonce);
    assert!(p1.prompt_nonce.starts_with(SUDO_NONCE_PREFIX));
    assert!(p1.prompt_nonce.ends_with(SUDO_NONCE_SUFFIX));
    assert!(p1.rewritten_command.contains(&p1.prompt_nonce));
}

#[test]
fn responder_injects_once_on_exact_nonce_split_across_chunks_and_zeroizes_immediately() {
    let nonce = generate_sudo_nonce();
    let pw = SudoPassword::new("top-secret-sudo-pw!").unwrap();
    let mut responder = SudoStdinResponder::new(&nonce, pw).unwrap();

    assert_eq!(responder.state(), SudoResponderState::Armed);
    assert!(responder.has_secret_in_memory());
    assert!(!format!("{responder:?}").contains("top-secret-sudo-pw!"));

    let fake = responder.feed_chunk(
        SudoStreamKind::Stderr,
        b"[sudo] password for ops: \n__PORTICO_SUDO_PROMPT_wrong__:",
    );
    assert!(fake.stdin_payload.is_none());
    assert_eq!(fake.prompts_matched, 0);
    assert!(!fake.repeat_prompt_blocked);
    assert!(responder.has_secret_in_memory());

    let split_at = nonce.len() / 2;
    let part1 = responder.feed_chunk(SudoStreamKind::Stderr, nonce[..split_at].as_bytes());
    assert!(part1.stdin_payload.is_none());
    assert_eq!(part1.prompts_matched, 0);
    assert!(responder.has_secret_in_memory());

    let mut second_bytes = nonce[split_at..].as_bytes().to_vec();
    second_bytes.extend_from_slice(b"service restarted\n");
    let part2 = responder.feed_chunk(SudoStreamKind::Stderr, &second_bytes);

    assert_eq!(part2.prompts_matched, 1);
    assert!(!part2.repeat_prompt_blocked);
    assert!(!format!("{part2:?}").contains("top-secret-sudo-pw!"));
    assert_eq!(responder.state(), SudoResponderState::InjectedOnce);
    assert!(!responder.has_secret_in_memory());
    assert_eq!(responder.injection_count(), 1);

    let payload = part2.stdin_payload.expect("expected one-shot stdin payload");
    assert_eq!(payload.as_slice(), b"top-secret-sudo-pw!\n");

    let cleaned = String::from_utf8(part2.cleaned_output).unwrap();
    assert!(!cleaned.contains(&nonce));
    assert_eq!(cleaned, "service restarted\n");
}

#[test]
fn responder_blocks_repeat_injection_across_stderr_stdout_and_same_chunk() {
    let nonce = generate_sudo_nonce();
    let pw = SudoPassword::new("one-shot-only").unwrap();
    let mut responder = SudoStdinResponder::new(&nonce, pw).unwrap();

    let first_chunk = format!("{nonce}\r\n");
    let first = responder.feed_chunk(SudoStreamKind::Stdout, first_chunk.as_bytes());
    assert!(first.stdin_payload.is_some());
    assert!(!first.repeat_prompt_blocked);
    assert!(first.cleaned_output.is_empty());
    assert!(!responder.has_secret_in_memory());

    let retry_chunk = format!("{nonce}Sorry, try again.\n{nonce}sudo: 1 incorrect password\n");
    let second = responder.feed_chunk(SudoStreamKind::Stderr, retry_chunk.as_bytes());
    assert!(second.stdin_payload.is_none());
    assert!(second.repeat_prompt_blocked);
    assert_eq!(second.prompts_matched, 2);
    assert_eq!(responder.state(), SudoResponderState::BlockedRepeatPrompt);
    assert_eq!(responder.injection_count(), 1);
    assert_eq!(responder.blocked_repeat_count(), 2);

    let cleaned_stderr = String::from_utf8(second.cleaned_output).unwrap();
    assert!(!cleaned_stderr.contains(&nonce));
    assert_eq!(
        cleaned_stderr,
        "Sorry, try again.\nsudo: 1 incorrect password\n"
    );

    let pw2 = SudoPassword::new("burst-once").unwrap();
    let mut responder2 = SudoStdinResponder::new(&nonce, pw2).unwrap();
    let burst = format!("{nonce}{nonce}done\n");
    let res = responder2.feed_chunk(SudoStreamKind::Stderr, burst.as_bytes());
    assert_eq!(res.prompts_matched, 2);
    assert!(res.stdin_payload.is_some());
    assert!(res.repeat_prompt_blocked);
    assert_eq!(responder2.injection_count(), 1);
    assert_eq!(responder2.blocked_repeat_count(), 1);
    assert_eq!(String::from_utf8(res.cleaned_output).unwrap(), "done\n");
}

#[test]
fn output_sanitization_strips_nonce_lines_and_redacts_secrets_in_output_and_errors() {
    let nonce = "__PORTICO_SUDO_PROMPT_fedcba9876543210fedcba9876543210__:";

    let raw_standalone = format!("before\n{nonce}\nafter\n");
    assert_eq!(sanitize_sudo_output(&raw_standalone, nonce), "before\nafter\n");

    let raw_crlf = format!("{nonce}\r\nok\r\n");
    assert_eq!(sanitize_sudo_output(&raw_crlf, nonce), "ok\r\n");

    let raw_inline = format!("{nonce}nginx: configuration file ok\n");
    assert_eq!(
        sanitize_sudo_output(&raw_inline, nonce),
        "nginx: configuration file ok\n"
    );

    let raw_err = format!("ssh exec failed at {nonce} using my-ultra-secret-pw");
    let clean_err = sanitize_sudo_error(&raw_err, nonce, &["my-ultra-secret-pw"]);
    assert!(!clean_err.contains(nonce));
    assert!(!clean_err.contains("my-ultra-secret-pw"));
    assert!(clean_err.contains("[REDACTED]"));

    let pw = SudoPassword::new("unused-pw").unwrap();
    let mut responder = SudoStdinResponder::new(nonce, pw).unwrap();
    let mut collected_out = Vec::new();
    let mut collected_err = Vec::new();
    let out_chunk = responder.feed_chunk(SudoStreamKind::Stdout, b"ok\n");
    collected_out.extend_from_slice(&out_chunk.cleaned_output);
    for b in format!("line1\n{nonce}\r\n__PORTICO_PARTIAL").bytes() {
        let out = responder.feed_chunk(SudoStreamKind::Stderr, &[b]);
        collected_err.extend_from_slice(&out.cleaned_output);
    }
    let report = responder.finalize_output(collected_out, collected_err);
    assert_eq!(report.stdout, "ok\n");
    assert_eq!(report.stderr, "line1\n__PORTICO_PARTIAL");
    assert!(report.password_injected);
    assert!(!report.repeat_prompt_blocked);
    assert!(!responder.has_secret_in_memory());
    let report_debug = format!("{report:?}");
    assert!(!report_debug.contains("unused-pw"));
    assert!(!report_debug.contains(nonce));
}

#[tokio::test]
async fn async_stdin_writer_delivers_once_and_zeroizes_on_both_success_and_error() {
    let nonce = generate_sudo_nonce();
    let pw = SudoPassword::new("async-sudo-pass").unwrap();
    let mut responder = SudoStdinResponder::new(&nonce, pw).unwrap();
    let payload = responder
        .feed_chunk(SudoStreamKind::Stderr, nonce.as_bytes())
        .stdin_payload
        .unwrap();

    let mut sink = Vec::new();
    write_stdin_payload_and_zeroize(&mut sink, payload)
        .await
        .unwrap();
    assert_eq!(sink, b"async-sudo-pass\n");

    let pw2 = SudoPassword::new("callback-sudo-pass").unwrap();
    let mut responder2 = SudoStdinResponder::new(&nonce, pw2).unwrap();
    let payload2 = responder2
        .feed_chunk(SudoStreamKind::Stderr, nonce.as_bytes())
        .stdin_payload
        .unwrap();
    let mut captured = Vec::new();
    deliver_stdin_payload_and_zeroize(payload2, |bytes| {
        captured.extend_from_slice(bytes);
        async { Ok::<(), std::io::Error>(()) }
    })
    .await
    .unwrap();
    assert_eq!(captured, b"callback-sudo-pass\n");

    let pw3 = SudoPassword::new("failing-sink-pass").unwrap();
    let mut responder3 = SudoStdinResponder::new(&nonce, pw3).unwrap();
    let payload3 = responder3
        .feed_chunk(SudoStreamKind::Stderr, nonce.as_bytes())
        .stdin_payload
        .unwrap();
    let err = deliver_stdin_payload_and_zeroize(payload3, |_| async {
        Err::<(), std::io::Error>(std::io::Error::new(
            std::io::ErrorKind::BrokenPipe,
            "channel closed",
        ))
    })
    .await
    .unwrap_err();
    assert_eq!(err.kind(), std::io::ErrorKind::BrokenPipe);
    assert!(!err.to_string().contains("failing-sink-pass"));
}

#[test]
fn elevation_mode_requires_touch_id_flag_vault_password_and_rewritable_command() {
    let host_off = sample_host(false);
    let host_on = sample_host(true);

    assert_eq!(
        resolve_sudo_elevation_mode(&host_off, true),
        SudoElevationMode::HandoverOnly
    );
    assert_eq!(
        resolve_sudo_elevation_mode(&host_on, false),
        SudoElevationMode::HandoverOnly
    );
    assert_eq!(
        resolve_sudo_elevation_mode(&host_on, true),
        SudoElevationMode::TouchIdPipe
    );

    assert!(can_use_touch_id_sudo_pipe(
        &host_on,
        "sudo systemctl restart nginx",
        true,
        true
    ));
    assert!(!can_use_touch_id_sudo_pipe(
        &host_on,
        "sudo systemctl restart nginx",
        true,
        false
    ));
    assert!(!can_use_touch_id_sudo_pipe(
        &host_on,
        "echo hi | sudo tee /srv/app/out",
        true,
        true
    ));
    assert!(!can_use_touch_id_sudo_pipe(
        &host_off,
        "sudo systemctl restart nginx",
        true,
        true
    ));
}
