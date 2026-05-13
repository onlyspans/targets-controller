using Grpc.Core;
using Agents.Communication;
using Onlyspans.TargetsController.Registry;
using Targets.Communication;
using AgentLogLevel = Agents.Communication.LogLevel;
using TargetLogLevel = Targets.Communication.LogLevel;

namespace Onlyspans.TargetsController.Services;

public sealed class AgentsGrpcService(
    ITargetConnectionRegistry registry,
    ILogger<AgentsGrpcService> logger
) : AgentService.AgentServiceBase
{
    public override async Task Connect(
        IAsyncStreamReader<AgentMessage> requestStream,
        IServerStreamWriter<ControllerMessage> responseStream,
        ServerCallContext context)
    {
        var ct = context.CancellationToken;
        string? targetId = null;

        try
        {
            await foreach (var message in requestStream.ReadAllAsync(ct))
            {
                switch (message.PayloadCase)
                {
                    case AgentMessage.PayloadOneofCase.Registration:
                        targetId = message.Registration.TargetId;
                        registry.RegisterAgent(targetId, responseStream);
                        logger.LogInformation(
                            "Agent connected: target={TargetId} type={AgentType} version={Version}",
                            targetId,
                            message.Registration.AgentType,
                            message.Registration.Version);
                        break;

                    case AgentMessage.PayloadOneofCase.Log:
                        if (targetId is null) break;
                        var log = message.Log;
                        var logExecutionId = string.IsNullOrWhiteSpace(log.ExecutionId)
                            ? log.DeploymentId
                            : log.ExecutionId;
                        logger.LogDebug(
                            "[{TargetId}] [{ExecutionId}] {Message}",
                            targetId, logExecutionId, log.Message);

                        registry.PublishResult(logExecutionId, new ExecutionResult
                        {
                            ExecutionId = logExecutionId,
                            DeploymentId = log.DeploymentId,
                            Timestamp = log.Timestamp,
                            Type = ResultType.Log,
                            Message = log.Message,
                            LogLevel = MapLogLevel(log.Level)
                        });
                        break;

                    case AgentMessage.PayloadOneofCase.Completed:
                        if (targetId is null) break;
                        var completed = message.Completed;
                        var completedExecutionId = string.IsNullOrWhiteSpace(completed.ExecutionId)
                            ? completed.DeploymentId
                            : completed.ExecutionId;
                        logger.LogInformation(
                            "Agent reported completion: target={TargetId} execution={ExecutionId} deployment={DeploymentId} success={Success}",
                            targetId, completedExecutionId, completed.DeploymentId, completed.Success);

                        registry.PublishResult(completedExecutionId, new ExecutionResult
                        {
                            ExecutionId = completedExecutionId,
                            DeploymentId = completed.DeploymentId,
                            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            Type = completed.Success ? ResultType.Success : ResultType.Error,
                            Message = completed.HasErrorMessage
                                ? completed.ErrorMessage
                                : "Deployment completed successfully"
                        });
                        registry.CompleteExecution(completedExecutionId);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Agent connection closed: target={TargetId}", targetId ?? "unknown");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Agent connection error: target={TargetId}", targetId ?? "unknown");
        }
        finally
        {
            if (targetId is not null)
                registry.UnregisterAgent(targetId);
        }
    }

    private static TargetLogLevel MapLogLevel(AgentLogLevel level) => level switch
    {
        AgentLogLevel.Debug => TargetLogLevel.Debug,
        AgentLogLevel.Info => TargetLogLevel.Info,
        AgentLogLevel.Warning => TargetLogLevel.Warning,
        AgentLogLevel.Error => TargetLogLevel.Error,
        _ => TargetLogLevel.Unspecified
    };
}
