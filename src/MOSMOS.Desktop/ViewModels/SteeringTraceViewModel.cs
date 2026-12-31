namespace MOSMOS.Desktop.ViewModels;

/// <summary>A steering instruction the user queued while the agent was running.</summary>
public sealed class SteeringTraceViewModel : ChatTraceItem
{
    public SteeringTraceViewModel(string text)
    {
        Text = text ?? string.Empty;
    }

    public string Text { get; }
}
