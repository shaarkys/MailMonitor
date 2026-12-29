//! Command-line switches.

/// Starts hidden in the tray; also part of the autostart command.
pub const MINIMIZED_ARGUMENT: &str = "--minimized";
const LOG_LEVEL_PREFIX: &str = "--log-level=";

/// The level names of the .NET version, so that existing shortcuts keep working.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord)]
pub enum LogLevel {
    Trace,
    Debug,
    #[default]
    Information,
    Warning,
    Error,
    Critical,
}

impl LogLevel {
    const ALL: [(&str, Self); 6] = [
        ("Trace", Self::Trace),
        ("Debug", Self::Debug),
        ("Information", Self::Information),
        ("Warning", Self::Warning),
        ("Error", Self::Error),
        ("Critical", Self::Critical),
    ];

    /// A name in any case, or its number (0 to 5).
    fn parse(text: &str) -> Option<Self> {
        Self::ALL
            .iter()
            .enumerate()
            .find(|(number, (name, _))| name.eq_ignore_ascii_case(text) || text == number.to_string())
            .map(|(_, (_, level))| *level)
    }

    /// `tracing` has no level above error.
    pub fn as_tracing(self) -> tracing::Level {
        match self {
            Self::Trace => tracing::Level::TRACE,
            Self::Debug => tracing::Level::DEBUG,
            Self::Information => tracing::Level::INFO,
            Self::Warning => tracing::Level::WARN,
            Self::Error | Self::Critical => tracing::Level::ERROR,
        }
    }
}

/// `--demo` seeds demo accounts when none exist, `--minimized` starts hidden (in the tray when available) and
/// `--log-level=<Trace|Debug|Information|Warning|Error|Critical>` changes the file log level. Unknown arguments are ignored.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct StartupOptions {
    pub demo: bool,
    pub start_minimized: bool,
    pub log_level: LogLevel,
    pub ignored_argument_count: usize,
}

impl StartupOptions {
    /// `args` without the program name.
    pub fn parse<S: AsRef<str>>(args: impl IntoIterator<Item = S>) -> Self {
        let mut options = Self::default();
        for raw in args {
            let arg = raw.as_ref().trim();
            if arg.eq_ignore_ascii_case("--demo") {
                options.demo = true;
            } else if arg.eq_ignore_ascii_case(MINIMIZED_ARGUMENT) {
                options.start_minimized = true;
            } else if let Some(level) = arg
                .get(..LOG_LEVEL_PREFIX.len())
                .filter(|prefix| prefix.eq_ignore_ascii_case(LOG_LEVEL_PREFIX))
                .and_then(|prefix| LogLevel::parse(&arg[prefix.len()..]))
            {
                options.log_level = level;
            } else {
                options.ignored_argument_count += 1;
            }
        }
        options
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn known_switches_are_parsed() {
        let options = StartupOptions::parse(["--demo", "--MINIMIZED", "--log-level=debug", "--unknown", "--log-level=nonsense"]);
        assert!(options.demo);
        assert!(options.start_minimized);
        assert_eq!(LogLevel::Debug, options.log_level);
        assert_eq!(2, options.ignored_argument_count);
    }

    #[test]
    fn the_default_is_a_normal_start() {
        let options = StartupOptions::parse([""; 0]);
        assert!(!options.demo);
        assert!(!options.start_minimized);
        assert_eq!(LogLevel::Information, options.log_level);
    }

    #[test]
    fn non_ascii_arguments_are_only_ignored() {
        assert_eq!(2, StartupOptions::parse(["--log-leveč=1", "příliš"]).ignored_argument_count);
    }
}
