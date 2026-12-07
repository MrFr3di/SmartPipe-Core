using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using BenchmarkDotNet.Attributes;
using SmartPipe.Core;
using SmartPipe.Extensions.Http;

namespace SmartPipe.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("RuntimeIo")]
public class HttpSourceCorrelationBenchmarks
{
    private const int RecordCount = 1_024;
    private static readonly byte[] Body = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1\n", RecordCount)));

    private HttpClient _client = null!;
    private HttpListener? _listener;
    private Task? _server;
    private PipelineComponent<IPipelineSource<int>> _source = null!;

    [Params(false, true)]
    public bool UseLoopback { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var uri = new Uri("http://127.0.0.1/");
        if (UseLoopback)
        {
            using var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
            uri = new Uri($"http://127.0.0.1:{port}/");

            _listener = new HttpListener();
            _listener.Prefixes.Add(uri.AbsoluteUri);
            _listener.Start();
            _server = ServeResponsesAsync(_listener);
            _client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        }
        else
        {
            _client = new HttpClient(new BufferedResponseHandler());
        }

        _source = HttpPipelineComponents.Source<int>(
            _client,
            (_, _) => ValueTask.FromResult(new HttpRequestMessage(HttpMethod.Get, uri)),
            ReadRecordsAsync);
    }

    [Benchmark(OperationsPerInvoke = RecordCount)]
    public async Task<int> ReadResponse()
    {
        var context = new PipelineActivationContext(new PipelineKey("http-correlation"), Guid.NewGuid());
        await using var source = await _source.Activator(context, CancellationToken.None);
        await source.InitializeAsync();
        var count = 0;
        var sum = 0;
        await foreach (var envelope in source.ReadEnvelopesAsync())
        {
            count++;
            sum += envelope.Payload;
        }

        if (count != RecordCount || sum != RecordCount)
            throw new InvalidOperationException("The HTTP source benchmark received unexpected records.");

        return sum;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _client?.Dispose();
        _listener?.Close();
        _server?.GetAwaiter().GetResult();
    }

    private static async IAsyncEnumerable<int> ReadRecordsAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await reader.ReadLineAsync(ct) is { } line)
            yield return int.Parse(line, CultureInfo.InvariantCulture);
    }

    private static async Task ServeResponsesAsync(HttpListener listener)
    {
        try
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                using var response = context.Response;
                response.ContentLength64 = Body.Length;
                await response.OutputStream.WriteAsync(Body);
            }
        }
        catch (HttpListenerException) when (!listener.IsListening)
        {
        }
        catch (ObjectDisposedException) when (!listener.IsListening)
        {
        }
    }

    private sealed class BufferedResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) });
    }
}
