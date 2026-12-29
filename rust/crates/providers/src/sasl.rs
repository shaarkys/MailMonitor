//! Client side of the SASL mechanisms: SCRAM-SHA-256, SCRAM-SHA-1 (RFC 5802, RFC 7677), PLAIN, LOGIN and XOAUTH2.
//!
//! The cryptography comes from `ring`. No available crate offers these mechanisms with wiped buffers and a check of the server
//! signature that the caller can see; the message format itself is a few lines.
use base64::{Engine, engine::general_purpose::STANDARD};
use ring::{digest, hmac, pbkdf2};
use std::num::NonZeroU32;
use zeroize::Zeroizing;

/// Upper bound for the work a server can ask for.
const MAX_ITERATIONS: u32 = 2_000_000;

pub type Secret = Zeroizing<Vec<u8>>;

/// The answer of the server does not follow the mechanism, or the server could not prove that it knows the password.
#[derive(Debug)]
pub struct SaslError;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ScramHash {
    Sha1,
    Sha256,
}

pub enum Sasl {
    Plain { user: String, password: Zeroizing<String> },
    Login { user: String, password: Zeroizing<String>, step: u8 },
    XOAuth2 { user: String, token: Zeroizing<String>, sent: bool },
    Scram(Box<Scram>),
}

impl Sasl {
    pub fn scram(hash: ScramHash, user: &str, password: &str) -> Result<Self, SaslError> {
        let mut nonce = [0u8; 24];
        getrandom::fill(&mut nonce).map_err(|_| SaslError)?;
        Ok(Self::Scram(Box::new(Scram::new(hash, user, password, STANDARD.encode(nonce)))))
    }

    pub fn name(&self) -> &'static str {
        match self {
            Self::Plain { .. } => "PLAIN",
            Self::Login { .. } => "LOGIN",
            Self::XOAuth2 { .. } => "XOAUTH2",
            Self::Scram(scram) if scram.hash == ScramHash::Sha1 => "SCRAM-SHA-1",
            Self::Scram(_) => "SCRAM-SHA-256",
        }
    }

    /// The client speaks first. LOGIN waits for the first question instead.
    pub fn has_initial_response(&self) -> bool {
        !matches!(self, Self::Login { .. })
    }

    /// The next client message. The first call for a mechanism with an initial response has an empty challenge.
    pub async fn respond(&mut self, challenge: &[u8]) -> Result<Secret, SaslError> {
        match self {
            Self::Plain { user, password } => {
                let mut message = Secret::new(Vec::with_capacity(user.len() + password.len() + 2));
                message.push(0);
                message.extend_from_slice(user.as_bytes());
                message.push(0);
                message.extend_from_slice(password.as_bytes());
                Ok(message)
            }
            Self::Login { user, password, step } => {
                *step += 1;
                match step {
                    1 => Ok(Secret::new(user.as_bytes().to_vec())),
                    2 => Ok(Secret::new(password.as_bytes().to_vec())),
                    _ => Err(SaslError),
                }
            }
            // After a refusal the server explains the error in a second challenge and waits for an empty answer.
            Self::XOAuth2 { sent: true, .. } => Ok(Secret::default()),
            Self::XOAuth2 { user, token, sent } => {
                *sent = true;
                let mut message = Secret::new(Vec::with_capacity(user.len() + token.len() + 32));
                for part in ["user=", user.as_str(), "\u{1}auth=Bearer ", token.as_str(), "\u{1}\u{1}"] {
                    message.extend_from_slice(part.as_bytes());
                }
                Ok(message)
            }
            Self::Scram(scram) => scram.respond(challenge).await,
        }
    }

    /// May the success message of the server be believed? With SCRAM only after the server proved that it knows the password.
    pub fn is_complete(&self) -> bool {
        match self {
            Self::Scram(scram) => matches!(scram.state, ScramState::Done),
            Self::Login { step, .. } => *step == 2,
            _ => true,
        }
    }
}

enum ScramState {
    First,
    AwaitChallenge,
    AwaitSignature { server_key: hmac::Key, auth_message: String },
    Done,
    Failed,
}

pub struct Scram {
    hash: ScramHash,
    password: Zeroizing<String>,
    nonce: String,
    first_bare: String,
    state: ScramState,
}

