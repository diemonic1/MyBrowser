using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace MyBrowser;

/// <summary>Storage of sync files: any S3 (in tests, a folder in memory).</summary>
public interface IObjectStore
{
    /// <summary>A file; null in Data: no file; NotModified: unchanged since <paramref name="etag"/>.</summary>
    Task<ObjectResult> GetAsync(string key, string? etag = null, CancellationToken ct = default);
    Task PutAsync(string key, byte[] data, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
    /// <summary>Names of files that start with prefix.</summary>
    Task<List<string>> ListAsync(string prefix, CancellationToken ct = default);
}

public sealed record ObjectResult(byte[]? Data, string? ETag, bool NotModified = false);

/// <summary>The storage answered with an error; the text is understandable to the user.</summary>
public sealed class S3Exception(string message, int status = 0, string code = "", Exception? inner = null) : Exception(message, inner)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// S3 client without third-party libraries: read, write, delete and list. Signature is AWS Signature V4, address of the form
/// https://server/bucket/file. At Cloud.ru the access key consists of two parts, "tenant ID:Key ID", SyncSettings assembles it.
/// </summary>
public sealed class S3Client : IObjectStore, IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _region, _bucket, _access, _secret;
    /// <summary>Every attempt (request method), for statistics.</summary>
    private readonly Action<string>? _onRequest;

