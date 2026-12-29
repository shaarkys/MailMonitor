//! [`WamApi`] over WinRT. Silent calls run on the blocking pool; interactive calls run on their own single-threaded
//! apartment with a message loop, so the caller's thread does not matter.
use super::wam::{WamAccount, WamApi, WamFailure, WamProvider, WamResponse, WamStatus, WamTokenRequest};
use async_trait::async_trait;
use mailmonitor_core::CancellationToken;
use std::{collections::HashMap, sync::Mutex, sync::PoisonError, time::Duration};
use tracing::debug;
use windows::{
    Foundation::{AsyncStatus, IAsyncAction, IAsyncOperation, Metadata::ApiInformation, TypedEventHandler},
    Security::{
        Authentication::Web::Core::{
            FindAllWebAccountsStatus, WebAuthenticationCoreManager, WebTokenRequest, WebTokenRequestPromptType,
            WebTokenRequestResult, WebTokenRequestStatus,
        },
        Credentials::{WebAccount, WebAccountProvider},
    },
    UI::ApplicationSettings::{
        AccountsSettingsPane, AccountsSettingsPaneCommandsRequestedEventArgs, WebAccountProviderCommand,
        WebAccountProviderCommandInvokedHandler,
    },
    Win32::{
        Foundation::{HWND, RECT},
        System::WinRT::{
            IAccountsSettingsPaneInterop, IWebAuthenticationCoreManagerInterop, RO_INIT_SINGLETHREADED, RoInitialize,
            RoUninitialize,
        },
        UI::WindowsAndMessaging::{
            CreateWindowExW, DestroyWindow, DispatchMessageW, GetWindowRect, IsWindow, MSG, MWMO_INPUTAVAILABLE,
            MsgWaitForMultipleObjectsEx, PM_REMOVE, PeekMessageW, QS_ALLINPUT, SetForegroundWindow, TranslateMessage,
            WS_EX_TOOLWINDOW, WS_POPUP, WS_VISIBLE,
        },
    },
    core::{HSTRING, IInspectable, Interface, factory, w},
};
use zeroize::Zeroizing;

const PROVIDER_ID: &str = "https://login.microsoft.com";
/// Provider of the account the user is signed in to Windows with.
const DEFAULT_PROVIDER_ID: &str = "https://login.windows.local";
const MANAGER_CLASS: &str = "Windows.Security.Authentication.Web.Core.WebAuthenticationCoreManager";

type Outcome<T> = Result<T, WamFailure>;

impl From<windows::core::Error> for WamFailure {
    fn from(error: windows::core::Error) -> Self {
        Self::Os(error.code().0)
    }
}

/// WinRT returns null for "not found"; the bindings report that as an error with a success code.
fn optional<T>(result: Outcome<T>) -> Outcome<Option<T>> {
    match result {
        Ok(value) => Ok(Some(value)),
        Err(WamFailure::Os(0)) => Ok(None),
        Err(e) => Err(e),
    }
}

pub struct WindowsWam {
    window_title: String,
}

impl WindowsWam {
    pub fn new(window_title: &str) -> Self {
        Self { window_title: window_title.to_owned() }
    }

    /// Whether an account provider exists on this PC. Neither signs in nor lists accounts.
    pub async fn provider_exists(&self, provider: &WamProvider) -> Result<bool, WamFailure> {
        let provider = provider.clone();
        blocking(&CancellationToken::new(), move |wait| match find_provider(&provider, wait) {
            Ok(_) => Ok(true),
            Err(WamFailure::ProviderNotFound) => Ok(false),
            Err(e) => Err(e),
        })
        .await
    }
}

/// Waits for WinRT operations on the current thread.
struct Wait {
    cancel: CancellationToken,
    /// Dispatch window messages while waiting (single-threaded apartment).
    pump: bool,
}

