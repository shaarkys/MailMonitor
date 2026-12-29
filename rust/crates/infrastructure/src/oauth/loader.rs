//! Builds the merged registry. Layers, in order:
//!
//! 1. built-in entries (no client IDs);
//! 2. the release file `oauth-providers.json` next to the executable: only `clientId`, `clientSecret` and `tenant` of
//!    built-in entries;
//! 3. the developer file in the configuration folder: the same for built-in entries, and complete additional entries;
//! 4. the user's registrations from the configuration: never built-in, never reusing an identifier.
//!
//! Invalid entries or files are refused with a logged reason; loading never fails because of them.
use super::{
    registry::{OAuthRegistrationOrigin, OAuthRegistrySnapshot},
    validator,
};
use crate::{
    configuration::normalize::{account_types, canonical, enum_name},
    json,
    paths::AppPaths,
};
use mailmonitor_core::{
    accounts::MailProtocol,
    authentication::{OAuthAccountTypes, OAuthClientKind, OAuthProviderRegistration, OAuthResource, OAuthScopeSets},
    configuration::AppConfiguration,
};
use serde::Deserialize;
use serde_json::Value;
use std::{
    collections::HashSet,
    fs::File,
    io::{self, Read},
    path::{Path, PathBuf},
    sync::Arc,
};
use tracing::{info, warn};
use url::Url;

const BUILT_IN: &str = include_str!("../../resources/oauth-providers.json");
const CLIENT_ID_PLACEHOLDER: &str = "{clientId}";
/// Upper bound for override files.
pub const MAX_OVERRIDE_FILE_BYTES: u64 = 1024 * 1024;

const MISSING_FIELDS: &str = "required fields (id, displayName, clientKind, resources) are missing";
const MISSING_RESOURCE_FIELDS: &str = "a resource is missing required fields (id, protocols, allowedHosts, scopes)";

/// File form. Every member is optional so that override files can be checked for fields they must not set.
#[derive(Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct Entry {
    id: Option<String>,
    display_name: Option<String>,
    client_kind: Option<OAuthClientKind>,
    client_id: Option<String>,
    client_secret: Option<String>,
    authority: Option<String>,
    tenant: Option<String>,
    account_types: Option<OAuthAccountTypes>,
    authorization_endpoint: Option<String>,
    token_endpoint: Option<String>,
    revocation_endpoint: Option<String>,
    redirect_uris: Option<Vec<Option<String>>>,
    resources: Option<Vec<Option<ResourceEntry>>>,
    email_domains: Option<Vec<Option<String>>>,
}

#[derive(Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct ResourceEntry {
    id: Option<String>,
    protocols: Option<Vec<MailProtocol>>,
    allowed_hosts: Option<Vec<Option<String>>>,
    scopes: Option<ScopeEntry>,
    requires_broad_scope: bool,
}

#[derive(Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct ScopeEntry {
    read_only: Option<Vec<Option<String>>>,
    manage: Option<Vec<Option<String>>>,
}

impl Entry {
    fn sets_more_than_client_identity(&self) -> bool {
        self.display_name.is_some()
            || self.client_kind.is_some()
            || self.authority.is_some()
            || self.account_types.is_some()
            || self.authorization_endpoint.is_some()
            || self.token_endpoint.is_some()
            || self.revocation_endpoint.is_some()
            || self.redirect_uris.is_some()
            || self.resources.is_some()
            || self.email_domains.is_some()
    }

