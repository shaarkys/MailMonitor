using Avalonia.Threading;

namespace MailMonitor.Desktop.Services;

/// <summary>Marshals work to the UI thread. Abstracted so view models can be tested without Avalonia.</summary>
internal interface IUiDispatcher
{
    bool CheckAccess();

    void Post(Action action);
}

internal sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action) => Dispatcher.UIThread.Post(action);
}
