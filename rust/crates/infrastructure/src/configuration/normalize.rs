//! Brings a parsed configuration document into the form the typed model reads.
//!
//! The .NET version tolerates more than a strict deserializer: missing or `null` values get the model's defaults, enum
//! names are read without regard to case, and an invalid credential reference is dropped instead of failing the file. These
//! rules are applied to the JSON tree, so the shared model stays strict.
use mailmonitor_core::{
    accounts::*,
    agents::{AgentSettings, RuleHandoff},
    authentication::{OAuthClientKind, OAuthProviderRegistration},
    configuration::*,
    rules::*,
    secrets::SecretReference,
};
use serde::{Deserialize, Deserializer, Serialize, de::DeserializeOwned, forward_to_deserialize_any};
use serde_json::{Map, Value};
use std::{fmt, sync::LazyLock};
use url::Url;
use uuid::Uuid;

type Object = Map<String, Value>;

static ROOT: LazyLock<Object> = LazyLock::new(|| template(AppConfiguration::default(), &["schemaVersion"]));
static ACCOUNT: LazyLock<Object> = LazyLock::new(|| {
    template(AccountSettings::new(AccountId::new_random(), "", MailProtocol::Imap), &["id", "displayName", "protocol"])
});
static RULE: LazyLock<Object> = LazyLock::new(|| template(MailRule::new(Uuid::new_v4(), ""), &["id", "name"]));
static GROUP: LazyLock<Object> = LazyLock::new(|| template(RuleConditionGroup::default(), &[]));
static CONDITION: LazyLock<Object> = LazyLock::new(|| {
    let condition = RuleCondition {
        field: RuleField::Subject,
        operator: RuleOperator::Contains,
        value: String::new(),
        header_name: None,
        case_sensitive: false,
        negate: false,
    };
    template(condition, &["field", "operator"])
});
static REGISTRATION: LazyLock<Object> = LazyLock::new(|| {
    let registration = OAuthProviderRegistration {
        id: String::new(),
        display_name: String::new(),
        client_kind: OAuthClientKind::Msal,
        client_id: None,
        client_secret: None,
        authority: None,
        tenant: None,
        account_types: Default::default(),
        authorization_endpoint: None,
        token_endpoint: None,
        revocation_endpoint: None,
        redirect_uris: vec![],
        resources: vec![],
        email_domains: vec![],
        is_built_in: false,
    };
    template(registration, &["id", "displayName", "clientKind", "resources"])
});

/// The model's default values without the members a file must provide itself.
fn template(value: impl Serialize, required: &[&str]) -> Object {
    let mut object = match serde_json::to_value(value) {
        Ok(Value::Object(object)) => object,
        _ => unreachable!("the configuration model serializes to an object"),
    };
    for name in required {
        object.remove(*name);
    }
    object
}

/// What was changed because it could not be used.
#[derive(Debug, Default, PartialEq, Eq)]
pub(crate) struct Discarded {
    pub secret_references: usize,
    pub addresses: usize,
    /// Parts of the handover to agents; without them nothing is handed over.
    pub agents: usize,
}