    fn to_registration(&self, is_built_in: bool) -> Result<OAuthProviderRegistration, &'static str> {
        let (Some(id), Some(display_name), Some(client_kind), Some(resources)) =
            (&self.id, &self.display_name, self.client_kind, &self.resources)
        else {
            return Err(MISSING_FIELDS);
        };
        // A null entry becomes an empty text, which the validator refuses.
        let texts = |list: &Vec<Option<String>>| list.iter().map(|t| t.clone().unwrap_or_default()).collect::<Vec<_>>();
        let resources = resources
            .iter()
            .map(|resource| {
                let resource = resource.as_ref()?;
                let scopes = resource.scopes.as_ref()?;
                Some(OAuthResource {
                    id: resource.id.clone()?,
                    protocols: resource.protocols.clone()?,
                    allowed_hosts: texts(resource.allowed_hosts.as_ref()?),
                    scopes: OAuthScopeSets {
                        read_only: texts(scopes.read_only.as_ref()?),
                        manage: texts(scopes.manage.as_ref()?),
                    },
                    requires_broad_scope: resource.requires_broad_scope,
                })
            })
            .collect::<Option<Vec<_>>>()
            .ok_or(MISSING_RESOURCE_FIELDS)?;
        let redirect_uris = self
            .redirect_uris
            .iter()
            .flatten()
            .filter_map(|uri| resolve_redirect(uri.as_deref().unwrap_or_default(), self.client_id.as_deref()).transpose())
            .collect::<Result<_, _>>()?;
        let endpoint = |value: &Option<String>| {
            value.as_deref().map(Url::parse).transpose().map_err(|_| "an endpoint is not an absolute URL")
        };
        let not_blank = |value: &Option<String>| value.clone().filter(|v| !v.trim().is_empty());
        Ok(OAuthProviderRegistration {
            id: id.clone(),
            display_name: display_name.clone(),
            client_kind,
            client_id: not_blank(&self.client_id),
            client_secret: self.client_secret.clone().filter(|s| !s.is_empty()),
            authority: self.authority.clone(),
            tenant: not_blank(&self.tenant),
            account_types: self.account_types.unwrap_or_default(),
            authorization_endpoint: endpoint(&self.authorization_endpoint)?,
            token_endpoint: endpoint(&self.token_endpoint)?,
            revocation_endpoint: endpoint(&self.revocation_endpoint)?,
            redirect_uris,
            resources,
            email_domains: self.email_domains.iter().flat_map(texts).map(|d| d.trim().to_lowercase()).collect(),
            is_built_in,
        })
    }
}

/// Substitutes `{clientId}` (used by the redirect URI of the Windows broker). Without a client ID such a URI means nothing
/// and is left out (`Ok(None)`).
pub(super) fn resolve_redirect(uri: &str, client_id: Option<&str>) -> Result<Option<Url>, &'static str> {
    if uri.trim().is_empty() {
        return Err("a redirect URI is empty");
    }
    // Parsing would remove "a/.." and hide it.
    if uri.contains("..") {
        return Err("a redirect URI contains '..'");
    }
    // A parsed address has the braces encoded.
    let encoded = |text: &str| text.to_ascii_lowercase().find("%7bclientid%7d").map(|at| (at, "%7bclientid%7d".len()));
    let mut text = uri.to_owned();
    while let Some((at, length)) = text.find(CLIENT_ID_PLACEHOLDER).map(|at| (at, CLIENT_ID_PLACEHOLDER.len())).or(encoded(&text))
    {
        match client_id {
            Some(id) if !id.trim().is_empty() && !id.contains(['{', '%']) => text.replace_range(at..at + length, id),
            _ => return Ok(None),
        }
    }
    Url::parse(&text).map(Some).map_err(|_| "a redirect URI is not an absolute URI")
}

