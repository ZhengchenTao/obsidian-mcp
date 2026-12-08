using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using ObsidianMcp.Config;
using ObsidianMcp.Services;
using ObsidianMcp.Tools;

namespace ObsidianMcp.Tests;

public class VaultMutationToolsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vault-mutations-").FullName;
    private readonly string _logs = Directory.CreateTempSubdirectory("vault-audit-").FullName;
    private readonly HttpContextAccessor _http = new() { HttpContext = new DefaultHttpContext() };
    private readonly VaultMutationTools _tools;
    private readonly ListVaultTreeTool _tree;

    public VaultMutationToolsTests()
    {
        var resolver = new VaultPathResolver(Options.Create(new VaultOptions
        {
            Root = _root,
            Blacklist = ["private"],
        }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["AuditLog:Directory"] = _logs }).Build();
        Scope("read:obsidian write:obsidian");
        _tools = new VaultMutationTools(resolver, new AuditLogger(config), _http);
        _tree = new ListVaultTreeTool(resolver, _http);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PatchReplacesLiteralTextAndPreservesUtf8AndLineEndings(bool bom)
    {
        var path = Write("Notes/Title.md", "第一行\r\n旧文字\r\n第三行\n", bom);
        var result = Json(await _tools.PatchFile("Notes/Title.md", "旧文字", "新文字"));

        Assert.Equal(1, result.GetProperty("replacements").GetInt32());
        Assert.Equal("第一行\r\n新文字\r\n第三行\n", File.ReadAllText(path));
        Assert.Equal(bom, File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public async Task PatchRejectsMissingAndNonuniqueTextBeforeWriting()
    {
        var path = Write("note.md", "one one");
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => _tools.PatchFile("note.md", "two", "other"));
        var multiple = await Assert.ThrowsAsync<InvalidOperationException>(() => _tools.PatchFile("note.md", "one", "other"));
        Assert.Contains("zero times", missing.Message);
        Assert.Contains("multiple times", multiple.Message);
        Assert.Equal("one one", File.ReadAllText(path));

        var result = Json(await _tools.PatchFile("note.md", "one", "", replace_all: true));
        Assert.Equal(2, result.GetProperty("replacements").GetInt32());
        Assert.Equal(" ", File.ReadAllText(path));
    }

    [Fact]
    public async Task MoveFileLeavesLinksAloneByDefaultAndPreservesExistingDestination()
    {
        var from = Write("Notes/Old.md", "content");
        var reference = Write("reference.md", "[[Notes/Old]]");
        var existing = Write("Notes/Exists.md", "other");
        await Assert.ThrowsAsync<IOException>(() => _tools.MovePath("Notes/Old.md", "Notes/Exists.md"));
        Assert.Equal("content", File.ReadAllText(from));
        Assert.Equal("other", File.ReadAllText(existing));
        var result = Json(await _tools.MovePath("Notes/Old.md", "Notes/New.md"));
        Assert.Equal(0, result.GetProperty("updatedFiles").GetInt32());
        Assert.False(File.Exists(from));
        Assert.Equal("content", File.ReadAllText(Absolute("Notes/New.md")));
        Assert.Equal("[[Notes/Old]]", File.ReadAllText(reference));
    }

    [Fact]
    public async Task MoveDirectoryUpdatesIdentifiableLinksAndPreservesAliasesAnchorsAndEmbeds()
    {
        var old = Write("Old/sub/Note.md", "[[./Sibling#Heading]] [[../Note]]");
        Write("Old/sub/Sibling.md", "");
        Write("Old/Note.md", "");
        Write("Old/diagram.png", "");
        var root = Write("Index.md", "[[Old/sub/Note.md#Heading|My label]] ![[Old/diagram.png]] [[Sibling]] [[Note]]\r\n" +
            "~~~\r\n[[Old/sub/Note]]\r\n~~~\r\n" + "\x60[[Old/sub/Note]]\x60 <!-- [[Old/sub/Note]] -->", bom: true);
        var child = Write("Else/Links.md", "[[../Old/sub/Note#^block]] [[/Old/Note]]");
        var locked = Write("private/secret.md", "[[Old/Note]]");

        var result = Json(await _tools.MovePath("Old", "Renamed", update_wikilinks: true));

        Assert.Equal(2, result.GetProperty("updatedFiles").GetInt32());
        Assert.False(File.Exists(old));
        Assert.Equal("[[./Sibling#Heading]] [[../Note]]", File.ReadAllText(Absolute("Renamed/sub/Note.md")));
        Assert.Equal("[[Renamed/sub/Note.md#Heading|My label]] ![[Renamed/diagram.png]] [[Renamed/sub/Sibling]] [[Note]]\r\n" +
            "~~~\r\n[[Old/sub/Note]]\r\n~~~\r\n" + "\x60[[Old/sub/Note]]\x60 <!-- [[Old/sub/Note]] -->", File.ReadAllText(root));
        Assert.Equal("[[../Renamed/sub/Note#^block]] [[/Renamed/Note]]", File.ReadAllText(child));
        Assert.Equal("[[Old/Note]]", File.ReadAllText(locked));
        Assert.True(File.ReadAllBytes(root).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
    }

    [Fact]
    public async Task MovingANotePreservesRelativeLinksToOtherNotes()
    {
        Write("Old/Note.md", "[[./Sibling|label]]");
        Write("Old/Sibling.md", "");
        Directory.CreateDirectory(Absolute("Destination"));

        var result = Json(await _tools.MovePath("Old/Note.md", "Destination/Note.md", update_wikilinks: true));

        Assert.Equal(1, result.GetProperty("updatedFiles").GetInt32());
        Assert.Equal("[[../Old/Sibling|label]]", File.ReadAllText(Absolute("Destination/Note.md")));
    }

    [Fact]
    public async Task DeleteMovesDirectoryToTrashAndCanRecoverIt()
    {
        var from = Write("Notes/Nested/keep.md", "keep me");
        await Assert.ThrowsAsync<IOException>(() => _tools.DeletePath("Notes"));
        Assert.True(File.Exists(from));
        Assert.False(Directory.Exists(Absolute(".trash")));

        var result = Json(await _tools.DeletePath("Notes", recursive: true));
        var recovery = result.GetProperty("trashPath").GetString()!;
        Assert.Matches(@"^\.trash/\d{8}-\d{6}/Notes$", recovery);
        Assert.False(File.Exists(from));
        Assert.Equal("keep me", File.ReadAllText(Absolute(recovery + "/Nested/keep.md")));
        Directory.Move(Absolute(recovery), Absolute("Notes"));
        Assert.Equal("keep me", File.ReadAllText(from));
    }

    [Fact]
    public async Task DeleteMovesFilesAndEmptyDirectoriesWithoutOverwritingTrash()
    {
        Write("Notes/file.md", "first");
        var first = Json(await _tools.DeletePath("Notes/file.md")).GetProperty("trashPath").GetString()!;
        Write("Notes/file.md", "second");
        var second = Json(await _tools.DeletePath("Notes/file.md")).GetProperty("trashPath").GetString()!;
        Directory.CreateDirectory(Absolute("Empty"));
        var empty = Json(await _tools.DeletePath("Empty")).GetProperty("trashPath").GetString()!;

        Assert.NotEqual(first, second);
        Assert.Equal("first", File.ReadAllText(Absolute(first)));
        Assert.Equal("second", File.ReadAllText(Absolute(second)));
        Assert.False(Directory.Exists(Absolute("Empty")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Absolute(empty)));
    }

    [Theory]
    [InlineData("private/note.md")]
    [InlineData(".obsidian/config")]
    [InlineData(".git/config")]
    [InlineData(".trash/old.md")]
    [InlineData("../outside.md")]
    [InlineData(@"..\outside.md")]
    [InlineData(@"C:\outside.md")]
    public async Task MutationsRejectProtectedPathsAndTraversal(string blocked)
    {
        Write("allowed.md", "before");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.PatchFile(blocked, "before", "after"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.MovePath(blocked, "moved.md"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.MovePath("allowed.md", blocked));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.DeletePath(blocked));
        Assert.Equal("before", File.ReadAllText(Absolute("allowed.md")));
    }

    [Fact]
    public async Task DirectoryMovesAndDeletesCannotCarryProtectedDescendantsOrTheVaultRoot()
    {
        Write("Notes/private/secret.md", "");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.MovePath("Notes", "Moved"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.DeletePath("Notes", recursive: true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.DeletePath("./", recursive: true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.MovePath(".", "Moved"));
        Assert.True(File.Exists(Absolute("Notes/private/secret.md")));
        Assert.False(Directory.Exists(Absolute("Moved")));
    }

    [Fact]
    public async Task ToolsEnforceWriteScope()
    {
        Scope("read:obsidian");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.PatchFile("note.md", "a", "b"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.MovePath("note.md", "new.md"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tools.DeletePath("note.md"));
    }

    [Fact]
    public void TreeMetadataIsOptInAndReadsOnlyTopLevelYamlScalars()
    {
        var note = Write("note.md", "---\r\nstatus: \"ready: review\" # comment\r\nupdated: 2026-12-08\r\n---\r\nbody", bom: true);
        Write("nested.md", "---\nmetadata:\n  status: internal\n---\n");
        Write("broken.md", "---\nstatus: [bad\n---\n");
        Write("later.md", "title\n---\nstatus: hidden\n---");
        Write("private/hidden.md", "secret");
        Write(".trash/hidden.md", "old");
        Write("asset.txt", "plain text");
        var when = new DateTime(2026, 12, 8, 0, 1, 2, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(note, when);

        var simple = Json(_tree.ListVaultTree()).GetProperty("children").EnumerateArray().ToArray();
        Assert.All(simple, e => Assert.Equal(2, e.EnumerateObject().Count()));
        var detailed = Json(_tree.ListVaultTree(include_meta: true)).GetProperty("children").EnumerateArray()
            .ToDictionary(node => node.GetProperty("name").GetString()!);
        Assert.Equal(simple.Length, detailed.Count);
        Assert.Equal(new FileInfo(note).Length, detailed["note.md"].GetProperty("sizeBytes").GetInt64());
        Assert.Equal(when.ToString("O"), detailed["note.md"].GetProperty("modifiedAt").GetString());
        Assert.Equal("ready: review", detailed["note.md"].GetProperty("status").GetString());
        Assert.Equal("2026-12-08", detailed["note.md"].GetProperty("updated").GetString());
        foreach (var name in new[] { "nested.md", "broken.md", "later.md", "asset.txt" })
            Assert.False(detailed[name].TryGetProperty("status", out _));
        Assert.False(detailed.ContainsKey("private"));
        Assert.False(detailed.ContainsKey(".trash"));
    }

    private void Scope(string value) => _http.HttpContext!.User = new ClaimsPrincipal(
        new ClaimsIdentity([new Claim("scope", value)], "test"));

    private string Absolute(string relative) => Path.Combine(_root, relative);

    private string Write(string relative, string content, bool bom = false)
    {
        var path = Absolute(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(bom));
        return path;
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    public void Dispose()
    {
        _http.HttpContext = null;
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_logs, recursive: true);
    }
}
