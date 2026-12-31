using System.Windows;
using System.Windows.Input;
using MOSMOS.Models;

namespace MOSMOS.Desktop;

public partial class ToolApprovalWindow : Window
{
    public ToolApprovalWindow(ToolApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        InitializeComponent();
        OperationText.Text = request.Operation;
        ToolText.Text = request.ToolName;
        var isComputerInput = ToolPermissionCatalog.IsComputerInputTool(request.ToolName);
        TargetText.Text = string.IsNullOrWhiteSpace(request.Path) || request.Path == "."
            ? (isComputerInput ? "(desktop)" : "(workspace)")
            : request.Path;
        if (isComputerInput)
        {
            FooterText.Text = "This sends real mouse or keyboard input to your desktop. Deny does nothing.";
        }

        var commandLine = request.CommandLine?.Trim() ?? string.Empty;
        var canAlwaysAllow = ToolPermissionCatalog.IsCommandTool(request.ToolName) && commandLine.Length > 0;
        if (commandLine.Length > 0)
        {
            CommandText.Text = commandLine;
        }
        else
        {
            CommandSection.Visibility = Visibility.Collapsed;
        }

        var hasDetails = !string.IsNullOrWhiteSpace(request.Details);
        DetailsText.Text = hasDetails
            ? request.Details
            : "No additional details were provided for this tool call.";
        if (!hasDetails)
        {
            DetailsText.Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
        }

        AlwaysAllowButton.Visibility = canAlwaysAllow ? Visibility.Visible : Visibility.Collapsed;
        ApplySignalStrip((FindResource("WarningBrush") as System.Windows.Media.SolidColorBrush)?.Color);
        Loaded += (_, _) => AllowButton.Focus();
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

    private void CloseClicked(object sender, RoutedEventArgs e) => Complete(approved: false, always: false);

    private void ApplySignalStrip(System.Windows.Media.Color? color)
    {
        var signal = color ?? System.Windows.Media.Color.FromRgb(0xE7, 0xB5, 0x5E);
        SignalStripStart.Color = signal;
        SignalStripMid.Color = System.Windows.Media.Color.FromArgb(0x99, signal.R, signal.G, signal.B);
        SignalStripEnd.Color = System.Windows.Media.Color.FromArgb(0x00, signal.R, signal.G, signal.B);
    }

    public bool Approved { get; private set; }

    public bool AllowAlways { get; private set; }

    private void AllowClicked(object sender, RoutedEventArgs e) => Complete(approved: true, always: false);

    private void AlwaysAllowClicked(object sender, RoutedEventArgs e) => Complete(approved: true, always: true);

    private void DenyClicked(object sender, RoutedEventArgs e) => Complete(approved: false, always: false);

    private void Complete(bool approved, bool always)
    {
        Approved = approved;
        AllowAlways = always;
        DialogResult = approved;
    }
}