/// Reads the documents; the enum names are matched without regard to case, as in the settings.
fn parse_document(bytes: &[u8]) -> Result<Vec<Option<Entry>>, String> {
    let invalid = || "the content is not a valid registry".to_owned();
    let mut document = json::parse(json::without_bom(bytes))?;
    if !document.is_object() {
        return Err(invalid());
    }
    if let Some(providers) = document.get_mut("providers").and_then(Value::as_array_mut) {
        for provider in providers.iter_mut().filter_map(Value::as_object_mut) {
            enum_name::<OAuthClientKind>(provider, "clientKind");
            account_types(provider);
            let resources = provider.get_mut("resources").and_then(Value::as_array_mut);
            for resource in resources.into_iter().flatten().filter_map(Value::as_object_mut) {
                let protocols = resource.get_mut("protocols").and_then(Value::as_array_mut);
                protocols.into_iter().flatten().for_each(canonical::<MailProtocol>);
            }
        }
    }
    let providers = document.get_mut("providers").map(Value::take).unwrap_or_default();
    Option::<Vec<Option<Entry>>>::deserialize(providers).map(Option::unwrap_or_default).map_err(|_| invalid())
}

fn read_file(path: &Path) -> Result<Vec<Option<Entry>>, String> {
    let read = || -> io::Result<Vec<u8>> {
        let mut bytes = Vec::new();
        File::open(path)?.take(MAX_OVERRIDE_FILE_BYTES + 1).read_to_end(&mut bytes)?;
        Ok(bytes)
    };
    let bytes = read().map_err(|e| e.kind().to_string())?;
    if bytes.len() as u64 > MAX_OVERRIDE_FILE_BYTES {
        return Err("the file is too large".into());
    }
    parse_document(&bytes)
}

/// Identifiers come from untrusted files; they are logged only when they have the expected shape.
fn refused(id: Option<&str>, layer: &str, reason: &str) {
    let id = id.filter(|id| validator::is_valid_id(id)).unwrap_or("<invalid id>");
    warn!("OAuth registration '{id}' from the {layer} layer was rejected: {reason}.");
}

struct Working {
    entry: Entry,
    is_built_in: bool,
    origin: OAuthRegistrationOrigin,
}
impl Working {
    fn has_id(&self, id: &str) -> bool {
        self.entry.id.as_deref().is_some_and(|own| own.eq_ignore_ascii_case(id))
    }
}

pub struct OAuthRegistryLoader {
    release_file: PathBuf,
    developer_file: PathBuf,
}

impl OAuthRegistryLoader {
    pub fn new(paths: &AppPaths) -> Self {
        Self { release_file: paths.release_oauth_overrides_file(), developer_file: paths.local_oauth_overrides_file() }
    }

    /// Loads and merges every layer; reads only small local files.
    pub fn load(&self, configuration: Option<&AppConfiguration>) -> OAuthRegistrySnapshot {
        let built_in = parse_document(BUILT_IN.as_bytes()).unwrap_or_else(|reason| {
            // Excluded by the tests; without it no sign-in is offered.
            tracing::error!("The built-in OAuth provider registry is invalid: {reason}.");
            vec![]
        });
        let mut entries: Vec<Working> = built_in
            .into_iter()
            .flatten()
            .map(|entry| Working { entry, is_built_in: true, origin: OAuthRegistrationOrigin::BuiltIn })
            .collect();
        apply_file(&self.release_file, "release", OAuthRegistrationOrigin::ReleaseFile, false, &mut entries);
        apply_file(&self.developer_file, "developer", OAuthRegistrationOrigin::DeveloperFile, true, &mut entries);

        let mut result = OAuthRegistrySnapshot::default();
        for Working { entry, is_built_in, origin } in entries {
            let accepted = entry.to_registration(is_built_in).map_err(str::to_owned).and_then(|r| accept(r, &result));
            match accepted {
                Ok(registration) => add(&mut result, registration, origin),
                Err(reason) => refused(entry.id.as_deref(), if is_built_in { "built-in" } else { "developer" }, &reason),
            }
        }
        for custom in configuration.iter().flat_map(|c| &c.custom_oauth_registrations) {
            let mut registration = custom.clone();
            registration.is_built_in = false;
            let redirects: Result<Vec<Url>, _> = custom
                .redirect_uris
                .iter()
                .filter_map(|uri| resolve_redirect(uri.as_str(), custom.client_id.as_deref()).transpose())
                .collect();
            let accepted = if result.find(&custom.id).is_some() {
                Err("the identifier is already used by another registration".to_owned())
            } else {
                redirects.map_err(str::to_owned).and_then(|redirects| {
                    registration.redirect_uris = redirects;
                    accept(registration, &result)
                })
            };
            match accepted {
                Ok(registration) => add(&mut result, registration, OAuthRegistrationOrigin::User),
                Err(reason) => refused(Some(&custom.id), "custom", &reason),
            }
        }
        info!(
            "OAuth provider registry loaded: {} registration(s), {} with a client ID.",
            result.registrations.len(),
            result.registrations.iter().filter(|r| r.is_configured()).count()
        );
        result
    }
}

