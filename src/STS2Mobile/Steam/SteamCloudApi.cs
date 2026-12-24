using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam;

// ICloudApi over SteamKit2 CCloud unified messages plus Steam's HTTP file hosts.
public class SteamCloudApi : ICloudApi
{
    private const uint AppId = 2868840;
    private const uint ListPageSize = 500;
    private const uint HttpMethodPost = 3; // Steam's EHTTPMethod; everything else we get is PUT

    private readonly SteamConnection _connection;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public SteamCloudApi(string accountName, string refreshToken)
    {
        _connection = new SteamConnection(accountName, refreshToken);
    }

    public void Disconnect() => _connection.Disconnect();

    public void Dispose()
    {
        _connection.Dispose();
        _http.Dispose();
    }

    public Task<List<CloudFile>> ListAsync() =>
        RetryOnce(async () =>
        {
            var files = new List<CloudFile>();
            while (true)
            {
                var page = await _connection
                    .SendCloud<
                        CCloud_EnumerateUserFiles_Request,
                        CCloud_EnumerateUserFiles_Response
                    >(
                        "EnumerateUserFiles",
                        new CCloud_EnumerateUserFiles_Request
                        {
                            appid = AppId,
                            extended_details = true,
                            start_index = (uint)files.Count,
                            count = ListPageSize,
                        }
                    )
                    .ConfigureAwait(false);

                foreach (var file in page.files)
                    files.Add(
                        new CloudFile(
                            file.filename,
                            (int)file.file_size,
                            DateTimeOffset.FromUnixTimeSeconds((long)file.timestamp),
                            NormalizeSha(file.file_sha)
                        )
                    );

                if (page.files.Count < ListPageSize)
                    return files;
            }
        });

