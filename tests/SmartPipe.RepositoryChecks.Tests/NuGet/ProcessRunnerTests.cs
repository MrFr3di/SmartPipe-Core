using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using SmartPipe.RepositoryChecks.Infrastructure;

namespace SmartPipe.RepositoryChecks.Tests.NuGet;

[Collection(ExternalProcessCollection.Name)]
public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_UsesOwnedHost_AndForwardsArgumentsOutputAndExitCode()
    {
        var locator = new RecordingProcessHostLocator(new RepositoryCheckProcessHostLocator().Locate());
        var runner = new ProcessRunner(processHostLocator: locator);
        var request = CreateFixtureRequest(
            ["echo", "23", "argument with spaces", "quote\"argument"],
            TimeSpan.FromSeconds(10));

        var result = await runner.RunAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(1, locator.Calls);
        Assert.Equal(23, result.ExitCode);
        Assert.Contains("ARG:argument with spaces", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("ARG:quote\"argument", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("fixture-stderr", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_NormalExitTearsDownWhileOwnershipLeaderIsAlive()
    {
        var terminator = new LeaderAwareTerminator();
        var runner = new ProcessRunner(terminator);

        var result = await runner.RunAsync(
            CreateFixtureRequest(["echo", "23"], TimeSpan.FromSeconds(10)),
            TestContext.Current.CancellationToken);

        Assert.Equal(23, result.ExitCode);
        Assert.True(terminator.WasCalled);
        Assert.True(terminator.LeaderWasAlive);
    }

    [Fact]
    public async Task RunAsync_ClassifiesRepositoryCheckHostStartupFailure()
    {
        var missingHost = Path.Combine(Path.GetTempPath(), $"missing-host-{Guid.NewGuid():N}.exe");
        var runner = new ProcessRunner(
            processHostLocator: new RecordingProcessHostLocator(new ProcessHostLaunch(missingHost, [])));

        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(
            () => runner.RunAsync(
                CreateFixtureRequest("pressure", TimeSpan.FromSeconds(10)),
                TestContext.Current.CancellationToken));

        Assert.Equal(ProcessFailureKind.StartFailure, exception.FailureKind);
    }

    [Fact]
    public async Task RunAsync_PreCanceled_DoesNotLocateOrStartHost()
    {
        var locator = new RecordingProcessHostLocator(new RepositoryCheckProcessHostLocator().Locate());
        var runner = new ProcessRunner(processHostLocator: locator);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(
            () => runner.RunAsync(CreateFixtureRequest("touch", TimeSpan.FromSeconds(10)), cancellation.Token));

        Assert.Equal(ProcessFailureKind.Canceled, exception.FailureKind);
        Assert.Equal(0, locator.Calls);
    }

    [Fact]
    public async Task RunAsync_ClassifiesZeroExitWithoutControlHandshakeAsStartFailure()
    {
        var fixture = GetFixtureExecutablePath();
        var runner = new ProcessRunner(
            processHostLocator: new RecordingProcessHostLocator(
                new ProcessHostLaunch(fixture, ["exit-zero"])),
            processHostHandshakeTimeout: TimeSpan.FromMilliseconds(250));

        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(
            () => runner.RunAsync(
                CreateFixtureRequest("pressure", TimeSpan.FromSeconds(10)),
                TestContext.Current.CancellationToken));

        Assert.Equal(ProcessFailureKind.StartFailure, exception.FailureKind);
    }

    [Fact]
    public async Task RunAsync_ClassifiesMalformedControlFrameAsStartFailure()
    {
        var fixture = GetFixtureExecutablePath();
        var runner = new ProcessRunner(
            processHostLocator: new RecordingProcessHostLocator(
                new ProcessHostLaunch(fixture, ["malformed-host"])));

        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(
            () => runner.RunAsync(
                CreateFixtureRequest("pressure", TimeSpan.FromSeconds(10)),
                TestContext.Current.CancellationToken));

        Assert.Equal(ProcessFailureKind.StartFailure, exception.FailureKind);
        Assert.Contains("phase: wait-ready", exception.Message, StringComparison.Ordinal);
        Assert.Contains("failure: ProcessHostProtocolException", exception.Message, StringComparison.Ordinal);
        Assert.Contains("reason: invalid-control-message", exception.Message, StringComparison.Ordinal);
        Assert.NotNull(exception.InnerException);
    }

    [Fact]
    public async Task RunAsync_PostStartProtocolFailureTearsDownGroupMember()
    {
        var processIdPath = Path.Combine(Path.GetTempPath(), $"smartpipe-malformed-member-{Guid.NewGuid():N}.pid");
        int? descendantProcessId = null;
        var terminator = new RecordingTerminator();
        var runner = new ProcessRunner(
            terminator,
            TimeSpan.FromSeconds(2),
            processHostLocator: new RecordingProcessHostLocator(
                new ProcessHostLaunch(
                    GetFixtureExecutablePath(),
                    ["post-start-malformed-host", processIdPath])));
        try
        {
            var exception = await Assert.ThrowsAsync<ProcessRunnerException>(
                () => runner.RunAsync(
                    CreateFixtureRequest("pressure", TimeSpan.FromSeconds(10)),
                    TestContext.Current.CancellationToken));

            Assert.Equal(ProcessFailureKind.StartFailure, exception.FailureKind);
            Assert.Contains("phase: wait-target-exit", exception.Message, StringComparison.Ordinal);
            descendantProcessId = int.Parse(
                await File.ReadAllTextAsync(processIdPath, TestContext.Current.CancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            Assert.NotNull(terminator.ProcessId);
            await AssertProcessExitedAsync(descendantProcessId.Value);
        }
        finally
        {
            await KillFixtureIfRunningAsync(descendantProcessId);
            File.Delete(processIdPath);
        }
    }

    [Fact]
    public async Task RunAsync_CancelWhileConnectedHostHasNotReportedReady_DoesNotStartTarget()
    {
        var fixture = GetFixtureExecutablePath();
        var signalName = $"smartpipe-host-connected-{Guid.NewGuid():N}";
        var targetStartedPath = Path.Combine(Path.GetTempPath(), $"smartpipe-target-not-started-{Guid.NewGuid():N}");
        using var signal = CreateSignalServer(signalName);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runner = new ProcessRunner(
            processHostLocator: new RecordingProcessHostLocator(
                new ProcessHostLaunch(fixture, ["delayed-host", signalName])));
        try
        {
            var runTask = runner.RunAsync(
                CreateFixtureRequest(["touch", targetStartedPath], TimeSpan.FromSeconds(30)),
                cancellation.Token);
            await WaitForSignalAsync(signal);

            cancellation.Cancel();
            var exception = await Assert.ThrowsAsync<ProcessRunnerException>(() => runTask);

            Assert.Equal(ProcessFailureKind.Canceled, exception.FailureKind);
            Assert.False(File.Exists(targetStartedPath));
        }
        finally
        {
            File.Delete(targetStartedPath);
        }
    }

    [Fact]
    public async Task RunAsync_ClassifiesTargetStartupFailureReportedByHost()
    {
        var runner = new ProcessRunner();
        var missingTarget = Path.Combine(Path.GetTempPath(), $"missing-target-{Guid.NewGuid():N}.exe");

        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(
            () => runner.RunAsync(
                new ProcessRequest(missingTarget, ["argument with spaces"], TimeSpan.FromSeconds(10)),
                TestContext.Current.CancellationToken));

        Assert.Equal(ProcessFailureKind.StartFailure, exception.FailureKind);
    }

    [Theory]
    [InlineData()]
    [InlineData("pipe-only")]
    [InlineData("pipe", "nonce-only")]
    [InlineData("pipe", "0123456789abcdef0123456789abcdef", "target-without-separator")]
    public async Task ProcessHost_RejectsMalformedArguments(params string[] arguments)
    {
        var exitCode = await RepositoryCheckProcessHost.RunAsync(arguments);

        Assert.Equal(RepositoryCheckProcessHost.InvalidArgumentsExitCode, exitCode);
    }

    [Fact]
    public async Task ProcessHost_FailsClosedWhenTreeOwnershipCannotBeInitialized()
    {
        var pipeName = $"smartpipe-test-{Guid.NewGuid():N}";
        var nonce = Guid.NewGuid().ToString("N");
        using var control = CreateControlServer(pipeName);
        var hostTask = RepositoryCheckProcessHost.RunAsync(
            [pipeName, nonce, GetFixtureExecutablePath(), "", "--", "wait"],
            new ThrowingProcessTreeOwnershipFactory(),
            hostLifetimeCancellation: TestContext.Current.CancellationToken);

        await control.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RepositoryCheckProcessHost.InvalidArgumentsExitCode, await hostTask);
        await Assert.ThrowsAsync<ProcessHostProtocolException>(
            () => ProcessHostControlProtocol.ReadAsync(
                control,
                nonce,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProcessHost_CancelDuringDelayedOwnershipInitialization_NeverStartsTarget()
    {
        var pipeName = $"smartpipe-test-{Guid.NewGuid():N}";
        var nonce = Guid.NewGuid().ToString("N");
        var startedPath = Path.Combine(Path.GetTempPath(), $"smartpipe-not-started-{Guid.NewGuid():N}");
        var ownershipFactory = new DelayedProcessTreeOwnershipFactory();
        using var control = CreateControlServer(pipeName);
        try
        {
            var hostTask = RepositoryCheckProcessHost.RunAsync(
                [pipeName, nonce, GetFixtureExecutablePath(), "", "--", "touch", startedPath],
                ownershipFactory,
                hostLifetimeCancellation: TestContext.Current.CancellationToken);
            await control.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            await ownershipFactory.InitializationEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

            await ProcessHostControlProtocol.WriteAsync(
                control,
                nonce,
                new ProcessHostControlMessage(ProcessHostControlMessageKind.Cancel),
                TestContext.Current.CancellationToken);

            Assert.Equal(0, await hostTask.WaitAsync(TestContext.Current.CancellationToken));
            Assert.False(File.Exists(startedPath));
        }
        finally
        {
            ownershipFactory.ReleaseInitialization.TrySetResult();
            File.Delete(startedPath);
        }
    }

    [Fact]
    public async Task ProcessHostSession_StartAcknowledgementHasItsOwnBoundedDeadline()
    {
        using var session = new ProcessHostSession(
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromSeconds(3));
        using var client = new NamedPipeClientStream(
            ".", session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        // Start server accept before the client connects; otherwise Windows can
        // wait indefinitely for a server-side ConnectNamedPipe operation.
        var serverReady = session.WaitForReadyAsync(TestContext.Current.CancellationToken);
        await client.ConnectAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await ProcessHostControlProtocol.WriteAsync(
            client, session.Nonce,
            new ProcessHostControlMessage(ProcessHostControlMessageKind.Ready),
            TestContext.Current.CancellationToken);
        await serverReady.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var started = session.SendStartAndWaitForResultAsync(TestContext.Current.CancellationToken);
        Assert.Equal(
            ProcessHostControlMessageKind.Start,
            (await ProcessHostControlProtocol.ReadAsync(
                client, session.Nonce, TestContext.Current.CancellationToken)).Kind);
        // The ready deadline has elapsed; STARTED still has a separate bound.
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        await ProcessHostControlProtocol.WriteAsync(
            client, session.Nonce,
            new ProcessHostControlMessage(ProcessHostControlMessageKind.Started),
            TestContext.Current.CancellationToken);
        Assert.True(await started);
    }

    [Fact]
    public async Task ProcessHost_PreReadyCommandDeadlineAllowsDelayedStartAfterReady()
    {
        var pipeName = $"smartpipe-test-{Guid.NewGuid():N}";
        var nonce = Guid.NewGuid().ToString("N");
        using var hostLifetime = new CancellationTokenSource();
        using var control = CreateControlServer(pipeName);
        var hostTask = RepositoryCheckProcessHost.RunAsync(
            [pipeName, nonce, GetFixtureExecutablePath(), "", "--", "echo", "0"],
            new ImmediateProcessTreeOwnershipFactory(),
            hostLifetimeCancellation: hostLifetime.Token);
        try
        {
            await control.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            Assert.Equal(
                ProcessHostControlMessageKind.Ready,
                (await ProcessHostControlProtocol.ReadAsync(
                    control, nonce, TestContext.Current.CancellationToken)).Kind);

            // The previous 5-second read began before READY and timed out under
            // heavy Windows scheduling pressure despite the consumer's longer deadline.
            await Task.Delay(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
            await ProcessHostControlProtocol.WriteAsync(
                control, nonce,
                new ProcessHostControlMessage(ProcessHostControlMessageKind.Start),
                TestContext.Current.CancellationToken);
            Assert.Equal(
                ProcessHostControlMessageKind.Started,
                (await ProcessHostControlProtocol.ReadAsync(
                    control, nonce, TestContext.Current.CancellationToken)).Kind);
            Assert.Equal(
                ProcessHostControlMessageKind.Exit,
                (await ProcessHostControlProtocol.ReadAsync(
                    control, nonce, TestContext.Current.CancellationToken)).Kind);
            await ProcessHostControlProtocol.WriteAsync(
                control, nonce,
                new ProcessHostControlMessage(ProcessHostControlMessageKind.Teardown),
                TestContext.Current.CancellationToken);
        }
        finally
        {
            hostLifetime.Cancel();
            Assert.Equal(RepositoryCheckProcessHost.InvalidArgumentsExitCode,
                await hostTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessHost_MissingOrMalformedTeardownNeverReleasesOwnershipLeader(bool malformed)
    {
        var pipeName = $"smartpipe-test-{Guid.NewGuid():N}";
        var nonce = Guid.NewGuid().ToString("N");
        using var hostLifetime = new CancellationTokenSource();
        using var control = CreateControlServer(pipeName);
        var hostTask = RepositoryCheckProcessHost.RunAsync(
            [pipeName, nonce, GetFixtureExecutablePath(), "", "--", "echo", "0"],
            new ImmediateProcessTreeOwnershipFactory(),
            hostLifetimeCancellation: hostLifetime.Token);
        try
        {
            await control.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            Assert.Equal(
                ProcessHostControlMessageKind.Ready,
                (await ProcessHostControlProtocol.ReadAsync(
                    control,
                    nonce,
                    TestContext.Current.CancellationToken)).Kind);
            await ProcessHostControlProtocol.WriteAsync(
                control,
                nonce,
                new ProcessHostControlMessage(ProcessHostControlMessageKind.Start),
                TestContext.Current.CancellationToken);
            Assert.Equal(
                ProcessHostControlMessageKind.Started,
                (await ProcessHostControlProtocol.ReadAsync(
                    control,
                    nonce,
                    TestContext.Current.CancellationToken)).Kind);
            Assert.Equal(
                ProcessHostControlMessageKind.Exit,
                (await ProcessHostControlProtocol.ReadAsync(
                    control,
                    nonce,
                    TestContext.Current.CancellationToken)).Kind);

            if (malformed)
            {
                await ProcessHostControlProtocol.WriteAsync(
                    control,
                    nonce,
                    new ProcessHostControlMessage(ProcessHostControlMessageKind.Start),
                    TestContext.Current.CancellationToken);
            }
            else
            {
                control.Dispose();
            }

            await Assert.ThrowsAsync<TimeoutException>(
                () => hostTask.WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken));
        }
        finally
        {
            hostLifetime.Cancel();
            Assert.Equal(RepositoryCheckProcessHost.InvalidArgumentsExitCode, await hostTask);
        }
    }

    [Theory]
    [InlineData("125")]
    [InlineData("126")]
    public async Task RunAsync_TargetControlLookingOutputAndReservedExitCodesRemainOrdinary(string exitCode)
    {
        var runner = new ProcessRunner();

        var result = await runner.RunAsync(
            CreateFixtureRequest(["spoof-control", exitCode], TimeSpan.FromSeconds(10)),
            TestContext.Current.CancellationToken);

        Assert.Equal(int.Parse(exitCode, System.Globalization.CultureInfo.InvariantCulture), result.ExitCode);
        Assert.Contains("__SMARTPIPE_TARGET_START_FAILURE__", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("|StartFailed|target-start", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DrainsLargeOutputWithoutDeadlock_AndBoundsRetainedText()
    {
        const int maximumRetainedCharacters = 4096;
        var runner = new ProcessRunner(maximumRetainedOutputCharacters: maximumRetainedCharacters);

        var result = await runner.RunAsync(
            CreateFixtureRequest("pressure", TimeSpan.FromSeconds(10)),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.InRange(result.StandardOutput.Length, 1, maximumRetainedCharacters + 64);
        Assert.InRange(result.StandardError.Length, 1, maximumRetainedCharacters + 64);
        Assert.Contains("output truncated", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("output truncated", result.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("STDOUT-END", result.StandardOutput, StringComparison.Ordinal);
        Assert.EndsWith("STDERR-END", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_RedactsLongUnterminatedQueryBeforeRetentionAndSpill()
    {
        var runner = new ProcessRunner(maximumRetainedOutputCharacters: 4096);

        var result = await runner.RunAsync(
            CreateFixtureRequest("long-query", TimeSpan.FromSeconds(10)),
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain("super-secret-token", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal("https://example.test/package?<redacted>", result.StandardOutput);
    }

    [Fact]
    public async Task OutputCollector_RedactsQuerySplitAcrossReaderChunksBeforeRetention()
    {
        var reader = new ChunkedTextReader(
            "prefix https://example.test/package?to",
            "ken=split-secret",
            "\nnext-line");
        var collector = new BoundedRedactingOutputCollector(4096);

        var result = await collector.CollectAsync(reader);

        Assert.DoesNotContain("split-secret", result, StringComparison.Ordinal);
        Assert.Contains("https://example.test/package?<redacted>", result, StringComparison.Ordinal);
        Assert.EndsWith("next-line", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abcd", "abcd")]
    [InlineData("abcdefgh", "abcdefgh")]
    public async Task OutputCollector_ContentAtOrBelowRetentionLimit_IsNotMarkedTruncated(
        string input,
        string expected)
    {
        var collector = new BoundedRedactingOutputCollector(8);

        var result = await collector.CollectAsync(new StringReader(input));

        Assert.Equal(expected, result);
        Assert.DoesNotContain("output truncated", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OutputCollector_ContentBeyondRetentionLimit_PreservesExactTail()
    {
        var collector = new BoundedRedactingOutputCollector(8);

        var result = await collector.CollectAsync(new StringReader("abcdefghij"));

        Assert.Equal("[output truncated]\ncdefghij", result);
    }

    [Fact]
    public async Task RunAsync_CancelsReadyOwnedHostTree_AndDoesNotLeakSilentDescendant()
    {
        var processIdPath = Path.Combine(Path.GetTempPath(), $"smartpipe-descendant-{Guid.NewGuid():N}.pid");
        int? descendantProcessId = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var signalName = $"smartpipe-descendant-started-{Guid.NewGuid():N}";
        using var signal = CreateSignalServer(signalName);
        try
        {
            var runner = new ProcessRunner(terminationObservationTimeout: TimeSpan.FromSeconds(2));

            var runTask = runner.RunAsync(
                CreateFixtureRequest(
                    ["spawn-descendant-signal", processIdPath, signalName],
                    TimeSpan.FromSeconds(30)),
                cancellation.Token);
            var signalTask = WaitForSignalAsync(signal);
            Assert.Same(signalTask, await Task.WhenAny(signalTask, runTask));
            await signalTask;
            cancellation.Cancel();
            var exception = await Assert.ThrowsAsync<ProcessRunnerException>(() => runTask);

            Assert.Equal(ProcessFailureKind.Canceled, exception.FailureKind);
            descendantProcessId = int.Parse(
                await File.ReadAllTextAsync(processIdPath, TestContext.Current.CancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            await AssertProcessExitedAsync(descendantProcessId.Value);
        }
        finally
        {
            await KillFixtureIfRunningAsync(descendantProcessId);
            File.Delete(processIdPath);
        }
    }

    [Fact]
    public async Task RunAsync_NormalExitTearsDownDescendantThatClosedInheritedOutput()
    {
        var processIdPath = Path.Combine(Path.GetTempPath(), $"smartpipe-detached-descendant-{Guid.NewGuid():N}.pid");
        int? descendantProcessId = null;
        try
        {
            var runner = new ProcessRunner(terminationObservationTimeout: TimeSpan.FromSeconds(2));

            var result = await runner.RunAsync(
                CreateFixtureRequest(
                    ["spawn-detached-descendant", processIdPath, "37"],
                    TimeSpan.FromSeconds(10)),
                TestContext.Current.CancellationToken);

            Assert.Equal(37, result.ExitCode);
            descendantProcessId = int.Parse(
                await File.ReadAllTextAsync(processIdPath, TestContext.Current.CancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            await AssertProcessExitedAsync(descendantProcessId.Value);
        }
        finally
        {
            await KillFixtureIfRunningAsync(descendantProcessId);
            File.Delete(processIdPath);
        }
    }

    [Fact]
    public async Task RunAsync_TimesOutBlockedChild_AndObservesItsExit()
    {
        var terminator = new RecordingTerminator();
        var runner = new ProcessRunner(terminator, TimeSpan.FromSeconds(2));
        var signalName = $"smartpipe-timeout-target-started-{Guid.NewGuid():N}";
        using var signal = CreateSignalServer(signalName);

        var runTask = runner.RunAsync(
            CreateFixtureRequest(["signal-wait", signalName], TimeSpan.FromSeconds(5)),
            TestContext.Current.CancellationToken);
        var signalTask = WaitForSignalAsync(signal);
        Assert.Same(signalTask, await Task.WhenAny(signalTask, runTask));
        await signalTask;
        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(() => runTask);

        Assert.Equal(ProcessFailureKind.Timeout, exception.FailureKind);
        Assert.NotNull(terminator.ProcessId);
        Assert.False(IsProcessRunning(terminator.ProcessId.Value));
    }

    [Fact]
    public async Task RunAsync_CancelsBlockedChild_KillsItAndObservesItsExit()
    {
        var terminator = new RecordingTerminator();
        var runner = new ProcessRunner(terminator, TimeSpan.FromSeconds(2));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var signalName = $"smartpipe-target-started-{Guid.NewGuid():N}";
        using var signal = CreateSignalServer(signalName);

        var runTask = runner.RunAsync(
            CreateFixtureRequest(["signal-wait", signalName], TimeSpan.FromSeconds(30)),
            cancellation.Token);
        await WaitForSignalAsync(signal);
        cancellation.Cancel();
        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(() => runTask);

        Assert.Equal(ProcessFailureKind.Canceled, exception.FailureKind);
        Assert.NotNull(terminator.ProcessId);
        Assert.False(IsProcessRunning(terminator.ProcessId.Value));
    }

    [Fact]
    public async Task RunAsync_ClassifiesTerminationFailureWithoutWaitingIndefinitely()
    {
        var terminator = new ThrowingTerminator(killBeforeThrow: false);
        var runner = new ProcessRunner(terminator, TimeSpan.FromMilliseconds(250));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var signalName = $"smartpipe-target-started-{Guid.NewGuid():N}";
        using var signal = CreateSignalServer(signalName);

        try
        {
            var runTask = runner.RunAsync(
                CreateFixtureRequest(["signal-wait", signalName], TimeSpan.FromSeconds(30)),
                cancellation.Token);
            await WaitForSignalAsync(signal);
            cancellation.Cancel();
            var exception = await Assert.ThrowsAsync<ProcessRunnerException>(() => runTask);

            Assert.Equal(ProcessFailureKind.TerminationFailure, exception.FailureKind);
            Assert.NotNull(terminator.ProcessId);
            Assert.True(IsProcessRunning(terminator.ProcessId.Value));
        }
        finally
        {
            await KillFixtureIfRunningAsync(terminator.ProcessId);
        }
    }

    [Fact]
    public async Task RunAsync_TreatsKillExceptionAfterExitAsCancellationRace()
    {
        var terminator = new ThrowingTerminator(killBeforeThrow: true);
        var runner = new ProcessRunner(terminator, TimeSpan.FromSeconds(2));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var signalName = $"smartpipe-target-started-{Guid.NewGuid():N}";
        using var signal = CreateSignalServer(signalName);

        var runTask = runner.RunAsync(
            CreateFixtureRequest(["signal-wait", signalName], TimeSpan.FromSeconds(30)),
            cancellation.Token);
        await WaitForSignalAsync(signal);
        cancellation.Cancel();
        var exception = await Assert.ThrowsAsync<ProcessRunnerException>(() => runTask);

        Assert.Equal(ProcessFailureKind.Canceled, exception.FailureKind);
        Assert.NotNull(terminator.ProcessId);
        Assert.False(IsProcessRunning(terminator.ProcessId.Value));
    }

    [Fact]
    public void DiagnosticRedactor_RedactsHomePathVariantsAndFileUri()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        Assert.NotEmpty(home);
        var slashNormalizedHome = home.Replace('\\', '/');
        var homeWithTrailingSeparator = home + Path.DirectorySeparatorChar;
        var homeFileUri = new Uri(homeWithTrailingSeparator).AbsoluteUri.TrimEnd('/');
        var diagnostic = $"{home}|{slashNormalizedHome}|{homeWithTrailingSeparator}|{homeFileUri}";

        var result = DiagnosticRedactor.Redact(diagnostic);

        Assert.DoesNotContain(home, result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(slashNormalizedHome, result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(homeFileUri, result, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, result.Split("<home>", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void DiagnosticRedactor_DoesNotRedactSiblingWithHomePrefix()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        var sibling = home + "2" + Path.DirectorySeparatorChar + "diagnostic.txt";

        var result = DiagnosticRedactor.Redact(sibling);

        Assert.Equal(sibling, result);
    }

    private static ProcessRequest CreateFixtureRequest(string mode, TimeSpan timeout)
    {
        return CreateFixtureRequest([mode], timeout);
    }

    private static ProcessRequest CreateFixtureRequest(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        return new ProcessRequest(GetFixtureExecutablePath(), arguments, timeout);
    }

    private static string GetFixtureExecutablePath()
    {
        var testOutputDirectory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = testOutputDirectory.Parent!.Name;
        var repositoryRoot = testOutputDirectory.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        var executableName = "SmartPipe.RepositoryChecks.ProcessFixture"
            + (OperatingSystem.IsWindows() ? ".exe" : string.Empty);
        return Path.Combine(
            repositoryRoot,
            "tests",
            "SmartPipe.RepositoryChecks.ProcessFixture",
            "bin",
            configuration,
            "net10.0",
            executableName);
    }

    private static NamedPipeServerStream CreateControlServer(string pipeName)
    {
        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static NamedPipeServerStream CreateSignalServer(string pipeName)
    {
        return new NamedPipeServerStream(
            pipeName,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static async Task WaitForSignalAsync(NamedPipeServerStream signal)
    {
        await signal.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        var value = new byte[1];
        await signal.ReadExactlyAsync(value, TestContext.Current.CancellationToken);
        Assert.Equal(1, value[0]);
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task AssertProcessExitedAsync(int processId)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            // The descendant already exited before observation began.
            return;
        }

        using (process)
            await AssertExitedWithinDeadlineAsync(process);
    }

    private static async Task AssertExitedWithinDeadlineAsync(Process process)
    {
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                   TestContext.Current.CancellationToken,
                   timeout.Token))
        {
            try
            {
                await process.WaitForExitAsync(cancellation.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Assert.Fail($"Process {process.Id} did not exit within the teardown interval. " +
                    "In Linux containers, ensure that PID 1 reaps orphaned processes.");
            }

            Assert.True(process.HasExited);
        }
    }

    private static async Task KillFixtureIfRunningAsync(int? processId)
    {
        if (!processId.HasValue)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId.Value);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                // An unreaped descendant can still have a PID after Kill. Bound cleanup too.
                await AssertExitedWithinDeadlineAsync(process);
            }
        }
        catch (ArgumentException)
        {
            // The process already exited.
        }
    }

    private sealed class RecordingTerminator : IProcessTerminator
    {
        public int? ProcessId { get; private set; }

        public void Kill(Process process)
        {
            ProcessId = process.Id;
            process.Kill(entireProcessTree: true);
        }
    }

    private sealed class LeaderAwareTerminator : IProcessTerminator
    {
        public bool WasCalled { get; private set; }

        public bool LeaderWasAlive { get; private set; }

        public void Kill(Process process)
        {
            WasCalled = true;
            LeaderWasAlive = !process.HasExited;
            process.Kill(entireProcessTree: true);
        }
    }

    private sealed class ThrowingProcessTreeOwnershipFactory : IProcessTreeOwnershipFactory
    {
        public ValueTask<IDisposable> InitializeAsync(CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Synthetic ownership initialization failure.");
        }
    }

    private sealed class DelayedProcessTreeOwnershipFactory : IProcessTreeOwnershipFactory
    {
        public TaskCompletionSource InitializationEntered { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseInitialization { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<IDisposable> InitializeAsync(CancellationToken cancellationToken)
        {
            InitializationEntered.TrySetResult();
            await ReleaseInitialization.Task.WaitAsync(cancellationToken);
            return new NoopOwnership();
        }
    }

    private sealed class ImmediateProcessTreeOwnershipFactory : IProcessTreeOwnershipFactory
    {
        public ValueTask<IDisposable> InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IDisposable>(new NoopOwnership());
        }
    }

    private sealed class NoopOwnership : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class RecordingProcessHostLocator(ProcessHostLaunch launch) : IProcessHostLocator
    {
        public int Calls { get; private set; }

        public ProcessHostLaunch Locate()
        {
            Calls++;
            return launch;
        }
    }

    private sealed class ThrowingTerminator(bool killBeforeThrow) : IProcessTerminator
    {
        public int? ProcessId { get; private set; }

        public void Kill(Process process)
        {
            ProcessId = process.Id;
            if (killBeforeThrow)
            {
                process.Kill(entireProcessTree: true);
            }

            throw new Win32Exception("Synthetic termination failure.");
        }
    }

    private sealed class ChunkedTextReader(params string[] chunks) : TextReader
    {
        private int _index;

        public override ValueTask<int> ReadAsync(
            Memory<char> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_index == chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            var chunk = chunks[_index++];
            chunk.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(chunk.Length);
        }
    }
}
