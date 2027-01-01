using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace IXAutoBackup.Core.Remote;

/// <summary>
/// AWS Signature Version 4 signing for the S3-compatible uploader.
/// Hand-rolled on purpose: no external dependencies, and the canonical
/// request / string-to-sign / signing-key steps are exactly the ones AWS
/// documents, so any S3-compatible service (AWS S3, Backblaze B2, MinIO,
/// Cloudflare R2, Wasabi) accepts the requests. The header set is validated
/// end-to-end by the smoke test against a local fake S3 server that
/// re-computes the signature with the same secret.
/// </summary>
public static class S3Signer
{
    public const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>ISO8601 basic timestamp, e.g. 20270101T120000Z (x-amz-date).</summary>
    public static string AmzDate(DateTime utc) =>
        utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Short date stamp used in the credential scope, e.g. 20270101.</summary>
    public static string DateStamp(DateTime utc) =>
        utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256Hex(Stream data)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(data)).ToLowerInvariant();
    }

    private static byte[] HmacSha256(byte[] key, string data) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    /// <summary>Hex-encoded SHA-256 of the canonical request (string-to-sign step 3).</summary>
    public static string HashCanonicalRequest(string canonicalRequest) =>
        Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest));

    /// <summary>
    /// The canonical request exactly as specified by SigV4: method, escaped
    /// path, empty query, sorted lowercase headers, signed header names and
    /// the payload hash.
    /// </summary>
    public static string CanonicalRequest(string method, string canonicalUri,
        IReadOnlyDictionary<string, string> headers, string payloadHash)
    {
        var canonicalHeaders = string.Concat(
            headers.Select(h => (Name: h.Key.Trim().ToLowerInvariant(), Value: h.Value.Trim()))
                .OrderBy(h => h.Name, StringComparer.Ordinal) // sort the LOWERCASED names
                .Select(h => $"{h.Name}:{h.Value}\n"));
        var signedHeaders = string.Join(";",
            headers.Keys.Select(k => k.Trim().ToLowerInvariant()).OrderBy(k => k, StringComparer.Ordinal));

        return string.Join('\n',
            method.ToUpperInvariant(),
            canonicalUri,
            "", // no query string on our PUTs
            canonicalHeaders,
            signedHeaders,
            payloadHash);
    }

    /// <summary>Step 2 of string-to-sign: algorithm, timestamp, scope, request hash.</summary>
    public static string StringToSign(string amzDate, string scope, string canonicalRequest) =>
        string.Join('\n', Algorithm, amzDate, scope, HashCanonicalRequest(canonicalRequest));

    /// <summary>Derives the date/region/service scoped signing key (HMAC chain).</summary>
    public static byte[] SigningKey(string secretKey, string dateStamp, string region, string service)
    {
        var kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    /// <summary>
    /// Percent-encodes a URL path for the canonical request: every segment
    /// RFC 3986 encoded, slashes preserved.
    /// </summary>
    public static string CanonicalUri(string path)
    {
        if (string.IsNullOrEmpty(path))
            return "/";
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
            segments[i] = Uri.EscapeDataString(segments[i]);
        var joined = string.Join('/', segments);
        return joined.StartsWith('/') ? joined : "/" + joined;
    }

    /// <summary>
    /// Signs a request: returns the complete header set to send — host,
    /// x-amz-content-sha256, x-amz-date and Authorization. <paramref name="url"/>
    /// decides the host header (including a non-default port) and the canonical
    /// URI; <paramref name="payloadHash"/> is the hex SHA-256 of the body.
    /// </summary>
    public static Dictionary<string, string> Sign(
        string accessKey, string secretKey, string region,
        string method, Uri url, string payloadHash, DateTime utcNow,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var host = url.IsDefaultPort ? url.Host : $"{url.Host}:{url.Port}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = host,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = AmzDate(utcNow)
        };
        if (extraHeaders is not null)
        {
            foreach (var kv in extraHeaders)
            {
                if (kv.Key.Equals("host", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase))
                    continue;
                headers[kv.Key] = kv.Value;
            }
        }

        var canonical = CanonicalRequest(method, CanonicalUri(url.AbsolutePath), headers, payloadHash);
        var dateStamp = DateStamp(utcNow);
        var scope = $"{dateStamp}/{region}/s3/aws4_request";
        var toSign = StringToSign(AmzDate(utcNow), scope, canonical);
        var key = SigningKey(secretKey, dateStamp, region, "s3");
        var signature = Convert.ToHexString(
            HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign))).ToLowerInvariant();

        var signedHeaders = string.Join(";",
            headers.Keys.Select(k => k.ToLowerInvariant()).OrderBy(k => k, StringComparer.Ordinal));

        headers["Authorization"] =
            $"{Algorithm} Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}";
        return headers;
    }
}