/// Completes the document and reads it. The error names a section, never a value.
pub(crate) fn read(mut document: Object) -> Result<(AppConfiguration, Discarded), String> {
    let mut discarded = Discarded::default();
    fill(&mut document, &ROOT);
    discard_unreadable::<AgentSettings>(&mut document, "agents", &mut discarded.agents);
    if let Some(general) = object(&mut document, "general") {
        enum_name::<ThemePreference>(general, "theme");
        enum_name::<MessageListAccountColorStyle>(general, "accountColorStyle");
        enum_name::<NotificationPopupMode>(general, "notificationPopup");
        enum_name::<MessageOpenMode>(general, "messageOpenMode");
        enum_name::<MarkReadOnViewMode>(general, "markReadOnView");
        enum_name::<TrayCountMode>(general, "trayCountMode");
        enum_name::<DeleteMode>(general, "deleteMode");
        enum_name::<NavigationLayout>(general, "navigationLayout");
    }
    if let Some(ui) = object(&mut document, "ui") {
        for column in objects(ui, "columns") {
            text(column, &["id"]);
            for (name, value) in [("id", "".into()), ("displayIndex", 0.into()), ("width", 0.into()), ("isVisible", false.into())]
            {
                column.entry(name).or_insert(value);
            }
        }
    }
    for account in objects(&mut document, "accounts") {
        read_account(account, &mut discarded);
    }
    for (i, rule) in objects(&mut document, "rules").enumerate() {
        discard_unreadable::<RuleHandoff>(rule, "agentHandoff", &mut discarded.agents);
        complete_rule(rule);
        if !is_guid(rule.get("id")) {
            return Err(format!("Invalid value at '$.rules[{i}].id'."));
        }
    }
    for registration in objects(&mut document, "customOAuthRegistrations") {
        read_registration(registration, &mut discarded);
    }
    for (i, account) in objects(&mut document, "accounts").enumerate() {
        if account.get("ruleIds").and_then(Value::as_array).is_some_and(|ids| ids.iter().any(|id| !is_guid(Some(id)))) {
            return Err(format!("Invalid value at '$.accounts[{i}].ruleIds'."));
        }
    }

    let document = Value::Object(document);
    match AppConfiguration::deserialize(&document) {
        Ok(configuration) => Ok((configuration, discarded)),
        Err(_) => Err(format!("Invalid value at '{}'.", locate(&document))),
    }
}

/// One rule in the settings representation; `None` when it cannot be read.
pub(crate) fn read_rule(mut rule: Object) -> Option<MailRule> {
    complete_rule(&mut rule);
    is_guid(rule.get("id")).then(|| MailRule::deserialize(&Value::Object(rule)).ok()).flatten()
}

/// Removes an optional section that cannot be read instead of refusing the whole file.
fn discard_unreadable<T: DeserializeOwned>(parent: &mut Object, name: &str, discarded: &mut usize) {
    if let Some(value) = parent.get(name)
        && T::deserialize(value).is_err()
    {
        *discarded += usize::from(!value.is_null());
        parent.remove(name);
    }
}

fn complete_rule(rule: &mut Object) {
    fill(rule, &RULE);
    text(rule, &["name"]);
    enum_name::<RuleExecutionMode>(rule, "mode");
    // What cannot be read is the narrower choice: new messages, and the Trash instead of a permanent deletion.
    enum_name::<RuleReach>(rule, "appliesTo");
    discard_unreadable::<RuleReach>(rule, "appliesTo", &mut 0);
    if let Some(group) = object(rule, "conditions") {
        read_group(group);
    }
    for action in objects(rule, "actions") {
        enum_name::<RuleActionKind>(action, "kind");
        discard_unreadable::<bool>(action, "permanently", &mut 0);
    }
}

fn read_account(account: &mut Object, discarded: &mut Discarded) {
    fill(account, &ACCOUNT);
    text(account, &["displayName"]);
    enum_name::<MailProtocol>(account, "protocol");
    enum_name::<AccessMode>(account, "accessMode");
    strings(account, &["monitoredFolders", "excludedFolders"]);
    if let Some(server) = object(account, "server") {
        for (name, value) in [("host", "".into()), ("port", 0.into()), ("security", "ImplicitTls".into())] {
            server.entry(name).or_insert(value);
        }
        text(server, &["host"]);
        enum_name::<TransportSecurity>(server, "security");
    }
    if let Some(authentication) = object(account, "authentication") {
        enum_name::<AuthenticationKind>(authentication, "kind");
        // The value may be a password somebody pasted into the file: it must neither stay in memory nor be written back.
        if let Some(reference) = authentication.get_mut("passwordReference")
            && !reference.is_null()
            && reference.as_str().and_then(SecretReference::parse).is_none()
        {
            *reference = Value::Null;
            discarded.secret_references += 1;
        }
        if let Some(oauth) = object(authentication, "oAuth") {
            text(oauth, &["registrationId"]);
            enum_name::<OAuthConfigurationMode>(oauth, "mode");
        }
    }
    if let Some(view) = object(account, "view") {
        enum_name::<FolderDisplayMode>(view, "folderDisplay");
        enum_name::<ReadStateFilter>(view, "readFilter");
    }
}

