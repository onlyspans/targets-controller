using System.Threading.Channels;
using Agents.Communication;
using Grpc.Core;
using Targets.Communication;

namespace Onlyspans.TargetsController.Registry;

public interface ITargetConnectionRegistry
{
    void RegisterAgent(string targetId, IServerStreamWriter<ControllerMessage> commandStream);

    void UnregisterAgent(string targetId);

    bool IsAgentConnected(string targetId);

    Task WriteToAgentAsync(string targetId, ControllerMessage message, CancellationToken ct);

    ChannelReader<ExecutionResult> CreateExecutionChannel(string executionId);

    void PublishResult(string executionId, ExecutionResult result);

    void CompleteExecution(string executionId);
}
