using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.Encodings.Web;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using MailMonitor.Desktop.ViewModels;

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

    private const string OpenPlacesScript =
        "[...document.querySelectorAll('[data-mm-picture]')].map(p=>p.getAttribute('data-mm-picture')).join()";

    private const string EmptyPage = "<!DOCTYPE html><html><body></body></html>";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    private readonly NativeWebView _browser;
    private readonly DispatcherTimer _startTimer;
    private readonly List<LoadedPicture> _pictures = [];
    private string _html = EmptyPage;
    private bool _pageLoaded;
    private bool _placing;
    private int _page;
    private bool _placeAgain;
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
        _browser.NavigationCompleted += (_, _) =>
        {
            // A script sent to the previous page may never return.
            _page++;
            _placing = false;
            _pageLoaded = true;
            PlacePictures();
        };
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

    /// <summary>Shows a sanitized page, with the pictures loaded so far; null shows an empty one.</summary>
    public void Show(string? html, IEnumerable<LoadedPicture>? pictures = null)
    {
        _html = html ?? EmptyPage;
        _pictures.Clear();
        _pictures.AddRange(pictures ?? []);
        Render();
    }

    /// <summary>Puts a downloaded picture in the place of its placeholder. The view itself stays without network access.</summary>
    public void Add(LoadedPicture picture)
    {
        _pictures.Add(picture);
        PlacePictures();
    }

    /// <summary>
    /// Fills the placeholders the shown page still has. Asking the page makes this safe to repeat, also while the previous page
    /// is still shown; the identifiers are random for every message, so a picture never gets into another message.
    /// </summary>
    private async void PlacePictures()
    {
        _placeAgain = true;
        if (_placing)
        {
            return;
        }

        _placing = true;
        var page = _page;
        try
        {
            while (_placeAgain && _ready && _pageLoaded && !_failed && page == _page)
            {
                _placeAgain = false;
                if (_pictures.Count == 0)
                {
                    break;
                }

                var open = ((await _browser.InvokeScript(OpenPlacesScript)) ?? string.Empty).Trim('"').Split(',').ToHashSet(StringComparer.Ordinal);
                foreach (var picture in _pictures.Where(p => open.Contains(p.Target.Id)).ToList())
                {
                    if (page != _page)
                    {
                        break;
                    }

                    await _browser.InvokeScript(PlaceScript(picture));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The placeholders stay.
        }
        finally
        {
            if (page == _page)
            {
                _placing = false;
            }
        }
    }

    /// <summary>Run by the host; scripts of the page stay off. The new element is built like the embedded pictures of the page.</summary>
    private static string PlaceScript(LoadedPicture picture)
    {
        var image = JsonEncodedText.Encode(picture.Target.CreateImage(picture.Data.MediaType, picture.Data.Data), JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
        return $"(()=>{{const p=document.querySelector('[data-mm-picture=\"{picture.Target.Id}\"]');if(!p)return false;p.outerHTML=\"{image}\";return true}})()";
    }

    private void Render()
    {
        if (!_ready || _failed)
        {
            return;
        }

        // A script of the previous page may never return.
        _page++;
        _placing = false;
        _pageLoaded = false;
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
