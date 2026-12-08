using System.ComponentModel;
using ModelContextProtocol.Server;
using ObsidianMcp.Auth;
using ObsidianMcp.Services;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace ObsidianMcp.Tools;

[McpServerToolType]
public class ListVaultTreeTool(VaultPathResolver resolver, IHttpContextAccessor http)
{
    [McpServerTool]
    [Description(
        "Return a depth-limited directory tree of the entire Obsidian vault as JSON. " +
        "Use this first when you need an overview of the vault structure. " +
        "Each node has { name, type (file|directory), children? }. " +
        "Use include_meta to add sizeBytes, modifiedAt, and available YAML status and updated fields to file nodes. " +
        "Hidden directories (.obsidian, .trash, .git) and any path in Vault__Blacklist are excluded. " +
        "Prefer this over multiple list_files calls when you need the big picture.")]
    public object ListVaultTree(
        [Description("Maximum depth to traverse (default 3). Root is depth 0.")] int depth = 3,
        [Description("Include file size, UTC modification time and available frontmatter fields.")] bool include_meta = false)
    {
        ToolScopeGuard.EnsureScope(http, ScopePolicies.ReadObsidian);

        if (depth < 0) depth = 0;
        if (depth > 10) depth = 10; // 防止超大 vault 超时

        var root = resolver.VaultRoot;
        return BuildNode(root, root, depth, include_meta);
    }

    private object BuildNode(string path, string root, int remainingDepth, bool includeMeta)
    {
        var name = path == root ? "/" : Path.GetFileName(path);

        if (File.Exists(path))
        {
            return includeMeta ? FileNode(path, name) : new { name, type = "file" };
        }

        if (!Directory.Exists(path))
            return new { name, type = "unknown" };

        if (remainingDepth == 0)
            return new { name, type = "directory" };

        // 枚举子项，排序：目录先、文件后，各自按名字排序
        List<object> children = [];

        try
        {
            var entries = Directory.GetFileSystemEntries(path)
                .Where(entry => !Path.GetFileName(entry).StartsWith('.') && resolver.CanAccess(entry))
                .OrderBy(e => File.Exists(e) ? 1 : 0)
                .ThenBy(e => Path.GetFileName(e), StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
                children.Add(BuildNode(entry, root, remainingDepth - 1, includeMeta));
        }
        catch (UnauthorizedAccessException)
        {
            // 无权限目录跳过
        }

        return new { name, type = "directory", children };
    }

    private static Dictionary<string, object> FileNode(string path, string name)
    {
        var file = new FileInfo(path);
        var node = new Dictionary<string, object>
        {
            ["name"] = name,
            ["type"] = "file",
            ["sizeBytes"] = file.Length,
            ["modifiedAt"] = file.LastWriteTimeUtc.ToString("O"),
        };

        if (!Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase))
            return node;

        try
        {
            using var reader = File.OpenText(path);
            if (reader.ReadLine()?.TrimEnd() != "---")
                return node;

            var header = new StringBuilder();
            string? line;
            while ((line = reader.ReadLine()) is not null && line.TrimEnd() is not ("---" or "..."))
                header.AppendLine(line);
            if (line is null)
                return node;

            var yaml = new YamlStream();
            yaml.Load(new StringReader(header.ToString()));
            if (yaml.Documents.FirstOrDefault()?.RootNode is YamlMappingNode mapping)
            {
                foreach (var key in new[] { "status", "updated" })
                {
                    if (mapping.Children.TryGetValue(new YamlScalarNode(key), out var value)
                        && value is YamlScalarNode { Value: not null } scalar)
                        node[key] = scalar.Value;
                }
            }
        }
        catch (YamlException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return node;
    }
}
