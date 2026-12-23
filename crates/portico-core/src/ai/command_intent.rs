use crate::telemetry::sanitize_detail;

use super::command_distiller::{
    base_tool_name, contains_sensitive_or_ephemeral, is_env_assignment, normalize_whitespace,
    strip_outer_quotes, tokenize_shell,
};

const MAX_TASK_CHARS: usize = 120;

/// Resolves a human-readable purpose description for a distilled command.
///
/// Priority:
/// 1. Caller-supplied `task` intent (sanitized & checked against secret leakage).
/// 2. Deterministic zero-LLM semantic synthesis from the command skeleton, OS, and workspace.
///
/// Returns `(description, came_from_task)`.
pub fn resolve_command_description(
    task: Option<&str>,
    skeleton_template: &str,
    workspace: Option<&str>,
) -> (String, bool) {
    if let Some(clean_task) = sanitize_task_intent(task) {
        return (clean_task, true);
    }
    (
        describe_skeleton_deterministically(skeleton_template, workspace),
        false,
    )
}

/// Validates and normalizes an AI-supplied `task` string, dropping any input that looks
/// secret-bearing or ephemeral so credentials can never leak into descriptions.
pub fn sanitize_task_intent(raw: Option<&str>) -> Option<String> {
    let text = raw?;
    let collapsed = normalize_whitespace(text);
    if collapsed.chars().count() < 2 {
        return None;
    }
    if contains_sensitive_or_ephemeral(&collapsed) {
        return None;
    }
    let scrubbed = sanitize_detail(&collapsed);
    if scrubbed != collapsed || scrubbed.contains("[REDACTED]") || scrubbed.contains("redacted") {
        return None;
    }
    let clipped: String = collapsed.chars().take(MAX_TASK_CHARS).collect();
    Some(clipped)
}

/// Pure local, zero-LLM semantic describer turning a parameterized skeleton into a concise
/// human-readable Chinese purpose summary for both Desktop UI and Agent `host.inspect`.
pub fn describe_skeleton_deterministically(
    skeleton_template: &str,
    workspace: Option<&str>,
) -> String {
    let tokens = tokenize_shell(skeleton_template);
    let segments = split_chain_segments(&tokens);
    let mut phrases = Vec::new();
    for seg in segments.iter().take(2) {
        if let Some(p) = describe_single_segment(seg, workspace) {
            if !phrases.contains(&p) {
                phrases.push(p);
            }
        }
    }
    match phrases.len() {
        0 => {
            if let Some(ws) = clean_workspace_label(workspace) {
                format!("在 {ws} 执行常用运维命令")
            } else {
                "执行常用运维命令".into()
            }
        }
        1 => phrases.remove(0),
        _ => format!("{}，并{}", phrases[0], phrases[1]),
    }
}

fn split_chain_segments(tokens: &[String]) -> Vec<Vec<String>> {
    let mut segments = Vec::new();
    let mut cur = Vec::new();
    for tok in tokens {
        if matches!(tok.as_str(), "&&" | "||" | ";") {
            if !cur.is_empty() {
                segments.push(std::mem::take(&mut cur));
            }
        } else {
            cur.push(tok.clone());
        }
    }
    if !cur.is_empty() {
        segments.push(cur);
    }
    segments
}