impl Wait {
    fn step(&self) {
        if !self.pump {
            std::thread::sleep(Duration::from_millis(5));
            return;
        }
        // SAFETY: plain message loop calls; `message` is valid for the duration of each call.
        unsafe {
            let mut message = MSG::default();
            while PeekMessageW(&mut message, None, 0, 0, PM_REMOVE).as_bool() {
                let _ = TranslateMessage(&message);
                DispatchMessageW(&message);
            }
            MsgWaitForMultipleObjectsEx(None, 30, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        }
    }

    fn until_done(&self, status: impl Fn() -> windows::core::Result<AsyncStatus>, stop: impl Fn()) -> Outcome<()> {
        while status()? == AsyncStatus::Started {
            if self.cancel.is_cancelled() {
                stop();
                return Err(WamFailure::Cancelled);
            }
            self.step();
        }
        if status()? == AsyncStatus::Canceled { Err(WamFailure::Cancelled) } else { Ok(()) }
    }

    fn operation<T: windows::core::RuntimeType + 'static>(&self, operation: IAsyncOperation<T>) -> Outcome<T> {
        self.until_done(
            || operation.Status(),
            || {
                let _ = operation.Cancel();
            },
        )?;
        Ok(operation.GetResults()?)
    }

    fn action(&self, action: IAsyncAction) -> Outcome<()> {
        self.until_done(
            || action.Status(),
            || {
                let _ = action.Cancel();
            },
        )?;
        Ok(action.GetResults()?)
    }
}

/// Runs a non-interactive call on the blocking pool. Dropping the future cancels it.
async fn blocking<T: Send + 'static>(
    cancel: &CancellationToken,
    work: impl FnOnce(&Wait) -> Outcome<T> + Send + 'static,
) -> Outcome<T> {
    let cancel = cancel.child_token();
    let _stop = cancel.clone().drop_guard();
    tokio::task::spawn_blocking(move || work(&Wait { cancel, pump: false })).await.unwrap_or(Err(WamFailure::Cancelled))
}

/// Runs an interactive call on its own UI thread. Dropping the future cancels it.
async fn on_ui_thread<T: Send + 'static>(
    cancel: &CancellationToken,
    work: impl FnOnce(&Wait) -> Outcome<T> + Send + 'static,
) -> Outcome<T> {
    let cancel = cancel.child_token();
    let _stop = cancel.clone().drop_guard();
    let (sender, receiver) = tokio::sync::oneshot::channel();
    let thread = std::thread::Builder::new().name("wam-sign-in".into()).spawn(move || {
        // SAFETY: initializes this new thread's apartment; paired with RoUninitialize below on success.
        let result = match unsafe { RoInitialize(RO_INIT_SINGLETHREADED) } {
            Ok(()) => {
                let result = work(&Wait { cancel, pump: true });
                // SAFETY: balances the successful RoInitialize; `work` released its COM objects.
                unsafe { RoUninitialize() };
                result
            }
            Err(e) => Err(e.into()),
        };
        let _ = sender.send(result);
    });
    thread.map_err(|_| WamFailure::Os(windows::Win32::Foundation::E_FAIL.0))?;
    receiver.await.unwrap_or(Err(WamFailure::Os(windows::Win32::Foundation::E_FAIL.0)))
}

fn find_provider(provider: &WamProvider, wait: &Wait) -> Outcome<WebAccountProvider> {
    let operation = WebAuthenticationCoreManager::FindAccountProviderWithAuthorityAsync(
        &HSTRING::from(PROVIDER_ID),
        &HSTRING::from(provider.authority()),
    )?;
    optional(wait.operation(operation))?.ok_or(WamFailure::ProviderNotFound)
}

fn find_web_account(provider: &WebAccountProvider, id: &str, wait: &Wait) -> Outcome<Option<WebAccount>> {
    optional(wait.operation(WebAuthenticationCoreManager::FindAccountAsync(provider, &HSTRING::from(id))?))
}

fn required_account(provider: &WebAccountProvider, id: &str, wait: &Wait) -> Outcome<WebAccount> {
    find_web_account(provider, id, wait)?.ok_or(WamFailure::Os(windows::Win32::Foundation::E_FAIL.0))
}

