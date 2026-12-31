using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MOSMOS.Desktop;

public partial class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string headline, string detail, string confirmLabel)
    {
        InitializeComponent();
        Title = $"MOSMOS — {title}";
        EyebrowText.Text = title.ToUpperInvariant();
        HeadlineText.Text = headline;
        DetailText.Text = detail;
        DetailCard.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        ConfirmButton.Content = confirmLabel;
        ApplySignalStrip((FindResource("DangerBrush") as SolidColorBrush)?.Color);
        Loaded += (_, _) => ConfirmButton.Focus();
    }

    private void ApplySignalStrip(Color? color)
    {
        var signal = color ?? Color.FromRgb(0xF0, 0x4E, 0x52);
        SignalStripStart.Color = signal;
        SignalStripMid.Color = Color.FromArgb(0x99, signal.R, signal.G, signal.B);
        SignalStripEnd.Color = Color.FromArgb(0x00, signal.R, signal.G, signal.B);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // The mouse button may have been released before DragMove started.
            }
        }
    }

    public bool Confirmed { get; private set; }

    private void ConfirmClicked(object sender, RoutedEventArgs e) => Complete(true);

    private void CancelClicked(object sender, RoutedEventArgs e) => Complete(false);

    private void CloseClicked(object sender, RoutedEventArgs e) => Complete(false);

    private void Complete(bool confirmed)
    {
        Confirmed = confirmed;
        DialogResult = confirmed;
    }
}
