using System.Windows;
using System.Windows.Controls;

namespace MOSMOS.Desktop.Behaviors;

/// <summary>Two-way binding bridge for PasswordBox.Password, which is not a dependency property in WPF.</summary>
public static class PasswordBoxAssistant
{
    // Default null (not string.Empty) so the initial binding of an empty key still raises the change callback and
    // hooks PasswordChanged; otherwise a provider with no saved API key would never push edits back to the source.
    public static readonly DependencyProperty BoundPasswordProperty = DependencyProperty.RegisterAttached(
        "BoundPassword",
        typeof(string),
        typeof(PasswordBoxAssistant),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));

    private static readonly DependencyProperty IsUpdatingProperty = DependencyProperty.RegisterAttached(
        "IsUpdating",
        typeof(bool),
        typeof(PasswordBoxAssistant),
        new PropertyMetadata(false));

    public static string GetBoundPassword(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.GetValue(BoundPasswordProperty) as string ?? string.Empty;
    }

    public static void SetBoundPassword(DependencyObject element, string value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(BoundPasswordProperty, value);
    }

    private static void OnBoundPasswordChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not PasswordBox passwordBox)
        {
            return;
        }

        passwordBox.PasswordChanged -= OnPasswordChanged;
        if (!(bool)passwordBox.GetValue(IsUpdatingProperty))
        {
            var newPassword = e.NewValue as string ?? string.Empty;
            if (!string.Equals(passwordBox.Password, newPassword, StringComparison.Ordinal))
            {
                passwordBox.Password = newPassword;
            }
        }

        passwordBox.PasswordChanged += OnPasswordChanged;
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        var passwordBox = (PasswordBox)sender;
        if ((bool)passwordBox.GetValue(IsUpdatingProperty))
        {
            return;
        }

        passwordBox.SetValue(IsUpdatingProperty, true);
        try
        {
            var binding = passwordBox.GetBindingExpression(BoundPasswordProperty);
            passwordBox.SetCurrentValue(BoundPasswordProperty, passwordBox.Password);
            binding?.UpdateSource();
        }
        finally
        {
            passwordBox.SetValue(IsUpdatingProperty, false);
        }
    }
}
