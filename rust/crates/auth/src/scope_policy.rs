//! Least-privilege guard: refuses scopes the application never needs, so that a mistaken or hostile registry entry
//! cannot widen the grant (sending mail, `/.default`, identity-only sets).

const FORBIDDEN: [&str; 7] =
    ["Mail.Send", "Mail.Send.Shared", "SMTP.Send", "SMTP.SendAsApp", "gmail.send", "gmail.compose", ".default"];
const IDENTITY: [&str; 4] = ["openid", "profile", "offline_access", "email"];

/// `Err` holds a reason that is safe to log.
pub fn check_scopes(scopes: &[String]) -> Result<(), String> {
    if scopes.is_empty() {
        return Err("the scope set is empty".into());
    }
    let mut has_resource_scope = false;
    for scope in scopes {
        if scope.is_empty() || scope.chars().any(|c| c.is_whitespace() || c.is_control()) {
            return Err("a scope is empty or contains whitespace".into());
        }
        let trimmed = scope.trim_end_matches('/');
        let name = trimmed.rsplit('/').next().unwrap_or(trimmed);
        if FORBIDDEN.iter().any(|f| f.eq_ignore_ascii_case(name)) {
            return Err(format!("the scope '{name}' is broader than this application needs and is never requested"));
        }
        has_resource_scope |= !IDENTITY.iter().any(|i| i.eq_ignore_ascii_case(scope));
    }
    // An identity-only token has no audience that could be checked against the resource's hosts.
    if has_resource_scope { Ok(()) } else { Err("the scope set contains no resource scope".into()) }
}
