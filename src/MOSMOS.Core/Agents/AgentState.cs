namespace MOSMOS.Core.Agents;

/// <summary>Lifecycle state of an agent task.</summary>
public enum AgentState
{
    Created,
    Running,
    WaitingForModel,
    ExecutingTool,
    Completed,
    Failed,
    Cancelled,
    MaxIterationsReached,
}