impl Scram {
    fn new(hash: ScramHash, user: &str, password: &str, nonce: String) -> Self {
        // Text that SASLprep refuses is used as it is; some servers have such passwords.
        let prepare = |text: &str| stringprep::saslprep(text).map_or_else(|_| text.to_owned(), |t| t.into_owned());
        let user = prepare(user).replace('=', "=3D").replace(',', "=2C");
        let first_bare = format!("n={user},r={nonce}");
        Self { hash, password: Zeroizing::new(prepare(password)), nonce, first_bare, state: ScramState::First }
    }

    async fn respond(&mut self, challenge: &[u8]) -> Result<Secret, SaslError> {
        match std::mem::replace(&mut self.state, ScramState::Failed) {
            ScramState::First => {
                self.state = ScramState::AwaitChallenge;
                Ok(Secret::new(format!("n,,{}", self.first_bare).into_bytes()))
            }
            ScramState::AwaitChallenge => {
                let (message, server_key, auth_message) = self.prove(challenge).await?;
                self.state = ScramState::AwaitSignature { server_key, auth_message };
                Ok(message)
            }
            ScramState::AwaitSignature { server_key, auth_message } => {
                let text = std::str::from_utf8(challenge).map_err(|_| SaslError)?;
                let signature = text.split(',').find_map(|p| p.strip_prefix("v=")).ok_or(SaslError)?;
                let signature = STANDARD.decode(signature).map_err(|_| SaslError)?;
                hmac::verify(&server_key, auth_message.as_bytes(), &signature).map_err(|_| SaslError)?;
                self.state = ScramState::Done;
                Ok(Secret::default())
            }
            ScramState::Done | ScramState::Failed => Err(SaslError),
        }
    }

