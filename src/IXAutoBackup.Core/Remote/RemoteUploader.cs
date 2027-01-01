using System.Net;
using System.Net.Http.Headers;
using System.Text;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Util;

namespace IXAutoBackup.Core.Remote;

/// <summary>Outcome of uploading a finished run to the remote destination.</summary>
public sealed class UploadResult
{
    public bool Success { get; set; }
    public int FilesUploaded { get; set; }

    /// <summary>S3 only: objects that already exist at the same size (folder re-runs).</summary>
    public int FilesSkipped { get; set; }
    public long BytesUploaded { get; set; }
    public string Message { get; set; } = "";
    public List<string> Problems { get; } = new();
}

/// <summary>
/// Uploads a finished backup (one archive file, or a run/mirror folder) to the
/// task's remote destination: S3-compatible object storage (AWS S3, Backblaze
/// B2, MinIO, R2, Wasabi — SigV4, see <see cref="S3Signer"/>) or FTP/FTPS.
///
/// The local copy stays authoritative: uploads run after a successful local
/// run, Check Data and self-healing never touch the remote, and a failed
/// upload is reported as a failure notification while the local backup keeps
/// its good state.
/// </summary>
public static class RemoteUploader
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromHours(2) // large archives on slow links
    };

    private const int Attempts = 3;

    public static async Task<UploadResult> UploadAsync(RemoteConfig cfg, string localPath,
        string taskKey, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var result = new UploadResult();
        try
        {
            if (cfg.Kind == RemoteKind.None)
                return Fail(result, "No remote destination configured.");
            if (!File.Exists(localPath) && !Directory.Exists(localPath))
                return Fail(result, $"Nothing to upload: {localPath} does not exist.");

            var prefix = (cfg.Prefix ?? "").Replace('\\', '/').Trim('/');
            var baseKey = string.IsNullOrEmpty(prefix)
                ? taskKey.Replace('\\', '/').Trim('/')
                : prefix + "/" + taskKey.Replace('\\', '/').Trim('/');

            result = cfg.Kind == RemoteKind.S3
                ? await UploadS3Async(cfg, localPath, baseKey, result, log, cancellationToken)
                : await Task.Run(() => UploadFtp(cfg, localPath, baseKey, result, log, cancellationToken),
                    cancellationToken);

            result.Message = result.Success
                ? $"Uploaded {result.FilesUploaded} file(s) ({PathUtil.FormatBytes(result.BytesUploaded)})" +
                  (result.FilesSkipped > 0 ? $", {result.FilesSkipped} already there" : "") +
                  $" to {Describe(cfg)}."
                : $"Upload to {Describe(cfg)} failed: {result.Message}";
            log?.Invoke(result.Message);
        }
        catch (OperationCanceledException)
        {
            result.Success = false;
            result.Message = "Upload cancelled.";
            log?.Invoke(result.Message);
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = ex.Message;
            result.Problems.Add(ex.Message);
            log?.Invoke($"Upload failed: {ex.Message}");
        }
        return result;
    }

    private static string Describe(RemoteConfig cfg) => cfg.Kind == RemoteKind.S3
        ? $"s3://{cfg.Bucket}/{(cfg.Prefix ?? "").Trim('/')}".TrimEnd('/')
        : $"ftp://{cfg.Bucket}/{(cfg.Prefix ?? "").Trim('/')}".TrimEnd('/');

    private static UploadResult Fail(UploadResult result, string message)
    {
        result.Success = false;
        result.Message = message;
        result.Problems.Add(message);
        return result;
    }

    // ===================== S3 =====================

    private static async Task<UploadResult> UploadS3Async(RemoteConfig cfg, string localPath,
        string baseKey, UploadResult result, Action<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.Bucket))
            return Fail(result, "S3 bucket is not set.");
        if (string.IsNullOrWhiteSpace(cfg.AccessKey) || string.IsNullOrWhiteSpace(cfg.SecretKey))
            return Fail(result, "S3 access key / secret key are not set.");

        var endpoint = string.IsNullOrWhiteSpace(cfg.Endpoint)
            ? $"https://s3.{cfg.Region}.amazonaws.com"
            : cfg.Endpoint.Trim();
        if (!endpoint.Contains("://", StringComparison.Ordinal))
            endpoint = "https://" + endpoint;
        var baseUri = new Uri(endpoint.EndsWith('/') ? endpoint : endpoint + "/");

        // Virtual-host style only where it is safe: AWS endpoints get
        // bucket.s3.region.amazonaws.com, everything else (Backblaze, MinIO,
        // custom gateways, the local test server) uses path style.
        var virtualHost = baseUri.Host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase)
                          && IsDnsBucket(cfg.Bucket);
        var scheme = baseUri.Scheme;
        var authority = baseUri.IsDefaultPort
            ? baseUri.Host
            : $"{baseUri.Host}:{baseUri.Port}";

        var files = EnumerateLocal(localPath, baseKey).ToList();
        log?.Invoke($"Uploading {files.Count} file(s) to s3://{cfg.Bucket}/...");

        foreach (var (local, key) in files)
        {
            ct.ThrowIfCancellationRequested();

            // Folder re-runs rewrite every unchanged file locally; skip the
            // upload when the object already exists at the same size.
            var uri = BuildObjectUri(scheme, authority, virtualHost, cfg.Bucket, key);
            var localSize = new FileInfo(local).Length;
            if (await RemoteObjectExistsAsync(uri, cfg, localSize, ct))
            {
                result.FilesSkipped++;
                continue;
            }

            var done = false;
            string? lastError = null;
            for (var attempt = 1; attempt <= Attempts && !done; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var size = new FileInfo(local).Length;
                    string payloadHash;
                    using (var stream = File.OpenRead(local))
                        payloadHash = S3Signer.Sha256Hex(stream);

                    var headers = S3Signer.Sign(cfg.AccessKey, cfg.SecretKey, cfg.Region,
                        "PUT", uri, payloadHash, DateTime.UtcNow);

                    using var request = new HttpRequestMessage(HttpMethod.Put, uri);
                    foreach (var h in headers)
                    {
                        if (h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                            request.Headers.TryAddWithoutValidation("Authorization", h.Value);
                        else if (h.Key.Equals("host", StringComparison.OrdinalIgnoreCase))
                            request.Headers.Host = h.Value;
                        else
                            request.Headers.TryAddWithoutValidation(h.Key, h.Value);
                    }

                    var body = File.OpenRead(local);
                    var content = new StreamContent(new ProgressStream(body, size));
                    // ProgressStream is not seekable, so HttpClient would fall
                    // back to chunked transfer — S3 wants a plain Content-Length.
                    content.Headers.ContentLength = size;
                    request.Content = content;
                    using var response = await Http.SendAsync(request, ct);
                    if (!response.IsSuccessStatusCode)
                    {
                        var text = await response.Content.ReadAsStringAsync(ct);
                        lastError = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}" +
                                    (string.IsNullOrWhiteSpace(text) ? "" : $": {Trim(text)}");
                        if ((int)response.StatusCode is >= 500 or 429)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                            continue; // transient — retry
                        }
                        break; // 4xx (permissions, wrong bucket...) — retrying will not help
                    }

                    result.FilesUploaded++;
                    result.BytesUploaded += size;
                    log?.Invoke($"  uploaded {key} ({PathUtil.FormatBytes(size)})");
                    done = true;
                }
                catch (HttpRequestException ex)
                {
                    lastError = ex.Message;
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                }
            }

            if (!done)
            {
                result.Problems.Add($"{key}: {lastError ?? "upload failed"}");
                log?.Invoke($"  ERROR {key}: {lastError ?? "upload failed"}");
            }
        }

        result.Success = result.Problems.Count == 0;
        if (!result.Success && result.FilesUploaded == 0 && result.Message.Length == 0)
            result.Message = string.Join("; ", result.Problems.Take(3));
        else if (!result.Success)
            result.Message = $"{result.Problems.Count} file(s) failed to upload.";
        return result;
    }

    /// <summary>
    /// True when a bucket name can be used as a virtual-host DNS label
    /// (lowercase, no dots — dots would break the TLS certificate).
    /// </summary>
    private static bool IsDnsBucket(string bucket)
    {
        if (bucket.Length < 3 || bucket.Length > 63)
            return false;
        if (bucket.StartsWith('-') || bucket.EndsWith('-') ||
            bucket.StartsWith('.') || bucket.EndsWith('.') ||
            bucket.Contains('.'))
            return false;
        foreach (var c in bucket)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
                return false;
        }
        return true;
    }

    private static Uri BuildObjectUri(string scheme, string authority, bool virtualHost,
        string bucket, string key)
    {
        var escaped = string.Join('/',
            key.Split('/').Select(Uri.EscapeDataString));
        return virtualHost
            ? new Uri($"{scheme}://{bucket}.{authority}/{escaped}")
            : new Uri($"{scheme}://{authority}/{bucket}/{escaped}");
    }

    private static async Task<bool> RemoteObjectExistsAsync(Uri uri, RemoteConfig cfg,
        long localSize, CancellationToken ct)
    {
        try
        {
            var headers = S3Signer.Sign(cfg.AccessKey, cfg.SecretKey, cfg.Region,
                "HEAD", uri, S3Signer.Sha256Hex(Array.Empty<byte>()), DateTime.UtcNow);
            using var request = new HttpRequestMessage(HttpMethod.Head, uri);
            foreach (var h in headers)
            {
                if (h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation("Authorization", h.Value);
                else if (h.Key.Equals("host", StringComparison.OrdinalIgnoreCase))
                    request.Headers.Host = h.Value;
                else
                    request.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
            using var response = await Http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            // Skip only when the remote object is byte-identical in size.
            var remote = response.Content.Headers.ContentLength;
            return remote is not null && remote == localSize;
        }
        catch
        {
            return false; // HEAD is only a skip optimisation — fall through to PUT
        }
    }

    // ===================== FTP =====================

    private static UploadResult UploadFtp(RemoteConfig cfg, string localPath,
        string baseKey, UploadResult result, Action<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.Bucket))
            return Fail(result, "FTP root folder is not set.");
        if (string.IsNullOrWhiteSpace(cfg.AccessKey))
            return Fail(result, "FTP user name is not set.");

        var host = cfg.Endpoint.Trim();
        if (host.Contains("://", StringComparison.Ordinal))
            host = new Uri(host).Authority;
        var scheme = cfg.UseSsl ? "ftps" : "ftp";
        var root = cfg.Bucket.Replace('\\', '/').Trim('/');

        var files = EnumerateLocal(localPath, baseKey).ToList();
        log?.Invoke($"Uploading {files.Count} file(s) to {scheme}://{host}/{root}/...");

        foreach (var (local, key) in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var remotePath = "/" + string.Join('/',
                    new[] { root, key }.Where(s => s.Length > 0)
                        .SelectMany(s => s.Split('/')).Where(s => s.Length > 0));
                EnsureFtpDirectories(scheme, host, remotePath, cfg, ct);

                var uri = new Uri($"{scheme}://{host}{remotePath}");
                var size = new FileInfo(local).Length;
                UploadFtpFile(uri, local, cfg, ct, n => { });
                result.FilesUploaded++;
                result.BytesUploaded += size;
                log?.Invoke($"  uploaded {key} ({PathUtil.FormatBytes(size)})");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Problems.Add($"{key}: {ex.Message}");
                log?.Invoke($"  ERROR {key}: {ex.Message}");
            }
        }

        result.Success = result.Problems.Count == 0;
        if (!result.Success)
            result.Message = $"{result.Problems.Count} file(s) failed to upload.";
        return result;
    }

    /// <summary>Creates every folder above the file; "already exists" is fine.</summary>
    private static void EnsureFtpDirectories(string scheme, string host, string remoteFilePath,
        RemoteConfig cfg, CancellationToken ct)
    {
        var segments = remoteFilePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        for (var i = 0; i < segments.Length - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            current += "/" + segments[i];
            var uri = new Uri($"{scheme}://{host}{current}");
            try
            {
                var request = CreateFtpRequest(uri, cfg, WebRequestMethods.Ftp.MakeDirectory);
                using var response = (FtpWebResponse)request.GetResponse();
            }
            catch (WebException ex)
            {
                // 550 = already exists (or denied — the upload below reports it)
                if (ex.Response is not FtpWebResponse)
                    throw;
            }
        }
    }

    private static void UploadFtpFile(Uri uri, string localFile, RemoteConfig cfg,
        CancellationToken ct, Action<long> onChunk)
    {
        var request = CreateFtpRequest(uri, cfg, WebRequestMethods.Ftp.UploadFile);
        request.ContentLength = new FileInfo(localFile).Length;
        using var requestStream = request.GetRequestStream();
        using var file = File.OpenRead(localFile);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            requestStream.Write(buffer, 0, read);
            onChunk(read);
        }
        using var response = (FtpWebResponse)request.GetResponse();
    }

    private static FtpWebRequest CreateFtpRequest(Uri uri, RemoteConfig cfg, string method)
    {
#pragma warning disable SYSLIB0014 // WebRequest is obsolete, but FTP needs FtpWebRequest — HttpClient has no FTP
        var request = (FtpWebRequest)WebRequest.Create(uri);
#pragma warning restore SYSLIB0014
        request.Method = method;
        request.Credentials = new NetworkCredential(cfg.AccessKey, cfg.SecretKey ?? "");
        request.EnableSsl = cfg.UseSsl;
        request.UsePassive = true;
        request.UseBinary = true;
        request.KeepAlive = false;
        request.Timeout = 60_000;
        return request;
    }

    // ===================== shared =====================

    /// <summary>(local file, remote key) pairs for a file or folder upload.</summary>
    private static IEnumerable<(string Local, string Key)> EnumerateLocal(string localPath, string baseKey)
    {
        baseKey = baseKey.Replace('\\', '/').Trim('/');
        if (File.Exists(localPath))
        {
            yield return (localPath, $"{baseKey}/{Path.GetFileName(localPath)}");
            yield break;
        }
        foreach (var file in Directory.EnumerateFiles(localPath, "*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     IgnoreInaccessible = true,
                     AttributesToSkip = FileAttributes.ReparsePoint
                 }))
        {
            var rel = Path.GetRelativePath(localPath, file).Replace('\\', '/');
            yield return (file, $"{baseKey}/{rel}");
        }
    }

    private static string Trim(string text) =>
        text.Length <= 200 ? text.Trim() : text[..200].Trim() + "…";

    /// <summary>Reports bytes read while the HTTP client pulls the body.</summary>
    private sealed class ProgressStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _expected;

        public ProgressStream(Stream inner, long expected)
        {
            _inner = inner;
            _expected = expected;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _expected;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
