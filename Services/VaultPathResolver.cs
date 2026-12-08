using ObsidianMcp.Config;
using Microsoft.Extensions.Options;

namespace ObsidianMcp.Services;

/// <summary>
/// Vault 路径安全守卫（chroot 语义）。
///
/// 职责：
///   - 把相对路径拼接到 VaultRoot，防止路径穿越（../）
///   - 拒绝绝对路径输入
///   - 拒绝命中黑名单的路径段
///
/// 线程安全，注册为 Singleton。
/// </summary>
public class VaultPathResolver
{
    // hardcode 黑名单路径段（任意路径段命中即拒）。
    // 这几个是 Obsidian / Git 的内部目录，访问它们既无意义也容易踩坑（例如读取 .obsidian
    // 配置可能泄露插件 secret）。用户可通过 Vault__Blacklist__N 追加自己的敏感目录。
    private static readonly HashSet<string> HardcodeBlacklist =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".obsidian",
            ".trash",
            ".git",
        };

    private readonly string _root;
    private readonly string _rootPrefix;
    private readonly HashSet<string> _blacklist;

    internal static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal SemaphoreSlim WriteGate { get; } = new(1, 1);

    public VaultPathResolver(IOptions<VaultOptions> opts)
    {
        var o = opts.Value;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(o.Root));
        _rootPrefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;

        // 合并 hardcode + env 配置的黑名单，去重
        _blacklist = new HashSet<string>(HardcodeBlacklist, StringComparer.OrdinalIgnoreCase);
        foreach (var b in o.Blacklist)
            if (!string.IsNullOrWhiteSpace(b))
                _blacklist.Add(b.Trim());
    }

    /// <summary>返回 vault 根目录的绝对路径（规范化后）。</summary>
    public string VaultRoot => _root;

    /// <summary>
    /// 将相对路径解析为 vault 内的绝对路径。
    ///
    /// 可能抛出：
    ///   UnauthorizedAccessException — 路径穿越、绝对路径、命中黑名单、目标是 symlink
    ///   ArgumentException — relativePath 为空
    /// </summary>
    public string Resolve(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("路径不能为空。", nameof(relativePath));

        var normalizedRel = relativePath.Replace('\\', '/');
        if (Path.IsPathRooted(normalizedRel) ||
            (normalizedRel.Length >= 2 && char.IsAsciiLetter(normalizedRel[0]) && normalizedRel[1] == ':'))
            throw new UnauthorizedAccessException(
                $"拒绝绝对路径输入：{relativePath}");

        var segments = normalizedRel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Contains(".."))
            throw new UnauthorizedAccessException($"路径穿越 vault 根目录：{relativePath}");
        if (OperatingSystem.IsWindows() && segments.Any(segment => segment != "." &&
            (segment.EndsWith('.') || segment.EndsWith(' ') || segment.Contains(':'))))
            throw new UnauthorizedAccessException($"拒绝非规范路径：{relativePath}");

        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(_root, normalizedRel)));

        // 确认解析后的路径仍在 vault root 内
        if (!IsUnderRoot(target))
            throw new UnauthorizedAccessException(
                $"路径穿越 vault 根目录：{relativePath}");

        // 逐段检查黑名单
        foreach (var segment in segments)
        {
            if (_blacklist.Contains(segment))
                throw new UnauthorizedAccessException($"路径命中黑名单段 '{segment}'：{relativePath}");
        }

        // 拒绝 symlink（无论指向 vault 内外，统一禁；vault 真实内容应是普通文件 / 目录）。
        // 这是兜底防线：万一 WebDAV / 操作失误把 symlink 落到 vault 里，避免 Tool 跟随到容器外。
        RejectSymlink(target, relativePath);

        return target;
    }

    /// <summary>
    /// 检查路径自身（以及任一父级路径段）是否是 symlink。是 → 拒绝。
    /// 防御链外文件 leak（例如有人在 vault 里建一个指向 /etc/passwd 的软链）。
    /// </summary>
    internal void RejectSymlink(string absPath, string original)
    {
        // 从 absPath 一直向上检查到 _root（不含 root 本体；root 是已知信任的挂载点）
        var current = absPath;
        while (current != null && current.Length > _root.Length)
        {
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new UnauthorizedAccessException($"拒绝 symlink 路径：{original}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            var parent = Path.GetDirectoryName(current);
            if (parent == null || parent == current) break;
            current = parent;
        }
    }

    /// <summary>检查绝对路径是否在 vault root 下（含等于 root）。</summary>
    private bool IsUnderRoot(string absPath)
    {
        return absPath.Equals(_root, PathComparison) || absPath.StartsWith(_rootPrefix, PathComparison);
    }

    internal bool CanAccess(string absolutePath)
    {
        try
        {
            return Resolve(Path.GetRelativePath(_root, absolutePath)).Equals(absolutePath, PathComparison);
        }
        catch (UnauthorizedAccessException) { return false; }
    }
}
