using Portico.Windows.Models;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public enum QuickJumpAction
{
    Terminal,
    Detail,
    Files,
    Command
}

public sealed record QuickJumpResult(
    HostItem? Host,
    QuickJumpAction Action,
    string? CommandId)
{
    public bool OpenTerminal => Action == QuickJumpAction.Terminal;
}

public sealed record PaletteCommand(
    string Id,
    string Title,
    string Category,
    WpfUi.SymbolRegular Icon,
    string Keywords,
    bool IsDanger = false);

/// <summary>
/// Command palette catalog and fuzzy matchers for <see cref="QuickJumpContent"/>.
/// </summary>
public static class QuickJumpPaletteCatalog
{
    public static readonly IReadOnlyList<PaletteCommand> GlobalCommands =
    [
        new("nav:fleet", "切换到主机状态", "导航", WpfUi.SymbolRegular.Grid20, "fleet status hosts overview 主机 状态 概览 列表 卡片"),
        new("nav:terminal", "切换到终端工作区", "导航", WpfUi.SymbolRegular.WindowConsole20, "terminal ssh shell console 终端 命令行 工作区"),
        new("nav:files", "切换到文件 SFTP", "导航", WpfUi.SymbolRegular.Folder20, "files sftp upload download 文件 传输 目录"),
        new("nav:containers", "切换到 Docker 容器", "导航", WpfUi.SymbolRegular.Box20, "docker containers podman 容器 镜像"),
        new("nav:tunnels", "切换到端口转发", "导航", WpfUi.SymbolRegular.Globe20, "tunnels port forward socks5 proxy 端口 转发 隧道 代理"),
        new("nav:commands", "切换到指令编排", "导航", WpfUi.SymbolRegular.Code20, "commands playbook atomic scripts 指令 编排 命令 脚本"),
        new("nav:ai", "切换到 AI 接入中心", "导航", WpfUi.SymbolRegular.Sparkle20, "ai mcp agent approval jit 接入 审批 智能体"),
        new("nav:vault", "切换到密钥库 Vault", "导航", WpfUi.SymbolRegular.LockClosed20, "vault keys secrets password dpapi 密钥 密钥库 凭证 密码"),
        new("nav:settings", "切换到系统设置", "导航", WpfUi.SymbolRegular.Settings20, "settings preferences config telemetry 设置 偏好 配置"),
        new("action:add_host", "新增主机", "操作", WpfUi.SymbolRegular.Add20, "add new host server create 新增 添加 新建 主机"),
        new("action:import_ssh", "导入 SSH Config", "操作", WpfUi.SymbolRegular.Document20, "import ssh config ~/.ssh/config 导入 配置"),
        new("action:import_1password", "从 1Password 导入 SSH 密钥", "操作", WpfUi.SymbolRegular.Key20, "1password onepassword op import ssh key 导入 密钥"),
        new("action:toggle_theme", "切换浅色 / 深色模式", "外观", WpfUi.SymbolRegular.WeatherMoon20, "theme dark light mode appearance 主题 浅色 深色 夜间 亮色"),
        new("action:refresh", "立即刷新全部主机状态", "操作", WpfUi.SymbolRegular.ArrowClockwise20, "refresh probe reload sync 刷新 探测 状态 同步"),
        new("action:revoke_all_jit", "急停：撤销全部 AI 临时免审 (JIT)", "安全", WpfUi.SymbolRegular.ShieldError20, "revoke jit emergency stop kill switch 急停 撤销 免审 安全 暂停 ai", IsDanger: true)
    ];

    public static bool MatchesHost(HostItem h, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            bool tokenMatched = DisplayFormatters.HostMatchesQuery(h, token)
                || HostTierHelper.ShortBadge(h.EffectiveTier).Contains(token, StringComparison.OrdinalIgnoreCase)
                || HostTierHelper.DisplayName(h.EffectiveTier).Contains(token, StringComparison.OrdinalIgnoreCase)
                || (h.EffectiveTransportMode.IsBastionShell
                    && "堡垒机 bastion".Contains(token, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(h.Profile.Purpose)
                    && h.Profile.Purpose.Contains(token, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(h.Profile.Hardware)
                    && h.Profile.Hardware.Contains(token, StringComparison.OrdinalIgnoreCase));

            if (!tokenMatched)
                return false;
        }
        return true;
    }

    public static bool MatchesCommand(PaletteCommand cmd, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        string haystack = $"{cmd.Title} {cmd.Category} {cmd.Id} {cmd.Keywords}";
        foreach (string token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