    public Task<byte[]> DownloadAsync(string path) =>
        RetryOnce(async () =>
        {
            var info = await _connection
                .SendCloud<CCloud_ClientFileDownload_Request, CCloud_ClientFileDownload_Response>(
                    "ClientFileDownload",
                    new CCloud_ClientFileDownload_Request { appid = AppId, filename = path }
                )
                .ConfigureAwait(false);

            if (info.appid != AppId || string.IsNullOrEmpty(info.url_host))
                throw new InvalidOperationException($"Cloud download failed for {path}");

            var scheme = info.use_https ? "https" : "http";
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{scheme}://{info.url_host}{info.url_path}"
            );
            foreach (var header in info.request_headers)
                request.Headers.TryAddWithoutValidation(header.name, header.value);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            var transferred = data.Length;

            // Compressed files arrive as a ZIP (magic PK\x03\x04). The checksum
            // is of the unpacked file, so a match means there is nothing to unpack.
            var isZip = data.AsSpan().StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 });
            if (isZip && !SHA1.HashData(data).AsSpan().SequenceEqual(info.sha_file))
                data = CloudCompression.Decompress(data);
            if (
                info.sha_file?.Length == 20
                && !SHA1.HashData(data).AsSpan().SequenceEqual(info.sha_file)
            )
                throw new InvalidDataException($"{path} does not match Steam's checksum");

            PatchHelper.Log(
                $"[Cloud] Downloaded {path} ({transferred} bytes sent, {data.Length} unpacked)"
            );
            return data;
        });

    public async Task DeleteAsync(string path, ulong batchId)
    {
        var request = new CCloud_ClientDeleteFile_Request
        {
            appid = AppId,
            filename = path,
            is_explicit_delete = true,
        };
        if (batchId != 0)
            request.upload_batch_id = batchId;
        try
        {
            await RetryOnce(() =>
                    _connection.SendCloud<
                        CCloud_ClientDeleteFile_Request,
                        CCloud_ClientDeleteFile_Response
                    >(
                        "ClientDeleteFile",
                        request
                    )
                )
                .ConfigureAwait(false);
        }
        catch (SteamRequestException ex) when (ex.Result == EResult.FileNotFound)
        {
            // Already gone.
        }
    }

    public async Task<ulong> BeginBatchAsync(
        IReadOnlyCollection<string> uploads,
        IReadOnlyCollection<string> deletes
    )
    {
        var request = new CCloud_BeginAppUploadBatch_Request
        {
            appid = AppId,
            machine_name = "android",
        };
        request.files_to_upload.AddRange(uploads);
        request.files_to_delete.AddRange(deletes);
        var response = await _connection
            .SendCloud<CCloud_BeginAppUploadBatch_Request, CCloud_BeginAppUploadBatch_Response>(
                "BeginAppUploadBatch",
                request
            )
            .ConfigureAwait(false);
        return response.batch_id;
    }

    public Task CompleteBatchAsync(ulong batchId, bool succeeded) =>
        _connection.SendCloud<
            CCloud_CompleteAppUploadBatch_Request,
            CCloud_CompleteAppUploadBatch_Response
        >(
            "CompleteAppUploadBatchBlocking",
            new CCloud_CompleteAppUploadBatch_Request
            {
                appid = AppId,
                batch_id = batchId,
                batch_eresult = (uint)(succeeded ? EResult.OK : EResult.Fail),
            }
        );

    public async Task UploadAsync(
        string path,
        byte[] content,
        DateTimeOffset timestamp,
        ulong batchId
    )
    {
        var sha = SHA1.HashData(content);
        var (body, compressed) = CloudCompression.Compress(content);

        var beginRequest = new CCloud_ClientBeginFileUpload_Request
        {
            appid = AppId,
            filename = path,
            file_size = (uint)body.Length,
            raw_file_size = (uint)content.Length,
            file_sha = sha,
            time_stamp = (ulong)timestamp.ToUnixTimeSeconds(),
            can_encrypt = false,
            is_shared_file = false,
        };
        if (batchId != 0)
            beginRequest.upload_batch_id = batchId;

        var begin = await BeginAsync(beginRequest).ConfigureAwait(false);
        if (begin == null)
        {
            // Steam refuses, because it has this version already or because an
            // earlier upload of the file was cut off and is still open.
            if (await IsStoredAsync(path, sha).ConfigureAwait(false))
            {
                PatchHelper.Log($"[Cloud] Steam already has this version of {path}");
                return;
            }
            try
            {
                await CommitAsync(path, sha, succeeded: false).ConfigureAwait(false);
            }
            catch (SteamRequestException ex)
            {
                PatchHelper.Log($"[Cloud] {path}: {ex.Message}");
            }
            begin =
                await BeginAsync(beginRequest).ConfigureAwait(false)
                ?? throw new SteamRequestException("ClientBeginFileUpload", EResult.TooManyPending);
        }

        Exception failure = null;
        try
        {
            foreach (var block in begin.block_requests)
                await SendBlockAsync(block, body).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // Always commit, also after a failed transfer: Steam keeps the upload
        // open otherwise and refuses the retry with TooManyPending.
        var commit = await CommitAsync(path, sha, failure == null).ConfigureAwait(false);

        if (failure != null)
            throw failure;
        if (!commit.file_committed)
            throw new SteamRequestException("ClientCommitFileUpload", EResult.Fail);

        PatchHelper.Log(
            $"[Cloud] Uploaded {path} ({content.Length} bytes, {body.Length} sent, compressed={compressed})"
        );
    }

    public Task GiveUpUploadAsync(string path, string sha) =>
        CommitAsync(path, Convert.FromHexString(sha), succeeded: false);

    private Task<CCloud_ClientCommitFileUpload_Response> CommitAsync(
        string path,
        byte[] sha,
        bool succeeded
    ) =>
        _connection.SendCloud<
            CCloud_ClientCommitFileUpload_Request,
            CCloud_ClientCommitFileUpload_Response
        >(
            "ClientCommitFileUpload",
            new CCloud_ClientCommitFileUpload_Request
            {
                transfer_succeeded = succeeded,
                appid = AppId,
                file_sha = sha,
                filename = path,
            }
        );

    // Returns null when Steam does not accept the upload now.
    private async Task<CCloud_ClientBeginFileUpload_Response> BeginAsync(
        CCloud_ClientBeginFileUpload_Request request
    )
    {
        try
        {
            var response = await _connection
                .SendCloud<
                    CCloud_ClientBeginFileUpload_Request,
                    CCloud_ClientBeginFileUpload_Response
                >("ClientBeginFileUpload", request)
                .ConfigureAwait(false);
            return response.block_requests.Count > 0 ? response : null;
        }
        catch (SteamRequestException ex)
            when (ex.Result is EResult.DuplicateRequest or EResult.TooManyPending)
        {
            PatchHelper.Log($"[Cloud] {request.filename}: {ex.Message}");
            return null;
        }
    }

    private async Task<bool> IsStoredAsync(string path, byte[] sha)
    {
        var list = await ListAsync().ConfigureAwait(false);
        var stored = list.Find(f => CloudFileCache.CanonicalizePath(f.Path) == path);
        return stored?.Sha == Convert.ToHexString(sha);
    }

    private async Task SendBlockAsync(ClientCloudFileUploadBlockDetails block, byte[] body)
    {
        var scheme = block.use_https ? "https" : "http";
        using var request = new HttpRequestMessage(
            block.http_method == HttpMethodPost ? HttpMethod.Post : HttpMethod.Put,
            $"{scheme}://{block.url_host}{block.url_path}"
        );

        request.Content =
            block.explicit_body_data?.Length > 0
                ? new ByteArrayContent(block.explicit_body_data)
                : new ByteArrayContent(body, (int)block.block_offset, (int)block.block_length);
        request.Content.Headers.ContentType = new("application/octet-stream");

        foreach (var header in block.request_headers)
            request.Headers.TryAddWithoutValidation(header.name, header.value);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    // For operations that are safe to repeat: the first call after a long pause
    // often finds the old connection dead.
    private static async Task<T> RetryOnce<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is OperationCanceledException or HttpRequestException or InvalidDataException)
        {
            PatchHelper.Log($"[Cloud] Retrying after {ex.GetType().Name}: {ex.Message}");
            return await operation().ConfigureAwait(false);
        }
    }

    private static string NormalizeSha(string sha) =>
        sha?.Length == 40 ? sha.ToUpperInvariant() : null;
}
