using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace MailMonitor.Desktop.Views;

/// <summary>Whether and where the formatted view can run.</summary>
/// <param name="IsSupported">Windows with the Microsoft Edge WebView2 runtime.</param>
/// <param name="UserDataFolder">Working folder of the browser component. It runs in private mode, so no message content is kept there.</param>
internal sealed record FormattedViewOptions(bool IsSupported, string UserDataFolder)
{
    public static FormattedViewOptions Detect(string dataDirectory) => new(
        OperatingSystem.IsWindows() && WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2) is { IsSupported: true, IsInstalled: true },
        Path.Combine(dataDirectory, "FormattedView"));
}

/// <summary>
/// Shows a page built by the HTML sanitizer in WebView2 (ADR 0017): a separate sandboxed process, private mode, scripts off and
/// every network name and address unreachable. It fails closed: when a restriction cannot be applied nothing is shown and
/// <see cref="Failed"/> is raised. Every navigation is cancelled and handed to <see cref="LinkClicked"/>.
/// </summary>
internal sealed class FormattedMessageView : Decorator
{
    /// <summary>Sends every request, including those to IP addresses and to this computer, nowhere.</summary>
    internal const string BrowserArguments =
        "--host-resolver-rules=\"MAP * ~NOTFOUND\" --proxy-server=\"http://0.0.0.0:9\" --proxy-bypass-list=\"<-loopback>\" --disable-background-networking --no-pings";

    private const string EmptyPage = "<!DOCTYPE html><html><body></body></html>";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    private readonly NativeWebView _browser;
    private readonly DispatcherTimer _startTimer;
    private string _html = EmptyPage;
    private bool _ready;
    private bool _failed;

    public FormattedMessageView(FormattedViewOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Only WebView2: the control would otherwise fall back to the old EdgeHTML engine without these restrictions.
        _browser = new NativeWebView { AdapterPreference = [WebViewAdapterType.WebView2] };
        _browser.EnvironmentRequested += (_, e) =>
        {
            e.EnableDevTools = false;
            if (e is WindowsWebView2EnvironmentRequestedEventArgs environment)
            {
                environment.UserDataFolder = options.UserDataFolder;
                environment.IsInPrivateModeEnabled = true;
                environment.AdditionalBrowserArguments = BrowserArguments;
            }
            else
            {
                Fail();
            }
        };
        _browser.AdapterCreated += OnAdapterCreated;
        _browser.AdapterDestroyed += (_, _) => _ready = false;
        _browser.NavigationStarted += OnNavigationStarted;
        _browser.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            RaiseLink(e.Request);
        };
        _browser.ProcessTerminated += (_, _) => Fail();
        _startTimer = new DispatcherTimer { Interval = StartTimeout };
        _startTimer.Tick += (_, _) => Fail();
        AttachedToVisualTree += (_, _) =>
        {
            if (!_ready && !_failed)
            {
                _startTimer.Start();
            }
        };
        DetachedFromVisualTree += (_, _) => _startTimer.Stop();
        Child = _browser;
    }

    /// <summary>A link was clicked; nothing was opened.</summary>
    public event EventHandler<Uri>? LinkClicked;

    /// <summary>The view cannot be used (missing component, a restriction could not be applied, or it crashed).</summary>
    public event EventHandler? Failed;

    /// <summary>Shows a sanitized page; null shows an empty one.</summary>
    public void Show(string? html)
    {
        _html = html ?? EmptyPage;
        Render();
    }

    private void Render()
    {
        if (!_ready || _failed)
        {
            return;
        }

        try
        {
            _browser.NavigateToString(_html, new Uri("about:blank"));
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException)
        {
            Fail();
        }
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        _startTimer.Stop();
        try
        {
            if (!OperatingSystem.IsWindows() || e.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle)
            {
                Fail();
                return;
            }

            Restrict(handle.CoreWebView2);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            Fail();
            return;
        }

        _ready = true;
        Render();
    }

    private static void Restrict(nint coreWebView)
    {
        var settings = ((ICoreWebView2)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(coreWebView, CreateObjectFlags.None)).GetSettings();
        settings.PutIsScriptEnabled(0);
        settings.PutIsWebMessageEnabled(0);
        settings.PutAreDefaultScriptDialogsEnabled(0);
        settings.PutIsStatusBarEnabled(0);
        settings.PutAreDevToolsEnabled(0);
        settings.PutAreDefaultContextMenusEnabled(0);
        settings.PutAreHostObjectsAllowed(0);
        settings.PutIsBuiltInErrorPageEnabled(0);
        if (settings.GetIsScriptEnabled() != 0)
        {
            throw new InvalidOperationException("Scripts could not be turned off.");
        }
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        // The sanitizer writes no data: or about: addresses into links, so these are only the pages shown by Render.
        if (e.Request is { } address && (address.Scheme == "data" || address.OriginalString == "about:blank"))
        {
            return;
        }

        e.Cancel = true;
        RaiseLink(e.Request);
    }

    /// <summary>Outside the browser's callback: a dialog must not run inside it.</summary>
    private void RaiseLink(Uri? address)
    {
        if (address is not null)
        {
            Dispatcher.UIThread.Post(() => LinkClicked?.Invoke(this, address));
        }
    }

    private void Fail()
    {
        _startTimer.Stop();
        if (_failed)
        {
            return;
        }

        _failed = true;
        Dispatcher.UIThread.Post(() => Failed?.Invoke(this, EventArgs.Empty));
    }
}

/// <summary>The beginning of the WebView2 interface (WebView2.h of Microsoft.Web.WebView2 1.0.4443.33); later methods are not declared.</summary>
[GeneratedComInterface]
[Guid("76eceacb-0462-4d94-ac83-423a6793775e")]
internal partial interface ICoreWebView2
{
    ICoreWebView2Settings GetSettings();
}

/// <summary>Settings of a web view, in the order of the COM interface. The values are Win32 BOOLs.</summary>
[GeneratedComInterface]
[Guid("e562e4f0-d7fa-43ac-8d71-c05150499f00")]
internal partial interface ICoreWebView2Settings
{
    int GetIsScriptEnabled();

    void PutIsScriptEnabled(int value);

    int GetIsWebMessageEnabled();

    void PutIsWebMessageEnabled(int value);

    int GetAreDefaultScriptDialogsEnabled();

    void PutAreDefaultScriptDialogsEnabled(int value);

    int GetIsStatusBarEnabled();

    void PutIsStatusBarEnabled(int value);

    int GetAreDevToolsEnabled();

    void PutAreDevToolsEnabled(int value);

    int GetAreDefaultContextMenusEnabled();

    void PutAreDefaultContextMenusEnabled(int value);

    int GetAreHostObjectsAllowed();

    void PutAreHostObjectsAllowed(int value);

    int GetIsZoomControlEnabled();

    void PutIsZoomControlEnabled(int value);

    int GetIsBuiltInErrorPageEnabled();

    void PutIsBuiltInErrorPageEnabled(int value);
}