fn add(snapshot: &mut OAuthRegistrySnapshot, registration: OAuthProviderRegistration, origin: OAuthRegistrationOrigin) {
    snapshot.origins.insert(registration.id.to_ascii_lowercase(), origin);
    snapshot.registrations.push(Arc::new(registration));
}

fn accept(
    registration: OAuthProviderRegistration,
    accepted: &OAuthRegistrySnapshot,
) -> Result<OAuthProviderRegistration, String> {
    if let Some(reason) = validator::validate(&registration) {
        return Err(reason.to_owned());
    }
    if !registration.is_built_in {
        let existing = accepted.registrations.iter().map(Arc::as_ref);
        if let Some(reason) = validator::validate_against_built_ins(&registration, existing) {
            return Err(reason);
        }
    }
    Ok(registration)
}

fn apply_file(path: &Path, layer: &str, origin: OAuthRegistrationOrigin, allow_new: bool, entries: &mut Vec<Working>) {
    if !path.is_file() {
        return;
    }
    let document = match read_file(path) {
        Ok(document) => document,
        Err(reason) => {
            warn!("The {layer} OAuth registry file was ignored: {reason}.");
            return;
        }
    };
    let mut seen = HashSet::new();
    for entry in document {
        let entry = entry.unwrap_or_default();
        let Some(id) = entry.id.clone().filter(|id| validator::is_valid_id(id)) else {
            refused(entry.id.as_deref(), layer, "the identifier is missing or invalid");
            continue;
        };
        if !seen.insert(id.clone()) {
            refused(Some(&id), layer, "the identifier appears more than once in the file");
            continue;
        }
        match entries.iter_mut().find(|e| e.has_id(&id)) {
            Some(existing) if existing.is_built_in => match with_client_identity(&existing.entry, &entry) {
                Ok(changed) => {
                    existing.entry = changed;
                    existing.origin = origin;
                    info!("OAuth registration '{id}' received its client configuration from the {layer} layer.");
                }
                Err(reason) => refused(Some(&id), layer, reason),
            },
            _ if !allow_new => refused(Some(&id), layer, "only built-in registrations can be overridden here"),
            Some(_) => refused(Some(&id), layer, "the identifier is already defined"),
            None => {
                entries.push(Working { entry, is_built_in: false, origin });
                info!("OAuth registration '{id}' was added by the {layer} layer.");
            }
        }
    }
}

/// Anything besides the client identity (endpoints, hosts, scopes, redirects) refuses the whole override, and so does a
/// value that would make the entry invalid, so the built-in one stays usable.
fn with_client_identity(current: &Entry, change: &Entry) -> Result<Entry, &'static str> {
    if change.sets_more_than_client_identity() {
        return Err("overrides of built-in registrations may only set clientId, clientSecret and tenant");
    }
    let mut entry = current.clone();
    entry.client_id = change.client_id.clone().or(entry.client_id);
    entry.client_secret = change.client_secret.clone().or(entry.client_secret);
    entry.tenant = change.tenant.clone().or(entry.tenant);
    match validator::validate(&entry.to_registration(true)?) {
        Some(reason) => Err(reason),
        None => Ok(entry),
    }
}
