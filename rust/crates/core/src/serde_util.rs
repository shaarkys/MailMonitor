//! Serde helpers for the value formats System.Text.Json writes.

/// .NET `TimeSpan` constant format: `[-][d.]hh:mm:ss[.fffffff]`.
pub mod timespan {
    use serde::{Deserialize, Deserializer, Serializer, de::Error};
    use std::time::Duration;

    pub fn format(value: &Duration) -> String {
        let total = value.as_secs();
        let (days, h, m, s) = (total / 86400, total / 3600 % 24, total / 60 % 60, total % 60);
        let mut text = if days > 0 { format!("{days}.") } else { String::new() };
        text += &format!("{h:02}:{m:02}:{s:02}");
        let ticks = value.subsec_nanos() / 100;
        if ticks > 0 {
            text += &format!(".{ticks:07}");
        }
        text
    }

    pub fn parse(text: &str) -> Option<Duration> {
        let parts: Vec<&str> = text.split(':').collect();
        let [first, m, s] = parts[..] else {
            return None;
        };
        let (days, h) = first.split_once('.').unwrap_or(("0", first));
        let (s, fraction) = s.split_once('.').unwrap_or((s, ""));
        let number = |t: &str| {
            (!t.is_empty() && t.len() <= 8 && t.bytes().all(|b| b.is_ascii_digit())).then(|| t.parse::<u64>().ok()).flatten()
        };
        let (days, h, m, s) = (number(days)?, number(h)?, number(m)?, number(s)?);
        if h > 23 || m > 59 || s > 59 || fraction.len() > 7 {
            return None;
        }
        let ticks = if fraction.is_empty() { 0 } else { number(&format!("{fraction:0<7}"))? };
        Some(Duration::new(days * 86400 + h * 3600 + m * 60 + s, ticks as u32 * 100))
    }

    pub fn serialize<S: Serializer>(value: &Duration, s: S) -> Result<S::Ok, S::Error> {
        s.serialize_str(&format(value))
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(d: D) -> Result<Duration, D::Error> {
        parse(&String::deserialize(d)?).ok_or_else(|| D::Error::custom("invalid time span"))
    }
}

/// .NET `TimeOnly`: `HH:mm:ss[.fffffff]`; also accepts `HH:mm`.
pub mod time_only {
    use chrono::NaiveTime;
    use serde::{Deserialize, Deserializer, Serializer, de::Error};

    pub fn serialize<S: Serializer>(value: &Option<NaiveTime>, s: S) -> Result<S::Ok, S::Error> {
        match value {
            Some(t) => s.serialize_str(&t.format("%H:%M:%S").to_string()),
            None => s.serialize_none(),
        }
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(d: D) -> Result<Option<NaiveTime>, D::Error> {
        let Some(text) = Option::<String>::deserialize(d)? else {
            return Ok(None);
        };
        NaiveTime::parse_from_str(&text, "%H:%M:%S%.f")
            .or_else(|_| NaiveTime::parse_from_str(&text, "%H:%M"))
            .map(Some)
            .map_err(|_| D::Error::custom("invalid time"))
    }
}

#[cfg(test)]
mod tests {
    use super::timespan::{format, parse};
    use std::time::Duration;

    #[test]
    fn timespan_matches_dotnet() {
        assert_eq!(format(&Duration::from_secs(300)), "00:05:00");
        assert_eq!(format(&Duration::from_secs(90061)), "1.01:01:01");
        assert_eq!(parse("00:05:00"), Some(Duration::from_secs(300)));
        assert_eq!(parse("1.01:01:01.5"), Some(Duration::from_millis(90_061_500)));
        for bad in ["", "5", "25:00:00", "-00:05:00", "00:60:00", "a:b:c", "00:00:00.12345678"] {
            assert_eq!(parse(bad), None, "{bad}");
        }
    }
}
