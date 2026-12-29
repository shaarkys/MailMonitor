//! Rolling log files. Every rendered line passes through a redactor before it reaches the file, so credentials and e-mail
//! addresses never hit the disk even when a caller logs something it should not have.
use crate::paths::{AppPaths, create_private_directory};
use chrono::{DateTime, Datelike, Local, NaiveDate, Utc};
use mailmonitor_core::clock::Clock;
use std::{
    fmt::{self, Write as _},
    fs::{self, File, OpenOptions},
    io::{self, Write as _},
    panic::{AssertUnwindSafe, catch_unwind},
    path::{Path, PathBuf},
    sync::{Arc, Mutex, PoisonError},
};
use tracing::{
    Event, Level, Subscriber,
    field::{Field, Visit},
    level_filters::LevelFilter,
};
use tracing_subscriber::layer::{Context, Layer};

pub const FILE_SIZE_LIMIT: u64 = 10 * 1024 * 1024;
pub const RETAINED_FILES: usize = 14;

const PREFIX: &str = "mailmonitor-";
const NOT_REDACTED: &str = "[REDACTED: log event could not be redacted]";
const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };
/// How often opening a file is tried again when it fails, for example on a full disk.
const RETRY_MINUTES: i64 = 1;

type Redactor = Box<dyn Fn(&str) -> String + Send + Sync>;

/// Writes `mailmonitor-YYYYMMDD[_NNN].log`: a new file every local day and every 10 MiB, the newest 14 are kept. Libraries
/// only get their warnings and errors written, since their detailed logs can contain server names and protocol data.
pub struct FileLog {
    level: LevelFilter,
    redact: Redactor,
    clock: Arc<dyn Clock>,
    files: Mutex<RollingFile>,
}

impl FileLog {
    /// Creates the log directory of `paths` for the current user only.
    pub fn new(
        paths: &AppPaths,
        level: LevelFilter,
        redact: impl Fn(&str) -> String + Send + Sync + 'static,
        clock: Arc<dyn Clock>,
    ) -> io::Result<Self> {
        create_private_directory(paths.log_directory())?;
        let files = RollingFile::new(paths.log_directory().to_owned(), FILE_SIZE_LIMIT, RETAINED_FILES);
        Ok(Self { level, redact: Box::new(redact), clock, files: Mutex::new(files) })
    }

    fn accepts(&self, level: Level, target: &str) -> bool {
        // The program itself is called `MailMonitor`, the libraries `mailmonitor_*`.
        let own = target.get(..11).is_some_and(|t| t.eq_ignore_ascii_case("mailmonitor"));
        level <= self.level && (level <= Level::WARN || own)
    }

    fn write(&self, now: DateTime<Utc>, level: Level, target: &str, message: &str) {
        let line = format!("{} [{}] {target}: {message}", now.format("%Y-%m-%dT%H:%M:%S%.3fZ"), abbreviation(level));
        // A failing redactor must never let unredacted text through nor end the application.
        let line = catch_unwind(AssertUnwindSafe(|| (self.redact)(&line))).unwrap_or_else(|_| NOT_REDACTED.to_owned());
        self.files.lock().unwrap_or_else(PoisonError::into_inner).write(now, &(line + NEW_LINE));
    }
}

impl<S: Subscriber> Layer<S> for FileLog {
    fn on_event(&self, event: &Event<'_>, _: Context<'_, S>) {
        let metadata = event.metadata();
        if self.accepts(*metadata.level(), metadata.target()) {
            let mut text = Text::default();
            event.record(&mut text);
            self.write(self.clock.now_utc(), *metadata.level(), metadata.target(), &(text.message + &text.fields));
        }
    }

    fn max_level_hint(&self) -> Option<LevelFilter> {
        Some(self.level)
    }
}

fn abbreviation(level: Level) -> &'static str {
    match level {
        Level::TRACE => "VRB",
        Level::DEBUG => "DBG",
        Level::INFO => "INF",
        Level::WARN => "WRN",
        Level::ERROR => "ERR",
    }
}

/// The message, followed by the fields as ` name=value`.
#[derive(Default)]
struct Text {
    message: String,
    fields: String,
}
impl Text {
    fn add(&mut self, field: &Field, value: fmt::Arguments<'_>) {
        // Writing to a String cannot fail.
        let _ = match field.name() {
            "message" => write!(self.message, "{value}"),
            name => write!(self.fields, " {name}={value}"),
        };
    }
}
impl Visit for Text {
    fn record_debug(&mut self, field: &Field, value: &dyn fmt::Debug) {
        self.add(field, format_args!("{value:?}"));
    }
    fn record_str(&mut self, field: &Field, value: &str) {
        self.add(field, format_args!("{value}"));
    }
    fn record_error(&mut self, field: &Field, value: &(dyn std::error::Error + 'static)) {
        self.add(field, format_args!("{value}"));
    }
}

struct RollingFile {
    directory: PathBuf,
    limit: u64,
    retained: usize,
    current: Option<OpenFile>,
    retry_after: Option<DateTime<Utc>>,
}
struct OpenFile {
    file: File,
    day: NaiveDate,
    sequence: u32,
    length: u64,
}

impl RollingFile {
    fn new(directory: PathBuf, limit: u64, retained: usize) -> Self {
        Self { directory, limit, retained, current: None, retry_after: None }
    }

