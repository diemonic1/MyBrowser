using System.Net;

namespace MyBrowser.UnitTests;

/// <summary>Клиент хранилища — против поддельного сервера в памяти, без сети.</summary>
public class S3ClientTests
{
    private sealed class Server(params Func<HttpRequestMessage, HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Asked.Add(r.Method + " " + r.RequestUri!.PathAndQuery);
            Assert.True(Asked.Count <= answers.Length, "Лишний запрос: " + Asked[^1]);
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

    private static string Error(string code) => $"<Error><Code>{code}</Code><Message>текст сервера</Message></Error>";
    private static S3Client Client(Server server, Action<string>? count = null) => new("https://s3.test", "region", "bucket", "access", "secret", server, count);

    [Fact]
    public async Task Чтение_файла()
    {
        var server = new Server(Answer(200, "данные", "\"v1\""), r =>
        {
            Assert.Equal("\"v1\"", r.Headers.GetValues("If-None-Match").Single());
            return Answer(304)(r);
        }, Answer(404, Error("NoSuchKey")));
        using var client = Client(server);
        var first = await client.GetAsync("папка/a b");
        Assert.Equal(("данные", "\"v1\""), (Encoding.UTF8.GetString(first.Data!), first.ETag));
        Assert.True((await client.GetAsync("a", first.ETag)).NotModified);
        Assert.Null((await client.GetAsync("нет")).Data);
        Assert.Equal("GET /bucket/%D0%BF%D0%B0%D0%BF%D0%BA%D0%B0/a%20b", server.Asked[0]);
    }

    [Fact]
    public async Task Список_из_нескольких_страниц()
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
    [InlineData(400, "Странная", "ошибкой 400 Странная: текст сервера")]
    public async Task Ошибка_хранилища_понятными_словами(int status, string code, string text)
    {
        using var client = Client(new Server(Answer(status, Error(code))));
        var ex = await Assert.ThrowsAsync<S3Exception>(() => client.GetAsync("a"));
        Assert.Contains(text, ex.Message);
        Assert.Equal((status, code), (ex.Status, ex.Code));
    }

    [Fact]
    public async Task Не_S3_сервер()
    {
        using var client = Client(new Server(Answer(200, "<html><br>привет")));
        Assert.Contains("не как S3", (await Assert.ThrowsAsync<S3Exception>(() => client.ListAsync(""))).Message);
    }

    [Fact]
    public async Task Временный_сбой_повторяется_и_каждая_попытка_считается()
    {
        var counted = new List<string>();
        var server = new Server(Answer(503), Answer(200), Answer(403, Error("AccessDenied")), Answer(204));
        using var client = Client(server, counted.Add);
        await client.PutAsync("a", [1]);
        await client.DeleteAsync("a"); // у Cloud.ru отказ после смены прав бывает временным
        Assert.Equal(["PUT", "PUT", "DELETE", "DELETE"], counted);
    }

    [Fact]
    public async Task Отмена_не_повторяется()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var client = Client(new Server(Answer(200)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("a", null, cts.Token));
    }
}