fn describe_single_segment(seg: &[String], workspace: Option<&str>) -> Option<String> {
    let mut tool = String::new();
    let mut raw_args: Vec<&str> = Vec::new();
    for tok in seg {
        let unq = strip_outer_quotes(tok);
        let lower = unq.to_ascii_lowercase();
        if tool.is_empty() {
            if matches!(lower.as_str(), "sudo" | "env" | "command" | "nohup")
                || is_env_assignment(unq)
            {
                continue;
            }
            tool = base_tool_name(&lower);
        } else {
            raw_args.push(unq);
        }
    }
    if tool.is_empty() {
        return None;
    }

    let sub1 = first_non_flag(&raw_args).unwrap_or("");
    let sub1_lower = sub1.to_ascii_lowercase();
    let sub2 = nth_non_flag(&raw_args, 1).unwrap_or("");
    let sub2_lower = sub2.to_ascii_lowercase();
    let joined = seg.join(" ");
    let has_service = joined.contains("{{service}}");
    let has_config = joined.contains("{{config}}");
    let has_path = joined.contains("{{path}}");
    let has_port = joined.contains("{{port}}");
    let has_ref = joined.contains("{{ref}}");
    let svc_label = if has_service { " {{service}}" } else { "" };

    let desc = match tool.as_str() {
        "systemctl" => match sub1_lower.as_str() {
            "status" | "is-active" => format!("查看 systemd 服务{svc_label} 运行状态"),
            "restart" => format!("重启 systemd 服务{svc_label}"),
            "start" => format!("启动 systemd 服务{svc_label}"),
            "stop" => format!("停止 systemd 服务{svc_label}"),
            "reload" => format!("重载 systemd 服务{svc_label} 配置"),
            "enable" => format!("设置 systemd 服务{svc_label} 开机自启"),
            "disable" => format!("关闭 systemd 服务{svc_label} 开机自启"),
            _ => format!("管理 systemd 服务{svc_label}"),
        },
        "journalctl" => format!("查看 systemd 服务{svc_label} 日志"),
        "service" => format!("操作或查询系统服务{svc_label}"),
        "get-service" => format!("查询 Windows 服务{svc_label} 状态"),
        "restart-service" => format!("重启 Windows 服务{svc_label}"),
        "start-service" => format!("启动 Windows 服务{svc_label}"),
        "stop-service" => format!("停止 Windows 服务{svc_label}"),
        "docker" => match sub1_lower.as_str() {
            "ps" => "查看 Docker 容器运行状态".into(),
            "logs" => format!("查看 Docker 容器{svc_label} 日志"),
            "restart" => format!("重启 Docker 容器{svc_label}"),
            "start" => format!("启动 Docker 容器{svc_label}"),
            "stop" => format!("停止 Docker 容器{svc_label}"),
            "rm" => format!("删除 Docker 容器{svc_label}"),
            "inspect" => format!("查看 Docker 容器{svc_label} 详情配置"),
            "stats" => "查看 Docker 容器资源占用".into(),
            "build" => "构建 Docker 镜像".into(),
            "compose" => match sub2_lower.as_str() {
                "up" => format!("启动 Docker Compose 服务{svc_label}"),
                "down" => "停止并清理 Docker Compose 服务栈".into(),
                "restart" => format!("重启 Docker Compose 服务{svc_label}"),
                "logs" => format!("查看 Docker Compose 服务{svc_label} 日志"),
                "ps" => "查看 Docker Compose 服务状态".into(),
                _ => "管理 Docker Compose 服务栈".into(),
            },
            _ => format!("执行 Docker {sub1} 操作").trim().to_string(),
        },
        "docker-compose" => match sub1_lower.as_str() {
            "up" => format!("启动 Docker Compose 服务{svc_label}"),
            "down" => "停止并清理 Docker Compose 服务栈".into(),
            "restart" => format!("重启 Docker Compose 服务{svc_label}"),
            "logs" => format!("查看 Docker Compose 服务{svc_label} 日志"),
            _ => "管理 Docker Compose 服务栈".into(),
        },
        "dotnet" => match sub1_lower.as_str() {
            "build" => match (has_config, has_path) {
                (true, true) => "以 {{config}} 配置构建 .NET 项目（{{path}}）".into(),
                (true, false) => "以 {{config}} 配置构建 .NET 项目".into(),
                (false, true) => "构建 .NET 项目（{{path}}）".into(),
                _ => "构建 .NET 项目".into(),
            },
            "test" => "运行 .NET 自动化测试".into(),
            "publish" => "发布 .NET 构建产物".into(),
            "clean" => "清理 .NET 构建产物".into(),
            _ => format!("执行 dotnet {sub1} 操作").trim().to_string(),
        },
        "cargo" => match sub1_lower.as_str() {
            "build" => {
                if has_config {
                    "使用 {{config}} 配置编译 Rust 项目".into()
                } else {
                    "编译 Rust 工作区".into()
                }
            }
            "test" => "运行 Rust 自动化测试".into(),
            "check" => "检查 Rust 代码编译".into(),
            "clippy" => "运行 Rust Clippy 静态检查".into(),
            "install" => "安装 Rust 工具二进制".into(),
            _ => format!("执行 Cargo {sub1} 操作").trim().to_string(),
        },
        "swift" => match sub1_lower.as_str() {
            "build" => {
                if has_config {
                    "以 {{config}} 配置编译 Swift 项目".into()
                } else {
                    "编译 macOS Swift 项目".into()
                }
            }
            "test" => "运行 macOS Swift 自动化测试".into(),
            _ => format!("执行 Swift {sub1} 操作").trim().to_string(),
        },
        "npm" | "pnpm" | "yarn" => match sub1_lower.as_str() {
            "install" | "ci" => "安装前端依赖".into(),
            "test" => "运行前端自动化测试".into(),
            "build" => "构建前端产物".into(),
            "run" if !sub2.is_empty() => format!("运行前端脚本 {sub2}"),
            _ => format!("执行 {tool} {sub1} 操作").trim().to_string(),
        },
        "git" => match sub1_lower.as_str() {
            "status" => "查看 Git 仓库工作区状态".into(),
            "diff" => "查看 Git 代码变更差异".into(),
            "log" => "查看 Git 提交历史".into(),
            "checkout" | "switch" => {
                if has_ref { "切换 Git 分支/提交 {{ref}}".into() } else { "切换 Git 分支或恢复文件".into() }
            }
            "pull" => "拉取远端 Git 更新".into(),
            "push" => "推送本地 Git 提交到远端".into(),
            "reset" => "重置 Git 提交状态".into(),
            "rebase" => "执行 Git 变基".into(),
            "merge" => "合并 Git 分支".into(),
            _ => format!("执行 Git {sub1} 操作").trim().to_string(),
        },
        "nvidia-smi" => "查询 GPU 负载、显存与温度".into(),
        "df" => "检查磁盘空间占用".into(),
        "du" => "统计目录磁盘体积占用".into(),
        "free" => "查看系统内存使用情况".into(),
        "ps" | "top" | "htop" => "查看系统进程与资源占用".into(),
        "ss" | "netstat" | "lsof" => "检查主机监听端口与网络连接".into(),
        "curl" | "wget" => {
            if has_port {
                "探测端口 {{port}} HTTP 接口状态".into()
            } else {
                "请求 HTTP 接口并检查响应".into()
            }
        }
        "cmake" | "make" | "msbuild" => "执行项目编译构建".into(),
        "apt" | "apt-get" | "yum" | "dnf" | "brew" | "pip" | "pip3" => {
            format!("使用 {tool} 管理软件包（{sub1}）").replace("（）", "")
        }
        "rm" | "remove-item" => {
            if has_path { "删除指定目录或文件 {{path}}".into() } else { "删除目标文件或目录".into() }
        }
        _ => {
            let ws_prefix = clean_workspace_label(workspace)
                .map(|w| format!("在 {w} "))
                .unwrap_or_default();
            if sub1.is_empty() || sub1.starts_with("{{") {
                format!("{ws_prefix}执行 {tool} 命令")
            } else {
                format!("{ws_prefix}执行 {tool} {sub1}")
            }
        }
    };

    Some(desc)
}

fn first_non_flag<'a>(args: &'a [&'a str]) -> Option<&'a str> {
    nth_non_flag(args, 0)
}

fn nth_non_flag<'a>(args: &'a [&'a str], target_idx: usize) -> Option<&'a str> {
    let mut seen = 0usize;
    for a in args {
        if a.starts_with('-') || a.is_empty() {
            continue;
        }
        if seen == target_idx {
            return Some(*a);
        }
        seen += 1;
    }
    None
}

fn clean_workspace_label(workspace: Option<&str>) -> Option<String> {
    let ws = workspace?.trim();
    if ws.is_empty() || ws == "-" {
        return None;
    }
    let label = ws.rsplit(['/', '\\']).find(|s| !s.is_empty()).unwrap_or(ws);
    Some(label.chars().take(32).collect())
}
