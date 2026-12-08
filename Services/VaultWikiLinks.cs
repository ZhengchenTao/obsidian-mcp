using System.Text.RegularExpressions;

namespace ObsidianMcp.Services;

internal sealed class VaultWikiLinks
{
    private static readonly Regex Links = new(
        @"(?ms)^ {0,3}(?<fence>\x60{3,}|~{3,})[^\r\n]*\r?\n.*?(?:^ {0,3}\k<fence>[\x60~]*[ \t]*\r?$|\z)" +
        @"|(?<ticks>\x60+)[^\r\n]*?\k<ticks>(?!\x60)|<!--.*?(?:-->|\z)" +
        @"|(?<!\\)\[\[(?<target>[^\r\n\[\]#|]+)(?<suffix>[#|][^\r\n\]]*)?\]\]",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private readonly string _root;
    private readonly Dictionary<string, string?> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _suffix = new(StringComparer.OrdinalIgnoreCase);

    public VaultWikiLinks(string root, IEnumerable<string> entries)
    {
        _root = root;
        foreach (var absolute in entries)
        {
            var path = Relative(absolute);
            Add(_exact, path, absolute);
            AddSuffixes(path, absolute);
        }
    }

    public string Rewrite(string content, string note, Func<string, string> movedPath)
    {
        return Links.Replace(content, match =>
        {
            var target = match.Groups["target"];
            if (!target.Success) return match.Value;

            var reference = target.Value.Trim();
            if (reference.Length == 0) return match.Value;
            var path = reference.Replace('\\', '/');
            var relative = path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith("../", StringComparison.Ordinal);
            var rooted = path.StartsWith('/');
            var original = relative
                ? RelativeTarget(note, path)
                : Find(_exact, path.TrimStart('/')) ?? (rooted ? null : Find(_suffix, path));
            if (original is null) return match.Value;

            var destination = movedPath(original);
            if (destination == original && (!relative || movedPath(note) == note)) return match.Value;

            var updated = relative
                ? Path.GetRelativePath(Path.GetDirectoryName(movedPath(note))!, destination).Replace('\\', '/')
                : Relative(destination);
            if (!reference.EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(original) && updated.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                updated = updated[..^3];
            if (rooted) updated = "/" + updated;
            if (relative && !updated.StartsWith("../", StringComparison.Ordinal)) updated = "./" + updated;

            var padding = target.Value.Length - target.Value.TrimStart().Length;
            var trailing = target.Value.Length - target.Value.TrimEnd().Length;
            return "[[" + target.Value[..padding] + updated +
                target.Value[(target.Value.Length - trailing)..] + match.Groups["suffix"].Value + "]]";
        });
    }

    private string? RelativeTarget(string note, string path)
    {
        try
        {
            var absolute = Path.GetFullPath(path, Path.GetDirectoryName(note)!);
            return Find(_exact, Relative(absolute));
        }
        catch (ArgumentException) { return null; }
    }

    private string Relative(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');

    private void AddSuffixes(string path, string absolute)
    {
        var offset = 0;
        while (true)
        {
            Add(_suffix, path[offset..], absolute);
            var slash = path.IndexOf('/', offset);
            if (slash < 0) return;
            offset = slash + 1;
        }
    }

    private static string? Find(Dictionary<string, string?> index, string path)
    {
        if (index.TryGetValue(path, out var exact)) return exact;
        return index.GetValueOrDefault(path + ".md");
    }

    private static void Add(Dictionary<string, string?> index, string key, string absolute)
    {
        if (!index.TryAdd(key, absolute))
            index[key] = null;
    }
}
