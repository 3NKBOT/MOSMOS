namespace MOSMOS.Core.Exceptions;

/// <summary>Base type for expected, user-presentable MOSMOS failures.</summary>
public class MOSMOSException : Exception
{
    public MOSMOSException(string message) : base(message)
    {
    }

    public MOSMOSException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}
