namespace MOSMOS.Tools;

/// <summary>Raised when a requested path is not authorized by the workspace boundary or root configuration.</summary>
public sealed class WorkspaceAccessException : Exception
{
    public WorkspaceAccessException(string message) : base(message)
    {
    }
}
