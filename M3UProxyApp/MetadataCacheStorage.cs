using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

internal sealed class MetadataCacheStorage(string directory, FileStream lease, ILogger logger) : IDisposable
{
    private const string EntryExtension = ".entry";
    private static readonly JsonSerializerOptions json = new() { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };

    public static MetadataCacheStorage? Open(string folder, ILogger logger)
    {
        var directory = Path.Combine(folder, "metadata-v1");

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
            }
            else
            {
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var lease = File.Open(Path.Combine(directory, "cache.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var storage = new MetadataCacheStorage(directory, lease, logger);
            storage.Delete("write.tmp");

            return storage;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Metadata cache directory {Directory} is unavailable ({FailureType}); using memory", directory, exception.GetType().Name);

            return null;
        }
    }

    public static string SourceId(ProxySource source, Uri publicBaseUri) =>
        Hash([source.Name, source.Username, source.Password, publicBaseUri.AbsoluteUri, .. source.ServerUrls.Select(uri => uri.AbsoluteUri)]);

    public static string FileName(string sourceId, string action, string id) => Hash([sourceId, action, id]) + EntryExtension;

    public FileInfo[] GetFiles()
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*" + EntryExtension).OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFailure("list entries", exception);

            return [];
        }
    }

    public (PersistedMetadata Entry, long Bytes)? Read(FileInfo file, long maxBytes)
    {
        try
        {
            using var input = file.OpenRead();
            var bytes = input.Length;

            if (bytes <= maxBytes && JsonSerializer.Deserialize<PersistedMetadata>(input, json) is { } entry)
            {
                return (entry, bytes);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LogFailure("read entry", exception);
        }

        return null;
    }

    public long Write(string fileName, PersistedMetadata entry, long maxBytes)
    {
        const string temporaryName = "write.tmp";
        var temporaryPath = Path.Combine(directory, temporaryName);

        try
        {
            long length;

            using (var output = File.Open(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, entry, json);
                length = output.Length;

                if (length <= maxBytes)
                {
                    output.Flush(true);
                }
            }

            if (length > maxBytes)
            {
                Delete(temporaryName);

                return 0;
            }

            File.Move(temporaryPath, Path.Combine(directory, fileName), overwrite: true);

            return length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFailure("write entry", exception);
            Delete(temporaryName);

            return 0;
        }
    }

    public bool Clear()
    {
        try
        {
            var cleared = Delete("write.tmp");

            foreach (var file in Directory.EnumerateFiles(directory, "*" + EntryExtension))
            {
                cleared &= Delete(Path.GetFileName(file));
            }

            return cleared;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFailure("clear entries", exception);

            return false;
        }
    }

    public bool Delete(string fileName)
    {
        try
        {
            File.Delete(Path.Combine(directory, fileName));

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFailure("delete entry", exception);

            return false;
        }
    }

    public void Dispose() => lease.Dispose();

    private void LogFailure(string operation, Exception exception) =>
        logger.LogWarning("Metadata cache disk operation {Operation} failed ({FailureType})", operation, exception.GetType().Name);

    private static string Hash(string[] values) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
}

internal sealed record PersistedMetadata(string SourceId, string Action, string Id, MetadataReply Reply, DateTimeOffset StoredAt, TimeSpan Lifetime);
