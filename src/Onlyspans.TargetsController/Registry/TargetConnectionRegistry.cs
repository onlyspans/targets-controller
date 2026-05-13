using System.Collections.Concurrent;
using System.Threading.Channels;
using Agents.Communication;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Targets.Communication;

namespace Onlyspans.TargetsController.Registry;

public sealed class TargetConnectionRegistry(ILogger<TargetConnectionRegistry> logger)
    : ITargetConnectionRegistry
{
    private readonly ConcurrentDictionary<string, SerializedAgentWriter> _agents = new();

    private readonly ConcurrentDictionary<string, Channel<ExecutionResult>> _executions = new();

    public void RegisterAgent(string targetId, IServerStreamWriter<ControllerMessage> commandStream)
    {
        _agents[targetId] = new SerializedAgentWriter(commandStream);
        logger.LogInformation("Agent registered for target {TargetId}", targetId);
    }

    public void UnregisterAgent(string targetId)
    {
        _agents.TryRemove(targetId, out _);
        logger.LogInformation("Agent unregistered for target {TargetId}", targetId);
    }

    public bool IsAgentConnected(string targetId) => _agents.ContainsKey(targetId);

    public async Task WriteToAgentAsync(string targetId, ControllerMessage message, CancellationToken ct)
    {
        if (!_agents.TryGetValue(targetId, out var writer))
        {
            throw new InvalidOperationException($"No agent connected for target '{targetId}'");
        }

        await writer.WriteAsync(message, ct);
    }

    public ChannelReader<ExecutionResult> CreateExecutionChannel(string executionId)
    {
        var channel = Channel.CreateUnbounded<ExecutionResult>();
        _executions[executionId] = channel;
        return channel.Reader;
    }

    public void PublishResult(string executionId, ExecutionResult result)
    {
        if (_executions.TryGetValue(executionId, out var channel))
            channel.Writer.TryWrite(result);
    }

    public void CompleteExecution(string executionId)
    {
        if (_executions.TryRemove(executionId, out var channel))
            channel.Writer.Complete();
    }

    private sealed class SerializedAgentWriter(IServerStreamWriter<ControllerMessage> stream)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);

        public async Task WriteAsync(ControllerMessage message, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                await stream.WriteAsync(message, ct);
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
