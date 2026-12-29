//! Reports whether the Windows account broker and its two Microsoft providers can be found. It does not sign in, list
//! accounts or print identifiers.
#[cfg(windows)]
#[tokio::main(flavor = "current_thread")]
async fn main() {
    use mailmonitor_auth::microsoft::{WamApi, WamProvider, WindowsWam};
    let wam = WindowsWam::new("WAM probe");
    println!("WAM API supported: {}", wam.is_supported());
    for (name, provider) in [("work or school", WamProvider::Entra("organizations".into())), ("personal", WamProvider::Consumers)]
    {
        match wam.provider_exists(&provider).await {
            Ok(found) => println!("Provider for {name} accounts found: {found}"),
            Err(e) => println!("Provider for {name} accounts: error {e:?}"),
        }
    }
}

#[cfg(not(windows))]
fn main() {
    println!("WAM exists only on Windows.");
}
