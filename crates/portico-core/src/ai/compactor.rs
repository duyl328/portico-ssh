use std::collections::VecDeque;

use portico_protocol::AiOutputPage;
use tokio::sync::Mutex;
use uuid::Uuid;

use crate::{CoreError, CoreResult};

const DEFAULT_MAX_LINES: usize = 28;
const DEFAULT_MAX_BYTES: usize = 1_500;
const MAX_ERROR_LINES: usize = 10;
const MAX_CACHED_OUTPUTS: usize = 64;
const MAX_ESCAPED_SPIKES_PER_RUN: usize = 6;

#[derive(Debug, Clone)]
pub struct CompactedOutput {
    pub lines: Vec<String>,
    pub errors: Vec<String>,
    pub total_lines: usize,
    pub truncated: bool,
    pub full_cleaned_lines: Vec<String>,
}

#[derive(Debug, Clone)]
struct NumSlot {
    value: f64,
    unit: String,
    explicit_unit: bool,
    is_seq_key: bool,
}

#[derive(Debug, Clone)]
struct ParsedLine {
    raw: String,
    sig: String,
    timestamp: Option<String>,
    nums: Vec<NumSlot>,
}

/// Strips ANSI CSI/OSC escape sequences and terminal progress redraw noise (`\r`).
pub fn strip_ansi(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = String::with_capacity(input.len());
    let mut i = 0;

    while i < bytes.len() {
        if bytes[i] == 0x1b {
            i += 1;
            if i >= bytes.len() {
                break;
            }
            match bytes[i] {
                b'[' => {
                    i += 1;
                    while i < bytes.len() && !(0x40..=0x7e).contains(&bytes[i]) {
                        i += 1;
                    }
                    if i < bytes.len() {
                        i += 1;
                    }
                }
                b']' => {
                    i += 1;
                    while i < bytes.len() {
                        if bytes[i] == 0x07 {
                            i += 1;
                            break;
                        }
                        if bytes[i] == 0x1b && i + 1 < bytes.len() && bytes[i + 1] == b'\\' {
                            i += 2;
                            break;
                        }
                        i += 1;
                    }
                }
                _ => {
                    i += 1;
                }
            }
            continue;
        }

        let slice = &input[i..];
        let Some(ch) = slice.chars().next() else {
            break;
        };
        if ch == '\r' {
            if bytes.get(i + 1) != Some(&b'\n') {
                if let Some(last_nl) = out.rfind('\n') {
                    out.truncate(last_nl + 1);
                } else {
                    out.clear();
                }
            }
        } else if !ch.is_control() || ch == '\n' || ch == '\t' {
            out.push(ch);
        }
        i += ch.len_utf8();
    }

    out
}

/// Computes a domain-agnostic structural template signature (Drain-lite) by replacing volatile
/// tokens (timestamps, ephemeral ports, durations, numbers, key=num fields, CSV cells, long hex
/// IDs) with placeholders while preserving status/error keys and non-numeric structure.
pub fn template_signature(line: &str) -> String {
    parse_line(line).sig
}

fn parse_line(line: &str) -> ParsedLine {
    let words: Vec<&str> = line.split_whitespace().collect();
    let mut sig = String::with_capacity(line.len());
    let mut timestamp = None;
    let mut nums = Vec::new();
    let mut prev_was_port_kw = false;

    for (idx, &raw_tok) in words.iter().enumerate() {
        if !sig.is_empty() {
            sig.push(' ');
        }
        let next_word = words.get(idx + 1).copied();
        if raw_tok.contains(',') && !raw_tok.ends_with(',') && raw_tok.len() > 2 {
            let mut csv_parts = Vec::new();
            for cell in raw_tok.split(',') {
                csv_parts.push(normalize_atom(cell, false, None, &mut timestamp, &mut nums));
            }
            sig.push_str(&csv_parts.join(","));
        } else {
            let norm = normalize_atom(
                raw_tok,
                prev_was_port_kw,
                next_word,
                &mut timestamp,
                &mut nums,
            );
            sig.push_str(&norm);
        }
        prev_was_port_kw = raw_tok.eq_ignore_ascii_case("port");
    }

    ParsedLine {
        raw: line.to_string(),
        sig,
        timestamp,
        nums,
    }
}