    public S3Client(string endpoint, string region, string bucket, string accessKey, string secretKey, HttpMessageHandler? handler = null, Action<string>? onRequest = null)
    {
        _endpoint = new Uri(endpoint.TrimEnd('/') + "/");
        (_region, _bucket, _access, _secret) = (region, bucket, accessKey, secretKey);
        _onRequest = onRequest;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromMinutes(3),
        };
    }

    public void Dispose() => _http.Dispose();

    public async Task<ObjectResult> GetAsync(string key, string? etag = null, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Get, key, null, null, etag, ct);
        if (r.StatusCode == HttpStatusCode.NotModified) return new(null, etag, true);
        if (r.StatusCode == HttpStatusCode.NotFound)
        {
            var error = await ErrorAsync(r, ct);
            if (error.Code == "NoSuchBucket") throw error;
            return new(null, null);
        }
        if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, ct);
        return new(await r.Content.ReadAsByteArrayAsync(ct), r.Headers.ETag?.ToString());
    }

    public async Task PutAsync(string key, byte[] data, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Put, key, null, data, null, ct);
        if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, ct, $"write {key}, {data.Length} bytes, files written before it: {_written}");
        Interlocked.Increment(ref _written);
    }

    private int _written;

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Delete, key, null, null, null, ct);
        if (!r.IsSuccessStatusCode && r.StatusCode != HttpStatusCode.NotFound) throw await ErrorAsync(r, ct);
    }

    public async Task<List<string>> ListAsync(string prefix, CancellationToken ct = default)
    {
        var result = new List<string>();
        string? token = null;
        do
        {
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["list-type"] = "2", ["prefix"] = prefix };
            if (token != null) query["continuation-token"] = token;
            using var r = await SendAsync(HttpMethod.Get, "", query, null, null, ct);
            if (!r.IsSuccessStatusCode) throw await ErrorAsync(r, ct);
            XDocument doc;
            try { doc = XDocument.Parse(await r.Content.ReadAsStringAsync(ct)); }
            catch (System.Xml.XmlException ex) { throw new S3Exception(L.T("sync.errors.not_s3"), (int)r.StatusCode, "", ex); }
            result.AddRange(doc.Descendants().Where(e => e.Name.LocalName == "Contents")
                .Select(e => e.Elements().FirstOrDefault(x => x.Name.LocalName == "Key")?.Value).OfType<string>());
            var more = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value == "true";
            token = more ? doc.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value : null;
        } while (token != null);
        return result;
    }

    private const int DeniedRetries = 6;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string key, SortedDictionary<string, string>? query, byte[]? body, string? etag, CancellationToken ct)
    {
        var denied = 0;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _onRequest?.Invoke(method.Method);
                var response = await _http.SendAsync(Build(method, key, query, body, etag, DateTime.UtcNow), ct);
                // At Cloud.ru, after rights are changed some servers still remember the old ones for a while: the same request passes one time and not another.
                // So a refusal is final only if it repeated several times in a row.
                if (response.StatusCode == HttpStatusCode.Forbidden && denied < DeniedRetries
                    && (await response.Content.ReadAsStringAsync(ct)).Contains("<Code>AccessDenied</Code>"))
                {
                    denied++;
                    attempt--;
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(400 * denied), ct);
                    continue;
                }
                // Overload or a failure on the service side: two more attempts with a pause.
                if ((int)response.StatusCode is not (429 or >= 500) || attempt >= 3) return response;
                response.Dispose();
            }
            catch (HttpRequestException ex)
            {
                if (attempt >= 3) throw new S3Exception(L.T("sync.errors.no_connection", ("error", ex.Message)), 0, "Network", ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                if (attempt >= 3) throw new S3Exception(L.T("sync.errors.timeout"), 0, "Network", ex);
            }
            await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
        }
    }

    // ───────────────────────────── signature ─────────────────────────────

    internal HttpRequestMessage Build(HttpMethod method, string key, SortedDictionary<string, string>? query, byte[]? body, string? etag, DateTime utc)
    {
        var path = _endpoint.AbsolutePath + Encode(_bucket) + (key.Length > 0 ? "/" + string.Join('/', key.Split('/').Select(Encode)) : "");
        var queryText = query == null ? "" : string.Join('&', query.Select(q => Encode(q.Key) + "=" + Encode(q.Value)));
        var url = _endpoint.GetLeftPart(UriPartial.Authority) + path + (queryText.Length > 0 ? "?" + queryText : "");
        var host = _endpoint.IsDefaultPort ? _endpoint.Host : _endpoint.Host + ":" + _endpoint.Port;
        var hash = Hex(SHA256.HashData(body ?? []));
        var date = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        var request = new HttpRequestMessage(method, url);
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", hash);
        request.Headers.TryAddWithoutValidation("x-amz-date", date);
        request.Headers.TryAddWithoutValidation("Authorization", Sign(method.Method, path, queryText, host, hash, date));
        if (etag != null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        if (body != null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/octet-stream");
        }
        return request;
    }

    private string Sign(string method, string path, string query, string host, string hash, string date)
    {
        const string signed = "host;x-amz-content-sha256;x-amz-date";
        var canonical = $"{method}\n{path}\n{query}\nhost:{host}\nx-amz-content-sha256:{hash}\nx-amz-date:{date}\n\n{signed}\n{hash}";
        var day = date[..8];
        var scope = $"{day}/{_region}/s3/aws4_request";
        var text = $"AWS4-HMAC-SHA256\n{date}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var k = Hmac(Encoding.UTF8.GetBytes("AWS4" + _secret), day);
        k = Hmac(Hmac(Hmac(k, _region), "s3"), "aws4_request");
        return $"AWS4-HMAC-SHA256 Credential={_access}/{scope}, SignedHeaders={signed}, Signature={Hex(Hmac(k, text))}";
    }

    private static byte[] Hmac(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    /// <summary>Encoding by S3 rules: only letters, digits and "-._~" are left unchanged.</summary>
    private static string Encode(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            if (b < 128 && (char.IsAsciiLetterOrDigit((char)b) || (char)b is '-' or '.' or '_' or '~')) sb.Append((char)b);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>An understandable text for the user, response details as a nested exception for the log.</summary>
    private static async Task<S3Exception> ErrorAsync(HttpResponseMessage r, CancellationToken ct, string what = "")
    {
        string code = "", message = "", body = "";
        try
        {
            body = await r.Content.ReadAsStringAsync(ct);
            var doc = XDocument.Parse(body);
            code = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value ?? "";
            message = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value ?? "";
        }
        catch { /* a response without a description */ }
        var status = (int)r.StatusCode;
        var text = code switch
        {
            "InvalidAccessKeyId" => L.T("sync.errors.unknown_key_id"),
            "SignatureDoesNotMatch" => L.T("sync.errors.wrong_secret"),
            "NoSuchBucket" => L.T("sync.errors.no_bucket"),
            "RequestTimeTooSkewed" => L.T("sync.errors.clock_skew"),
            "AccessDenied" => L.T("sync.errors.access_denied"),
            "QuotaExceeded" => L.T("sync.errors.quota"),
            _ when status == 403 => L.T("sync.errors.forbidden"),
            _ when message.Length > 0 => L.T("sync.errors.server_message", ("code", (status + " " + code).TrimEnd()), ("message", message)),
            _ => L.T("sync.errors.server", ("code", (status + " " + code).TrimEnd())),
        };
        if (what.Length == 0) what = r.RequestMessage?.Method + " " + r.RequestMessage?.RequestUri?.PathAndQuery;
        var id = r.Headers.TryGetValues("x-amz-request-id", out var ids) ? string.Join(",", ids) : "none";
        var server = message.Length > 0 ? message : body.Length > 300 ? body[..300] : body;
        return new S3Exception(text, status, code, new Exception($"{what}; response {status} {code}: {server}; server {r.Headers.Server}; request {id}"));
    }
}
