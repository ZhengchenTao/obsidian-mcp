using System.Text;

namespace ObsidianMcp.Services;

internal sealed record VaultText(string Content, bool HasBom)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] Bom = Encoding.UTF8.GetPreamble();

    public static async Task<VaultText> ReadAsync(string path, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var hasBom = bytes.AsSpan().StartsWith(Bom);
        return new VaultText(Utf8.GetString(bytes.AsSpan(hasBom ? Bom.Length : 0)), hasBom);
    }

    public async Task ReplaceAsync(string path, string replacement, CancellationToken ct)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".mcp-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (stream)
            {
                if (HasBom)
                    await stream.WriteAsync(Bom, ct);
                await stream.WriteAsync(Utf8.GetBytes(replacement), ct);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));

            if (this != await ReadAsync(path, ct))
                throw new IOException("Vault file changed while the operation was in progress.");

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
