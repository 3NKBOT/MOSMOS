using System.Windows;
using System.Windows.Controls;

namespace MOSMOS.Desktop.ViewModels;

public sealed class ChatTraceTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TextTemplate { get; set; }
    public DataTemplate? ThinkingTemplate { get; set; }
    public DataTemplate? ToolTemplate { get; set; }
    public DataTemplate? SteeringTemplate { get; set; }
    public DataTemplate? TodoTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        TextTraceViewModel => TextTemplate,
        ThinkingTraceViewModel => ThinkingTemplate,
        ToolActivityViewModel => ToolTemplate,
        SteeringTraceViewModel => SteeringTemplate,
        TodoListTraceViewModel => TodoTemplate,
        _ => base.SelectTemplate(item, container)
    };
}
