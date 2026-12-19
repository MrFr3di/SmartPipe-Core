using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Extensions.Http.Json;

namespace SmartPipe.Extensions.Http.Json.Tests;

public sealed class HttpJsonConnectionLifetimeTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancelAfterFirstRecord_ReleasesOnlyTransportSlot(int version)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(version, async context =>
        {
            var aborted = context.RequestAborted;
            using var registration = aborted.Register(() => disconnected.TrySetResult());
            await context.Response.WriteAsync("1\n2", aborted);
            await context.Response.Body.FlushAsync(aborted);
            await Task.Delay(Timeout.InfiniteTimeSpan, aborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }, ct);
        using var client = CreateClient(server, version);
        await using (var run = await Definition(client).StartAsync(ct))
        {
            var first = await run.Outputs.ReadAsync(ct);
            Assert.Equal(1, first.Result.Value);
            await run.CancelAsync(ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(ct));
            Assert.False(run.Outputs.TryRead(out _));
        }

        await disconnected.Task.WaitAsync(ct);
        await AssertNextRunAsync(client, ct);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BrokenResponseAfterCompleteRecord_FaultsAndReleasesSlot(int version)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(version, async context =>
        {
            context.Response.ContentLength = 100;
            await context.Response.WriteAsync("1\n2", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await abort.Task.WaitAsync(ct);
            context.Abort();
        }, ct);
        using var client = CreateClient(server, version);
        await using (var run = await Definition(client).StartAsync(ct))
        {
            try
            {
                Assert.Equal(1, (await run.Outputs.ReadAsync(ct)).Result.Value);
            }
            finally
            {
                abort.TrySetResult();
            }
            var error = await Record.ExceptionAsync(() => run.Completion.WaitAsync(ct));
            Assert.True(error is IOException or HttpRequestException, error?.ToString());
            Assert.Equal(PipelineRunState.Faulted, run.State);
            Assert.False(run.Outputs.TryRead(out _));
        }

        await AssertNextRunAsync(client, ct);
    }

    [Theory]
    [InlineData(1, "gzip")]
    [InlineData(1, "br")]
    [InlineData(2, "gzip")]
    [InlineData(2, "br")]
    public async Task DecodedBodyLimit_RejectsCompressedRecordAndReleasesSlot(int version, string encoding)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        const int limit = 128;
        using var buffer = new MemoryStream();
        await using (Stream encoder = encoding == "gzip"
            ? new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true)
            : new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            await encoder.WriteAsync(Encoding.UTF8.GetBytes(new string(' ', 512) + "1\n"), ct);
        }
        var body = buffer.ToArray();
        Assert.True(body.Length < limit);
        await using var server = await StartServerAsync(version, async context =>
        {
            context.Response.Headers.ContentEncoding = encoding;
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body, context.RequestAborted);
        }, ct);
        using var client = CreateClient(server, version);
        await using (var run = await Definition(client, new HttpNdjsonOptions { MaxUnframedBytes = limit }).StartAsync(ct))
        {
            var error = await Assert.ThrowsAsync<JsonException>(() => run.Completion.WaitAsync(ct));
            Assert.Contains("128-byte limit", error.Message, StringComparison.Ordinal);
            Assert.False(run.Outputs.TryRead(out _));
        }

        await AssertNextRunAsync(client, ct);
    }

    private static async Task<WebApplication> StartServerAsync(int version, RequestDelegate first, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.Http2.MaxStreamsPerConnection = 1;
            options.Listen(IPAddress.Loopback, 0, listen =>
                listen.Protocols = version == 1 ? HttpProtocols.Http1 : HttpProtocols.Http2);
        });
        var server = builder.Build();
        var calls = 0;
        server.Run(context => Interlocked.Increment(ref calls) == 1
            ? first(context)
            : context.Response.WriteAsync("3\n", context.RequestAborted));
        try
        {
            await server.StartAsync(ct);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    private static HttpClient CreateClient(WebApplication server, int version) =>
        new(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            MaxResponseDrainSize = 0,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
            UseProxy = false,
        })
        {
            BaseAddress = new Uri(server.Urls.Single()),
            DefaultRequestVersion = version == 1 ? HttpVersion.Version11 : HttpVersion.Version20,
        };

    private static PipelineDefinition<int, int> Definition(HttpClient client, HttpNdjsonOptions? options = null) =>
        HttpJsonPipelineDefinitionBuilderExtensions.FromHttpNdjson(
            new PipelineKey("connection-lifetime"), client,
            (_, _) => ValueTask.FromResult(new HttpRequestMessage(HttpMethod.Get, "items")
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            }), TestJsonContext.Default.Int32, options).Build();

    private static async Task AssertNextRunAsync(HttpClient client, CancellationToken ct)
    {
        await using var run = await Definition(client).StartAsync(ct);
        await run.Completion.WaitAsync(ct);
        Assert.Equal(3, (await run.Outputs.ReadAsync(ct)).Result.Value);
        Assert.False(run.Outputs.TryRead(out _));
    }
}