// The recursion is bounded by the nesting limit of the parser.
fn read_group(group: &mut Object) {
    fill(group, &GROUP);
    enum_name::<RuleGroupMode>(group, "mode");
    for condition in objects(group, "conditions") {
        fill(condition, &CONDITION);
        enum_name::<RuleField>(condition, "field");
        enum_name::<RuleOperator>(condition, "operator");
    }
    for inner in objects(group, "groups") {
        read_group(inner);
    }
}

fn read_registration(registration: &mut Object, discarded: &mut Discarded) {
    fill(registration, &REGISTRATION);
    text(registration, &["id", "displayName"]);
    enum_name::<OAuthClientKind>(registration, "clientKind");
    account_types(registration);
    for name in ["authorizationEndpoint", "tokenEndpoint", "revocationEndpoint"] {
        if let Some(value) = registration.get_mut(name)
            && is_relative_address(value)
        {
            *value = Value::Null;
            discarded.addresses += 1;
        }
    }
    if let Some(Value::Array(addresses)) = registration.get_mut("redirectUris") {
        let before = addresses.len();
        addresses.retain(|address| !address.is_null() && !is_relative_address(address));
        discarded.addresses += before - addresses.len();
    }
    strings(registration, &["emailDomains"]);
    lists(registration, &["resources"]);
    for resource in objects(registration, "resources") {
        text(resource, &["id"]);
        lists(resource, &["protocols", "allowedHosts"]);
        strings(resource, &["allowedHosts"]);
        if let Some(Value::Array(protocols)) = resource.get_mut("protocols") {
            for protocol in protocols {
                canonical::<MailProtocol>(protocol);
            }
        }
        if resource.get("scopes").is_some_and(Value::is_null) {
            resource.insert("scopes".into(), Value::Object(Object::new()));
        }
        if let Some(scopes) = object(resource, "scopes") {
            for name in ["readOnly", "manage"] {
                scopes.entry(name).or_insert(Value::Null);
            }
            lists(scopes, &["readOnly", "manage"]);
            strings(scopes, &["readOnly", "manage"]);
        }
    }
}

/// Adds missing members and replaces `null` where the model has a default, also in nested objects.
fn fill(target: &mut Object, template: &Object) {
    for (name, default) in template {
        match (target.get_mut(name), default) {
            (Some(Value::Object(value)), Value::Object(default)) => fill(value, default),
            (Some(value), _) if !value.is_null() || default.is_null() => {}
            _ => {
                target.insert(name.clone(), default.clone());
            }
        }
    }
}

fn object<'a>(parent: &'a mut Object, name: &str) -> Option<&'a mut Object> {
    parent.get_mut(name).and_then(Value::as_object_mut)
}

/// The objects of a list. `null` entries carry no information and are removed.
fn objects<'a>(parent: &'a mut Object, name: &str) -> impl Iterator<Item = &'a mut Object> {
    let mut list = parent.get_mut(name).and_then(Value::as_array_mut);
    if let Some(list) = &mut list {
        list.retain(|item| !item.is_null());
    }
    list.into_iter().flatten().filter_map(Value::as_object_mut)
}

/// A present but `null` text is empty.
fn text(parent: &mut Object, names: &[&str]) {
    replace_null(parent, names, || Value::String(String::new()));
}

/// A present but `null` list is empty.
fn lists(parent: &mut Object, names: &[&str]) {
    replace_null(parent, names, || Value::Array(vec![]));
}

fn replace_null(parent: &mut Object, names: &[&str], value: fn() -> Value) {
    for name in names {
        if let Some(current) = parent.get_mut(*name)
            && current.is_null()
        {
            *current = value();
        }
    }
}

/// Removes `null` entries of text lists.
fn strings(parent: &mut Object, names: &[&str]) {
    for name in names {
        if let Some(Value::Array(list)) = parent.get_mut(*name) {
            list.retain(|item| !item.is_null());
        }
    }
}

/// Only the "D" form (with hyphens) is a GUID in this file; account ids have their own form.
fn is_guid(value: Option<&Value>) -> bool {
    value.and_then(Value::as_str).is_some_and(|text| text.len() == 36 && Uuid::try_parse(text).is_ok())
}

/// A relative address loads in the .NET version but can never be used for sign-in. One with a scheme must be valid.
fn is_relative_address(value: &Value) -> bool {
    value.as_str().is_some_and(|text| Url::parse(text) == Err(url::ParseError::RelativeUrlWithoutBase))
}

