using System.Windows;
using System.Windows.Input;

namespace MOSMOS.Desktop;

public partial class WorkspaceTrustWindow : Window
{
    public WorkspaceTrustWindow(string workspaceName, string workspacePath)
    {
        InitializeComponent();
        WorkspaceNameText.Text = string.IsNullOrWhiteSpace(workspaceName) ? "Workspace" : workspaceName;
        WorkspacePathText.Text = workspacePath;
        WorkspacePathText.Visibility = string.IsNullOrWhiteSpace(workspacePath)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ApplySignalStrip((FindResource("AccentBrush") as System.Windows.Media.SolidColorBrush)?.Color);
        Loaded += (_, _) => TrustButton.Focus();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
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

    private void CloseClicked(object sender, RoutedEventArgs e) => Complete(MessageBoxResult.Cancel);

    private void ApplySignalStrip(System.Windows.Media.Color? color)
    {
        var signal = color ?? System.Windows.Media.Color.FromRgb(0xE2, 0xA4, 0x4C);
        SignalStripStart.Color = signal;
        SignalStripMid.Color = System.Windows.Media.Color.FromArgb(0x99, signal.R, signal.G, signal.B);
        SignalStripEnd.Color = System.Windows.Media.Color.FromArgb(0x00, signal.R, signal.G, signal.B);
    }

    public MessageBoxResult Result { get; private set; } = MessageBoxResult.Cancel;

    private void TrustClicked(object sender, RoutedEventArgs e) => Complete(MessageBoxResult.Yes);

    private void PlanOnlyClicked(object sender, RoutedEventArgs e) => Complete(MessageBoxResult.No);

    private void CancelClicked(object sender, RoutedEventArgs e) => Complete(MessageBoxResult.Cancel);

    private void Complete(MessageBoxResult result)
    {
        Result = result;
        DialogResult = result == MessageBoxResult.Yes;
    }
}
