namespace MOSMOS.Desktop.ViewModels;

public sealed class TextTraceViewModel : ChatTraceItem
{
    private string _text = string.Empty;
    public string Text { get => _text; private set => SetProperty(ref _text, value); }
    public void Append(string delta) => Text += delta;
}
