//! Measures reading messages and the message cache with synthetic data. `rust/bench/dotnet` does the same with the .NET version;
//! both print the median of the rounds. Usage: `compare <empty folder>`; the .NET program then uses the same folder.
use mailmonitor_core::{
    CancellationToken,
    accounts::AccountId,
    clock::SystemClock,
    messages::{MailAddress, MessageKey, MessageSummary},
    providers::{SyncResult, SyncResultKind},
    storage::{MailboxCache, MessageQuery},
};
use mailmonitor_infrastructure::storage::SqliteMailboxCache;
use mailmonitor_security::content::{SafeMessageReader, SafeReadOptions};
use std::{fs, path::Path, sync::Arc, time::Instant};

const MESSAGES: usize = 20_000;
const PAGE: usize = 500;

fn median(mut values: Vec<f64>) -> f64 {
    values.sort_by(f64::total_cmp);
    values[values.len() / 2]
}

fn write_corpus(folder: &Path) -> std::io::Result<()> {
    let head = |kind: &str| {
        format!(
            "From: Sender <sender@example.org>\r\nTo: Me <me@example.org>\r\nSubject: =?utf-8?Q?P=C5=99ehled_t=C3=BDdne?=\r\n\
             Date: Mon, 14 Dec 2026 10:00:00 +0100\r\nMessage-ID: <1@example.org>\r\nMIME-Version: 1.0\r\nContent-Type: {kind}\r\n"
        )
    };
    let plain =
        format!("{}\r\n{}", head("text/plain; charset=utf-8"), "Lorem ipsum dolor sit amet https://example.org/a\r\n".repeat(40));
    let cell = "<tr><td style=\"padding:4px;color:#333\"><b>Offer</b> <a href=\"https://shop.example/item\">shop.example</a>\
                <img src=\"https://img.example/p.png\"></td></tr>\r\n";
    let html =
        format!("{}\r\n<html><body><table>{}</table></body></html>\r\n", head("text/html; charset=utf-8"), cell.repeat(600));
    let line = format!("{}\r\n", "QUJD".repeat(19));
    let attachment = format!(
        "{}\r\n--b\r\nContent-Type: text/plain\r\n\r\nSee the file.\r\n--b\r\nContent-Type: application/pdf; name=a.pdf\r\n\
         Content-Disposition: attachment; filename=a.pdf\r\nContent-Transfer-Encoding: base64\r\n\r\n{}--b--\r\n",
        head("multipart/mixed; boundary=b"),
        line.repeat(13_000)
    );
    for (name, text) in [("plain", plain), ("html", html), ("attachment", attachment)] {
        fs::write(folder.join(format!("{name}.eml")), text)?;
    }
    Ok(())
}

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let folder = std::env::args().nth(1).ok_or("the folder is missing")?;
    let folder = Path::new(&folder);
    write_corpus(folder)?;

    let (reader, options) = (SafeMessageReader::new(), SafeReadOptions::default());
    for (name, count) in [("plain", 200), ("html", 20), ("attachment", 20)] {
        let raw = fs::read(folder.join(format!("{name}.eml")))?;
        let rounds = (0..7).map(|_| {
            let start = Instant::now();
            for _ in 0..count {
                std::hint::black_box(reader.read(&raw, &options, &CancellationToken::new()).expect("the message is readable"));
            }
            start.elapsed().as_secs_f64() * 1000.0 / f64::from(count)
        });
        println!("read {name} ({} KB): {:.3} ms", raw.len() / 1024, median(rounds.collect()));
    }

    let account = AccountId::new_random();
    let (mut writes, mut queries, mut searches) = (vec![], vec![], vec![]);
    for round in 0..3 {
        let cache = SqliteMailboxCache::new(folder.join(format!("rust-{round}.db")), Arc::new(SystemClock));
        cache.initialize().await?;
        let start = Instant::now();
        for page in 0..MESSAGES / PAGE {
            let upserts = (page * PAGE..(page + 1) * PAGE).map(|n| MessageSummary {
                subject: format!("Weekly report number {n}"),
                from: Some(MailAddress {
                    display_name: Some(format!("Sender {}", n % 50)),
                    address: format!("s{}@example.org", n % 50),
                }),
                received_utc: chrono::DateTime::from_timestamp(1_760_000_000 + n as i64 * 60, 0),
                size_bytes: Some(2000),
                is_read: Some(n % 3 != 0),
                folder_ids: vec!["INBOX".into()],
                internet_message_id: Some(format!("<{n}@example.org>")),
                ..MessageSummary::new(MessageKey::new(account, &format!("INBOX|1|{n}")))
            });
            let result =
                SyncResult { upserts: upserts.collect(), has_more: true, ..SyncResult::new(SyncResultKind::Incremental) };
            cache.apply_sync_result(account, "INBOX", result).await?;
        }
        writes.push(start.elapsed().as_secs_f64() * 1000.0);
        for _ in 0..7 {
            let start = Instant::now();
            let found = cache.query(&MessageQuery { limit: 5000, ..Default::default() }).await?;
            assert_eq!(found.len(), 5000);
            queries.push(start.elapsed().as_secs_f64() * 1000.0);
            let start = Instant::now();
            let found =
                cache.query(&MessageQuery { search_text: Some("number 1999".into()), limit: 5000, ..Default::default() }).await?;
            assert_eq!(found.len(), 11);
            searches.push(start.elapsed().as_secs_f64() * 1000.0);
        }
    }
    println!("store {MESSAGES} messages in pages of {PAGE}: {:.0} ms", median(writes));
    println!("list 5000 of {MESSAGES}: {:.1} ms", median(queries));
    println!("search in {MESSAGES}: {:.1} ms", median(searches));
    Ok(())
}
