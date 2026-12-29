//! Microsoft sign-in through the Windows Web Account Manager without the MSAL runtime. Request properties, account
//! lookup and response parsing follow MSAL.NET's open-source WAM client (`Platforms/Features/WamBroker`, 4.44.0).
//! Tokens stay in WAM: only its opaque account ID is stored, in the secret store, because the consumer provider does not
//! list accounts and a silent request needs the account.
//!
//! The app registration must contain the redirect URI `ms-appx-web://microsoft.aad.brokerplugin/{client_id}`; WAM derives
//! it from the client ID, so it is not part of the request.
use super::{
    CONSUMERS_TENANT_ID, MicrosoftClient, MicrosoftClientKey, MicrosoftError, MicrosoftInteractiveRequest, MicrosoftTokenResult,
    home_account_id, home_tenant, with_reserved_scopes,
};
use crate::grant_store::{GrantKind, GrantStore};
use async_trait::async_trait;
use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{CancellationToken, clock::Clock, secrets::SecretStore};
use std::{collections::HashMap, fmt, sync::Arc};
use tracing::{debug, info, warn};
use zeroize::{Zeroize, Zeroizing};

/// Authority of the `https://login.microsoft.com` account provider. Each kind is served by its own WAM plug-in.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum WamProvider {
    /// Personal Microsoft accounts.
    Consumers,
    /// Work and school accounts: `organizations`, a tenant or an authority URL.
    Entra(String),
}
impl WamProvider {
    pub fn authority(&self) -> &str {
        match self {
            Self::Consumers => "consumers",
            Self::Entra(authority) => authority,
        }
    }
}

#[derive(Clone)]
pub struct WamAccount {
    /// Opaque ID for `FindAccountAsync`.
    pub id: String,
    pub user_name: String,
    pub tenant_id: Option<String>,
    pub object_id: Option<String>,
    /// Hexadecimal CID of a personal account.
    pub safe_customer_id: Option<String>,
}
impl fmt::Debug for WamAccount {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("WamAccount([REDACTED])")
    }
}
impl WamAccount {
    /// `{oid}.{tid}`, or for a personal account the CID as a GUID plus the consumer tenant.
    fn home_account_id(&self, provider: &WamProvider) -> Option<String> {
        match provider {
            WamProvider::Entra(_) => Some(format!("{}.{}", self.object_id.as_ref()?, self.tenant_id.as_ref()?)),
            WamProvider::Consumers => {
                let cid = self.safe_customer_id.as_deref()?;
                let valid = cid.len() == 16 && cid.bytes().all(|b| b.is_ascii_hexdigit());
                valid.then(|| {
                    let cid = cid.to_ascii_lowercase();
                    format!("00000000-0000-0000-{}-{}.{CONSUMERS_TENANT_ID}", &cid[..4], &cid[4..])
                })
            }
        }
    }
}

#[derive(Clone)]
pub struct WamTokenRequest {
    pub provider: WamProvider,
    pub scope: String,
    pub client_id: String,
    /// `WebTokenRequestPromptType.ForceAuthentication`.
    pub force_authentication: bool,
    pub properties: Vec<(&'static str, String)>,
}
impl fmt::Debug for WamTokenRequest {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("WamTokenRequest").field("provider", &self.provider).finish_non_exhaustive()
    }
}

/// `WebTokenRequestStatus`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WamStatus {
    Success,
    UserCancel,
    AccountSwitch,
    UserInteractionRequired,
    AccountProviderNotAvailable,
    ProviderError,
}