fn normalize_atom(
    tok: &str,
    after_port_kw: bool,
    next_word: Option<&str>,
    timestamp_out: &mut Option<String>,
    nums_out: &mut Vec<NumSlot>,
) -> String {
    if after_port_kw
        && !tok.is_empty()
        && tok
            .trim_end_matches(|c: char| !c.is_ascii_digit())
            .chars()
            .all(|c| c.is_ascii_digit())
    {
        return "<PORT>".into();
    }
    if is_date_or_time(tok) {
        if timestamp_out.is_none() {
            *timestamp_out = extract_hms(tok);
        }
        return "<TS>".into();
    }
    // Strip ephemeral port suffix on IP/host like 127.0.0.1:44502 or [172.20.0.3]:45614
    if let Some((host, port_part)) = tok.rsplit_once(':') {
        let port_digits = port_part.trim_end_matches(|c: char| c == ',' || c == ';' || c == ')');
        if !host.is_empty()
            && !port_digits.is_empty()
            && port_digits.len() <= 5
            && port_digits.chars().all(|c| c.is_ascii_digit())
            && (host.contains('.') || host.starts_with('['))
        {
            return format!("{host}:<PORT>");
        }
    }
    // key=value tokens (e.g. ping `icmp_seq=1 time=0.452`, logfmt `latency=12.4ms`, `temp=64C`)
    if let Some((key, raw_val)) = tok.split_once('=') {
        let clean_key = key.trim_start_matches(|c: char| c == '(' || c == '[' || c == '{');
        if !clean_key.is_empty()
            && !raw_val.is_empty()
            && clean_key
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-' || c == '.')
            && !is_status_key(clean_key)
        {
            let val = raw_val.trim_matches(|c: char| {
                c == ',' || c == ';' || c == ')' || c == ']' || c == '}' || c == '"' || c == '\''
            });
            if is_date_or_time(val) {
                if timestamp_out.is_none() {
                    *timestamp_out = extract_hms(val);
                }
                return format!("{key}=<TS>");
            }
            if let Some((num, unit, explicit)) = parse_num_with_unit(val, next_word) {
                nums_out.push(NumSlot {
                    value: num,
                    unit: unit.clone(),
                    explicit_unit: explicit,
                    is_seq_key: is_seq_key(clean_key),
                });
                let placeholder = unit_placeholder(&unit);
                return format!("{key}={placeholder}");
            }
            if is_hex_id(val) {
                return format!("{key}=<HEX>");
            }
        }
    }

    let stripped = tok.trim_matches(|c: char| {
        c == ',' || c == ';' || c == '#' || c == '(' || c == ')' || c == '[' || c == ']'
    });
    if let Some((num, unit, explicit)) = parse_num_with_unit(stripped, next_word) {
        nums_out.push(NumSlot {
            value: num,
            unit: unit.clone(),
            explicit_unit: explicit,
            is_seq_key: false,
        });
        return unit_placeholder(&unit).into();
    }
    if is_hex_id(stripped) {
        return "<HEX>".into();
    }
    tok.to_string()
}

fn is_status_key(key: &str) -> bool {
    matches!(
        key.to_ascii_lowercase().as_str(),
        "status" | "code" | "http_status" | "rc" | "exit" | "exit_code" | "errno" | "err"
    )
}

fn is_seq_key(key: &str) -> bool {
    matches!(
        key.to_ascii_lowercase().as_str(),
        "seq"
            | "icmp_seq"
            | "ttl"
            | "id"
            | "pid"
            | "tid"
            | "line"
            | "idx"
            | "index"
            | "port"
            | "hop"
            | "count"
    )
}

fn is_hex_id(s: &str) -> bool {
    let trimmed = s.strip_prefix("0x").unwrap_or(s);
    trimmed.len() >= 8
        && trimmed.chars().all(|c| c.is_ascii_hexdigit())
        && trimmed.chars().any(|c| c.is_ascii_digit())
}

fn unit_placeholder(unit: &str) -> &'static str {
    match unit {
        "ms" | "us" | "µs" | "ns" | "s" => "<DUR>",
        "%" => "<PCT>",
        _ => "<NUM>",
    }
}

fn parse_num_with_unit(s: &str, next_word: Option<&str>) -> Option<(f64, String, bool)> {
    if s.is_empty() {
        return None;
    }
    let suffixes = ["ms", "us", "µs", "ns", "°C", "%", "s", "C"];
    for suf in suffixes {
        if let Some(num_part) = s.strip_suffix(suf) {
            if let Some(v) = parse_clean_float(num_part) {
                let norm_unit = if suf == "µs" { "us" } else { suf };
                return Some((v, norm_unit.to_string(), true));
            }
        }
    }
    if let Some(v) = parse_clean_float(s) {
        if let Some(nw) = next_word {
            let clean_nw = nw.trim_matches(|c: char| c == ',' || c == ';' || c == ')');
            if matches!(clean_nw, "ms" | "us" | "µs" | "ns" | "s" | "%" | "°C" | "C") {
                let norm_unit = if clean_nw == "µs" { "us" } else { clean_nw };
                return Some((v, norm_unit.to_string(), true));
            }
        }
        return Some((v, String::new(), false));
    }
    None
}

fn parse_clean_float(s: &str) -> Option<f64> {
    if s.is_empty() {
        return None;
    }
    let body = s.strip_prefix('-').unwrap_or(s);
    if body.is_empty() || body.matches('.').count() > 1 {
        return None;
    }
    if !body.chars().all(|c| c.is_ascii_digit() || c == '.') {
        return None;
    }
    if !body.chars().any(|c| c.is_ascii_digit()) {
        return None;
    }
    s.parse::<f64>().ok().filter(|v| v.is_finite())
}

fn is_date_or_time(tok: &str) -> bool {
    let s = tok.trim_matches(|c: char| c == '[' || c == ']' || c == ',');
    if s.len() < 8 {
        return false;
    }
    let bytes = s.as_bytes();
    if bytes.len() >= 10
        && bytes[0..4].iter().all(u8::is_ascii_digit)
        && (bytes[4] == b'/' || bytes[4] == b'-')
        && bytes[5..7].iter().all(u8::is_ascii_digit)
        && bytes[7] == bytes[4]
        && bytes[8..10].iter().all(u8::is_ascii_digit)
    {
        return true;
    }
    bytes[0..2].iter().all(u8::is_ascii_digit)
        && bytes[2] == b':'
        && bytes[3..5].iter().all(u8::is_ascii_digit)
        && bytes[5] == b':'
        && bytes[6..8].iter().all(u8::is_ascii_digit)
}

fn extract_hms(tok: &str) -> Option<String> {
    let s = tok.trim_matches(|c: char| c == '[' || c == ']' || c == ',');
    let candidate = if let Some((_, after_t)) = s.split_once('T') {
        after_t
    } else {
        s
    };
    let b = candidate.as_bytes();
    if b.len() >= 8
        && b[0..2].iter().all(u8::is_ascii_digit)
        && b[2] == b':'
        && b[3..5].iter().all(u8::is_ascii_digit)
        && b[5] == b':'
        && b[6..8].iter().all(u8::is_ascii_digit)
    {
        return Some(candidate[..8].to_string());
    }
    None
}

