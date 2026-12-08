using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;
using ObsidianMcp.Auth;
using ObsidianMcp.Services;

namespace ObsidianMcp.Tools;

[McpServerToolType]
public class VaultMutationTools(VaultPathResolver resolver, AuditLogger audit, IHttpContextAccessor http)
{
    [McpServerTool]
    [Description("Atomically replace text in an existing UTF-8 vault file. Requires write:obsidian.")]
    public Task<object> PatchFile(
        [Description("Vault-relative file path.")] string path,
        [Description("Exact, nonempty text to find.")] string old_text,
        [Description("Replacement text. Pass an empty string to remove the match.")] string new_text,
        [Description("Replace all matches. By default exactly one match is required.")] bool replace_all = false,
        CancellationToken ct = default) =>
        WriteAsync("patch_file", path, async () =>
        {
            if (string.IsNullOrEmpty(old_text))
                throw new ArgumentException("old_text must be nonempty.", nameof(old_text));
            ArgumentNullException.ThrowIfNull(new_text);

            var absolute = resolver.Resolve(path);
            var original = await VaultText.ReadAsync(absolute, ct);
            var matches = 0;
            var position = 0;
            while ((position = original.Content.IndexOf(old_text, position, StringComparison.Ordinal)) >= 0)
            {
                matches++;
                if (!replace_all && matches > 1)
                    throw new InvalidOperationException("old_text matched multiple times. Set replace_all=true or supply a unique match.");
                position += replace_all ? old_text.Length : 1;
            }

            if (matches == 0)
                throw new InvalidOperationException("old_text matched zero times.");
            if (old_text != new_text)
                await original.ReplaceAsync(absolute, original.Content.Replace(old_text, new_text, StringComparison.Ordinal), ct);
            return new { ok = true, replacements = matches };
        }, ct);

    [McpServerTool]
    [Description("Move or rename a vault file or directory. The destination parent must exist. Requires write:obsidian.")]
    public Task<object> MovePath(
        [Description("Vault-relative source path.")] string source,
        [Description("Vault-relative destination path, which must be free.")] string destination,
        [Description("Update Obsidian Wiki links to moved paths in accessible Markdown notes.")] bool update_wikilinks = false,
        CancellationToken ct = default) =>
        WriteAsync("move_path", $"{source} -> {destination}", async () =>
        {
            var from = ResolveMutationPath(source);
            var to = ResolveMutationPath(destination);
            if (Exists(to))
                throw new IOException($"Destination already exists: {destination}");
            if (to.StartsWith(from + Path.DirectorySeparatorChar, VaultPathResolver.PathComparison))
                throw new IOException("The destination cannot be inside the source.");

            var isDirectory = ValidateSource(from, recursive: true);
            var edits = update_wikilinks ? await FindLinkEditsAsync(from, to, ct) : [];
            ct.ThrowIfCancellationRequested();

            Move(from, to, isDirectory);
            await ApplyLinkEditsAsync(edits, from, to, isDirectory);
            return new { ok = true, updatedFiles = edits.Count };
        }, ct);

    [McpServerTool]
    [Description("Move a file or directory to the vault's .trash and return its recovery path. Requires write:obsidian.")]
    public Task<object> DeletePath(
        [Description("Vault-relative file or directory path.")] string path,
        [Description("Allow moving a nonempty directory to the trash.")] bool recursive = false,
        CancellationToken ct = default) =>
        WriteAsync("delete_path", path, () =>
        {
            var from = ResolveMutationPath(path);
            var isDirectory = ValidateSource(from, recursive);
            var relative = Path.GetRelativePath(resolver.VaultRoot, from);
            var timestamp = DateTime.UtcNow;
            string trashSlot;
            do
            {
                var slot = timestamp.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                trashSlot = Path.Combine(resolver.VaultRoot, ".trash", slot);
                resolver.RejectSymlink(trashSlot, ".trash");
                timestamp = timestamp.AddSeconds(1);
            }
            while (Exists(trashSlot));

            ct.ThrowIfCancellationRequested();
            var trashPath = Path.Combine(trashSlot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(trashPath)!);
            Move(from, trashPath, isDirectory);
            return Task.FromResult<object>(new
            {
                ok = true,
                trashPath = Path.GetRelativePath(resolver.VaultRoot, trashPath).Replace('\\', '/'),
            });
        }, ct);

