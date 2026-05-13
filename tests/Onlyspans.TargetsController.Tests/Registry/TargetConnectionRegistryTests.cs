using Agents.Communication;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Onlyspans.TargetsController.Registry;
using Onlyspans.TargetsController.Tests.Helpers;
using Targets.Communication;
using FluentAssertions;

namespace Onlyspans.TargetsController.Tests.Registry;

public sealed class TargetConnectionRegistryTests
{
    private readonly TargetConnectionRegistry _sut =
        new(NullLogger<TargetConnectionRegistry>.Instance);

    [Fact]
    public void RegisterAgent_StoresStream_GetAgentStreamReturnsSameInstance()
    {
        var stream = Substitute.For<IServerStreamWriter<ControllerMessage>>();

        _sut.RegisterAgent("t1", stream);

        _sut.IsAgentConnected("t1").Should().BeTrue();
    }

    [Fact]
    public void UnregisterAgent_AfterRegister_GetAgentStreamReturnsNull()
    {
        var stream = Substitute.For<IServerStreamWriter<ControllerMessage>>();
        _sut.RegisterAgent("t1", stream);

        _sut.UnregisterAgent("t1");

        _sut.IsAgentConnected("t1").Should().BeFalse();
    }

    [Fact]
    public void GetAgentStream_NeverRegistered_ReturnsNull()
    {
        _sut.IsAgentConnected("unknown").Should().BeFalse();
    }

    [Fact]
    public async Task RegisterAgent_CalledTwice_WritesToLatestStream()
    {
        var first = new FakeServerStreamWriter<ControllerMessage>();
        var second = new FakeServerStreamWriter<ControllerMessage>();

        _sut.RegisterAgent("t1", first);
        _sut.RegisterAgent("t1", second);

        await _sut.WriteToAgentAsync("t1", new ControllerMessage { Ping = new Ping() }, default);

        first.Messages.Should().BeEmpty();
        second.Messages.Should().ContainSingle();
    }

    [Fact]
    public async Task WriteToAgentAsync_ConcurrentWritesToSameTarget_AreSerialized()
    {
        var stream = new ConcurrencyTrackingStream();
        _sut.RegisterAgent("t1", stream);

        await Task.WhenAll(
            _sut.WriteToAgentAsync("t1", new ControllerMessage { Ping = new Ping() }, default),
            _sut.WriteToAgentAsync("t1", new ControllerMessage { Ping = new Ping() }, default));

        stream.MaxConcurrentWrites.Should().Be(1);
        stream.WriteCount.Should().Be(2);
    }

    [Fact]
    public void UnregisterAgent_NeverRegistered_DoesNotThrow()
    {
        var act = () => _sut.UnregisterAgent("unknown");

        act.Should().NotThrow();
    }

    [Fact]
    public void CreateExecutionChannel_ReturnsReadableChannel()
    {
        var reader = _sut.CreateExecutionChannel("exec-1");

        reader.Should().NotBeNull();
    }

    [Fact]
    public async Task PublishResult_WritesResultToChannel_CanBeRead()
    {
        var reader = _sut.CreateExecutionChannel("exec-1");
        var result = new ExecutionResult { ExecutionId = "exec-1", DeploymentId = "d1", Type = ResultType.Log, Message = "hello" };

        _sut.PublishResult("exec-1", result);
        _sut.CompleteExecution("exec-1");

        var items = new List<ExecutionResult>();
        await foreach (var item in reader.ReadAllAsync(CancellationToken.None))
            items.Add(item);

        items.Should().HaveCount(1);
        items[0].Message.Should().Be("hello");
    }

    [Fact]
    public void PublishResult_UnknownDeploymentId_DoesNotThrow()
    {
        var act = () => _sut.PublishResult("unknown", new ExecutionResult());

        act.Should().NotThrow();
    }

    [Fact]
    public async Task CompleteExecution_CompletesChannel_ReadAllAsyncTerminates()
    {
        var reader = _sut.CreateExecutionChannel("exec-1");

        _sut.CompleteExecution("exec-1");

        var items = new List<ExecutionResult>();
        await foreach (var item in reader.ReadAllAsync(CancellationToken.None))
            items.Add(item);

        items.Should().BeEmpty();
    }

    [Fact]
    public void CompleteExecution_UnknownExecutionId_DoesNotThrow()
    {
        var act = () => _sut.CompleteExecution("unknown");

        act.Should().NotThrow();
    }

    private sealed class ConcurrencyTrackingStream : IServerStreamWriter<ControllerMessage>
    {
        private int _activeWrites;
        private int _writeCount;
        private int _maxConcurrentWrites;

        public int WriteCount => _writeCount;
        public int MaxConcurrentWrites => _maxConcurrentWrites;
        public WriteOptions? WriteOptions { get; set; }

        public async Task WriteAsync(ControllerMessage message)
        {
            var active = Interlocked.Increment(ref _activeWrites);
            Interlocked.Increment(ref _writeCount);

            var observedMax = _maxConcurrentWrites;
            while (active > observedMax)
            {
                var original = Interlocked.CompareExchange(ref _maxConcurrentWrites, active, observedMax);
                if (original == observedMax)
                {
                    break;
                }

                observedMax = original;
            }

            await Task.Delay(25);
            Interlocked.Decrement(ref _activeWrites);
        }
    }
}