/// Replaces an enum name written in another case with the exact one; unknown names stay and are refused later.
pub(crate) fn enum_name<T: DeserializeOwned>(parent: &mut Object, name: &str) {
    if let Some(value) = parent.get_mut(name) {
        canonical::<T>(value);
    }
}

/// The flags form ("Personal, WorkOrSchool") of `accountTypes`.
pub(crate) fn account_types(registration: &mut Object) {
    if let Some(Value::String(types)) = registration.get_mut("accountTypes") {
        let names = types.split(',').map(|part| {
            ["None", "Personal", "WorkOrSchool", "Both"].into_iter().find(|n| n.eq_ignore_ascii_case(part.trim())).unwrap_or(part)
        });
        *types = names.collect::<Vec<_>>().join(",");
    }
}

pub(crate) fn canonical<T: DeserializeOwned>(value: &mut Value) {
    if let Value::String(text) = value
        && let Err(Variants(names)) = T::deserialize(VariantProbe)
        && let Some(name) = names.iter().find(|n| n.eq_ignore_ascii_case(text.trim()))
    {
        *value = Value::String((*name).to_owned());
    }
}

/// Asks an enum for its names: the derived implementation hands them to the deserializer.
struct VariantProbe;

#[derive(Debug)]
struct Variants(&'static [&'static str]);
impl fmt::Display for Variants {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("variant names")
    }
}
impl std::error::Error for Variants {}
impl serde::de::Error for Variants {
    fn custom<T: fmt::Display>(_: T) -> Self {
        Self(&[])
    }
}
impl<'de> Deserializer<'de> for VariantProbe {
    type Error = Variants;
    fn deserialize_any<V: serde::de::Visitor<'de>>(self, _: V) -> Result<V::Value, Variants> {
        Err(Variants(&[]))
    }
    fn deserialize_enum<V: serde::de::Visitor<'de>>(
        self,
        _: &'static str,
        names: &'static [&'static str],
        _: V,
    ) -> Result<V::Value, Variants> {
        Err(Variants(names))
    }
    forward_to_deserialize_any! {
        bool i8 i16 i32 i64 i128 u8 u16 u32 u64 u128 f32 f64 char str string bytes byte_buf option unit unit_struct
        newtype_struct seq tuple tuple_struct map struct identifier ignored_any
    }
}