/// Compacts raw command stdout/stderr for minimal LLM token usage using order-preserving
/// structural folding, numeric min~max envelopes, and automatic outlier/spike escape.
pub fn compact_output(raw: &str, max_lines: Option<usize>) -> CompactedOutput {
    compact_output_with_options(raw, max_lines, false)
}

/// Same as [`compact_output`], with an explicit `raw_mode` switch that bypasses template folding
/// while still stripping ANSI noise and enforcing safe output pagination budgets.
pub fn compact_output_with_options(
    raw: &str,
    max_lines: Option<usize>,
    raw_mode: bool,
) -> CompactedOutput {
    let max_cap = if raw_mode { 400 } else { 200 };
    let limit = max_lines.unwrap_or(DEFAULT_MAX_LINES).clamp(5, max_cap);
    let cleaned = strip_ansi(raw);

    let mut full_cleaned: Vec<String> = cleaned
        .lines()
        .map(|l| l.trim_end().to_string())
        .collect();
    while full_cleaned.last().map(|l| l.is_empty()).unwrap_or(false) {
        full_cleaned.pop();
    }
    let total_lines = full_cleaned.len();
    let non_empty_total = full_cleaned.iter().filter(|l| !l.is_empty()).count();

    let candidate_lines: Vec<String> = if raw_mode {
        full_cleaned.clone()
    } else {
        let parsed: Vec<ParsedLine> = full_cleaned
            .iter()
            .filter(|l| !l.is_empty())
            .map(|l| parse_line(l))
            .collect();
        fold_order_preserving(&parsed)
    };

    let mut errors: Vec<String> = Vec::new();
    for line in &candidate_lines {
        if is_error_like(line) && !errors.contains(line) {
            errors.push(truncate_line(line, 180));
            if errors.len() >= MAX_ERROR_LINES {
                break;
            }
        }
    }

    let folded_was_reduced = !raw_mode
        && non_empty_total > limit
        && candidate_lines.len() < non_empty_total;
    let byte_budget = if raw_mode {
        DEFAULT_MAX_BYTES.max(limit.saturating_mul(240))
    } else {
        DEFAULT_MAX_BYTES
    };
    let total_bytes: usize = candidate_lines.iter().map(|l| l.len() + 1).sum();
    if candidate_lines.len() <= limit && total_bytes <= byte_budget {
        return CompactedOutput {
            lines: candidate_lines,
            errors,
            total_lines,
            truncated: folded_was_reduced,
            full_cleaned_lines: full_cleaned,
        };
    }

    // Enforce strict head + tail budget caps when output still exceeds token budget,
    // collecting tail lines from the END backwards so final test/build summary lines
    // are never dropped when the byte budget fills up, while preserving high-signal
    // summary lines from the omitted middle region.
    let head_count = (limit / 3).clamp(3, 8).min(candidate_lines.len());
    let tail_count = limit
        .saturating_sub(head_count)
        .min(candidate_lines.len().saturating_sub(head_count));

    let head_budget = (byte_budget * 35 / 100).max(240);
    let mut head_lines: Vec<String> = Vec::with_capacity(head_count);
    let mut head_bytes = 0usize;
    for l in candidate_lines.iter().take(head_count) {
        let clipped = truncate_line(l, 180);
        let cost = clipped.len() + 1;
        if head_bytes + cost > head_budget && !head_lines.is_empty() {
            break;
        }
        head_bytes += cost;
        head_lines.push(clipped);
    }
    let head_taken = head_lines.len();

    let remaining_after_head = byte_budget.saturating_sub(head_bytes);
    let tentative_tail_start = candidate_lines.len().saturating_sub(tail_count);
    let mut highlight_reserve = 0usize;
    if !raw_mode && tentative_tail_start > head_taken {
        let mut seen = 0usize;
        for l in &candidate_lines[head_taken..tentative_tail_start] {
            if is_summary_highlight(l) {
                let clipped = truncate_line(l, 180);
                highlight_reserve = (highlight_reserve + clipped.len() + 1).min(360);
                seen += 1;
                if seen >= 6 || highlight_reserve >= 360 {
                    break;
                }
            }
        }
    }

    let tail_budget = remaining_after_head.saturating_sub(highlight_reserve);
    let mut tail_lines_rev: Vec<String> = Vec::with_capacity(tail_count);
    let mut tail_bytes = 0usize;
    for l in candidate_lines[head_taken..].iter().rev().take(tail_count) {
        let clipped = truncate_line(l, 180);
        let cost = clipped.len() + 1;
        if tail_bytes + cost > tail_budget && !tail_lines_rev.is_empty() {
            break;
        }
        tail_bytes += cost;
        tail_lines_rev.push(clipped);
    }
    tail_lines_rev.reverse();
    let tail_lines = tail_lines_rev;
    let actual_tail_start = candidate_lines.len().saturating_sub(tail_lines.len());
    let omitted = actual_tail_start.saturating_sub(head_taken);

    let mut middle_highlights: Vec<String> = Vec::new();
    if !raw_mode && omitted > 0 {
        let mut hl_budget = byte_budget
            .saturating_sub(head_bytes + tail_bytes)
            .max(highlight_reserve);
        for l in &candidate_lines[head_taken..actual_tail_start] {
            if is_summary_highlight(l) {
                let clipped = truncate_line(l, 180);
                if !head_lines.contains(&clipped)
                    && !tail_lines.contains(&clipped)
                    && !middle_highlights.contains(&clipped)
                    && clipped.len() + 1 <= hl_budget
                {
                    hl_budget = hl_budget.saturating_sub(clipped.len() + 1);
                    middle_highlights.push(clipped);
                    if middle_highlights.len() >= 6 {
                        break;
                    }
                }
            }
        }
    }

    let mut preview =
        Vec::with_capacity(head_lines.len() + tail_lines.len() + middle_highlights.len() + 1);
    preview.extend(head_lines);
    if omitted > 0 {
        preview.push(format!(
            "... [{omitted} groups omitted; read-output with output_ref for full {total_lines} lines] ..."
        ));
        preview.extend(middle_highlights);
    }
    preview.extend(tail_lines);

    CompactedOutput {
        lines: preview,
        errors,
        total_lines,
        truncated: true,
        full_cleaned_lines: full_cleaned,
    }
}

