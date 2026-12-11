using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HistoryVulcan.Core.Commands;

namespace HistoryStrenua;

internal static class CompagoStepTransfer
{
    // Keep individual command replies well below the node RPC frame limit, including Base64.
    private const int ChunkBytes = 512 * 1024;

    private sealed record Chunk(
        [property: JsonPropertyName("offset")] long Offset,
        [property: JsonPropertyName("length")] long Length,
        [property: JsonPropertyName("bytes")] byte[]? Bytes,
        [property: JsonPropertyName("sha256")] string? Sha256);

    internal static T DownloadAndUse<T>(string source, Func<string, CommandResult> invoke,
        CancellationToken cancellation, Func<string, T> use)
    {
        // The source may be a Linux or Windows path. Only the export's leaf name goes over the bus.
        var file = source[(source.LastIndexOfAny(['/', '\\']) + 1)..];
        if (!CompagoRules.IsStepFile(file)
            || !file.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '+'))
            throw new QuickCommandException("Compago 返回了无效的 STEP 导出文件名。");

        var directory = Directory.CreateTempSubdirectory("strenua-compago-");
        try
        {
            var path = Path.Combine(directory.FullName, file);
            Download(path, file, invoke, cancellation);
            cancellation.ThrowIfCancellationRequested();
            return use(path);
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void Download(string path, string file, Func<string, CommandResult> invoke,
        CancellationToken cancellation)
    {
        using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long offset = 0;
        long length = 0;
        string? checksum = null;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            var result = invoke(FormattableString.Invariant($"compago.export.read file={file} offset={offset}"));
            if (!result.Success)
                throw new QuickCommandException($"Compago STEP 下载失败：{result.Message}");

            var chunk = Decode(result.Data);
            if (offset == 0)
            {
                length = chunk.Length;
                checksum = chunk.Sha256;
                if (length <= 0 || checksum is not { Length: 64 } || !checksum.All(Uri.IsHexDigit))
                    throw new QuickCommandException("Compago 没有返回有效的 STEP 长度和 SHA-256。");
            }
            if (chunk.Offset != offset || chunk.Length != length
                || chunk.Bytes is not { Length: > 0 and <= ChunkBytes } bytes || bytes.Length > length - offset)
                throw new QuickCommandException("Compago STEP 下载块的偏移或长度不一致。");

            destination.Write(bytes);
            hash.AppendData(bytes);
            offset += bytes.Length;
        } while (offset < length);

        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(checksum, StringComparison.OrdinalIgnoreCase))
            throw new QuickCommandException("Compago STEP 下载后的 SHA-256 与生成节点不一致。");
    }

    private static Chunk Decode(object? data)
    {
        try
        {
            var json = data is JsonElement element ? element : JsonSerializer.SerializeToElement(data);
            return json.Deserialize<Chunk>() ?? throw new JsonException();
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            throw new QuickCommandException("Compago 返回了无效的 STEP 下载块。");
        }
    }
}