fn to_account(account: &WebAccount) -> Outcome<WamAccount> {
    let properties = account.Properties()?;
    let property = |name: &str| properties.Lookup(&HSTRING::from(name)).ok().map(|v| v.to_string_lossy());
    Ok(WamAccount {
        id: account.Id()?.to_string_lossy(),
        user_name: account.UserName()?.to_string_lossy(),
        tenant_id: property("TenantId"),
        object_id: property("OID"),
        safe_customer_id: property("SafeCustomerId"),
    })
}

fn to_request(request: &WamTokenRequest, provider: &WebAccountProvider) -> Outcome<WebTokenRequest> {
    let prompt = if request.force_authentication {
        WebTokenRequestPromptType::ForceAuthentication
    } else {
        WebTokenRequestPromptType::Default
    };
    let (scope, client_id) = (HSTRING::from(&request.scope), HSTRING::from(&request.client_id));
    let result = WebTokenRequest::CreateWithPromptType(provider, &scope, &client_id, prompt)?;
    let properties = result.Properties()?;
    for (name, value) in &request.properties {
        properties.Insert(&HSTRING::from(*name), &HSTRING::from(value))?;
    }
    result.SetCorrelationId(&HSTRING::from(uuid::Uuid::new_v4().to_string()))?;
    Ok(result)
}

fn to_response(result: &WebTokenRequestResult) -> Outcome<WamResponse> {
    let mut response = WamResponse {
        status: match result.ResponseStatus()? {
            WebTokenRequestStatus::Success => WamStatus::Success,
            WebTokenRequestStatus::UserCancel => WamStatus::UserCancel,
            WebTokenRequestStatus::AccountSwitch => WamStatus::AccountSwitch,
            WebTokenRequestStatus::UserInteractionRequired => WamStatus::UserInteractionRequired,
            WebTokenRequestStatus::AccountProviderNotAvailable => WamStatus::AccountProviderNotAvailable,
            _ => WamStatus::ProviderError,
        },
        token: Default::default(),
        properties: HashMap::new(),
        account: None,
        error_code: 0,
        error_message: String::new(),
    };
    if matches!(response.status, WamStatus::Success | WamStatus::AccountSwitch) {
        let data = result.ResponseData()?.GetAt(0)?;
        response.token = Zeroizing::new(data.Token()?.to_string_lossy());
        for pair in data.Properties()? {
            response.properties.insert(pair.Key()?.to_string_lossy(), pair.Value()?.to_string_lossy());
        }
        response.account = data.WebAccount().ok().map(|a| to_account(&a)).transpose()?;
    } else if let Ok(error) = result.ResponseError() {
        response.error_code = error.ErrorCode().unwrap_or_default();
        response.error_message = error.ErrorMessage().map(|m| m.to_string_lossy()).unwrap_or_default();
    }
    Ok(response)
}

fn window(handle: isize) -> Option<HWND> {
    let handle = HWND(handle as *mut core::ffi::c_void);
    // SAFETY: IsWindow accepts any value, including stale handles.
    (!handle.is_invalid() && unsafe { IsWindow(Some(handle)) }.as_bool()).then_some(handle)
}

/// Small window owned by this thread. The account picker and WAM need an HWND of the calling process, and the picker one
/// of the calling thread. MSAL uses a splash window in the same way.
struct HostWindow(HWND);

impl HostWindow {
    fn create(title: &str, parent: Option<HWND>) -> Outcome<Self> {
        const WIDTH: i32 = 320;
        const HEIGHT: i32 = 60;
        let mut area = RECT { left: 0, top: 0, right: 1280, bottom: 720 };
        // SAFETY: `area` outlives the call, the STATIC class is always registered, and the title is copied by the system.
        unsafe {
            if let Some(parent) = parent {
                let _ = GetWindowRect(parent, &mut area);
            }
            let x = area.left + (area.right - area.left - WIDTH) / 2;
            let y = area.top + (area.bottom - area.top - HEIGHT) / 2;
            let title = HSTRING::from(title);
            let style = WS_POPUP | WS_VISIBLE;
            let handle =
                CreateWindowExW(WS_EX_TOOLWINDOW, w!("STATIC"), &title, style, x, y, WIDTH, HEIGHT, parent, None, None, None)?;
            let _ = SetForegroundWindow(handle);
            Ok(Self(handle))
        }
    }
}
impl Drop for HostWindow {
    fn drop(&mut self) {
        // SAFETY: the window was created by this thread and is destroyed once.
        let _ = unsafe { DestroyWindow(self.0) };
    }
}

