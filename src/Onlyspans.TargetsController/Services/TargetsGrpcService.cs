using Grpc.Core;
using Onlyspans.TargetsController.Registry;
using Targets.Communication;
using AgentCommand = Agents.Communication.DeployCommand;
using AgentMessage = Agents.Communication.ControllerMessage;
using AgentCommandType = Agents.Communication.CommandType;
using AgentSnapshotChunk = Agents.Communication.SnapshotChunk;
using AgentStepCommand = Agents.Communication.StepCommand;
using TargetCommandType = Targets.Communication.CommandType;

namespace Onlyspans.TargetsController.Services;

public sealed class TargetsGrpcService(
    ITargetConnectionRegistry registry,
    ILogger<TargetsGrpcService> logger
) : TargetsService.TargetsServiceBase
{
    public override async Task ExecuteOnTarget(
        IAsyncStreamReader<DeploymentInput> requestStream,
        IServerStreamWriter<ExecutionResult> responseStream,
        ServerCallContext context)
    {
        var ct = context.CancellationToken;

        if (!await requestStream.MoveNext(ct) ||
            requestStream.Current.PayloadCase != DeploymentInput.PayloadOneofCase.Metadata)
        {
            await responseStream.WriteAsync(new ExecutionResult
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = ResultType.Error,
                Message = "First message must be StepTargetMetadata"
            }, ct);
            return;
        }

        var metadata = requestStream.Current.Metadata;
        if (string.IsNullOrWhiteSpace(metadata.ExecutionId))
        {
            await responseStream.WriteAsync(new ExecutionResult
            {
                DeploymentId = metadata.DeploymentId,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = ResultType.Error,
                Message = "StepTargetMetadata.execution_id is required"
            }, ct);
            return;
        }

        logger.LogInformation(
            "ExecuteOnTarget: execution={ExecutionId} deployment={DeploymentId} step={StepId} target={TargetId}",
            metadata.ExecutionId, metadata.DeploymentId, metadata.StepId, metadata.TargetId);

        if (!registry.IsAgentConnected(metadata.TargetId))
        {
            logger.LogWarning(
                "No agent connected for target {TargetId} — rejecting execution {ExecutionId}",
                metadata.TargetId, metadata.ExecutionId);

            await responseStream.WriteAsync(new ExecutionResult
            {
                ExecutionId = metadata.ExecutionId,
                DeploymentId = metadata.DeploymentId,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = ResultType.Error,
                Message = $"No agent connected for target '{metadata.TargetId}'"
            }, ct);
            return;
        }

        var resultReader = registry.CreateExecutionChannel(metadata.ExecutionId);

        logger.LogInformation(
            "Streaming snapshot to agent for execution={ExecutionId}",
            metadata.ExecutionId);

        try
        {
            await foreach (var input in requestStream.ReadAllAsync(ct))
            {
                if (input.PayloadCase != DeploymentInput.PayloadOneofCase.ArtifactChunk)
                {
                    registry.CompleteExecution(metadata.ExecutionId);
                    await responseStream.WriteAsync(new ExecutionResult
                    {
                        ExecutionId = metadata.ExecutionId,
                        DeploymentId = metadata.DeploymentId,
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Type = ResultType.Error,
                        Message = "Messages after StepTargetMetadata must be ArtifactChunk"
                    }, ct);
                    return;
                }

                await registry.WriteToAgentAsync(metadata.TargetId, new AgentMessage
                {
                    SnapshotChunk = new AgentSnapshotChunk
                    {
                        ExecutionId = metadata.ExecutionId,
                        DeploymentId = metadata.DeploymentId,
                        Data = input.ArtifactChunk.Data,
                        IsLast = input.ArtifactChunk.IsLast
                    }
                }, ct);
            }

            logger.LogInformation(
                "Sending DeployCommand for execution={ExecutionId}",
                metadata.ExecutionId);

            await registry.WriteToAgentAsync(metadata.TargetId, new AgentMessage
            {
                Deploy = new AgentCommand
                {
                    ExecutionId = metadata.ExecutionId,
                    DeploymentId = metadata.DeploymentId,
                    StepId = metadata.StepId,
                    StepName = metadata.StepName,
                    Command = MapCommand(metadata.Command),
                    EnvironmentVariables = { metadata.EnvironmentVariables }
                }
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            registry.CompleteExecution(metadata.ExecutionId);
            logger.LogError(
                ex,
                "Failed to route execution {ExecutionId} to target {TargetId}",
                metadata.ExecutionId,
                metadata.TargetId);
            await responseStream.WriteAsync(new ExecutionResult
            {
                ExecutionId = metadata.ExecutionId,
                DeploymentId = metadata.DeploymentId,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = ResultType.Error,
                Message = ex.Message
            }, ct);
            return;
        }

        try
        {
            await foreach (var result in resultReader.ReadAllAsync(ct))
            {
                await responseStream.WriteAsync(result, ct);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Execution {ExecutionId} cancelled", metadata.ExecutionId);
            registry.CompleteExecution(metadata.ExecutionId);
        }

        logger.LogInformation(
            "ExecuteOnTarget completed: execution={ExecutionId}", metadata.ExecutionId);
    }

    private static AgentStepCommand MapCommand(StepCommand command)
    {
        var mapped = new AgentStepCommand
        {
            Type = MapCommandType(command.Type),
            TimeoutSeconds = command.TimeoutSeconds,
            WorkingDirectory = command.WorkingDirectory
        };

        switch (command.SourceCase)
        {
            case StepCommand.SourceOneofCase.InlineScript:
                mapped.InlineScript = command.InlineScript;
                break;
            case StepCommand.SourceOneofCase.ScriptPath:
                mapped.ScriptPath = command.ScriptPath;
                break;
        }

        return mapped;
    }

    private static AgentCommandType MapCommandType(TargetCommandType type) => type switch
    {
        TargetCommandType.Shell => AgentCommandType.Shell,
        TargetCommandType.Kubernetes => AgentCommandType.Kubernetes,
        TargetCommandType.Helm => AgentCommandType.Helm,
        _ => AgentCommandType.Unspecified
    };
}