    async fn prove(&self, challenge: &[u8]) -> Result<(Secret, hmac::Key, String), SaslError> {
        let server_first = std::str::from_utf8(challenge).map_err(|_| SaslError)?;
        let (mut nonce, mut salt, mut iterations) = (None, None, None);
        for part in server_first.split(',') {
            match part.split_once('=') {
                // An extension the client must understand.
                Some(("m", _)) => return Err(SaslError),
                Some(("r", value)) => nonce = Some(value),
                Some(("s", value)) => salt = STANDARD.decode(value).ok(),
                Some(("i", value)) => iterations = value.parse().ok().filter(|i| *i <= MAX_ITERATIONS).and_then(NonZeroU32::new),
                _ => {}
            }
        }
        let nonce = nonce.filter(|n| n.len() > self.nonce.len() && n.starts_with(&self.nonce)).ok_or(SaslError)?;
        let (salt, iterations) = (salt.ok_or(SaslError)?, iterations.ok_or(SaslError)?);
        let without_proof = format!("c=biws,r={nonce}");
        let auth_message = format!("{},{server_first},{without_proof}", self.first_bare);

        let (derive, mac, hash) = match self.hash {
            ScramHash::Sha1 => (pbkdf2::PBKDF2_HMAC_SHA1, hmac::HMAC_SHA1_FOR_LEGACY_USE_ONLY, &digest::SHA1_FOR_LEGACY_USE_ONLY),
            ScramHash::Sha256 => (pbkdf2::PBKDF2_HMAC_SHA256, hmac::HMAC_SHA256, &digest::SHA256),
        };
        let password = self.password.clone();
        let salted = tokio::task::spawn_blocking(move || {
            let mut salted = Secret::new(vec![0; hash.output_len()]);
            pbkdf2::derive(derive, iterations, &salt, password.as_bytes(), &mut salted);
            salted
        })
        .await
        .map_err(|_| SaslError)?;

        let key = hmac::Key::new(mac, &salted);
        let client_key = hmac::sign(&key, b"Client Key");
        let stored_key = digest::digest(hash, client_key.as_ref());
        let signature = hmac::sign(&hmac::Key::new(mac, stored_key.as_ref()), auth_message.as_bytes());
        let proof: Vec<u8> = client_key.as_ref().iter().zip(signature.as_ref()).map(|(a, b)| a ^ b).collect();
        let server_key = hmac::sign(&key, b"Server Key");
        let message = format!("{without_proof},p={}", STANDARD.encode(proof));
        Ok((Secret::new(message.into_bytes()), hmac::Key::new(mac, server_key.as_ref()), auth_message))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    async fn exchange(hash: ScramHash, nonce: &str, server_first: &str, server_final: &str) -> (String, bool) {
        let mut scram = Scram::new(hash, "user", "pencil", nonce.to_owned());
        let first = scram.respond(b"").await.unwrap();
        assert_eq!(std::str::from_utf8(&first).unwrap(), format!("n,,n=user,r={nonce}"));
        let last = scram.respond(server_first.as_bytes()).await.unwrap();
        let text = String::from_utf8(last.to_vec()).unwrap();
        let accepted = scram.respond(server_final.as_bytes()).await.is_ok();
        assert_eq!(Sasl::Scram(Box::new(scram)).is_complete(), accepted);
        (text, accepted)
    }

    #[tokio::test]
    async fn scram_matches_the_examples_of_the_rfcs() {
        // RFC 5802 section 5.
        let (last, accepted) = exchange(
            ScramHash::Sha1,
            "fyko+d2lbbFgONRv9qkxdawL",
            "r=fyko+d2lbbFgONRv9qkxdawL3rfcNHYJY1ZVvWVs7j,s=QSXCR+Q6sek8bf92,i=4096",
            "v=rmF9pqV8S7suAoZWja4dJRkFsKQ=",
        )
        .await;
        assert_eq!(last, "c=biws,r=fyko+d2lbbFgONRv9qkxdawL3rfcNHYJY1ZVvWVs7j,p=v0X8v3Bz2T0CJGbJQyF0X+HI4Ts=");
        assert!(accepted);

        // RFC 7677 section 3.
        let first = "r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096";
        let nonce = "rOprNGfwEbeRWgbNEkqO";
        let (last, accepted) = exchange(ScramHash::Sha256, nonce, first, "v=6rriTRBi23WpRR/wtup+mMhUZUn/dB5nLTJRsjl95G4=").await;
        assert_eq!(
            last,
            "c=biws,r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,p=dHzbZapWIk4jUhN+Ute9ytag9zjfMHgsqmmiz7AndVQ="
        );
        assert!(accepted);

        // A server that does not know the password.
        assert!(!exchange(ScramHash::Sha256, nonce, first, "v=AAAATRBi23WpRR/wtup+mMhUZUn/dB5nLTJRsjl95G4=").await.1);
        assert!(!exchange(ScramHash::Sha256, nonce, first, "e=other-error").await.1);
    }

    #[tokio::test]
    async fn scram_refuses_bad_challenges() {
        for challenge in [
            "",
            "r=abc,s=QSXCR+Q6sek8bf92,i=4096",
            "r=other,s=QSXCR+Q6sek8bf92,i=4096",
            "r=abcdef,s=QSXCR+Q6sek8bf92,i=0",
            "r=abcdef,s=QSXCR+Q6sek8bf92,i=2000001",
            "r=abcdef,i=4096",
            "m=ext,r=abcdef,s=QSXCR+Q6sek8bf92,i=4096",
        ] {
            let mut scram = Scram::new(ScramHash::Sha256, "a,b=c", "pencil", "abc".to_owned());
            assert_eq!(scram.respond(b"").await.unwrap().as_slice(), b"n,,n=a=2Cb=3Dc,r=abc");
            assert!(scram.respond(challenge.as_bytes()).await.is_err(), "{challenge}");
            assert!(scram.respond(b"v=").await.is_err());
        }
    }

    #[tokio::test]
    async fn simple_mechanisms_have_the_documented_form() {
        let password = || Zeroizing::new("p w".to_owned());
        let mut plain = Sasl::Plain { user: "me".into(), password: password() };
        assert_eq!(plain.respond(b"").await.unwrap().as_slice(), b"\0me\0p w");
        let mut login = Sasl::Login { user: "me".into(), password: password(), step: 0 };
        assert!(!login.has_initial_response() && !login.is_complete());
        assert_eq!(login.respond(b"Username:").await.unwrap().as_slice(), b"me");
        assert_eq!(login.respond(b"Password:").await.unwrap().as_slice(), b"p w");
        assert!(login.is_complete());
        assert!(login.respond(b"again").await.is_err());
        let mut oauth = Sasl::XOAuth2 { user: "me".into(), token: Zeroizing::new("tok".into()), sent: false };
        assert_eq!(oauth.respond(b"").await.unwrap().as_slice(), b"user=me\x01auth=Bearer tok\x01\x01");
        assert!(oauth.respond(b"{\"status\":\"400\"}").await.unwrap().is_empty());
    }
}