fn pick(host: &HostWindow, choices: &[WamProvider], wait: &Wait) -> Outcome<Option<WamProvider>> {
    let picked = std::sync::Arc::new(Mutex::new(None));
    let mut commands = vec![];
    // Prepared before the pane is shown, so the event handler does not have to wait.
    for choice in choices {
        let provider = find_provider(choice, wait)?;
        let (slot, choice) = (picked.clone(), choice.clone());
        let handler = WebAccountProviderCommandInvokedHandler::new(move |_| {
            *slot.lock().unwrap_or_else(PoisonError::into_inner) = Some(choice.clone());
            Ok(())
        });
        let command = WebAccountProviderCommand::CreateWebAccountProviderCommand(&provider, &handler)?;
        commands.push(windows::core::AgileReference::new(&command)?);
    }
    let interop: IAccountsSettingsPaneInterop = factory::<AccountsSettingsPane, _>()?;
    // SAFETY: the window belongs to this thread and outlives the pane.
    let pane: AccountsSettingsPane = unsafe { interop.GetForWindow(host.0) }?;
    let handler =
        TypedEventHandler::<AccountsSettingsPane, AccountsSettingsPaneCommandsRequestedEventArgs>::new(move |_, args| {
            let list = args.ok()?.WebAccountProviderCommands()?;
            commands.iter().try_for_each(|command| list.Append(&command.resolve()?))
        });
    let registration = pane.AccountCommandsRequested(&handler)?;
    // SAFETY: as above.
    let shown: Outcome<IAsyncAction> = unsafe { interop.ShowAddAccountForWindowAsync(host.0) }.map_err(Into::into);
    let result = shown.and_then(|action| wait.action(action));
    let _ = pane.RemoveAccountCommandsRequested(registration);
    let picked = picked.lock().unwrap_or_else(PoisonError::into_inner).take();
    match result {
        Ok(()) => Ok(picked),
        // The pane may also end as "cancelled" when the user closes it.
        Err(WamFailure::Cancelled) if !wait.cancel.is_cancelled() => Ok(picked),
        Err(e) => Err(e),
    }
}

#[async_trait]
impl WamApi for WindowsWam {
    fn is_supported(&self) -> bool {
        let present = |method: &str| {
            ApiInformation::IsMethodPresent(&HSTRING::from(MANAGER_CLASS), &HSTRING::from(method)).unwrap_or(false)
        };
        present("GetTokenSilentlyAsync")
            && present("FindAllAccountsAsync")
            && factory::<WebAuthenticationCoreManager, IWebAuthenticationCoreManagerInterop>().is_ok()
    }

    async fn find_account(
        &self,
        provider: &WamProvider,
        account_id: &str,
        cancel: &CancellationToken,
    ) -> Outcome<Option<WamAccount>> {
        let (provider, id) = (provider.clone(), account_id.to_owned());
        blocking(cancel, move |wait| {
            find_web_account(&find_provider(&provider, wait)?, &id, wait)?.map(|a| to_account(&a)).transpose()
        })
        .await
    }