pub struct WamResponse {
    pub status: WamStatus,
    pub token: Zeroizing<String>,
    pub properties: HashMap<String, String>,
    pub account: Option<WamAccount>,
    pub error_code: u32,
    /// May name the user: only searched for an AADSTS number.
    pub error_message: String,
}
impl fmt::Debug for WamResponse {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "WamResponse({:?}, error=0x{:08x}, values=[REDACTED])", self.status, self.error_code)
    }
}
impl Drop for WamResponse {
    fn drop(&mut self) {
        self.properties.values_mut().for_each(Zeroize::zeroize);
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WamFailure {
    Cancelled,
    /// `FindAccountProviderAsync` returned nothing.
    ProviderNotFound,
    /// HRESULT of a failed call.
    Os(i32),
}
impl From<WamFailure> for MicrosoftError {
    fn from(failure: WamFailure) -> Self {
        let code = match failure {
            WamFailure::Cancelled => return Self::Cancelled,
            WamFailure::ProviderNotFound => "wam_provider_not_found".to_owned(),
            WamFailure::Os(hresult) => format!("wam_api_error_0x{hresult:08x}"),
        };
        Self::Service { code, status: 0, description: String::new(), correlation_id: None }
    }
}

/// The WinRT calls the client needs. `parent` is an HWND, 0 when unknown. No method opens UI except the two that take one.
#[async_trait]
pub trait WamApi: Send + Sync {
    /// Whether this Windows version has the broker API.
    fn is_supported(&self) -> bool;
    async fn find_account(
        &self,
        provider: &WamProvider,
        account_id: &str,
        cancel: &CancellationToken,
    ) -> Result<Option<WamAccount>, WamFailure>;
    /// Empty when the provider does not list accounts.
    async fn find_all_accounts(
        &self,
        provider: &WamProvider,
        client_id: &str,
        cancel: &CancellationToken,
    ) -> Result<Vec<WamAccount>, WamFailure>;
    /// Whether the user is signed in to Windows with a personal account.
    async fn is_default_account_consumer(&self, cancel: &CancellationToken) -> Result<bool, WamFailure>;
    async fn token_silent(
        &self,
        request: &WamTokenRequest,
        account_id: &str,
        cancel: &CancellationToken,
    ) -> Result<WamResponse, WamFailure>;
    /// Shows the Windows account picker with one entry per choice. `None` when the user closed it.
    async fn pick_provider(
        &self,
        parent: isize,
        choices: &[WamProvider],
        cancel: &CancellationToken,
    ) -> Result<Option<WamProvider>, WamFailure>;
    async fn token_interactive(
        &self,
        parent: isize,
        request: &WamTokenRequest,
        account_id: Option<&str>,
        cancel: &CancellationToken,
    ) -> Result<WamResponse, WamFailure>;
    async fn sign_out(&self, provider: &WamProvider, account_id: &str, cancel: &CancellationToken) -> Result<(), WamFailure>;
}

/// [`MicrosoftClient`] over WAM.
pub struct WamClient {
    api: Arc<dyn WamApi>,
    accounts: GrantStore,
    clock: Arc<dyn Clock>,
    client_capabilities: Vec<String>,
}

/// How an interactive request selects the account.
enum Selection<'a> {
    Known,
    New { login_hint: Option<&'a str> },
}

fn is_consumer_tenant(tenant: &str) -> bool {
    tenant.eq_ignore_ascii_case("consumers") || tenant.eq_ignore_ascii_case(CONSUMERS_TENANT_ID)
}

impl WamClient {
    pub fn new(api: Arc<dyn WamApi>, secrets: Arc<dyn SecretStore>, clock: Arc<dyn Clock>) -> Self {
        Self { api, accounts: GrantStore::new(secrets, GrantKind::MicrosoftWamAccount), clock, client_capabilities: vec![] }
    }

    /// Declares client capabilities, e.g. `cp1` for claims challenges (Conditional Access, CAE).
    pub fn with_client_capabilities(mut self, capabilities: Vec<String>) -> Self {
        self.client_capabilities = capabilities;
        self
    }

    pub fn is_supported(&self) -> bool {
        self.api.is_supported()
    }

    async fn find_account(
        &self,
        key: &MicrosoftClientKey,
        provider: &WamProvider,
        home: &str,
        cancel: &CancellationToken,
    ) -> Result<Option<WamAccount>, MicrosoftError> {
        if let Some(id) = self.accounts.read(&key.client_id, home).await? {
            if let Some(account) = self.api.find_account(provider, &id, cancel).await? {
                return Ok(Some(account));
            }
            debug!("the stored WAM account ID is no longer known");
        }
        // Work accounts can be listed, so an account signed in by the .NET version may be found here. Only the home account
        // ID counts: a matching user name does not prove the identity.
        let accounts = self.api.find_all_accounts(provider, &key.client_id, cancel).await?;
        let matches = |a: &WamAccount| a.home_account_id(provider).is_some_and(|id| id.eq_ignore_ascii_case(home));
        Ok(accounts.into_iter().find(matches))
    }

    /// `authority` is sent as a request property. `selection` is `None` for a silent request.
    async fn request(
        &self,
        key: &MicrosoftClientKey,
        provider: WamProvider,
        authority: String,
        scopes: &[String],
        selection: Option<Selection<'_>>,
        cancel: &CancellationToken,
    ) -> Result<WamTokenRequest, MicrosoftError> {
        let mut properties: Vec<(&'static str, String)> = vec![];
        let mut force = false;
        match (&provider, selection) {
            (WamProvider::Entra(_), selection) => {
                if let Some(Selection::New { login_hint }) = selection {
                    force = true;
                    properties.push(("prompt", "select_account".into()));
                    properties.extend(login_hint.map(|h| ("LoginHint", h.to_owned())));
                }
                properties.push(("wam_compat", "2.0".into()));
                if !self.client_capabilities.is_empty() {
                    let claims = serde_json::json!({"access_token": {"xms_cc": {"values": self.client_capabilities}}});
                    properties.push(("claims", claims.to_string()));
                }
            }
            (WamProvider::Consumers, selection) => {
                if let Some(Selection::New { login_hint }) = selection
                    && (login_hint.is_some() || !self.api.is_default_account_consumer(cancel).await?)
                {
                    force = true;
                    properties.push(("Client_uiflow", "new_account".into()));
                    properties.extend(login_hint.map(|h| ("LoginHint", h.to_owned())));
                }
                // v2 tokens as OAuth name/value pairs, with `client_info`.
                properties.push(("api-version", "2.0".into()));
                properties.push(("oauth2_batch", "1".into()));
                properties.push(("x-client-info", "1".into()));
            }
        }
        properties.push(("authority", authority));
        properties.push(("validateAuthority", "yes".into()));
        Ok(WamTokenRequest {
            provider,
            scope: with_reserved_scopes(scopes).join(" "),
            client_id: key.client_id.clone(),
            force_authentication: force,
            properties,
        })
    }

    fn parse(
        &self,
        provider: &WamProvider,
        response: &WamResponse,
        requested: &[String],
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        match response.status {
            // The user chose another account than the hinted one: the caller compares the identity.
            WamStatus::Success | WamStatus::AccountSwitch => {}
            _ => return Err(map_response_error(provider, response)),
        }
        let property =
            |name: &str| response.properties.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v.as_str());
        let split = |s: &str| s.split(' ').filter(|s| !s.is_empty()).map(str::to_owned).collect::<Vec<_>>();
        let now = self.clock.now_utc();
        let (access_token, expires_on, id_token, client_info, scopes) = match provider {
            WamProvider::Entra(_) => (
                response.token.clone(),
                property("TokenExpiresOn").and_then(windows_time),
                property("wamcompat_id_token").map(|t| Zeroizing::new(t.to_owned())),
                property("wamcompat_client_info").map(str::to_owned),
                property("wamcompat_scopes").map(split),
            ),
            WamProvider::Consumers => {
                let mut pairs = parse_batch(&response.token).ok_or_else(|| MicrosoftError::Service {
                    code: "wam_msa_error".into(),
                    status: 0,
                    description: String::new(),
                    correlation_id: None,
                })?;
                let expires_in = pairs.get("expires_in").and_then(|v| v.parse::<i32>().ok());
                (
                    pairs.remove("access_token").unwrap_or_default(),
                    expires_in.map(|s| now + TimeDelta::seconds(s.into())),
                    pairs.remove("id_token"),
                    pairs.get("client_info").map(|c| c.to_string()),
                    pairs.get("scope").map(|s| split(s)),
                )
            }
        };
        if expires_on.is_none() {
            warn!("the broker response has no expiry; the token is treated as expired");
        }
        let account = response.account.as_ref();
        let username = id_token
            .as_ref()
            .and_then(|t| preferred_username(t))
            .or_else(|| account.map(|a| a.user_name.clone()))
            .filter(|n| !n.is_empty());
        Ok(MicrosoftTokenResult {
            access_token,
            expires_on_utc: expires_on.unwrap_or(now),
            scopes: scopes.unwrap_or_else(|| requested.to_vec()),
            home_account_id: client_info
                .as_deref()
                .and_then(home_account_id)
                .or_else(|| account.and_then(|a| a.home_account_id(provider))),
            username,
        })
    }
}

/// Seconds since 1601-01-01 as decimal text.
fn windows_time(value: &str) -> Option<DateTime<Utc>> {
    const UNIX_EPOCH: i64 = 11_644_473_600;
    value.parse::<i64>().ok().filter(|v| *v > UNIX_EPOCH).and_then(|v| DateTime::from_timestamp(v - UNIX_EPOCH, 0))
}

/// `name=value` pairs joined with `&`. Percent escapes are decoded, but a `+` stays: compact tickets are base64.
fn parse_batch(text: &str) -> Option<HashMap<String, Zeroizing<String>>> {
    let mut result = HashMap::new();
    for pair in text.split('&') {
        let (name, value) = pair.split_once('=')?;
        let value = Zeroizing::new(value.replace('+', "%2B"));
        let mut decoded = crate::loopback::parse_query(&format!("v={}", value.as_str()))?;
        result.insert(name.to_ascii_lowercase(), Zeroizing::new(decoded.remove("v")?));
    }
    Some(result)
}

/// Display and login hint only, so the token from the local broker needs no validation.
fn preferred_username(id_token: &str) -> Option<String> {
    let payload = URL_SAFE_NO_PAD.decode(id_token.split('.').nth(1)?.trim_end_matches('=')).ok()?;
    let claims: serde_json::Value = serde_json::from_slice(&payload).ok()?;
    claims.get("preferred_username")?.as_str().filter(|n| n.len() <= 512).map(str::to_owned)
}

fn map_response_error(provider: &WamProvider, response: &WamResponse) -> MicrosoftError {
    const SERVER_TEMPORARILY_UNAVAILABLE: u32 = 0xcaa2_0005;
    const SERVER_ERROR_RECEIVED: u32 = 0xcaa2_0008;
    const SPURIOUS_ACTIVATION: u32 = 0x8008_0300;
    const ERROR_CANCELLED: u32 = 0x8007_04c7;
    let (code, description) = (response.error_code, response.error_message.clone());
    match response.status {
        WamStatus::UserCancel => MicrosoftError::user_cancelled(),
        WamStatus::ProviderError if code == ERROR_CANCELLED => MicrosoftError::user_cancelled(),
        WamStatus::UserInteractionRequired => {
            MicrosoftError::UiRequired { code: "interaction_required".into(), description, correlation_id: None }
        }
        WamStatus::ProviderError => {
            let entra = matches!(provider, WamProvider::Entra(_));
            // Facilities of the work account plug-in: HTTP, URLMON, INTERNET and background infrastructure.
            let transient = matches!(code, SERVER_TEMPORARILY_UNAVAILABLE | SERVER_ERROR_RECEIVED | SPURIOUS_ACTIVATION)
                || matches!((code >> 16) & 0x1fff, 0xaa3 | 0xaa7 | 0xaa8 | 0xaad);
            let name =
                if entra && transient { "temporarily_unavailable".into() } else { format!("wam_provider_error_0x{code:08x}") };
            info!(code = %format_args!("0x{code:08x}"), transient, "the Windows broker reported a provider error");
            MicrosoftError::Service { code: name, status: 0, description, correlation_id: None }
        }
        _ => WamFailure::ProviderNotFound.into(),
    }
}

#[async_trait]
impl MicrosoftClient for WamClient {
    async fn acquire_silent(
        &self,
        key: &MicrosoftClientKey,
        scopes: &[String],
        home: &str,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        let tenant = home_tenant(home);
        let authority = key.authority_for(tenant).to_string();
        let provider =
            if tenant.is_some_and(is_consumer_tenant) { WamProvider::Consumers } else { WamProvider::Entra(authority.clone()) };
        let Some(account) = self.find_account(key, &provider, home, cancel).await? else {
            return Err(MicrosoftError::unknown_account());
        };
        let request = self.request(key, provider, authority, scopes, None, cancel).await?;
        let response = self.api.token_silent(&request, &account.id, cancel).await?;
        self.parse(&request.provider, &response, scopes)
    }

    async fn acquire_interactive(
        &self,
        key: &MicrosoftClientKey,
        request: &MicrosoftInteractiveRequest,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        let entra = || WamProvider::Entra(if key.tenant == "common" { "organizations".into() } else { key.tenant.clone() });
        let mut account = None;
        let provider = if let Some(home) = &request.home_account_id {
            // The home tenant decides the provider, so re-authentication needs no picker.
            let provider = if home_tenant(home).is_some_and(is_consumer_tenant) { WamProvider::Consumers } else { entra() };
            account = self.find_account(key, &provider, home, cancel).await?;
            provider
        } else if key.tenant == "common" {
            let choices = [entra(), WamProvider::Consumers];
            let picked = self.api.pick_provider(request.parent_window, &choices, cancel).await?;
            picked.ok_or_else(MicrosoftError::user_cancelled)?
        } else if is_consumer_tenant(&key.tenant) {
            WamProvider::Consumers
        } else {
            entra()
        };
        // Some work account operations fail with /organizations; MSAL sends /common instead (MSAL.NET issue 3217).
        let authority = if key.tenant == "organizations" && matches!(provider, WamProvider::Entra(_)) {
            MicrosoftClientKey { client_id: key.client_id.clone(), tenant: "common".into() }.authority()
        } else {
            key.authority()
        };
        let selection = match account {
            Some(_) => Selection::Known,
            None => Selection::New { login_hint: request.login_hint.as_deref() },
        };
        let wam_request = self.request(key, provider, authority.to_string(), &request.scopes, Some(selection), cancel).await?;
        let account_id = account.as_ref().map(|a| a.id.as_str());
        let response = self.api.token_interactive(request.parent_window, &wam_request, account_id, cancel).await?;
        let result = self.parse(&wam_request.provider, &response, &request.scopes)?;
        // Without the ID a personal account could not be renewed silently, so a storage failure fails the sign-in. Another
        // identity than the expected one is refused by the caller and not remembered.
        if let (Some(home), Some(account)) = (&result.home_account_id, &response.account)
            && request.home_account_id.as_ref().is_none_or(|expected| expected == home)
        {
            self.accounts.save(&key.client_id, home, &account.id).await?;
        }
        Ok(result)
    }

    async fn remove_account(
        &self,
        key: &MicrosoftClientKey,
        home: &str,
        cancel: &CancellationToken,
    ) -> Result<bool, MicrosoftError> {
        let provider = if home_tenant(home).is_some_and(is_consumer_tenant) {
            WamProvider::Consumers
        } else {
            WamProvider::Entra("organizations".into())
        };
        let account = self.find_account(key, &provider, home, cancel).await?;
        let result = match &account {
            Some(account) => self.api.sign_out(&provider, &account.id, cancel).await,
            None => Ok(()),
        };
        self.accounts.delete(&key.client_id, home).await?;
        result?;
        Ok(account.is_some())
    }
}
