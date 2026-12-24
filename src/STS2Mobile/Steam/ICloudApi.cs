using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace STS2Mobile.Steam;

// One file as Steam lists it. Sha is the hex SHA-1 of the uncompressed content,
// or null when Steam did not send one.
public record CloudFile(string Path, int Size, DateTimeOffset Timestamp, string Sha)
{
    // Identifies this version of the content.
    public string Version => Sha ?? $"{Size}-{Timestamp.ToUnixTimeSeconds()}";
}

// The network operations the save store needs. Every method throws on failure.
public interface ICloudApi : IDisposable
{
    Task<List<CloudFile>> ListAsync();
    Task<byte[]> DownloadAsync(string path);
    Task UploadAsync(string path, byte[] content, DateTimeOffset timestamp, ulong batchId);
    Task DeleteAsync(string path, ulong batchId);

    // Tells Steam that an interrupted upload won't be finished; until then it
    // can refuse new ones.
    Task GiveUpUploadAsync(string path, string sha);

    // Groups changes so other devices see them as one. An open batch makes
    // Steam refuse uploads from every other device, so it must be completed.
    Task<ulong> BeginBatchAsync(
        IReadOnlyCollection<string> uploads,
        IReadOnlyCollection<string> deletes
    );
    Task CompleteBatchAsync(ulong batchId, bool succeeded);

    // Closes the connection. The next operation reconnects.
    void Disconnect();
}

// Steam can't be reached right now, so trying the next file is pointless.
public class SteamUnavailableException : Exception
{
    // True when Steam rejected the saved login; retrying can't help.
    public bool LoginRejected { get; init; }

    public SteamUnavailableException(string message)
        : base(message) { }
}
