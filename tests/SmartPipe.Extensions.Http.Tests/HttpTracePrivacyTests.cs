using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using SmartPipe.Core;
using SmartPipe.Extensions.Http;

namespace SmartPipe.Extensions.Http.Tests;

public sealed partial class HttpPipelineComponentsTests
{
    [Fact]
    public async Task TransportFailure_KeepsCallerErrorWithoutExportingAuthorizationInPipelineActivities()
    {
        const string token = "SP231-HTTP-CANARY";
        var stopped = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SmartPipeDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("http-privacy").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var client = new HttpClient(new RecordingHandler((request, _) =>
            Task.FromException<HttpResponseMessage>(
                new HttpRequestException($"Rejected {request.Headers.Authorization}"))));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var definition = HttpPipelineDefinitionBuilderExtensions.FromHttp<string>(
                new PipelineKey("http-privacy"),
                client,
                (_, _) => ValueTask.FromResult(new HttpRequestMessage(HttpMethod.Get, "https://example.test/")),
                ReadTextAsync)
            .Build();

        var error = await RunSourceExpectingFailureAndDisposeAsync(definition);
        Assert.Contains(token, Assert.IsType<HttpRequestException>(error).Message, StringComparison.Ordinal);

        var activities = stopped.Where(activity => activity.TraceId == parent.TraceId).ToArray();
        Assert.Contains(activities, activity =>
            activity.OperationName == "Pipeline.Run" && activity.Status == ActivityStatusCode.Error);
        foreach (var activity in activities)
        {
            AssertSafe(activity.DisplayName);
            AssertSafe(activity.StatusDescription);
            foreach (var tag in activity.TagObjects)
                AssertSafe(tag);
            foreach (var entry in activity.Events)
            {
                AssertSafe(entry.Name);
                foreach (var tag in entry.Tags)
                    AssertSafe(tag);
            }
        }

        static void AssertSafe(object? value) =>
            Assert.DoesNotContain(token, value?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }
}
