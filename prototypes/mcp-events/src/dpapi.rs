//! Windows DPAPI for the current user.
//! Same code as `rust/crates/security/src/secrets/dpapi.rs` of the application.
#![allow(unsafe_code)]

use std::ptr;
use windows::Win32::{
    Foundation::{HLOCAL, LocalFree},
    Security::Cryptography::{CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData},
};
use windows::core::PCWSTR;
use zeroize::{Zeroize, Zeroizing};

/// The operation failed; the cause is not kept because system texts are localized.
#[derive(Debug)]
pub struct DpapiError;

pub fn protect(plain: &[u8]) -> Result<Vec<u8>, DpapiError> {
    let input = blob(plain)?;
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: `input` points to `plain`, which outlives the call and is only read. No description, entropy or prompt is passed.
    // `output` is written by the call and owned by the guard afterwards.
    unsafe { CryptProtectData(&input, PCWSTR::null(), None, None, None, CRYPTPROTECT_UI_FORBIDDEN, &mut output) }
        .map_err(|_| DpapiError)?;
    Ok(SystemBuffer(output).bytes().to_vec())
}

pub fn unprotect(protected: &[u8]) -> Result<Zeroizing<Vec<u8>>, DpapiError> {
    let input = blob(protected)?;
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: as in `protect`.
    unsafe { CryptUnprotectData(&input, None, None, None, None, CRYPTPROTECT_UI_FORBIDDEN, &mut output) }
        .map_err(|_| DpapiError)?;
    Ok(Zeroizing::new(SystemBuffer(output).bytes().to_vec()))
}

fn blob(data: &[u8]) -> Result<CRYPT_INTEGER_BLOB, DpapiError> {
    Ok(CRYPT_INTEGER_BLOB { cbData: u32::try_from(data.len()).map_err(|_| DpapiError)?, pbData: data.as_ptr().cast_mut() })
}

/// Memory that DPAPI allocated: wiped and freed when dropped.
struct SystemBuffer(CRYPT_INTEGER_BLOB);

impl SystemBuffer {
    fn bytes(&self) -> &[u8] {
        if self.0.pbData.is_null() {
            return &[];
        }
        // SAFETY: a successful call returned `cbData` initialized bytes at `pbData`, valid until `drop` frees them.
        unsafe { std::slice::from_raw_parts(self.0.pbData, self.0.cbData as usize) }
    }
}

impl Drop for SystemBuffer {
    fn drop(&mut self) {
        if self.0.pbData.is_null() {
            return;
        }
        // SAFETY: the memory is exclusively owned by this value, `cbData` bytes long, and not used after this.
        unsafe {
            std::slice::from_raw_parts_mut(self.0.pbData, self.0.cbData as usize).zeroize();
            LocalFree(Some(HLOCAL(self.0.pbData.cast())));
        }
        self.0.pbData = ptr::null_mut();
    }
}
