using System.Threading.Channels;
using Agents.Communication;
using FluentAssertions;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Onlyspans.TargetsController.Registry;
using Onlyspans.TargetsController.Services;
using Onlyspans.TargetsController.Tests.Helpers;
using Targets.Communication;
using AgentCommandType = Agents.Communication.CommandType;
using AgentControllerMessage = Agents.Communication.ControllerMessage;
using TargetCommandType = Targets.Communication.CommandType;
using TargetStepCommand = Targets.Communication.StepCommand;

namespace Onlyspans.TargetsController.Tests.Services;

public sealed class TargetsGrpcServiceTests
{
    private readonly ITargetConnectionRegistry _registry = Substitute.For<ITargetConnectionRegistry>();
    private readonly TargetsGrpcService _sut;

    public TargetsGrpcServiceTests()
    {
        _registry.WriteToAgentAsync(
                Arg.Any<string>(),
                Arg.Any<AgentControllerMessage>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        _sut = new TargetsGrpcService(_registry, NullLogger<TargetsGrpcService>.Instance);
    }

    private static ServerCallContext MakeContext(CancellationToken ct = default)
    {
        var ctx = Substitute.For<ServerCallContext>();
        ctx.CancellationToken.Returns(ct);
        return ctx;
    }

    private static DeploymentInput Metadata(
        string deploymentId = "d1",
        string targetId = "t1",
        Dictionary<string, string>? environmentVariables = null)
    {
        var metadata = new StepTargetMetadata
        {
            DeploymentId = deploymentId,
            ExecutionId = "exec-1",
            StepId = "s1",
            StepName = "deploy",
            TargetId = targetId,
            Command = new TargetStepCommand
            {
                Type = TargetCommandType.Shell,
                InlineScript = "echo ok"
            }
        };

        if (environmentVariables is not null)
            metadata.EnvironmentVariables.Add(environmentVariables);

        return new DeploymentInput { Metadata = metadata };
    }

    private static DeploymentInput Chunk(string deploymentId = "d1", bool isLast = true) =>
        new()
        {
            ArtifactChunk = new ArtifactChunk
            {
                Data = Google.Protobuf.ByteString.CopyFromUtf8("payload"),
                IsLast = isLast
            }
        };

    [Fact]
    public async Task ExecuteOnTarget_NoAgentConnected_WritesErrorResult()
    {
        var requestStream = new FakeAsyncStreamReader<DeploymentInput>([Metadata()]);
        var responseStream = new FakeServerStreamWriter<ExecutionResult>();
        _registry.IsAgentConnected("t1").Returns(false);

        await _sut.ExecuteOnTarget(requestStream, responseStream, MakeContext());

        responseStream.Messages.Should().HaveCount(1);
        responseStream.Messages[0].Type.Should().Be(ResultType.Error);
        responseStream.Messages[0].DeploymentId.Should().Be("d1");
        responseStream.Messages[0].Message.Should().Contain("t1");
    }

    [Fact]
    public async Task ExecuteOnTarget_HappyPath_SendsDeployCommand()
    {
        var channel = Channel.CreateUnbounded<ExecutionResult>();
        channel.Writer.Complete();

        _registry.IsAgentConnected("t1").Returns(true);
        _registry.CreateExecutionChannel("exec-1").Returns(channel.Reader);

        var envVars = new Dictionary<string, string> { ["KEY"] = "VALUE" };
        var requestStream = new FakeAsyncStreamReader<DeploymentInput>([Metadata(environmentVariables: envVars), Chunk()]);
        var responseStream = new FakeServerStreamWriter<ExecutionResult>();

        await _sut.ExecuteOnTarget(requestStream, responseStream, MakeContext());

        await _registry.Received(1).WriteToAgentAsync(
            "t1",
            Arg.Is<AgentControllerMessage>(m =>
                m.PayloadCase == AgentControllerMessage.PayloadOneofCase.Deploy &&
                m.Deploy.ExecutionId == "exec-1" &&
                m.Deploy.DeploymentId == "d1" &&
                m.Deploy.StepId == "s1" &&
                m.Deploy.StepName == "deploy" &&
                m.Deploy.Command.Type == AgentCommandType.Shell &&
                m.Deploy.Command.InlineScript == "echo ok" &&
                m.Deploy.EnvironmentVariables["KEY"] == "VALUE"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteOnTarget_HappyPath_StreamsArtifactChunksToAgentBeforeDeploy()
    {
        var channel = Channel.CreateUnbounded<ExecutionResult>();
        channel.Writer.Complete();

        _registry.IsAgentConnected("t1").Returns(true);
        _registry.CreateExecutionChannel("exec-1").Returns(channel.Reader);

        var requestStream = new FakeAsyncStreamReader<DeploymentInput>([Metadata(), Chunk(isLast: true)]);
        var responseStream = new FakeServerStreamWriter<ExecutionResult>();

        await _sut.ExecuteOnTarget(requestStream, responseStream, MakeContext());

        var messages = _registry.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(_registry.WriteToAgentAsync))
            .Select(c => (AgentControllerMessage)c.GetArguments()[1]!)
            .ToList();

        messages.Should().HaveCount(2);
        messages[0].PayloadCase.Should().Be(AgentControllerMessage.PayloadOneofCase.SnapshotChunk);
        messages[0].SnapshotChunk.ExecutionId.Should().Be("exec-1");
        messages[0].SnapshotChunk.DeploymentId.Should().Be("d1");
        messages[0].SnapshotChunk.IsLast.Should().BeTrue();
        messages[1].PayloadCase.Should().Be(AgentControllerMessage.PayloadOneofCase.Deploy);
    }

    [Fact]
    public async Task ExecuteOnTarget_HappyPath_ForwardsExecutionResultsToWorker()
    {
        var channel = Channel.CreateUnbounded<ExecutionResult>();
        await channel.Writer.WriteAsync(new ExecutionResult { ExecutionId = "exec-1", DeploymentId = "d1", Type = ResultType.Log, Message = "msg1" });
        await channel.Writer.WriteAsync(new ExecutionResult { ExecutionId = "exec-1", DeploymentId = "d1", Type = ResultType.Success });
        channel.Writer.Complete();

        _registry.IsAgentConnected("t1").Returns(true);
        _registry.CreateExecutionChannel("exec-1").Returns(channel.Reader);

        var requestStream = new FakeAsyncStreamReader<DeploymentInput>([Metadata(), Chunk()]);
        var responseStream = new FakeServerStreamWriter<ExecutionResult>();

        await _sut.ExecuteOnTarget(requestStream, responseStream, MakeContext());

        responseStream.Messages.Should().HaveCount(2);
        responseStream.Messages[0].Type.Should().Be(ResultType.Log);
        responseStream.Messages[1].Type.Should().Be(ResultType.Success);
    }

    [Fact]
    public async Task ExecuteOnTarget_Cancellation_CallsCompleteDeployment()
    {
        using var cts = new CancellationTokenSource();
        var channel = Channel.CreateUnbounded<ExecutionResult>();

        _registry.IsAgentConnected("t1").Returns(true);
        _registry.CreateExecutionChannel("exec-1").Returns(channel.Reader);

        var requestStream = new FakeAsyncStreamReader<DeploymentInput>([Metadata(), Chunk()]);
        var responseStream = new FakeServerStreamWriter<ExecutionResult>();

        var serviceTask = _sut.ExecuteOnTarget(requestStream, responseStream, MakeContext(cts.Token));

        
        await cts.CancelAsync();
        await serviceTask;

        _registry.Received(1).CompleteExecution("exec-1");
    }
}