/// Folds contiguous period-1 runs (`A A A`) and contiguous period-2 heartbeat pairs (`A B A B`)
/// in strict chronological order, automatically escaping numeric spikes/outliers verbatim.
fn fold_order_preserving(parsed: &[ParsedLine]) -> Vec<String> {
    let mut out = Vec::with_capacity(parsed.len());
    let mut i = 0;

    while i < parsed.len() {
        // 1. Contiguous period-1 run of identical template signatures.
        let mut j = i + 1;
        while j < parsed.len() && parsed[j].sig == parsed[i].sig {
            j += 1;
        }
        if j - i >= 2 {
            let refs: Vec<&ParsedLine> = parsed[i..j].iter().collect();
            emit_folded_group(&refs, &mut out);
            i = j;
            continue;
        }

        // 2. Contiguous period-2 alternating heartbeat pairs (`A B A B ...`).
        if i + 3 < parsed.len()
            && parsed[i].sig != parsed[i + 1].sig
            && parsed[i + 2].sig == parsed[i].sig
            && parsed[i + 3].sig == parsed[i + 1].sig
        {
            let sig_a = &parsed[i].sig;
            let sig_b = &parsed[i + 1].sig;
            let mut pairs = 2usize;
            while i + (pairs + 1) * 2 <= parsed.len()
                && &parsed[i + pairs * 2].sig == sig_a
                && &parsed[i + pairs * 2 + 1].sig == sig_b
            {
                pairs += 1;
            }
            let a_refs: Vec<&ParsedLine> = (0..pairs).map(|k| &parsed[i + k * 2]).collect();
            let b_refs: Vec<&ParsedLine> = (0..pairs).map(|k| &parsed[i + k * 2 + 1]).collect();
            emit_folded_pairs(&a_refs, &b_refs, &mut out);
            i += pairs * 2;
            continue;
        }

        // 3. Single distinct event: always keep verbatim in place.
        out.push(parsed[i].raw.clone());
        i += 1;
    }

    out
}

fn emit_folded_pairs(a_refs: &[&ParsedLine], b_refs: &[&ParsedLine], out: &mut Vec<String>) {
    let slot_a = select_metric_slot(a_refs);
    let slot_b = select_metric_slot(b_refs);
    let spikes_a = slot_a
        .map(|s| detect_sparse_spikes(a_refs, s))
        .unwrap_or_default();
    let spikes_b = slot_b
        .map(|s| detect_sparse_spikes(b_refs, s))
        .unwrap_or_default();

    let mut spike_pairs: Vec<usize> = spikes_a
        .iter()
        .map(|(idx, _, _)| *idx)
        .chain(spikes_b.iter().map(|(idx, _, _)| *idx))
        .collect();
    spike_pairs.sort_unstable();
    spike_pairs.dedup();

    if spike_pairs.is_empty() {
        out.push(format_group_summary(a_refs, slot_a));
        out.push(format_group_summary(b_refs, slot_b));
        return;
    }

    let mut start = 0usize;
    for sp in spike_pairs {
        if sp > start {
            emit_pair_segment(&a_refs[start..sp], &b_refs[start..sp], slot_a, slot_b, out);
        }
        emit_single_or_spike(a_refs[sp], sp, slot_a, &spikes_a, out);
        emit_single_or_spike(b_refs[sp], sp, slot_b, &spikes_b, out);
        start = sp + 1;
    }
    if start < a_refs.len() {
        emit_pair_segment(&a_refs[start..], &b_refs[start..], slot_a, slot_b, out);
    }
}

fn emit_pair_segment(
    a_seg: &[&ParsedLine],
    b_seg: &[&ParsedLine],
    slot_a: Option<usize>,
    slot_b: Option<usize>,
    out: &mut Vec<String>,
) {
    if a_seg.len() == 1 {
        out.push(a_seg[0].raw.clone());
        out.push(b_seg[0].raw.clone());
    } else {
        out.push(format_group_summary(a_seg, slot_a));
        out.push(format_group_summary(b_seg, slot_b));
    }
}

fn emit_single_or_spike(
    line: &ParsedLine,
    idx: usize,
    slot: Option<usize>,
    spikes: &[(usize, f64, f64)],
    out: &mut Vec<String>,
) {
    if let Some(&(_, val, med)) = spikes.iter().find(|(i, _, _)| *i == idx) {
        let unit = slot
            .and_then(|s| line.nums.get(s))
            .map(|n| n.unit.as_str())
            .unwrap_or("");
        out.push(format!(
            "{} [spike: {} vs med {}]",
            line.raw,
            fmt_num_unit(val, unit),
            fmt_num_unit(med, unit)
        ));
    } else {
        out.push(line.raw.clone());
    }
}

