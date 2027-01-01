namespace MOSMOS.Desktop.ViewModels;

/// <summary>Base type for one entry in the assistant trace: collapsible thinking or a tool call row.</summary>
public abstract class ChatTraceItem : ObservableObject
{
    /// <summary>True while this entry is still in progress and should render a spinner.</summary>
    public virtual bool IsTraceRunning => false;

    /// <summary>True when this entry finished successfully and should render a check mark.</summary>
    public virtual bool IsTraceSuccess => false;

    /// <summary>True when this entry failed or was rejected and should render a warning mark.</summary>
    public virtual bool IsTraceFailure => false;
}
