using System.Net;

namespace MyBrowser.UnitTests;

/// <summary>The storage client — against a fake in-memory server, without a network.</summary>
public class S3ClientTests
{
    private sealed class Server(params Func<HttpRequestMessage, HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Asked.Add(r.Method + " " + r.RequestUri!.PathAndQuery);
            Assert.True(Asked.Count <= answers.Length, "Extra request: " + Asked[^1]);
            var answer = answers[Asked.Count - 1](r);
            answer.RequestMessage = r;
            return Task.FromResult(answer);
        }
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Answer(int status, string body = "", string? etag = null) => _ =>
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        if (etag != null) r.Headers.TryAddWithoutValidation("ETag", etag);
        return r;
    };

    private static string Error(string code) => $"<Error><Code>{code}</Code><Message>server text</Message></Error>";
    private static S3Client Client(Server server, Action<string>? count = null) => new("https://s3.test", "region", "bucket", "access", "secret", server, count);

    [Fact]
    public async Task File_reading()
    {
        var server = new Server(Answer(200, "data", "\"v1\""), r =>
        {
            Assert.Equal("\"v1\"", r.Headers.GetValues("If-None-Match").Single());
            return Answer(304)(r);
        }, Answer(404, Error("NoSuchKey")));
        using var client = Client(server);
        var first = await client.GetAsync("папка/a b");
        Assert.Equal(("data", "\"v1\""), (Encoding.UTF8.GetString(first.Data!), first.ETag));
        Assert.True((await client.GetAsync("a", first.ETag)).NotModified);
        Assert.Null((await client.GetAsync("none")).Data);
        Assert.Equal("GET /bucket/%D0%BF%D0%B0%D0%BF%D0%BA%D0%B0/a%20b", server.Asked[0]);
    }

    [Fact]
    public async Task List_of_several_pages()
    {
        const string ns = "xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"";
        var server = new Server(
            Answer(200, $"<ListBucketResult {ns}><IsTruncated>true</IsTruncated><NextContinuationToken>a+/=</NextContinuationToken><Contents><Key>p/1</Key></Contents></ListBucketResult>"),
            Answer(200, $"<ListBucketResult {ns}><IsTruncated>false</IsTruncated><Contents><Key>p/2</Key></Contents></ListBucketResult>"));
        using var client = Client(server);
        Assert.Equal(["p/1", "p/2"], await client.ListAsync("p/"));
        Assert.Contains("continuation-token=a%2B%2F%3D&list-type=2&prefix=p%2F", server.Asked[1]);
    }

    [Theory]
    [InlineData(403, "InvalidAccessKeyId", "не знает такого ключа")]
    [InlineData(403, "SignatureDoesNotMatch", "секретный ключ")]
    [InlineData(404, "NoSuchBucket", "Такого бакета нет")]
    [InlineData(403, "RequestTimeTooSkewed", "Часы компьютера")]
    [InlineData(400, "Odd", "ошибкой 400 Odd: server text")]
    public async Task Storage_error_in_plain_words(int status, string code, string text)
    {
        using var client = Client(new Server(Answer(status, Error(code))));
        var ex = await Assert.ThrowsAsync<S3Exception>(() => client.GetAsync("a"));
        Assert.Contains(text, ex.Message);
        Assert.Equal((status, code), (ex.Status, ex.Code));
    }

    [Fact]
    public async Task Not_an_S3_server()
    {
        using var client = Client(new Server(Answer(200, "<html><br>hello")));
        Assert.Contains("не как S3", (await Assert.ThrowsAsync<S3Exception>(() => client.ListAsync(""))).Message);
    }

    [Fact]
    public async Task Temporary_failure_is_repeated_and_every_attempt_is_counted()
    {
        var counted = new List<string>();
        var server = new Server(Answer(503), Answer(200), Answer(403, Error("AccessDenied")), Answer(204));
        using var client = Client(server, counted.Add);
        await client.PutAsync("a", [1]);
        await client.DeleteAsync("a"); // at Cloud.ru a refusal after a change of rights may be temporary
        Assert.Equal(["PUT", "PUT", "DELETE", "DELETE"], counted);
    }

    [Fact]
    public async Task Cancellation_is_not_repeated()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var client = Client(new Server(Answer(200)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("a", null, cts.Token));
    }
}