fn emit_folded_group(group: &[&ParsedLine], out: &mut Vec<String>) {
    let slot = select_metric_slot(group);
    let spikes = slot
        .map(|s| detect_sparse_spikes(group, s))
        .unwrap_or_default();

    if spikes.is_empty() {
        out.push(format_group_summary(group, slot));
        return;
    }

    let unit = slot
        .and_then(|s| group[0].nums.get(s))
        .map(|n| n.unit.as_str())
        .unwrap_or("");
    let mut start = 0usize;
    for (sp_idx, val, med) in spikes {
        if sp_idx > start {
            let seg = &group[start..sp_idx];
            if seg.len() == 1 {
                out.push(seg[0].raw.clone());
            } else {
                out.push(format_group_summary(seg, slot));
            }
        }
        out.push(format!(
            "{} [spike: {} vs med {}]",
            group[sp_idx].raw,
            fmt_num_unit(val, unit),
            fmt_num_unit(med, unit)
        ));
        start = sp_idx + 1;
    }
    if start < group.len() {
        let seg = &group[start..];
        if seg.len() == 1 {
            out.push(seg[0].raw.clone());
        } else {
            out.push(format_group_summary(seg, slot));
        }
    }
}

/// Picks the most informative numeric slot in a structurally identical run:
/// skips constants, skips explicit sequence keys (`seq=`, `ttl=`), skips strictly monotonic
/// step-1 counters (`0, 1, 2...`), and prioritizes explicit latency/rate units (`ms`/`s`/`%`).
fn select_metric_slot(group: &[&ParsedLine]) -> Option<usize> {
    if group.len() < 2 {
        return None;
    }
    let min_slots = group.iter().map(|l| l.nums.len()).min().unwrap_or(0);
    let mut best: Option<(u8, usize)> = None;

    for s in 0..min_slots {
        if group[0].nums[s].is_seq_key {
            continue;
        }
        let vals: Vec<f64> = group.iter().map(|l| l.nums[s].value).collect();
        let min_v = vals.iter().copied().fold(f64::INFINITY, f64::min);
        let max_v = vals.iter().copied().fold(f64::NEG_INFINITY, f64::max);
        if (max_v - min_v).abs() < 1e-9 {
            continue;
        }
        // Skip pure 1-step counters (e.g. `normal log line 0, 1, 2, ...`).
        if vals.len() >= 3 && vals.windows(2).all(|w| (w[1] - w[0] - 1.0).abs() < 1e-9) {
            continue;
        }
        let slot_meta = &group[0].nums[s];
        let priority = if slot_meta.explicit_unit {
            match slot_meta.unit.as_str() {
                "ms" | "us" | "ns" | "s" => 3,
                "%" | "C" | "°C" => 2,
                _ => 1,
            }
        } else {
            1
        };
        if best.map(|(p, _)| priority >= p).unwrap_or(true) {
            best = Some((priority, s));
        }
    }

    best.map(|(_, idx)| idx)
}

/// Returns sparse outlier indices `(index, value, median)` within a run (`len >= 4`).
/// If outliers exceed 33% of the run, the series is treated as high-variance rather than spiky.
fn detect_sparse_spikes(group: &[&ParsedLine], slot: usize) -> Vec<(usize, f64, f64)> {
    let n = group.len();
    if n < 4 {
        return Vec::new();
    }
    let vals: Vec<f64> = group.iter().map(|l| l.nums[slot].value).collect();
    let unit = group[0].nums[slot].unit.as_str();
    let median = compute_median(&vals);
    let abs_devs: Vec<f64> = vals.iter().map(|v| (v - median).abs()).collect();
    let mad = compute_median(&abs_devs);

    let abs_floor = match unit {
        "s" => 0.05,
        "%" => 25.0,
        "C" | "°C" => 12.0,
        "us" => 500.0,
        _ => 10.0,
    };
    let ratio_high = if unit == "%" { 2.0 } else { 3.0 };

    let mut spikes = Vec::new();
    for (idx, &v) in vals.iter().enumerate() {
        let high = v >= (median * ratio_high).max(median + abs_floor)
            || (mad > 1e-6 && (v - median) >= (6.0 * mad).max(abs_floor));
        let low = median > abs_floor
            && (v <= median * 0.2 || (mad > 1e-6 && (median - v) >= (6.0 * mad).max(abs_floor)));
        if high || low {
            spikes.push((idx, v, median));
        }
    }

    if spikes.is_empty() || spikes.len() * 3 > n || spikes.len() > MAX_ESCAPED_SPIKES_PER_RUN {
        return Vec::new();
    }
    spikes
}

fn compute_median(vals: &[f64]) -> f64 {
    let mut sorted = vals.to_vec();
    sorted.sort_by(|a, b| a.total_cmp(b));
    let mid = sorted.len() / 2;
    if sorted.len() % 2 == 1 {
        sorted[mid]
    } else {
        (sorted[mid - 1] + sorted[mid]) / 2.0
    }
}

fn format_group_summary(group: &[&ParsedLine], metric_slot: Option<usize>) -> String {
    let latest = &group.last().expect("non-empty group").raw;
    let mut meta = vec![format!("x{}", group.len())];

    if let (Some(t0), Some(t1)) = (
        group.first().and_then(|l| l.timestamp.as_deref()),
        group.last().and_then(|l| l.timestamp.as_deref()),
    ) {
        if t0 != t1 {
            meta.push(format!("{t0}..{t1}"));
        }
    }

    if let Some(s) = metric_slot {
        let vals: Vec<f64> = group.iter().map(|l| l.nums[s].value).collect();
        let min_v = vals.iter().copied().fold(f64::INFINITY, f64::min);
        let max_v = vals.iter().copied().fold(f64::NEG_INFINITY, f64::max);
        if (max_v - min_v).abs() > 1e-9 {
            let unit = group[0].nums[s].unit.as_str();
            meta.push(format!("{}~{}", fmt_num(min_v), fmt_num_unit(max_v, unit)));
        }
    }

    format!("{latest} ({})", meta.join(", "))
}

fn fmt_num(v: f64) -> String {
    if (v - v.round()).abs() < 1e-6 && v.abs() < 1e9 {
        format!("{}", v.round() as i64)
    } else if v.abs() >= 100.0 {
        format!("{v:.1}")
    } else {
        let s = format!("{v:.2}");
        s.trim_end_matches('0').trim_end_matches('.').to_string()
    }
}

