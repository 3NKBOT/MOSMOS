using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Animation;
using MOSMOS.Desktop.ViewModels;

namespace MOSMOS.Desktop;

public partial class TraceStatusIcon : UserControl
{
    public static readonly DependencyProperty IsReducedMotionProperty = DependencyProperty.Register(
        nameof(IsReducedMotion),
        typeof(bool),
        typeof(TraceStatusIcon),
        new PropertyMetadata(false, (d, _) => ((TraceStatusIcon)d).UpdateAnimationState()));

    private Storyboard? _storyboard;
    private INotifyPropertyChanged? _observed;

    public bool IsReducedMotion
    {
        get => (bool)GetValue(IsReducedMotionProperty);
        set => SetValue(IsReducedMotionProperty, value);
    }

    public TraceStatusIcon()
    {
        InitializeComponent();
        SetBinding(IsReducedMotionProperty, new Binding("DataContext.Settings.ReducedMotion")
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Window), 1)
        });
        Loaded += (_, _) => UpdateAnimationState();
        Unloaded += (_, _) => StopStoryboard();
        IsVisibleChanged += (_, _) => UpdateAnimationState();
        DataContextChanged += (_, _) => OnDataContextChanged();
    }

    private void OnDataContextChanged()
    {
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnObservedPropertyChanged;
            _observed = null;
        }

        if (DataContext is INotifyPropertyChanged observed)
        {
            _observed = observed;
            _observed.PropertyChanged += OnObservedPropertyChanged;
        }

        UpdateAnimationState();
    }

    private void OnObservedPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatTraceItem.IsTraceRunning) or null or "")
        {
            UpdateAnimationState();
        }
    }

    private void UpdateAnimationState()
    {
        if (!IsLoaded || !IsVisible || IsReducedMotion || DataContext is not ChatTraceItem { IsTraceRunning: true })
        {
            StopStoryboard();
            return;
        }

        _storyboard ??= (Storyboard)Resources["TraceSpinStoryboard"];
        _storyboard.Begin(this, true);
    }

    private void StopStoryboard()
    {
        _storyboard?.Stop(this);
    }
}
