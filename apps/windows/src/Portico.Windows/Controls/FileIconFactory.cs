using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Models;

namespace Portico.Windows.Controls;

/// <summary>
/// JetBrains IDEA / macOS Portico semantic file-type vector icon resolver (pure WPF Geometry, zero font blur).
/// </summary>
public static class FileIconFactory
{
    public sealed record FileTypeSpec(string IconKind, Color Tint, string? BadgeText, string KindLabel, bool Filled = false);

    public static FileTypeSpec Resolve(RemoteFileEntry entry)
    {
        if (entry.IsDir)
            return new("FolderFill", Color.FromRgb(105, 168, 238), null, "文件夹", Filled: true);

        string name = entry.Name.ToLowerInvariant();
        string ext = Path.GetExtension(name).TrimStart('.');

        if (name == "dockerfile" || name.StartsWith("dockerfile.") || name.StartsWith("docker-compose") || name is "compose.yml" or "compose.yaml")
            return new("Box", Color.FromRgb(64, 162, 242), "DOCKER", "Docker 配置");
        if (name is "makefile" or "cmakelists.txt" or "justfile" or "caddyfile")
            return new("Sliders", Color.FromRgb(138, 152, 174), "CFG", "构建 / 服务配置");
        if (name == ".env" || name.StartsWith(".env."))
            return new("Key", Color.FromRgb(226, 174, 56), "ENV", "环境变量");

        return ext switch
        {
            "rs" => new("Code", Color.FromRgb(226, 120, 72), "RS", "Rust 源码"),
            "cs" or "xaml" or "csproj" => new("Code", Color.FromRgb(118, 114, 232), ext.ToUpperInvariant(), ".NET / WPF"),
            "swift" => new("Code", Color.FromRgb(240, 108, 68), "SWIFT", "Swift 源码"),
            "py" or "pyi" => new("Code", Color.FromRgb(86, 162, 234), "PY", "Python 脚本"),
            "ts" or "tsx" => new("Code", Color.FromRgb(76, 152, 240), ext.ToUpperInvariant(), "TypeScript"),
            "js" or "jsx" or "mjs" => new("Code", Color.FromRgb(235, 190, 56), ext.ToUpperInvariant(), "JavaScript"),
            "go" => new("Code", Color.FromRgb(68, 192, 218), "GO", "Go 源码"),
            "sh" or "bash" or "zsh" or "ps1" => new("Terminal", Color.FromRgb(72, 194, 118), ext.ToUpperInvariant(), "Shell 脚本"),
            "json" or "jsonc" or "jsonl" => new("Code", Color.FromRgb(226, 178, 64), "JSON", "JSON 数据"),
            "yml" or "yaml" => new("List", Color.FromRgb(224, 104, 142), "YAML", "YAML 配置"),
            "toml" or "ini" or "conf" or "cfg" or "service" => new("Sliders", Color.FromRgb(144, 160, 184), ext.ToUpperInvariant(), "配置文件"),
            "md" or "mdx" or "txt" => new("FileText", Color.FromRgb(96, 176, 242), ext.ToUpperInvariant(), "文档"),
            "log" or "out" or "err" => new("FileText", Color.FromRgb(148, 156, 170), "LOG", "日志文件"),
            "sql" or "db" or "sqlite" or "sqlite3" => new("Database", Color.FromRgb(88, 166, 238), "SQL", "数据库"),
            "png" or "jpg" or "jpeg" or "gif" or "webp" or "svg" or "ico" => new("Image", Color.FromRgb(68, 192, 180), ext.ToUpperInvariant(), "图片"),
            "gz" or "tgz" or "zip" or "tar" or "xz" or "7z" or "zst" or "deb" or "rpm" => new("Archive", Color.FromRgb(212, 154, 78), ext.ToUpperInvariant(), "压缩包"),
            "pem" or "key" or "pub" or "crt" => new("Key", Color.FromRgb(230, 178, 66), ext.ToUpperInvariant(), "证书 / 密钥"),
            "onnx" or "pt" or "pth" or "safetensors" or "gguf" or "bin" => new("Cpu", Color.FromRgb(176, 126, 238), ext.ToUpperInvariant(), "模型 / 二进制"),
            _ => new("File", Color.FromRgb(136, 145, 160), string.IsNullOrEmpty(ext) ? null : ext.ToUpperInvariant()[..Math.Min(5, ext.Length)], string.IsNullOrEmpty(ext) ? "文件" : $"{ext.ToUpperInvariant()} 文件")
        };
    }

    public static UIElement CreateRowIcon(RemoteFileEntry entry, double size = 15)
    {
        var spec = Resolve(entry);
        return CrispIcon.Create(spec.IconKind, size, new SolidColorBrush(spec.Tint), stroke: 1.75, filled: spec.Filled);
    }

    public static UIElement CreateLargeTileIcon(RemoteFileEntry entry, double size = 44)
    {
        var spec = Resolve(entry);
        var grid = new Grid { Width = size + 6, Height = size + 4 };
        var box = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.24),
            Background = new SolidColorBrush(Color.FromArgb(30, spec.Tint.R, spec.Tint.G, spec.Tint.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, spec.Tint.R, spec.Tint.G, spec.Tint.B)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = CrispIcon.Create(spec.IconKind, size * 0.48, new SolidColorBrush(spec.Tint), stroke: 1.85, filled: spec.Filled)
        };
        grid.Children.Add(box);

        if (!string.IsNullOrEmpty(spec.BadgeText))
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 1, 4, 1),
                Background = new SolidColorBrush(Color.FromArgb(230, spec.Tint.R, spec.Tint.G, spec.Tint.B)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = new TextBlock
                {
                    Text = spec.BadgeText,
                    FontSize = 8,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White
                }
            };
            grid.Children.Add(badge);
        }

        return grid;
    }
}
