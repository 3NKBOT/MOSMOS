using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using MOSMOS.Core.Text;

namespace MOSMOS.Desktop;

/// <summary>
/// One-line, read-only code text for the inline diff review. Tokenizes <see cref="Code"/> for <see cref="Language"/>
/// with the shared <see cref="CodeTheme"/> brushes so added, removed and context lines keep syntax colouring.
/// </summary>
public sealed class CodeLineTextBlock : TextBlock
{
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code),
        typeof(string),
        typeof(CodeLineTextBlock),
        new PropertyMetadata(string.Empty, OnCodeChanged));

    public static readonly DependencyProperty CodeLanguageProperty = DependencyProperty.Register(
        nameof(CodeLanguage),
        typeof(string),
        typeof(CodeLineTextBlock),
        new PropertyMetadata("plaintext", OnCodeChanged));

    public CodeLineTextBlock()
    {
        FlowDirection = FlowDirection.LeftToRight;
        Rebuild();
    }

    public string Code
    {
        get => (string)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    public string CodeLanguage
    {
        get => (string)GetValue(CodeLanguageProperty);
        set => SetValue(CodeLanguageProperty, value);
    }

    private static void OnCodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((CodeLineTextBlock)d).Rebuild();
    }

    private void Rebuild()
    {
        Inlines.Clear();
        var code = Code ?? string.Empty;
        if (code.Length == 0)
        {
            Inlines.Add(new Run(" "));
            return;
        }

        var language = SyntaxHighlighter.NormalizeLanguage(CodeLanguage);
        if (!SyntaxHighlighter.IsHighlighted(language))
        {
            Inlines.Add(new Run(code));
            return;
        }

        foreach (var token in SyntaxHighlighter.Tokenize(code, language))
        {
            var run = new Run(token.Text);
            CodeTheme.StyleRun(run, token.Kind);
            Inlines.Add(run);
        }
    }
}