    /// Logging never fails the caller: a line that cannot be written is lost.
    fn write(&mut self, now: DateTime<Utc>, line: &str) {
        self.write_on(now.with_timezone(&Local).date_naive(), now, line);
    }

    fn write_on(&mut self, day: NaiveDate, now: DateTime<Utc>, line: &str) {
        let next = match &self.current {
            Some(open) if open.day == day && open.length < self.limit => None,
            Some(open) if open.day == day => Some(open.sequence + 1),
            _ if self.retry_after.is_some_and(|at| now < at) => return,
            _ => Some(latest_sequence(&self.directory, day)),
        };
        if let Some(sequence) = next {
            self.current = open(&self.directory, day, sequence, self.limit);
            if self.current.is_none() {
                self.retry_after = Some(now + chrono::TimeDelta::minutes(RETRY_MINUTES));
                return;
            }
            self.retry_after = None;
            self.delete_old_files();
        }
        if let Some(open) = &mut self.current
            && open.file.write_all(line.as_bytes()).is_ok()
        {
            open.length += line.len() as u64;
        }
    }

    fn delete_old_files(&self) {
        let mut files = log_files(&self.directory);
        files.sort_unstable();
        for (day, sequence) in files.iter().rev().skip(self.retained) {
            let _ = fs::remove_file(self.directory.join(file_name(*day, *sequence)));
        }
    }
}

/// The file with this number, or one of the next ones when it is full or used by another process.
fn open(directory: &Path, day: NaiveDate, first: u32, limit: u64) -> Option<OpenFile> {
    let mut options = OpenOptions::new();
    options.append(true).create(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        // Others may read, but not write or delete.
        options.share_mode(windows::Win32::Storage::FileSystem::FILE_SHARE_READ.0);
    }
    (first..first.saturating_add(4)).find_map(|sequence| {
        let file = options.open(directory.join(file_name(day, sequence))).ok()?;
        let length = file.metadata().ok()?.len();
        (length < limit).then_some(OpenFile { file, day, sequence, length })
    })
}

fn file_name(day: NaiveDate, sequence: u32) -> String {
    let day = format!("{PREFIX}{:04}{:02}{:02}", day.year(), day.month(), day.day());
    if sequence == 0 { format!("{day}.log") } else { format!("{day}_{sequence:03}.log") }
}

fn latest_sequence(directory: &Path, day: NaiveDate) -> u32 {
    log_files(directory).into_iter().filter(|(d, _)| *d == day).map(|(_, sequence)| sequence).max().unwrap_or(0)
}

/// Only names that this module gives; anything else in the folder is left alone.
fn log_files(directory: &Path) -> Vec<(NaiveDate, u32)> {
    let parse = |name: &str| {
        let stem = name.strip_prefix(PREFIX)?.strip_suffix(".log")?;
        let (day, sequence) = stem.split_once('_').unwrap_or((stem, "0"));
        let file = (NaiveDate::parse_from_str(day, "%Y%m%d").ok()?, sequence.parse().ok()?);
        (file_name(file.0, file.1) == name).then_some(file)
    };
    let entries = fs::read_dir(directory).into_iter().flatten().flatten();
    entries.filter_map(|entry| parse(entry.file_name().to_str()?)).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::clock::SystemClock;
    use mailmonitor_security::redaction;
    use std::error::Error;
    use tempfile::TempDir;
    use tracing::{debug, error, info, trace, warn};
    use tracing_subscriber::layer::SubscriberExt;

    fn paths(temp: &TempDir) -> AppPaths {
        let [c, d, l, s] = ["c", "d", "logs", "s"].map(|name| temp.path().join(name));
        AppPaths::new("Product", temp.path().to_owned(), false, c, d, l, s).unwrap()
    }
    fn log(temp: &TempDir, level: LevelFilter, redact: impl Fn(&str) -> String + Send + Sync + 'static, run: impl FnOnce()) {
        let layer = FileLog::new(&paths(temp), level, redact, Arc::new(SystemClock)).unwrap();
        tracing::subscriber::with_default(tracing_subscriber::registry().with(layer), run);
    }
    fn read_all(temp: &TempDir) -> String {
        let files: Vec<_> = fs::read_dir(temp.path().join("logs")).unwrap().map(|e| e.unwrap()).collect();
        assert!(!files.is_empty());
        assert!(files.iter().all(|f| f.file_name().to_str().unwrap().starts_with(PREFIX)));
        files.iter().map(|f| fs::read_to_string(f.path()).unwrap()).collect()
    }

    #[test]
    fn secrets_are_redacted_before_writing() {
        let temp = tempfile::tempdir().unwrap();
        log(&temp, LevelFilter::INFO, redaction::redact, || {
            info!("Request header Authorization: Bearer abc.def.ghi");
            info!("Form body grant_type=refresh&password=hunter2");
            info!(sender = "john.doe@example.com", "Message from {}", "john.doe@example.com");
            let failure = io::Error::other("refresh_token=rt-SECRET-123 failed");
            error!(error = &failure as &dyn Error, "Token refresh failed");
            warn!(password = "s3cr3t!", "Login for jane@example.org");
            debug!("Debug line below the minimum level");
        });
        let text = read_all(&temp);
        for secret in
            ["abc.def.ghi", "hunter2", "john.doe@example.com", "rt-SECRET-123", "s3cr3t!", "jane@example.org", "Debug line"]
        {
            assert!(!text.contains(secret), "{secret}: {text}");
        }
        for expected in
            ["[REDACTED]", "Token refresh failed", "[INF]", "[ERR]", "[WRN]", "mailmonitor_infrastructure::logging::tests: "]
        {
            assert!(text.contains(expected), "{expected}: {text}");
        }
        let (time, rest) = text.split_at("2026-01-02T03:04:05.678Z".len());
        assert!(chrono::NaiveDateTime::parse_from_str(time, "%Y-%m-%dT%H:%M:%S%.3fZ").is_ok(), "{time}");
        assert!(rest.starts_with(" [INF] "), "{rest}");
    }

    #[test]
    fn a_failing_redactor_never_leaks_text() {
        let temp = tempfile::tempdir().unwrap();
        log(&temp, LevelFilter::INFO, |text| text.replace("alpha", "<gone>"), || info!("alpha beta"));
        log(&temp, LevelFilter::INFO, |_| panic!("boom"), || info!("very-private-value"));
        let text = read_all(&temp);
        assert!(text.contains("<gone> beta") && text.contains("could not be redacted"), "{text}");
        assert!(!text.contains("alpha") && !text.contains("very-private-value"), "{text}");
    }

    #[test]
    fn the_level_applies_and_libraries_only_write_warnings() {
        let temp = tempfile::tempdir().unwrap();
        log(&temp, LevelFilter::TRACE, str::to_owned, || {
            trace!("own trace");
            debug!(target: "hyper::client", "library detail");
            warn!(target: "hyper::client", "library warning");
            info!(target: "MailMonitor::shell", "program detail");
        });
        log(&temp, LevelFilter::OFF, str::to_owned, || error!("switched off"));
        let text = read_all(&temp);
        assert!(text.contains("[VRB]") && text.contains("own trace") && text.contains("library warning"), "{text}");
        assert!(text.contains("program detail"));
        assert!(!text.contains("library detail") && !text.contains("switched off"), "{text}");
    }

    #[test]
    fn files_roll_by_day_and_size_and_old_ones_are_deleted() {
        let temp = tempfile::tempdir().unwrap();
        let directory = temp.path().to_owned();
        for other in ["notes.txt", "mailmonitor-old.log", "mailmonitor-20200101.log"] {
            fs::write(directory.join(other), "x").unwrap();
        }
        let day = |d| NaiveDate::from_ymd_opt(2026, 3, d).unwrap();
        let now = Utc::now();
        let mut files = RollingFile::new(directory.clone(), 10, 3);
        for _ in 0..3 {
            files.write_on(day(1), now, "12345\n");
        }
        // Full after two lines; the third one goes to the next file.
        assert_eq!(fs::read_to_string(directory.join("mailmonitor-20260301.log")).unwrap().len(), 12);
        assert_eq!(fs::read_to_string(directory.join("mailmonitor-20260301_001.log")).unwrap(), "12345\n");

        // A new process continues the last file.
        drop(files);
        let mut files = RollingFile::new(directory.clone(), 10, 3);
        files.write_on(day(1), now, "abc\n");
        assert_eq!(fs::read_to_string(directory.join("mailmonitor-20260301_001.log")).unwrap(), "12345\nabc\n");
        files.write_on(day(2), now, "next\n");

        let mut names: Vec<_> =
            fs::read_dir(&directory).unwrap().map(|e| e.unwrap().file_name().into_string().unwrap()).collect();
        names.sort();
        let expected = [
            "mailmonitor-20260301.log",
            "mailmonitor-20260301_001.log",
            "mailmonitor-20260302.log",
            "mailmonitor-old.log",
            "notes.txt",
        ];
        assert_eq!(names, expected);
    }
}