fn fmt_num_unit(v: f64, unit: &str) -> String {
    format!("{}{unit}", fmt_num(v))
}

fn is_error_like(line: &str) -> bool {
    let trimmed = line.trim();
    if trimmed.is_empty() {
        return false;
    }
    let lower = trimmed.to_ascii_lowercase();

    // Never flag passing test summaries (`0 failed`, `0 errors`, `with 0 failures`) or git commit
    // file lists (`create mode 100644 .../error.rs`) or bare single-token filenames (`choom`, `timeout`).
    if !trimmed.contains(char::is_whitespace) && !trimmed.contains(':') {
        return false;
    }
    if lower.starts_with("create mode ") || lower.starts_with("delete mode ") {
        return false;
    }
    if (lower.contains("0 failed") || lower.contains("0 errors") || lower.contains("0 failures"))
        && !lower.contains("error:")
        && !lower.contains("fatal:")
        && !lower.contains("panic")
    {
        return false;
    }
    if lower.ends_with(" ... ok") && !lower.contains("error:") && !lower.contains("panic") {
        return false;
    }
    // Skip XML documentation elements (e.g. `<member name="P:Wpf.Ui.Controls.Snackbar.Timeout">`)
    // unless they explicitly carry a runtime error prefix.
    if trimmed.starts_with('<')
        && trimmed.ends_with('>')
        && (lower.contains("<member ")
            || lower.contains("<summary")
            || lower.contains("<see ")
            || lower.contains("<param ")
            || lower.contains("<returns"))
        && !lower.contains("error:")
        && !lower.contains("fatal:")
        && !lower.contains("exception:")
    {
        return false;
    }

    let has_word = |needle: &str| -> bool {
        let bytes = lower.as_bytes();
        let nbytes = needle.as_bytes();
        let mut idx = 0usize;
        while let Some(pos) = lower[idx..].find(needle) {
            let start = idx + pos;
            let end = start + nbytes.len();
            let left_ok = start == 0
                || (!bytes[start - 1].is_ascii_alphanumeric()
                    && bytes[start - 1] != b'.'
                    && !(start >= 2 && &bytes[start - 2..start] == b"::"));
            let right_ok = end == bytes.len()
                || (!bytes[end].is_ascii_alphanumeric() && bytes[end] != b'.');
            if left_ok && right_ok {
                return true;
            }
            idx = start + 1;
        }
        false
    };

    let has_label = |label: &str| -> bool {
        let bytes = lower.as_bytes();
        let nbytes = label.as_bytes();
        let mut idx = 0usize;
        while let Some(pos) = lower[idx..].find(label) {
            let start = idx + pos;
            let end = start + nbytes.len();
            let left_ok = start == 0
                || (!bytes[start - 1].is_ascii_alphanumeric() && bytes[start - 1] != b':');
            let right_ok = end == bytes.len() || bytes[end] != b':';
            if left_ok && right_ok {
                return true;
            }
            idx = start + 1;
        }
        false
    };

    has_label("error:")
        || lower.contains("error[")
        || has_word("error")
        || has_word("fatal")
        || has_word("panic")
        || has_word("panicked")
        || has_word("exception")
        || has_word("failed")
        || lower.contains("connection refused")
        || lower.contains("permission denied")
        || lower.contains("access denied")
        || lower.contains("invalid user")
        || lower.contains("not allowed")
        || has_word("penalty")
        || has_word("oom")
        || lower.contains("out of memory")
        || has_label("warn:")
        || has_label("warning:")
        || lower.contains("[spike:")
        || lower.contains("timed out")
        || has_word("timeout")
        || has_word("unreachable")
}

fn is_summary_highlight(line: &str) -> bool {
    let trimmed = line.trim();
    if trimmed.is_empty() {
        return false;
    }
    let lower = trimmed.to_ascii_lowercase();
    lower.starts_with("result:")
        || lower.starts_with("test result:")
        || lower.starts_with("build succeeded")
        || lower.starts_with("build failed")
        || lower.contains("passed, ") && lower.contains("failed")
        || lower.contains("qa_exit=")
        || lower.contains("png_count=")
        || trimmed.contains("已成功生成")
        || trimmed.contains("生成失败")
}

fn truncate_line(line: &str, max_chars: usize) -> String {
    if line.chars().count() <= max_chars {
        line.to_string()
    } else {
        let mut s: String = line.chars().take(max_chars.saturating_sub(1)).collect();
        s.push('…');
        s
    }
}

struct CachedOutput {
    id: String,
    lines: Vec<String>,
}

/// Bounded in-memory ring buffer storing cleaned full outputs for exact line-range pagination.
#[derive(Default)]
pub struct OutputBufferStore {
    entries: Mutex<VecDeque<CachedOutput>>,
}

impl OutputBufferStore {
    pub fn new() -> Self {
        Self::default()
    }

    pub async fn store(&self, lines: Vec<String>) -> String {
        let id = format!("out_{}", &Uuid::new_v4().simple().to_string()[..8]);
        let mut guard = self.entries.lock().await;
        if guard.len() >= MAX_CACHED_OUTPUTS {
            guard.pop_front();
        }
        guard.push_back(CachedOutput {
            id: id.clone(),
            lines,
        });
        id
    }

