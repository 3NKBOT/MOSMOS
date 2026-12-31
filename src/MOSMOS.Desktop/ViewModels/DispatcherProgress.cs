using System.Windows.Threading;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>Delivers chat updates in order before the associated turn can finish.</summary>
internal sealed class DispatcherProgress<T>(Dispatcher dispatcher, Action<T> handler) : IProgress<T>
{
    public void Report(T value)
    {
        if (dispatcher.CheckAccess())
            handler(value);
        else
            dispatcher.Invoke(() => handler(value));
    }
}
