using System.Security.Cryptography;

namespace EasyVPN;

/// <summary>Downloads an installer, and keeps it only when it is the one expected.</summary>
public static class Download
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

    /// <exception cref="InvalidDataException">What came does not match <paramref name="sha256"/>; it is deleted.</exception>
    public static async Task ToFileAsync(HttpClient http, string url, string path, string sha256, CancellationToken ct)
    {
        var partial = path + ".part";
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(Limit);
            await using var download = await http.GetStreamAsync(url, limit.Token);
            await using var file = File.Create(partial);
            await download.CopyToAsync(file, limit.Token);
        }
        if (!await MatchesAsync(partial, sha256, ct))
        {
            File.Delete(partial);
            throw new InvalidDataException($"{Path.GetFileName(path)} does not match its checksum, so it was not installed.");
        }
        File.Move(partial, path, overwrite: true);
    }

    public static async Task<bool> MatchesAsync(string path, string sha256, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var file = File.OpenRead(path);
        return string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)), sha256, StringComparison.OrdinalIgnoreCase);
    }
}