    /// Reads 1-based line range `[start_line, start_line + count - 1]`.
    pub async fn read_page(
        &self,
        output_ref: &str,
        start_line: usize,
        count: usize,
    ) -> CoreResult<AiOutputPage> {
        let guard = self.entries.lock().await;
        let entry = guard
            .iter()
            .find(|e| e.id == output_ref)
            .ok_or_else(|| {
                CoreError::NotFound(format!("output_ref '{output_ref}' expired or not found"))
            })?;

        let total = entry.lines.len();
        let start = start_line.max(1);
        let limit = count.clamp(1, 200);
        if start > total {
            return Ok(AiOutputPage {
                output_ref: output_ref.to_string(),
                start_line: start,
                end_line: start.saturating_sub(1),
                total_lines: total,
                lines: Vec::new(),
                has_more: false,
            });
        }
        let start_idx = start - 1;
        let end_idx = (start_idx + limit).min(total);
        let slice = entry.lines[start_idx..end_idx].to_vec();
        Ok(AiOutputPage {
            output_ref: output_ref.to_string(),
            start_line: start,
            end_line: end_idx,
            total_lines: total,
            lines: slice,
            has_more: end_idx < total,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn strips_ansi_folds_duplicates_and_truncates() {
        let mut raw = String::from("\x1b[32mINFO\x1b[0m starting service\n");
        for _ in 0..5 {
            raw.push_str("\x1b[31mERROR\x1b[0m connection refused to 127.0.0.1:8080\n");
        }
        for i in 0..60 {
            raw.push_str(&format!("normal log line {i}\n"));
        }

        let compacted = compact_output(&raw, Some(15));
        assert!(compacted.truncated);
        assert_eq!(compacted.total_lines, 66);
        assert_eq!(compacted.errors.len(), 1);
        assert!(compacted.errors[0].contains("(x5)"));
        assert!(!compacted.errors[0].contains("\x1b["));
        assert!(compacted.lines.len() <= 5);
    }

    #[test]
    fn collapses_periodic_gitea_healthchecks_and_ephemeral_port_scans() {
        let mut raw = String::new();
        for i in 0..12 {
            raw.push_str(&format!(
                "2026/12/20 18:{:02}:10 .../server.go:2358 [I] PING DATABASE sqlite3\n",
                10 + i
            ));
            raw.push_str(&format!(
                "2026/12/20 18:{:02}:10 HTTPRequest [I] completed GET /api/healthz for 127.0.0.1:{} 200 OK in 0.{}ms\n",
                10 + i,
                40000 + i,
                3 + (i % 5)
            ));
        }
        for p in 45610..45620 {
            raw.push_str(&format!(
                "drop connection #0 from [172.20.0.3]:{p} on [172.20.0.2]:22 penalty: attempted authentication by invalid user\n"
            ));
        }

        let compacted = compact_output(&raw, None);
        assert_eq!(compacted.total_lines, 34);
        assert_eq!(compacted.lines.len(), 3);
        assert!(compacted.lines[0].contains("x12, 18:10:10..18:21:10"));
        assert!(compacted.lines[1].contains("x12, 18:10:10..18:21:10, 0.3~0.7ms"));
        assert!(compacted.lines[2].contains("(x10)"));
        assert_eq!(compacted.errors.len(), 1);
    }

    #[test]
    fn preserves_ping_spike_and_timeout_in_exact_chronological_order() {
        let mut raw = String::new();
        for seq in 1..=20 {
            let ms = if seq == 10 {
                420.5
            } else {
                0.42 + (seq % 4) as f64 * 0.05
            };
            raw.push_str(&format!(
                "64 bytes from 192.168.8.1: icmp_seq={seq} ttl=64 time={ms:.2} ms\n"
            ));
        }
        raw.push_str("Request timeout for icmp_seq 21\n");
        for seq in 22..=35 {
            let ms = 0.45 + (seq % 3) as f64 * 0.04;
            raw.push_str(&format!(
                "64 bytes from 192.168.8.1: icmp_seq={seq} ttl=64 time={ms:.2} ms\n"
            ));
        }

        let compacted = compact_output(&raw, None);
        assert_eq!(compacted.total_lines, 35);
        // Expected chronological order:
        // [0] baseline seq 1..9 (x9, 0.42~0.57ms)
        // [1] spike seq 10 (420.5ms [spike: ...])
        // [2] baseline seq 11..20 (x10, 0.42~0.57ms)
        // [3] Request timeout for icmp_seq 21
        // [4] baseline seq 22..35 (x14, 0.45~0.53ms)
        assert_eq!(compacted.lines.len(), 5, "lines: {:?}", compacted.lines);
        assert!(compacted.lines[0].contains("x9"));
        assert!(compacted.lines[0].contains("0.42~0.57ms"));
        assert!(compacted.lines[1].contains("icmp_seq=10"));
        assert!(compacted.lines[1].contains("[spike: 420.5ms"));
        assert!(compacted.lines[2].contains("x10"));
        assert_eq!(compacted.lines[3], "Request timeout for icmp_seq 21");
        assert!(compacted.lines[4].contains("x14"));
        assert!(compacted.errors.iter().any(|e| e.contains("[spike:")));
        assert!(compacted.errors.iter().any(|e| e.contains("timeout")));
    }

    #[test]
    fn compresses_csv_series_with_spike_escape_and_supports_raw_mode() {
        let mut raw = String::from("ts,node,status,latency\n");
        for i in 0..12 {
            let val = if i == 6 { 185.0 } else { 11.5 + (i % 3) as f64 * 0.3 };
            raw.push_str(&format!("2026-12-20T10:00:{:02}Z,jetson-1,ok,{val:.1}\n", i));
        }

        let compacted = compact_output(&raw, None);
        assert_eq!(compacted.lines[0], "ts,node,status,latency");
        assert!(compacted.lines.iter().any(|l| l.contains("185.0") && l.contains("[spike:")));
        assert!(compacted.lines.len() <= 5);

        let raw_out = compact_output_with_options(&raw, Some(50), true);
        assert_eq!(raw_out.lines.len(), 13);
        assert!(!raw_out.truncated);
    }

    #[tokio::test]
    async fn output_buffer_paginates_lines() {
        let store = OutputBufferStore::new();
        let lines: Vec<String> = (1..=50).map(|i| format!("line-{i}")).collect();
        let id = store.store(lines).await;

        let p1 = store.read_page(&id, 1, 20).await.unwrap();
        assert_eq!(p1.lines.len(), 20);
        assert_eq!(p1.lines[0], "line-1");
        assert!(p1.has_more);

        let p2 = store.read_page(&id, 45, 20).await.unwrap();
        assert_eq!(p2.lines.len(), 6);
        assert_eq!(p2.end_line, 50);
        assert!(!p2.has_more);
    }

    #[test]
    fn error_detector_avoids_passing_tests_and_bare_filenames() {
        assert!(!is_error_like(
            "test result: ok. 42 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.25s"
        ));
        assert!(!is_error_like("test ai::compactor::tests::preserves_ping_spike_and_timeout ... ok"));
        assert!(!is_error_like(" create mode 100644 crates/portico-core/src/error.rs"));
        assert!(!is_error_like("choom"));
        assert!(!is_error_like("foomatic-rip"));
        assert!(!is_error_like("timeout"));

        assert!(is_error_like("error[E0599]: no method named `chmod` found"));
        assert!(is_error_like("Request timeout for icmp_seq 21"));
        assert!(is_error_like("dial tcp 127.0.0.1:5432: connection refused"));
        assert!(is_error_like("kernel: Out of memory: Killed process 42"));
    }

    #[test]
    fn short_output_with_blank_lines_is_not_marked_truncated() {
        let raw = " Downloading crates ...\n\nerror: failed to download\nCaused by:\n  [97] proxy handshake error\n";
        let compacted = compact_output(raw, None);
        assert_eq!(compacted.total_lines, 5);
        assert!(!compacted.truncated);
    }

    #[test]
    fn raw_mode_preserves_structured_json_up_to_400_lines() {
        let mut raw = String::from("[\n");
        for i in 0..170 {
            raw.push_str(&format!("  {{\"id\": {i}, \"name\": \"item-{i}\"}},\n"));
        }
        raw.push_str("]\n");
        let compacted = compact_output_with_options(&raw, Some(240), true);
        assert!(!compacted.truncated);
        assert_eq!(compacted.lines.len(), 172);
    }

    #[test]
    fn short_output_with_duplicate_fold_is_not_marked_truncated() {
        let raw = "10.0.301\ncargo 1.96.1\n--- stderr ---\nfatal: not a git repository\nfatal: not a git repository\n";
        let compacted = compact_output(raw, None);
        assert_eq!(compacted.total_lines, 5);
        assert!(!compacted.truncated, "5-line output folded to (x2) must not claim truncation");
        assert!(compacted.lines.iter().any(|l| l.contains("(x2)")));
    }

    #[test]
    fn omitted_middle_preserves_test_summary_highlights() {
        let mut raw = String::new();
        for i in 0..20 {
            raw.push_str(&format!("  compiling module-{i} -> ok\n"));
        }
        raw.push_str("Result: 14 passed, 0 failed.\n");
        raw.push_str("qa_exit=1\n");
        raw.push_str("png_count=0\n");
        for i in 0..80 {
            raw.push_str(&format!("     Running tests/suite_{i}.rs (target/debug/deps/suite_{i})\n"));
        }
        let compacted = compact_output(&raw, Some(15));
        assert!(compacted.truncated);
        let joined = compacted.lines.join("\n");
        assert!(joined.contains("Result: 14 passed, 0 failed."), "missing test result summary in:\n{joined}");
        assert!(joined.contains("qa_exit=1"), "missing qa_exit highlight in:\n{joined}");
        assert!(joined.contains("png_count=0"), "missing png_count highlight in:\n{joined}");
    }

    #[test]
    fn byte_budget_truncation_always_preserves_actual_tail_lines() {
        let mut raw = String::new();
        raw.push_str("  正在确定要还原的项目…\n");
        raw.push_str("  Portico.Windows -> C:\\Users\\weiyp\\src\\portico-windows\\apps\\windows\\src\\Portico.Windows\\bin\\Release\\net10.0-windows\\Portico.dll\n");
        raw.push_str("已成功生成。\n");
        raw.push_str("    0 个警告\n    0 个错误\n");
        for i in 1..=18 {
            raw.push_str(&format!(
                "  [PASS] Long unit test suite #{i:02}: verifies DPAPI, ConPTY, NamedPipe, schema parity and layout\n"
            ));
        }
        raw.push_str("Result: 18 passed, 0 failed.\n");
        raw.push_str("qa_exit=0\n");
        raw.push_str("png_count=26\n");

        let compacted = compact_output(&raw, None);
        assert!(compacted.truncated);
        let joined = compacted.lines.join("\n");
        assert!(
            joined.contains("Result: 18 passed, 0 failed."),
            "tail test result must never be dropped by byte budget:\n{joined}"
        );
        assert!(joined.contains("qa_exit=0"), "tail qa_exit must be preserved:\n{joined}");
        assert!(joined.contains("png_count=26"), "tail png_count must be preserved:\n{joined}");
    }

    #[test]
    fn error_detector_ignores_xml_doc_and_dotted_member_identifiers() {
        assert!(!is_error_like(
            "<member name=\"P:Wpf.Ui.Controls.Snackbar.Timeout\">"
        ));
        assert!(!is_error_like("Wpf.Ui.Controls.Snackbar.Timeout = 5000"));
        assert!(!is_error_like("use std::error::Error;"));
        assert!(is_error_like("Request timeout for icmp_seq 21"));
        assert!(is_error_like("error: connection timed out"));
    }
}