    private async Task<object> WriteAsync(string tool, string path, Func<Task<object>> action, CancellationToken ct)
    {
        ToolScopeGuard.EnsureScope(http, ScopePolicies.WriteObsidian);
        var user = http.HttpContext?.User;
        var subject = user?.FindFirst("sub")?.Value ?? "unknown";
        var clientId = user?.FindFirst("client_id")?.Value ?? "unknown";

        await resolver.WriteGate.WaitAsync(ct);
        try
        {
            var result = await action();
            audit.LogWrite(subject, clientId, tool, path, 0, ok: true);
            return result;
        }
        catch (Exception ex)
        {
            audit.LogWrite(subject, clientId, tool, path, 0, ok: false, error: ex.Message);
            throw;
        }
        finally
        {
            resolver.WriteGate.Release();
        }
    }

    private string ResolveMutationPath(string path)
    {
        var absolute = resolver.Resolve(path);
        if (absolute.Equals(resolver.VaultRoot, VaultPathResolver.PathComparison))
            throw new UnauthorizedAccessException("The vault root cannot be moved or deleted.");
        return absolute;
    }

    private bool ValidateSource(string path, bool recursive)
    {
        if (File.Exists(path)) return false;
        if (!Directory.Exists(path)) throw new FileNotFoundException("Source path does not exist.");
        if (!recursive && Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException("Directory is not empty. Set recursive=true to move it to the trash.");
        foreach (var _ in Walk(path, strict: true)) { }
        return true;
    }

    private IEnumerable<string> Walk(string directory, bool strict)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (!resolver.CanAccess(entry))
            {
                if (strict)
                    throw new UnauthorizedAccessException("The directory contains a protected or symbolic-link path.");
                continue;
            }
            yield return entry;
            if (Directory.Exists(entry))
            {
                foreach (var child in Walk(entry, strict))
                    yield return child;
            }
        }
    }

    private async Task<List<LinkEdit>> FindLinkEditsAsync(string from, string to, CancellationToken ct)
    {
        var paths = Walk(resolver.VaultRoot, strict: false).ToArray();
        var wikilinks = new VaultWikiLinks(resolver.VaultRoot, paths);
        var edits = new List<LinkEdit>();
        string MovedPath(string path) => path.Equals(from, VaultPathResolver.PathComparison)
            || path.StartsWith(from + Path.DirectorySeparatorChar, VaultPathResolver.PathComparison)
            ? to + path[from.Length..] : path;

        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (!Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                continue;
            var before = await VaultText.ReadAsync(path, ct);
            var after = wikilinks.Rewrite(before.Content, path, MovedPath);
            if (after != before.Content)
                edits.Add(new LinkEdit(MovedPath(path), before, after));
        }
        return edits;
    }

    private async Task ApplyLinkEditsAsync(List<LinkEdit> edits, string from, string to, bool isDirectory)
    {
        var applied = new Stack<LinkEdit>();
        try
        {
            foreach (var edit in edits)
            {
                resolver.Resolve(Path.GetRelativePath(resolver.VaultRoot, edit.Path));
                await edit.Before.ReplaceAsync(edit.Path, edit.After, CancellationToken.None);
                applied.Push(edit);
            }
        }
        catch (Exception failure)
        {
            var rollbackErrors = new List<Exception>();
            foreach (var edit in applied)
            {
                try
                {
                    resolver.Resolve(Path.GetRelativePath(resolver.VaultRoot, edit.Path));
                    var updated = edit.Before with { Content = edit.After };
                    await updated.ReplaceAsync(edit.Path, edit.Before.Content, CancellationToken.None);
                }
                catch (Exception error) { rollbackErrors.Add(error); }
            }
            try
            {
                resolver.Resolve(Path.GetRelativePath(resolver.VaultRoot, from));
                resolver.Resolve(Path.GetRelativePath(resolver.VaultRoot, to));
                Move(to, from, isDirectory);
            }
            catch (Exception error) { rollbackErrors.Add(error); }
            if (rollbackErrors.Count > 0)
                throw new AggregateException("Wiki link update failed and the move could not be fully rolled back.",
                    new[] { failure }.Concat(rollbackErrors));
            throw;
        }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void Move(string from, string to, bool isDirectory)
    {
        if (isDirectory) Directory.Move(from, to);
        else File.Move(from, to);
    }

    private sealed record LinkEdit(string Path, VaultText Before, string After);
}
