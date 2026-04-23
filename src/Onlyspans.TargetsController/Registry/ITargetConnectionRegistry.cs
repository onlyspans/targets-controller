using System.Threading.Channels;
using Agents.Communication;
using Grpc.Core;
using Targets.Communication;

namespace Onlyspans.TargetsController.Registry;

public interface ITargetConnectionRegistry
{
    
    void RegisterAgent(string targetId, IServerStreamWriter<ControllerMessage> commandStream);

    
    void UnregisterAgent(string targetId);

    
    
    IServerStreamWriter<ControllerMessage>? GetAgentStream(string targetId);

    
    ChannelReader<ExecutionResult> CreateDeploymentChannel(string deploymentId);

    
    void PublishResult(string deploymentId, ExecutionResult result);

    
    void CompleteDeployment(string deploymentId);
}
