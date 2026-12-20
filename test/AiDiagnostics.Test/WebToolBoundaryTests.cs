using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using AiDiagnostics.Tools;

namespace AiDiagnostics.Test;

public class WebToolBoundaryTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    public async Task Tools_UnexpectedArgumentsReturnErrorsWithoutRequests(string arguments)
    {
        using var handler = new StubHandler();
        using var http = new HttpClient(handler);
        using var fetch = new WebFetchTool(1000, handler);
        var search = new WebSearchTool(http, "https://search.example.com", "", 1000);

        Assert.Contains("error", await fetch.ExecuteAsync(arguments, default));
        Assert.Contains("error", await search.ExecuteAsync(arguments, default));
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task Fetch_RedirectToPrivateAddressIsRejectedBeforeSecondRequest()
    {
        using var handler = new StubHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("http://127.0.0.1/secret") },
            },
        };
        using var fetch = new WebFetchTool(1000, handler);

        var result = await fetch.ExecuteAsync("""{"url":"https://example.com"}""", default);

        Assert.Contains("error", result);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task Fetch_RelativeRedirectIsResolvedAndLoopsAreBounded()
    {
        using var handler = new StubHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("/next", UriKind.Relative) },
            },
        };
        using var fetch = new WebFetchTool(1000, handler);

        var result = await fetch.ExecuteAsync("""{"url":"https://example.com/start"}""", default);

        Assert.Contains("重定向次数", JsonDocument.Parse(result).RootElement.GetProperty("error").GetString());
        Assert.Equal(6, handler.Urls.Count);
        Assert.Equal("https://example.com/next", handler.Urls[1]);
    }

    [Fact]
    public async Task Fetch_DecodesUtf8AcrossReadBoundaries()
    {
        using var handler = new StubHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TestStream(Encoding.UTF8.GetBytes("<body>中文😀</body>"), maxRead: 1)),
            },
        };
        using var fetch = new WebFetchTool(1000, handler);

        using var result = JsonDocument.Parse(await fetch.ExecuteAsync("""{"url":"https://example.com"}""", default));

        Assert.Equal("中文😀", result.RootElement.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    public async Task Fetch_DecodesCompressedResponses(string encoding)
    {
        using var handler = WebFetchTool.CreateHandler(
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            (_, _) => ValueTask.FromResult<Stream>(Response("<body>compressed 中文</body>", encoding)));
        using var fetch = new WebFetchTool(1000, handler);

        using var result = JsonDocument.Parse(await fetch.ExecuteAsync("""{"url":"http://public.example.com"}""", default));

        Assert.Equal("compressed 中文", result.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Fetch_DnsMixedPublicAndPrivateAddressesCannotReachConnector()
    {
        var connections = 0;
        using var handler = WebFetchTool.CreateHandler(
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Loopback }),
            (_, _) => { connections++; return ValueTask.FromResult<Stream>(Response("ok")); });
        using var fetch = new WebFetchTool(1000, handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            fetch.ExecuteAsync("""{"url":"http://public.example.com"}""", default));

        Assert.Equal(0, connections);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
    }

    [Fact]
    public async Task Fetch_ConnectsToValidatedIpWithoutSecondDnsLookup()
    {
        var resolutions = 0;
        var connected = new List<IPAddress>();
        using var handler = WebFetchTool.CreateHandler(
            (_, _) => Task.FromResult(new[] { ++resolutions == 1 ? IPAddress.Parse("8.8.8.8") : IPAddress.Loopback }),
            (endpoint, _) =>
            {
                connected.Add(endpoint.Address);
                return ValueTask.FromResult<Stream>(Response("public document"));
            });
        using var fetch = new WebFetchTool(1000, handler);

        var result = await fetch.ExecuteAsync("""{"url":"http://public.example.com"}""", default);

        Assert.Contains("public document", result);
        Assert.Equal(1, resolutions);
        Assert.Equal(IPAddress.Parse("8.8.8.8"), Assert.Single(connected));
    }

    [Fact]
    public async Task Fetch_RedirectHostGetsItsOwnDnsValidation()
    {
        var resolutions = new List<string>();
        var connections = 0;
        using var handler = WebFetchTool.CreateHandler(
            (host, _) =>
            {
                resolutions.Add(host);
                return Task.FromResult(new[] { host == "first.example.com" ? IPAddress.Parse("8.8.8.8") : IPAddress.Loopback });
            },
            (_, _) =>
            {
                connections++;
                return ValueTask.FromResult<Stream>(new TestStream(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 302 Found\r\nLocation: http://second.example.com/secret\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")));
            });
        using var fetch = new WebFetchTool(1000, handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            fetch.ExecuteAsync("""{"url":"http://first.example.com"}""", default));

        Assert.Equal(["first.example.com", "second.example.com"], resolutions);
        Assert.Equal(1, connections);
    }

    [Theory]
    [InlineData("::")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("ff02::1")]
    [InlineData("2002:7f00:0001::")]
    [InlineData("2001:db8::1")]
    [InlineData("100.64.1.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    public void Fetch_NonPublicDnsAddressesAreForbidden(string address) =>
        Assert.True(WebFetchTool.IsForbiddenAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("2606:4700:4700::1111")]
    public void Fetch_PublicAddressesRemainAllowed(string address) =>
        Assert.False(WebFetchTool.IsForbiddenAddress(IPAddress.Parse(address)));

    [Fact]
    public async Task Search_UsesQueryBeforeFragmentAndSkipsMalformedResults()
    {
        using var handler = new StubHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[null,1,{"title":"valid","url":"https://example.com","content":"doc"}]}"""),
            },
        };
        using var http = new HttpClient(handler);
        var search = new WebSearchTool(http, "https://search.example.com/?q=old&key=x#fragment", "", 1000);

        using var result = JsonDocument.Parse(await search.ExecuteAsync("""{"query":"a & b"}""", default));

        Assert.Equal("valid", result.RootElement.GetProperty("results")[0].GetProperty("title").GetString());
        var uri = new Uri(Assert.Single(handler.Urls));
        Assert.Equal(string.Empty, uri.Fragment);
        Assert.DoesNotContain("q=old", uri.Query);
        Assert.Contains("format=json", uri.Query);
        Assert.Contains("a%20%26%20b", uri.Query);
    }

    private static TestStream Response(string body, string? contentEncoding = null)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        if (contentEncoding is not null)
        {
            using var compressed = new MemoryStream();
            Stream compressor = contentEncoding switch
            {
                "gzip" => new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true),
                "deflate" => new DeflateStream(compressed, CompressionMode.Compress, leaveOpen: true),
                "br" => new BrotliStream(compressed, CompressionMode.Compress, leaveOpen: true),
                _ => throw new ArgumentOutOfRangeException(nameof(contentEncoding)),
            };
            using (compressor)
            {
                compressor.Write(payload);
            }
            payload = compressed.ToArray();
        }

        var header = contentEncoding is null ? string.Empty : $"Content-Encoding: {contentEncoding}\r\n";
        var response = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\n{header}Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
        return new TestStream([.. response, .. payload]);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    // HTTP 传输测试的双向流：预置响应，写入的请求直接丢弃，不出网。
    private sealed class TestStream(byte[] response, int maxRead = int.MaxValue) : Stream
    {
        private readonly MemoryStream _response = new(response);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _response.Read(buffer, offset, Math.Min(count, maxRead));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _response.ReadAsync(buffer[..Math.Min(buffer.Length, maxRead)], cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _response.Dispose(); base.Dispose(disposing); }
    }
}
