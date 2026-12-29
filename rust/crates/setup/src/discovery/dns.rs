//! MX and SRV lookups through the resolver of the operating system.
//!
//! `DnsQuery_W` is used instead of `hickory-resolver`: it is part of Windows, needs no additional crates, keeps the
//! system's cache, VPN and policy (NRPT, encrypted DNS) behaviour and is serviced by Windows. hickory would bring its own
//! protocol stack and only reads the name server addresses from the registry.
use async_trait::async_trait;
use std::time::Duration;

/// Per-query time limit.
pub const QUERY_TIMEOUT: Duration = Duration::from_secs(5);
const MAX_RECORDS: usize = 16;

/// The host name is as returned by DNS: unauthenticated and not validated.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct MxHost {
    pub host: String,
    pub preference: u16,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SrvHost {
    pub host: String,
    pub port: u16,
    pub priority: u16,
    pub weight: u16,
}

/// Carries the system error code only.
#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
#[error("The DNS lookup failed (error {0}).")]
pub struct DnsError(pub u32);

#[async_trait]
pub trait MxResolver: Send + Sync {
    /// Sorted by preference; empty when the domain does not exist or has no MX records.
    async fn resolve_mx(&self, ascii_domain: &str) -> Result<Vec<MxHost>, DnsError>;
}

pub struct SystemDnsResolver;

#[async_trait]
impl MxResolver for SystemDnsResolver {
    async fn resolve_mx(&self, ascii_domain: &str) -> Result<Vec<MxHost>, DnsError> {
        let mut hosts = blocking(ascii_domain, system::query_mx).await?;
        hosts.sort_by_key(|h| h.preference);
        hosts.truncate(MAX_RECORDS);
        Ok(hosts)
    }
}

impl SystemDnsResolver {
    /// RFC 6186 lookup, e.g. `_imaps._tcp.example.com`, sorted by priority. The discovery pipeline does not use it yet
    /// (see [`mailmonitor_core::account_setup::DiscoverySource::SrvRecord`]).
    pub async fn resolve_srv(&self, name: &str) -> Result<Vec<SrvHost>, DnsError> {
        let mut hosts = blocking(name, system::query_srv).await?;
        hosts.sort_by_key(|h| (h.priority, std::cmp::Reverse(h.weight)));
        hosts.truncate(MAX_RECORDS);
        Ok(hosts)
    }
}

async fn blocking<T: Send + 'static>(
    name: &str,
    query: impl FnOnce(&str) -> Result<Vec<T>, DnsError> + Send + 'static,
) -> Result<Vec<T>, DnsError> {
    let name = name.to_owned();
    tokio::task::spawn_blocking(move || query(&name)).await.unwrap_or(Err(DnsError(0)))
}

#[cfg(windows)]
mod system {
    use super::*;
    use windows::{
        Win32::{
            Foundation::{DNS_ERROR_RCODE_NAME_ERROR, DNS_INFO_NO_RECORDS, ERROR_SUCCESS},
            NetworkManagement::Dns::*,
        },
        core::{HSTRING, PWSTR},
    };

    pub fn query_mx(name: &str) -> Result<Vec<MxHost>, DnsError> {
        query(name, DNS_TYPE_MX, |record| {
            // SAFETY: `query` passes only records of the requested type, so the MX member of the union is the valid one.
            let data = unsafe { record.Data.MX };
            MxHost { host: text(data.pNameExchange), preference: data.wPreference }
        })
    }

    pub fn query_srv(name: &str) -> Result<Vec<SrvHost>, DnsError> {
        query(name, DNS_TYPE_SRV, |record| {
            // SAFETY: `query` passes only records of the requested type, so the SRV member of the union is the valid one.
            let data = unsafe { record.Data.SRV };
            SrvHost { host: text(data.pNameTarget), port: data.wPort, priority: data.wPriority, weight: data.wWeight }
        })
    }

    fn text(value: PWSTR) -> String {
        if value.is_null() {
            return String::new();
        }
        // SAFETY: names in a record list of DnsQuery_W are null-terminated and live until the list is freed.
        String::from_utf16_lossy(unsafe { value.as_wide() })
    }

    fn query<T>(name: &str, kind: DNS_TYPE, map: impl Fn(&DNS_RECORDW) -> T) -> Result<Vec<T>, DnsError> {
        let mut list: *mut DNS_RECORDA = std::ptr::null_mut();
        // SAFETY: the name is a null-terminated wide string that outlives the call; `list` receives a list owned by us.
        let status = unsafe { DnsQuery_W(&HSTRING::from(name), kind, DNS_QUERY_TREAT_AS_FQDN, None, &mut list, None) };
        let mut result = Vec::new();
        // The wide variant of the function returns wide records; the binding declares the ANSI layout type.
        let mut current = list.cast::<DNS_RECORDW>();
        // SAFETY: `current` is null or a valid record of the list, which is freed only after this loop.
        while let Some(record) = unsafe { current.as_ref() } {
            if record.wType == kind.0 {
                result.push(map(record));
            }
            current = record.pNext;
        }
        if !list.is_null() {
            // SAFETY: the list came from DnsQuery_W and no reference into it remains (all names were copied).
            unsafe { DnsFree(Some(list.cast_const().cast()), DnsFreeRecordList) };
        }
        match status {
            ERROR_SUCCESS => Ok(result),
            DNS_ERROR_RCODE_NAME_ERROR => Ok(vec![]),
            other if other.0 == DNS_INFO_NO_RECORDS as u32 => Ok(vec![]),
            other => Err(DnsError(other.0)),
        }
    }
}

#[cfg(not(windows))]
mod system {
    use super::*;

    pub fn query_mx(_: &str) -> Result<Vec<MxHost>, DnsError> {
        Err(DnsError(0))
    }
    pub fn query_srv(_: &str) -> Result<Vec<SrvHost>, DnsError> {
        Err(DnsError(0))
    }
}
