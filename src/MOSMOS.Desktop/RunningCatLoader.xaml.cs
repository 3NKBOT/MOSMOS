using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Animation;

namespace MOSMOS.Desktop;

public partial class RunningCatLoader : UserControl
{
    public static readonly DependencyProperty IsReducedMotionProperty = DependencyProperty.Register(
        nameof(IsReducedMotion),
        typeof(bool),
        typeof(RunningCatLoader),
        new PropertyMetadata(false, (d, _) => ((RunningCatLoader)d).UpdateAnimationState()));

    private Storyboard? _storyboard;

    public bool IsReducedMotion
    {
        get => (bool)GetValue(IsReducedMotionProperty);
        set => SetValue(IsReducedMotionProperty, value);
    }

    public RunningCatLoader()
    {
        InitializeComponent();
        SetBinding(IsReducedMotionProperty, new Binding("DataContext.Settings.ReducedMotion")
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Window), 1)
        });
        Loaded += (_, _) => UpdateAnimationState();
        Unloaded += (_, _) => StopStoryboard();
        IsVisibleChanged += (_, _) => UpdateAnimationState();
    }

    private void UpdateAnimationState()
    {
        if (!IsLoaded || !IsVisible || IsReducedMotion)
        {
            StopStoryboard();
            return;
        }

        _storyboard ??= (Storyboard)Resources["RunStoryboard"];
        _storyboard.Begin(this, true);
    }

    private void StopStoryboard()
    {
        _storyboard?.Stop(this);
    }
}
