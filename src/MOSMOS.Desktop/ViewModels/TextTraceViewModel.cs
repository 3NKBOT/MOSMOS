using System.Text;

namespace MOSMOS.Desktop.ViewModels;

public sealed class TextTraceViewModel : ChatTraceItem
{
    private readonly StringBuilder _text = new();
    private string _textValue = string.Empty;

    public string Text
    {
        get => _textValue;
        private set => SetProperty(ref _textValue, value);
    }

    public void Append(string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        _text.Append(delta);
        Text = _text.ToString();
    }
}
