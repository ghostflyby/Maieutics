using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Web;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

public sealed class WebFetchTests
{
    private static readonly IPAddress PublicAddress = IPAddress.Parse("93.184.216.34");
    private static readonly IPAddress SecondPublicAddress = IPAddress.Parse("151.101.1.69");

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.5.4")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("0.0.0.0")]
    [InlineData("100.64.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b:1::7f00:1")]
    [InlineData("2001:20::1")]
    [InlineData("2002:7f00:1::")]
    public void NonPublicAddressesAreRejected(string address)
    {
        Assert.False(WebAddressPolicy.IsPublic(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("93.184.216.34")]
    [InlineData("2606:4700:4700::1111")]
    public void PublicAddressesAreAccepted(string address)
    {
        Assert.True(WebAddressPolicy.IsPublic(IPAddress.Parse(address)));
    }

    [Fact(Timeout = 30_000)]
    public async Task PrivateAddressIsRejectedBeforeTheInnerHandlerRuns()
    {
        var resolver = new SequenceResolver([IPAddress.Loopback]);
        var handler = new ScriptedHandler(TextResponse("should not be reached"));
        using var client = WebFetchClient.CreateForTesting(resolver: resolver, innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://internal.example/"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_forbidden_address", failure.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact(Timeout = 30_000)]
    public async Task RedirectToPrivateAddressIsRejected()
    {
        var resolver = new SequenceResolver([PublicAddress], [IPAddress.Parse("10.1.2.3")]);
        var handler = new ScriptedHandler(
            RedirectResponse("http://internal.example/secret"),
            TextResponse("secret"));
        using var client = WebFetchClient.CreateForTesting(resolver: resolver, innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_forbidden_address", failure.Code);
        Assert.Equal(["public.example", "internal.example"], resolver.Hosts);
        Assert.Single(handler.Requests);
    }

    [Fact(Timeout = 30_000)]
    public async Task DnsAnswerChangeOnRedirectIsRejected()
    {
        var resolver = new SequenceResolver([PublicAddress], [IPAddress.Loopback]);
        var handler = new ScriptedHandler(RedirectResponse("/next"), TextResponse("secret"));
        using var client = WebFetchClient.CreateForTesting(resolver: resolver, innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/start"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_forbidden_address", failure.Code);
        Assert.Equal(["public.example", "public.example"], resolver.Hosts);
        Assert.Single(handler.Requests);
    }

    [Fact(Timeout = 30_000)]
    public async Task EveryResolvedAddressMustBePublic()
    {
        var resolver = new SequenceResolver([PublicAddress, IPAddress.Loopback]);
        var handler = new ScriptedHandler(TextResponse("should not be reached"));
        using var client = WebFetchClient.CreateForTesting(resolver: resolver, innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://mixed.example/"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_forbidden_address", failure.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact(Timeout = 30_000)]
    public async Task HandlerPinsValidatedAddressesAndHttp11WithoutResolvingAgain()
    {
        var resolver = new SequenceResolver([PublicAddress, SecondPublicAddress]);
        var handler = new ScriptedHandler(TextResponse("ok"));
        using var client = WebFetchClient.CreateForTesting(resolver: resolver, innerHandler: handler);

        await client.FetchAsync(new Uri("https://public.example/"), null, null,
            TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal([PublicAddress, SecondPublicAddress], request.PinnedAddresses);
        Assert.Equal(HttpVersion.Version11, request.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
        Assert.Equal(["public.example"], resolver.Hosts);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://public.example/file")]
    [InlineData("https://user:secret@public.example/")]
    public async Task NonHttpOrCredentialedTargetsAreRejected(string url)
    {
        var handler = new ScriptedHandler(TextResponse("should not be reached"));
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri(url), null, null, TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_scheme_forbidden", failure.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact(Timeout = 30_000)]
    public async Task RedirectCountIsBounded()
    {
        var resolver = new SequenceResolver([PublicAddress]);
        var handler = new ScriptedHandler(
            RedirectResponse("https://public.example/1"),
            RedirectResponse("https://public.example/2"),
            RedirectResponse("https://public.example/3"),
            TextResponse("never"));
        var options = new WebFetchOptions { MaximumRedirects = 2 };
        using var client = WebFetchClient.CreateForTesting(options, resolver, handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_too_many_redirects", failure.Code);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task RedirectWithoutLocationIsATypedFailure()
    {
        var resolver = new SequenceResolver([PublicAddress]);
        var handler = new ScriptedHandler(RedirectResponse(null));
        using var client = WebFetchClient.CreateForTesting(resolver: resolver, innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_redirect_invalid", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task OversizedBodyIsTruncatedAtTheByteCeiling()
    {
        var resolver = new SequenceResolver([PublicAddress]);
        var handler = new ScriptedHandler(TextResponse(new string('x', 500)));
        var options = new WebFetchOptions { MaximumResponseBytes = 32 };
        using var client = WebFetchClient.CreateForTesting(options, resolver, handler);

        var result = await client.FetchAsync(new Uri("https://public.example/"), null, null,
            TestContext.Current.CancellationToken);

        Assert.True(result.Truncated);
        Assert.True(result.BodyTruncated);
        Assert.False(result.ContentTruncated);
        Assert.Equal(32, result.Bytes);
        Assert.Equal(32, Content(result).Length);
    }

    [Fact(Timeout = 30_000)]
    public async Task TextCharacterLimitIsReportedSeparatelyFromBodyBytes()
    {
        var resolver = new SequenceResolver([PublicAddress]);
        var handler = new ScriptedHandler(TextResponse("a long response"));
        using var client = WebFetchClient.CreateForTesting(new WebFetchOptions(), resolver, handler);

        var result = await client.FetchAsync(new Uri("https://public.example/"), null, 5,
            TestContext.Current.CancellationToken);

        Assert.True(result.Truncated);
        Assert.True(result.ContentTruncated);
        Assert.False(result.BodyTruncated);
    }

    [Fact(Timeout = 30_000)]
    public async Task ClientSendsGetWithUserAgentAndCapsTheDecodedBody()
    {
        var options = new WebFetchOptions
        {
            MaximumResponseBytes = 32,
            UserAgent = "test-agent"
        };
        var handler = new ScriptedHandler(TextResponse(new string('x', 100)));
        using var client = WebFetchClient.CreateForTesting(
            options,
            new SequenceResolver([PublicAddress]),
            handler);

        var result = await client.FetchAsync(
            new Uri("https://public.example/"),
            null,
            null,
            TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("test-agent", request.UserAgent);
        Assert.Equal(32, result.Bytes);
        Assert.True(result.BodyTruncated);
    }

    [Fact(Timeout = 30_000)]
    public async Task GuardHandlerEnforcesAddressPolicyWhenUsedDirectly()
    {
        var resolver = new SequenceResolver([IPAddress.Loopback], [PublicAddress]);
        var inner = new ScriptedHandler(TextResponse("ok"));
        using var invoker = new HttpMessageInvoker(
            WebFetchHttpHandler.CreateForTesting(resolver: resolver, innerHandler: inner));

        using var localRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("https://localhost/secret"));
        var localFailure = await Assert.ThrowsAsync<WebFetchGuardException>(() =>
            invoker.SendAsync(localRequest, TestContext.Current.CancellationToken));
        Assert.Equal("web_fetch_forbidden_address", localFailure.Code);

        using var privateRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("https://private.example/"));
        var privateFailure = await Assert.ThrowsAsync<WebFetchGuardException>(() =>
            invoker.SendAsync(privateRequest, TestContext.Current.CancellationToken));
        Assert.Equal("web_fetch_forbidden_address", privateFailure.Code);
        Assert.Empty(inner.Requests);

        using var publicRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("https://public.example/"));
        using var ok = await invoker.SendAsync(publicRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var request = Assert.Single(inner.Requests);
        Assert.Equal([PublicAddress], request.PinnedAddresses);
        Assert.Equal(HttpVersion.Version11, request.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
    }

    [Fact]
    public void SynchronousSendIsRejected()
    {
        var resolver = new SequenceResolver([PublicAddress]);
        var inner = new ScriptedHandler(TextResponse("should not be reached"));
        using var invoker = new HttpMessageInvoker(
            WebFetchHttpHandler.CreateForTesting(resolver: resolver, innerHandler: inner));

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://public.example/"));
        Assert.Throws<NotSupportedException>(() => invoker.Send(request, TestContext.Current.CancellationToken));
        Assert.Empty(resolver.Hosts);
        Assert.Empty(inner.Requests);
    }

    [Fact]
    public void CreateForTestingStillValidatesOptionsWhenInnerHandlerIsSupplied()
    {
        using var inner = new ScriptedHandler(TextResponse("unused"));
        var invalid = new WebFetchOptions { MaximumResponseBytes = 0 };

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WebFetchHttpHandler.CreateForTesting(invalid, innerHandler: inner));
    }

    [Fact]
    public void DisposingClientDisposesUnderlyingHandler()
    {
        var handler = new ScriptedHandler(TextResponse("ok"));
        var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: handler);

        Assert.False(handler.Disposed);
        client.Dispose();
        Assert.True(handler.Disposed);
    }

    [Fact(Timeout = 30_000)]
    public async Task RedirectAndHttpErrorResponsesDoNotReadBody()
    {
        var redirectBodyRead = false;
        var errorBodyRead = false;
        var handler = new ScriptedHandler(
            () =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Content = new ThrowingOnReadContent(() => redirectBodyRead = true)
                };
                response.Headers.TryAddWithoutValidation("Location", "https://public.example/missing");
                return response;
            },
            () => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new ThrowingOnReadContent(() => errorBodyRead = true)
            });
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/start"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_http_error", failure.Code);
        Assert.False(redirectBodyRead);
        Assert.False(errorBodyRead);
    }

    [Fact(Timeout = 30_000)]
    public async Task BodyReadTimeoutIsReportedAsWebFetchTimeout()
    {
        var clock = new FakeTimeProvider();
        var bodyReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WebFetchOptions
        {
            Timeout = TimeSpan.FromSeconds(5),
            TimeProvider = clock
        };
        var handler = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new BlockingReadStream(bodyReadStarted))
        });
        using var client = WebFetchClient.CreateForTesting(
            options,
            new SequenceResolver([PublicAddress]),
            handler);

        var fetch = client.FetchAsync(new Uri("https://public.example/slow-body"), null, null,
            TestContext.Current.CancellationToken);
        await bodyReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(6));

        var failure = await Assert.ThrowsAsync<AgentToolException>(() => fetch);
        Assert.Equal("web_fetch_timeout", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task BodyReadCancellationRemainsCancellation()
    {
        var bodyReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var handler = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new BlockingReadStream(bodyReadStarted))
        });
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: handler);

        var fetch = client.FetchAsync(new Uri("https://public.example/cancel-body"), null, null, cancellation.Token);
        await bodyReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
    }

    [Fact(Timeout = 30_000)]
    public async Task BodyReadIoFailureIsReportedAsTransportFailure()
    {
        var handler = new ScriptedHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new FailingReadStream())
        });
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: handler);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/broken-body"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_transport_failed", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task ProductionPipelinePinsAddressesDecompressesAndDisablesAutoRedirect()
    {
        var connectedEndpoints = new List<IPEndPoint>();
        var wireRequests = new List<string>();
        var gzipBody = CompressGzip(Encoding.UTF8.GetBytes(new string('a', 128)));
        var rawRedirect = Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\n" +
            "Location: http://public.example/final\r\n" +
            "Content-Length: 0\r\n" +
            "Connection: close\r\n\r\n");
        var rawFinalHeader = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/plain\r\n" +
            "Content-Encoding: gzip\r\n" +
            $"Content-Length: {gzipBody.Length}\r\n" +
            "Connection: close\r\n\r\n");
        var rawFinal = new byte[rawFinalHeader.Length + gzipBody.Length];
        rawFinalHeader.CopyTo(rawFinal, 0);
        gzipBody.CopyTo(rawFinal, rawFinalHeader.Length);

        var streams = new Queue<byte[]>([rawRedirect, rawFinal]);
        var authorizedUris = new List<Uri>();
        var options = new WebFetchOptions
        {
            MaximumResponseBytes = 32,
            UserAgent = "pin-check-agent"
        };
        using var client = WebFetchClient.CreateWithConnectorForTesting(
            (endpoint, _) =>
            {
                connectedEndpoints.Add(endpoint);
                if (endpoint.Address.Equals(PublicAddress))
                    throw new SocketException((int)SocketError.ConnectionRefused);
                var stream = new InMemoryHttpStream(streams.Dequeue(), wireRequests.Add);
                return ValueTask.FromResult<Stream>(stream);
            },
            options,
            new SequenceResolver([PublicAddress, SecondPublicAddress], [SecondPublicAddress]));

        var result = await client.FetchAsync(
            new Uri("http://public.example/start"),
            (target, _) =>
            {
                authorizedUris.Add(target);
                return ValueTask.CompletedTask;
            },
            null,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                new IPEndPoint(PublicAddress, 80),
                new IPEndPoint(SecondPublicAddress, 80),
                new IPEndPoint(SecondPublicAddress, 80)
            ],
            connectedEndpoints);
        Assert.Equal(
            [new Uri("http://public.example/start"), new Uri("http://public.example/final")],
            authorizedUris);
        Assert.Equal(1, result.Redirects);
        Assert.True(result.BodyTruncated);
        Assert.Equal(32, result.Bytes);
        Assert.Equal(new string('a', 32), Content(result));
        Assert.Equal(2, wireRequests.Count);
        Assert.StartsWith("GET /start HTTP/1.1\r\n", wireRequests[0], StringComparison.Ordinal);
        Assert.Contains("User-Agent: pin-check-agent\r\n", wireRequests[0], StringComparison.Ordinal);
        Assert.StartsWith("GET /final HTTP/1.1\r\n", wireRequests[1], StringComparison.Ordinal);
    }

    [Fact(Timeout = 30_000)]
    public async Task FetchDeadlineUsesTheConfiguredClock()
    {
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new WebFetchOptions
        {
            Timeout = TimeSpan.FromSeconds(5),
            TimeProvider = clock
        };
        using var client = WebFetchClient.CreateForTesting(
            options,
            new SequenceResolver([PublicAddress]),
            new BlockingHandler(started));

        var fetch = client.FetchAsync(new Uri("https://public.example/"), null, null,
            TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(6));

        var failure = await Assert.ThrowsAsync<AgentToolException>(() => fetch);
        Assert.Equal("web_fetch_timeout", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task CallerCancellationRemainsCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new BlockingHandler(started));

        var fetch = client.FetchAsync(new Uri("https://public.example/"), null, null, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(0)]
    [InlineData(200_001)]
    public async Task CharacterBudgetIsBounded(int maximumCharacters)
    {
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("unused")));

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/"), null, maximumCharacters,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_invalid_arguments", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task HtmlResponseIsConvertedToMarkdownWithoutScripts()
    {
        const string html = """
                            <!doctype html>
                            <html><head><title>Docs title</title><style>.hidden{display:none}</style></head>
                            <body>
                            <h1>Heading</h1>
                            <p>Read <a href="/guide">the guide</a> and <strong>more</strong>.</p>
                            <script>alert('secret')</script>
                            <pre><code class="language-cs">var x = 1 &lt; 2;</code></pre>
                            </body></html>
                            """;
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(Response(200, "text/html; charset=utf-8", html)));

        var result = await client.FetchAsync(new Uri("https://example.com/start"), null, null,
            TestContext.Current.CancellationToken);

        Assert.Equal("markdown", result.Kind);
        Assert.Equal("Docs title", result.Title);
        Assert.Contains("# Heading", Content(result));
        Assert.Contains("[the guide](https://example.com/guide)", Content(result));
        Assert.Contains("**more**", Content(result));
        Assert.Contains("```cs", Content(result));
        Assert.Contains("var x = 1 < 2;", Content(result));
        Assert.DoesNotContain("secret", Content(result));
        Assert.DoesNotContain("display:none", Content(result));
    }

    [Fact]
    public void HtmlLinksDoNotPreserveExecutableSchemes()
    {
        var document = HtmlMarkdown.Convert(
            """<p><a href="javascript:alert(1)">click</a> <a href="mailto:x@example.com">mail</a></p>""",
            new Uri("https://example.com/"),
            10_000);

        Assert.Contains("click", document.Content);
        Assert.DoesNotContain("javascript:", document.Content);
        Assert.DoesNotContain("mailto:", document.Content);
    }

    [Fact]
    public void HtmlConversionIsCharacterBounded()
    {
        var document = HtmlMarkdown.Convert(
            $"<p>{new string('a', 200)}</p>",
            new Uri("https://example.com/"),
            50);

        Assert.True(document.Truncated);
        Assert.True(document.Content.Length <= 50 + "\n\n[truncated]".Length);
        Assert.EndsWith("[truncated]", document.Content);
    }

    [Fact]
    public void OrderedListsNumberItemsPerList()
    {
        var document = HtmlMarkdown.Convert(
            "<ol><li>One</li><li>Two</li></ol>",
            new Uri("https://example.com/"),
            10_000);

        Assert.Contains("1. One", document.Content);
        Assert.Contains("2. Two", document.Content);
    }

    [Fact]
    public void NestedOrderedListsRestartTheirOwnNumbering()
    {
        var document = HtmlMarkdown.Convert(
            "<ol><li>Outer one<ol><li>Inner one</li><li>Inner two</li></ol></li><li>Outer two</li></ol>",
            new Uri("https://example.com/"),
            10_000);

        Assert.Contains("1. Outer one", document.Content);
        Assert.Contains("1. Inner one", document.Content);
        Assert.Contains("2. Inner two", document.Content);
        Assert.Contains("2. Outer two", document.Content);
    }

    [Fact(Timeout = 30_000)]
    public async Task PlainTextResponseIsReturnedWithoutConversion()
    {
        var body = Encoding.Latin1.GetBytes("caf\u00e9");
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(BytesResponse(200, "text/plain; charset=iso-8859-1", body)));

        var result = await client.FetchAsync(new Uri("https://example.com/notes.txt"), null, null,
            TestContext.Current.CancellationToken);

        Assert.Equal("text", result.Kind);
        Assert.Equal("caf\u00e9", Content(result));
    }

    [Fact(Timeout = 30_000)]
    public async Task MissingContentTypeIsSniffed()
    {
        const string html = "<html><body><h2>Sniffed</h2></body></html>";
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(Response(200, null, html)));

        var result = await client.FetchAsync(new Uri("https://example.com/page"), null, null,
            TestContext.Current.CancellationToken);

        Assert.Equal("markdown", result.Kind);
        Assert.Contains("## Sniffed", Content(result));
    }

    [Fact(Timeout = 30_000)]
    public async Task BinaryResponseIsSummarizedInsteadOfDecoded()
    {
        var body = Encoding.ASCII.GetBytes("\u0000\u0001PNG");
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(
                BytesResponse(200, "image/png", body, "attachment; filename=\"photo.png\"")));

        var result = await client.FetchAsync(new Uri("https://example.com/photo"), null, null,
            TestContext.Current.CancellationToken);

        Assert.Equal("binary", result.Kind);
        Assert.Contains("Binary response", Content(result));
        Assert.Contains("image/png", Content(result));
        Assert.Equal("photo.png", result.FileName);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("attachment; filename*=UTF-8''photo%ZZ.png")]
    [InlineData("attachment; filename*=UTF-8''photo%")]
    [InlineData("attachment; filename*=UTF-8''")]
    public async Task MalformedExtendedFilenameFallsBackToNoName(string contentDisposition)
    {
        var body = Encoding.ASCII.GetBytes("\u0000PNG");
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(BytesResponse(200, "image/png", body, contentDisposition)));

        var result = await client.FetchAsync(new Uri("https://example.com/photo"), null, null,
            TestContext.Current.CancellationToken);

        Assert.Equal("binary", result.Kind);
        Assert.Null(result.FileName);
    }

    [Fact(Timeout = 30_000)]
    public async Task HttpErrorIsATypedFailure()
    {
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("not found", statusCode: 404)));

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://example.com/missing"), null, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_http_error", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task AuthorizerRunsOnEveryRedirectHopBeforeDnsResolution()
    {
        var calls = 0;
        var resolver = new SequenceResolver([PublicAddress]);
        var handler = new ScriptedHandler(RedirectResponse("/next"), TextResponse("never"));
        using var client = WebFetchClient.CreateForTesting(resolver: resolver, innerHandler: handler);

        ValueTask Authorize(Uri uri, CancellationToken cancellationToken)
        {
            calls++;
            if (calls == 2)
                throw new AgentToolException("web_fetch_forbidden", "The redirect hop is denied.");
            return ValueTask.CompletedTask;
        }

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            client.FetchAsync(new Uri("https://public.example/start"), Authorize, null,
                TestContext.Current.CancellationToken));

        Assert.Equal("web_fetch_forbidden", failure.Code);
        Assert.Equal(2, calls);
        Assert.Single(resolver.Hosts);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void NetPolicyDenialsWinAndAllowlistsNarrow()
    {
        var denied = Policy(("example.com", [], []));
        Assert.False(WebPermissionSurface.IsAllowed(denied, new Uri("https://example.com/")));
        Assert.False(WebPermissionSurface.IsAllowed(denied, new Uri("https://other.example/")));

        var denyAll = Policy(("", [], []), denyAll: true);
        Assert.False(WebPermissionSurface.IsAllowed(denyAll, new Uri("https://example.com/")));

        var narrowed = Policy(("", ["allowed.example"], []));
        Assert.True(WebPermissionSurface.IsAllowed(narrowed, new Uri("https://allowed.example/")));
        Assert.False(WebPermissionSurface.IsAllowed(narrowed, new Uri("https://example.com/")));

        var portSpecific = Policy(("", ["example.com:443"], []));
        Assert.True(WebPermissionSurface.IsAllowed(portSpecific, new Uri("https://example.com/")));
        Assert.False(WebPermissionSurface.IsAllowed(portSpecific, new Uri("https://example.com:8443/")));
    }

    [Fact]
    public void HostSuffixLookalikeDoesNotMatchAnExactGrant()
    {
        var policy = Policy(("", ["example.com"], []));
        Assert.False(WebPermissionSurface.IsAllowed(policy, new Uri("https://example.com.evil/")));
    }

    [Fact]
    public void EmptyNetPolicyDeniesTheTool()
    {
        var policy = PermissionLayerStore.Build([], new VariableTable(new NoVariables()));
        Assert.False(WebPermissionSurface.IsAllowed(policy, new Uri("https://example.com/")));
    }

    [Fact]
    public void ExplicitDenyWinsOverAnAllow()
    {
        var policy = Policy(("example.com", ["example.com"], []));
        Assert.False(WebPermissionSurface.IsAllowed(policy, new Uri("https://example.com/")));
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolEnforcesTheSessionNetPolicy()
    {
        var app = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Net] = new() { Deny = ["example.com"] }
            }
        };
        var acquirer = new PermissionPolicyAcquirer(
            () => new FixedLayerSource(app),
            new NoVariables());
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("should not be reached")));
        var functions = new WebFetchFunctions(client, acquirer);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            functions.Functions[0].InvokeAsync(
                Arguments("https://example.com/", AgentSessionId.Create()),
                TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("web_fetch_forbidden", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task WorkspaceWriteDefaultDeniesWebFetch()
    {
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("should not be reached")));
        var functions = new WebFetchFunctions(
            client,
            TestPermissionPolicies.Unconfigured());

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            functions.Functions[0].InvokeAsync(
                Arguments("https://example.com/", AgentSessionId.Create()),
                TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("web_fetch_forbidden", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task MissingPermissionPolicyDeniesWebFetch()
    {
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("should not be reached")));
        var functions = new WebFetchFunctions(client);

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            functions.Functions[0].InvokeAsync(
                Arguments("https://example.com/", AgentSessionId.Create()),
                TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("web_fetch_forbidden", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task ExplicitNetAllowPermitsWebFetch()
    {
        var app = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Net] = new() { Allow = ["example.com"] }
            }
        };
        var acquirer = new PermissionPolicyAcquirer(
            () => new FixedLayerSource(app),
            new NoVariables());
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("allowed")));
        var functions = new WebFetchFunctions(client, acquirer);

        var result = await functions.Functions[0].InvokeAsync(
            Arguments("https://example.com/", AgentSessionId.Create()),
            TestContext.Current.CancellationToken);

        var element = Assert.IsType<JsonElement>(result);
        var fetch = element.Deserialize(WebFetchJsonSerializerContext.Default.WebFetchResult);
        Assert.NotNull(fetch);
        Assert.Equal("allowed", Content(fetch));
    }

    [Fact(Timeout = 30_000)]
    public async Task FullAccessPresetPermitsWebFetch()
    {
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("full access")));
        var functions = new WebFetchFunctions(
            client,
            TestPermissionPolicies.Unconfigured(PermissionPreset.FullAccess));

        var result = await functions.Functions[0].InvokeAsync(
            Arguments("https://example.com/", AgentSessionId.Create()),
            TestContext.Current.CancellationToken);

        var element = Assert.IsType<JsonElement>(result);
        var fetch = element.Deserialize(WebFetchJsonSerializerContext.Default.WebFetchResult);
        Assert.NotNull(fetch);
        Assert.Equal("full access", Content(fetch));
    }

    [Fact(Timeout = 30_000)]
    public async Task ReadOnlyPresetDeniesWebFetchWithoutAnExplicitGrant()
    {
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(TextResponse("should not be reached")));
        var functions = new WebFetchFunctions(
            client,
            TestPermissionPolicies.Unconfigured(PermissionPreset.ReadOnly));

        var failure = await Assert.ThrowsAsync<AgentToolException>(() =>
            functions.Functions[0].InvokeAsync(
                Arguments("https://example.com/", AgentSessionId.Create()),
                TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("web_fetch_forbidden", failure.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolReturnsTheStructuredFetchResult()
    {
        var app = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Net] = new() { Allow = ["example.com"] }
            }
        };
        var acquirer = new PermissionPolicyAcquirer(
            () => new FixedLayerSource(app),
            new NoVariables());
        using var client = WebFetchClient.CreateForTesting(
            resolver: new SequenceResolver([PublicAddress]),
            innerHandler: new ScriptedHandler(Response(200, "text/plain", "hello")));
        var functions = new WebFetchFunctions(client, acquirer);

        var result = await functions.Functions[0].InvokeAsync(
            Arguments("https://example.com/", AgentSessionId.Create()),
            TestContext.Current.CancellationToken);

        var element = Assert.IsType<JsonElement>(result);
        var fetch = element.Deserialize(WebFetchJsonSerializerContext.Default.WebFetchResult);
        Assert.NotNull(fetch);
        Assert.Equal("hello", Content(fetch));
        Assert.Equal("https://example.com/", fetch.Url);
    }

    private static string Content(WebFetchResult result) => Assert.IsType<string>(result.Content);

    private static AIFunctionArguments Arguments(string url, AgentSessionId sessionId)
    {
        var context = new AgentToolContext(
            sessionId,
            AgentRunId.Create(),
            AgentToolCallId.Create(),
            static (_, _) => ValueTask.CompletedTask);
        return new AIFunctionArguments(new Dictionary<string, object?> { ["url"] = url })
        {
            Context = new Dictionary<object, object?>
            {
                [typeof(AgentToolContext)] = context
            }
        };
    }

    private static Func<HttpResponseMessage> TextResponse(string body, int statusCode = 200) =>
        Response(statusCode, "text/plain", body);

    private static Func<HttpResponseMessage> Response(
        int statusCode,
        string? contentType,
        string body,
        string? contentDisposition = null) =>
        BytesResponse(statusCode, contentType, Encoding.UTF8.GetBytes(body), contentDisposition);

    private static Func<HttpResponseMessage> BytesResponse(
        int statusCode,
        string? contentType,
        byte[] body,
        string? contentDisposition = null) =>
        () =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)statusCode)
            {
                Content = new ByteArrayContent(body)
            };
            if (contentType is not null)
                response.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            if (contentDisposition is not null)
                response.Content.Headers.TryAddWithoutValidation("Content-Disposition", contentDisposition);
            return response;
        };

    private static Func<HttpResponseMessage> RedirectResponse(string? location) =>
        () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            if (location is not null)
                response.Headers.TryAddWithoutValidation("Location", location);
            return response;
        };

    private static EffectivePolicy Policy(
        (string Host, string[] Allow, string[] Deny) rule,
        bool denyAll = false)
    {
        var kinds = new Dictionary<PermissionKind, PermissionKindRules>();
        if (rule.Host.Length > 0 || rule.Allow.Length > 0 || rule.Deny.Length > 0 || denyAll)
        {
            kinds[PermissionKind.Net] = new PermissionKindRules
            {
                Allow = rule.Allow,
                Deny = rule.Host.Length > 0 ? [rule.Host] : rule.Deny,
                DenyAll = denyAll
            };
        }

        return PermissionLayerStore.Build(
            [new PermissionLayer { Kinds = kinds }],
            new VariableTable(new NoVariables()));
    }

    private sealed class SequenceResolver(params IPAddress[][] answers) : IWebAddressResolver
    {
        private int _index;

        internal List<string> Hosts { get; } = [];

        public ValueTask<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Hosts.Add(host);
            var answer = answers[Math.Min(_index, answers.Length - 1)];
            _index++;
            return ValueTask.FromResult<IReadOnlyList<IPAddress>>(answer);
        }
    }

    private static byte[] CompressGzip(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(payload, 0, payload.Length);
        return output.ToArray();
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        Version Version,
        HttpVersionPolicy VersionPolicy,
        string UserAgent,
        IReadOnlyList<IPAddress>? PinnedAddresses);

    private sealed class ScriptedHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        internal List<RecordedRequest> Requests { get; } = [];

        internal bool Disposed { get; private set; }

        protected override HttpResponseMessage Send(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Synchronous requests must not reach the inner handler.");
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WebFetchHttpHandler.TryGetPinnedAddresses(request, out var addresses);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.Version,
                request.VersionPolicy,
                request.Headers.UserAgent.ToString(),
                addresses));
            var factory = responses[Math.Min(Requests.Count - 1, responses.Length - 1)];
            return Task.FromResult(factory());
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingOnReadContent(Action onRead) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            onRead();
            throw new InvalidOperationException("Response body must not be read.");
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            onRead();
            throw new InvalidOperationException("Response body must not be read.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class BlockingReadStream(TaskCompletionSource started) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("Simulated stream reset."));

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Simulated stream reset.");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class InMemoryHttpStream(byte[] responseBytes, Action<string> onRequestWritten) : Stream
    {
        private readonly MemoryStream _requestBuffer = new();
        private readonly TaskCompletionSource _requestReady =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _readOffset;
        private bool _recorded;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _requestBuffer.Write(buffer);
            if (_recorded) return;
            var text = Encoding.ASCII.GetString(_requestBuffer.GetBuffer(), 0, (int)_requestBuffer.Length);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                _recorded = true;
                onRequestWritten(text);
                _requestReady.TrySetResult();
            }
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await _requestReady.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var remaining = responseBytes.Length - _readOffset;
            if (remaining <= 0) return 0;
            var count = Math.Min(remaining, buffer.Length);
            responseBytes.AsSpan(_readOffset, count).CopyTo(buffer.Span);
            _readOffset += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class BlockingHandler(TaskCompletionSource started) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }

    private sealed class FixedLayerSource(PermissionLayer app) : IPermissionLayerSource
    {
        public PermissionLayer AppDefaults => app;

        public PermissionLayer? WorkspaceProfile => null;

        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => null;
    }

    private sealed class NoVariables : IPermissionVariableSource
    {
        public string? GetVariable(string name) => null;
    }
}