/// The section that cannot be read.
fn locate(document: &Value) -> String {
    fn item<T: DeserializeOwned>(document: &Value, name: &str) -> Option<String> {
        let bad = document[name].as_array()?.iter().position(|v| T::deserialize(v).is_err())?;
        Some(format!("$.{name}[{bad}]"))
    }
    fn section<T: DeserializeOwned>(document: &Value, name: &str) -> Option<String> {
        T::deserialize(&document[name]).is_err().then(|| format!("$.{name}"))
    }
    section::<GeneralSettings>(document, "general")
        .or_else(|| section::<UiPreferences>(document, "ui"))
        .or_else(|| section::<UpdateSettings>(document, "updates"))
        .or_else(|| section::<RuleExecutionSettings>(document, "ruleExecution"))
        .or_else(|| item::<AccountSettings>(document, "accounts"))
        .or_else(|| item::<MailRule>(document, "rules"))
        .or_else(|| item::<OAuthProviderRegistration>(document, "customOAuthRegistrations"))
        .unwrap_or_else(|| "$".to_owned())
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::time::Duration;

    const ID: &str = "0123456789abcdef0123456789abcdef";

    fn load(document: Value) -> Result<(AppConfiguration, Discarded), String> {
        let Value::Object(document) = document else { panic!("object expected") };
        read(document)
    }
    fn account(extra: Value) -> Value {
        let mut account = json!({ "id": ID, "displayName": "x", "protocol": "Imap" });
        for (name, value) in extra.as_object().unwrap() {
            account[name] = value.clone();
        }
        json!({ "accounts": [account] })
    }

    /// Every expectation was observed with the .NET version.
    #[test]
    fn odd_values_load_like_in_dotnet() {
        let general = load(json!({ "general": { "theme": " dark ", "deleteMode": null, "doNotDisturbFrom": "7:0" } })).unwrap().0;
        assert_eq!(general.general.theme, ThemePreference::Dark);
        assert_eq!(general.general.delete_mode, DeleteMode::Immediate);
        assert_eq!(general.general.do_not_disturb_from, chrono::NaiveTime::from_hms_opt(7, 0, 0));

        for (text, seconds) in [("5", 432_000), ("00:05", 300), ("0:5:0", 300), ("1.02:03", 93_780), ("-00:05:00", 0)] {
            let loaded = load(account(json!({ "pollInterval": text }))).unwrap().0;
            assert_eq!(loaded.accounts[0].poll_interval, Duration::from_secs(seconds), "{text}");
        }
        let loaded = load(account(json!({ "protocol": "imap", "id": ID.to_uppercase(), "displayName": null, "server": {},
            "monitoredFolders": [null, "INBOX"] })));
        let account = &loaded.unwrap().0.accounts[0];
        assert_eq!((account.display_name.as_str(), account.id.to_string().as_str()), ("", ID));
        assert_eq!(account.server, Some(ServerEndpoint { host: "".into(), port: 0, security: TransportSecurity::ImplicitTls }));
        assert_eq!(account.monitored_folders, ["INBOX"]);

        assert!(load(json!({ "accounts": [null] })).unwrap().0.accounts.is_empty());
        let ui = load(json!({ "ui": { "columns": [{ "id": "Subject" }] } })).unwrap().0.ui;
        assert_eq!(ui.columns, [ColumnLayout { id: "Subject".into(), display_index: 0, width: 0.0, is_visible: false }]);

        let (loaded, discarded) =
            load(json!({ "customOAuthRegistrations": [{ "id": "c", "displayName": "c", "clientKind": "nativeapppkce",
            "accountTypes": "personal, workorschool", "tokenEndpoint": "/token", "redirectUris": ["relative", "http://127.0.0.1"],
            "resources": [{ "id": "r", "protocols": ["imap"], "allowedHosts": null, "scopes": {} }] }] }))
            .unwrap();
        let registration = &loaded.custom_oauth_registrations[0];
        assert_eq!(registration.account_types, mailmonitor_core::authentication::OAuthAccountTypes::BOTH);
        assert_eq!(registration.token_endpoint, None);
        assert_eq!(registration.redirect_uris.len(), 1);
        assert_eq!(registration.resources[0].protocols, [MailProtocol::Imap]);
        assert!(registration.resources[0].scopes.manage.is_empty());
        assert_eq!(discarded.addresses, 2);
    }

    #[test]
    fn values_dotnet_refuses_are_refused_without_naming_them() {
        for (document, path) in [
            (json!({ "general": { "theme": "2" } }), "$.general"),
            (json!({ "general": { "maxConcurrentSyncs": 4.0 } }), "$.general"),
            (json!({ "general": { "doNotDisturbFrom": "7" } }), "$.general"),
            (json!({ "general": { "doNotDisturbFrom": "24:00" } }), "$.general"),
            (json!({ "ui": { "selectedNavigation": { "accountId": "" } } }), "$.ui"),
            (json!({ "updates": { "lastAutomaticCheckUtc": "soon" } }), "$.updates"),
            (account(json!({ "pollInterval": "24:00:00" })), "$.accounts[0]"),
            (account(json!({ "pollInterval": " 00:05:00" })), "$.accounts[0]"),
            (account(json!({ "server": { "port": null } })), "$.accounts[0]"),
            (account(json!({ "ruleIds": [ID] })), "$.accounts[0].ruleIds"),
            (json!({ "rules": [{ "id": ID, "name": "r" }] }), "$.rules[0].id"),
            (
                json!({ "customOAuthRegistrations": [{ "id": "c", "displayName": "c", "clientKind": "Msal", "resources": [{ "id": "r" }] }] }),
                "$.customOAuthRegistrations[0]",
            ),
            (
                json!({ "customOAuthRegistrations": [{ "id": "c", "displayName": "c", "clientKind": "Msal", "resources": [],
                "tokenEndpoint": "https://" }] }),
                "$.customOAuthRegistrations[0]",
            ),
        ] {
            assert_eq!(load(document).unwrap_err(), format!("Invalid value at '{path}'."));
        }
    }
}