    async fn find_all_accounts(
        &self,
        provider: &WamProvider,
        client_id: &str,
        cancel: &CancellationToken,
    ) -> Outcome<Vec<WamAccount>> {
        let (provider, client_id) = (provider.clone(), client_id.to_owned());
        blocking(cancel, move |wait| {
            let provider = find_provider(&provider, wait)?;
            let operation = WebAuthenticationCoreManager::FindAllAccountsWithClientIdAsync(&provider, &HSTRING::from(client_id))?;
            let result = wait.operation(operation)?;
            let status = result.Status()?;
            if status != FindAllWebAccountsStatus::Success {
                // Expected for personal accounts: that provider does not list them.
                debug!(status = status.0, "the account provider does not list accounts");
                return Ok(vec![]);
            }
            result.Accounts()?.into_iter().map(|a| to_account(&a)).collect()
        })
        .await
    }

    async fn is_default_account_consumer(&self, cancel: &CancellationToken) -> Outcome<bool> {
        blocking(cancel, |wait| {
            let operation = WebAuthenticationCoreManager::FindAccountProviderAsync(&HSTRING::from(DEFAULT_PROVIDER_ID))?;
            let provider = optional(wait.operation(operation))?;
            Ok(provider.is_some_and(|p| p.Authority().is_ok_and(|a| a.to_string_lossy() == "consumers")))
        })
        .await
    }

    async fn token_silent(
        &self,
        request: &WamTokenRequest,
        account_id: &str,
        cancel: &CancellationToken,
    ) -> Outcome<WamResponse> {
        let (request, id) = (request.clone(), account_id.to_owned());
        blocking(cancel, move |wait| {
            let provider = find_provider(&request.provider, wait)?;
            let account = required_account(&provider, &id, wait)?;
            let request = to_request(&request, &provider)?;
            let operation = WebAuthenticationCoreManager::GetTokenSilentlyWithWebAccountAsync(&request, &account)?;
            to_response(&wait.operation(operation)?)
        })
        .await
    }

    async fn pick_provider(
        &self,
        parent: isize,
        choices: &[WamProvider],
        cancel: &CancellationToken,
    ) -> Outcome<Option<WamProvider>> {
        let (title, choices) = (self.window_title.clone(), choices.to_vec());
        on_ui_thread(cancel, move |wait| pick(&HostWindow::create(&title, window(parent))?, &choices, wait)).await
    }

    async fn token_interactive(
        &self,
        parent: isize,
        request: &WamTokenRequest,
        account_id: Option<&str>,
        cancel: &CancellationToken,
    ) -> Outcome<WamResponse> {
        let (title, request, id) = (self.window_title.clone(), request.clone(), account_id.map(str::to_owned));
        on_ui_thread(cancel, move |wait| {
            let provider = find_provider(&request.provider, wait)?;
            let account = id.map(|id| required_account(&provider, &id, wait)).transpose()?;
            let request: IInspectable = to_request(&request, &provider)?.cast()?;
            let interop: IWebAuthenticationCoreManagerInterop = factory::<WebAuthenticationCoreManager, _>()?;
            // Without a parent the dialog could open behind other windows, so a host window takes its place.
            let host = if window(parent).is_none() { Some(HostWindow::create(&title, None)?) } else { None };
            let owner = host.as_ref().map(|h| h.0).or(window(parent)).unwrap_or_default();
            // SAFETY: the arguments are live objects of the documented runtime classes, and the result is requested as the
            // documented `IAsyncOperation<WebTokenRequestResult>`.
            let operation: IAsyncOperation<WebTokenRequestResult> = unsafe {
                match &account {
                    Some(account) => {
                        let account: IInspectable = account.cast()?;
                        interop.RequestTokenWithWebAccountForWindowAsync(owner, &request, &account)?
                    }
                    None => interop.RequestTokenForWindowAsync(owner, &request)?,
                }
            };
            to_response(&wait.operation(operation)?)
        })
        .await
    }

    async fn sign_out(&self, provider: &WamProvider, account_id: &str, cancel: &CancellationToken) -> Outcome<()> {
        let (provider, id) = (provider.clone(), account_id.to_owned());
        blocking(cancel, move |wait| match find_web_account(&find_provider(&provider, wait)?, &id, wait)? {
            Some(account) => wait.action(account.SignOutAsync()?),
            None => Ok(()),
        })
        .await
    }
}
