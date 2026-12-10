using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Internal;

/// <summary>
/// Invokes every subscriber of an event individually so a throwing handler neither prevents the
/// others from running nor breaks the background component that raised the event.
/// </summary>
internal static partial class SafeEventInvoker
{
    public static void Raise<TArgs>(EventHandler<TArgs>? handler, object sender, TArgs args, ILogger logger, string eventName)
    {
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList().Cast<EventHandler<TArgs>>())
        {
            try
            {
                subscriber(sender, args);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogHandlerFailed(logger, eventName, ex);
            }
        }
    }

    public static void Raise(EventHandler? handler, object sender, ILogger logger, string eventName)
    {
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList().Cast<EventHandler>())
        {
            try
            {
                subscriber(sender, EventArgs.Empty);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogHandlerFailed(logger, eventName, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A handler of the {EventName} event threw an exception.")]
    private static partial void LogHandlerFailed(ILogger logger, string eventName, Exception exception);
}
