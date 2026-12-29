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

    /// `d`, `[d.]hh:mm` or `[d.]hh:mm:ss[.fffffff]`; negative values give `None`.
    pub fn parse(text: &str) -> Option<Duration> {
        let number = |t: &str| {
            (!t.is_empty() && t.len() <= 8 && t.bytes().all(|b| b.is_ascii_digit())).then(|| t.parse::<u64>().ok()).flatten()
        };
        let parts: Vec<&str> = text.split(':').collect();
        let (first, m, s) = match parts[..] {
            [days] => return number(days).map(|d| Duration::from_secs(d * 86400)),
            [first, m] => (first, m, "00"),
            [first, m, s] => (first, m, s),
            _ => return None,
        };
        let (days, h) = first.split_once('.').unwrap_or(("0", first));
        let (s, fraction) = match s.split_once('.') {
            Some((_, "")) => return None,
            Some(split) => split,
            None => (s, ""),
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
        let text = String::deserialize(d)?;
        // .NET loads a negative interval; it is raised to the minimum when used, so zero stands for it.
        let (negative, text) = text.strip_prefix('-').map_or((false, text.as_str()), |t| (true, t));
        parse(text).map(|v| if negative { Duration::ZERO } else { v }).ok_or_else(|| D::Error::custom("invalid time span"))
    }
}

/// .NET `TimeOnly`: `HH:mm:ss[.fffffff]`; reading also accepts `H:m`.
pub mod time_only {
    use chrono::{NaiveTime, Timelike};
    use serde::{Deserialize, Deserializer, Serializer, de::Error};

    pub fn serialize<S: Serializer>(value: &Option<NaiveTime>, s: S) -> Result<S::Ok, S::Error> {
        match value {
            Some(t) => {
                let ticks = t.nanosecond() % 1_000_000_000 / 100;
                let fraction = if ticks > 0 { format!(".{ticks:07}") } else { String::new() };
                s.serialize_str(&format!("{:02}:{:02}:{:02}{fraction}", t.hour(), t.minute(), t.second()))
            }
            None => s.serialize_none(),
        }
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(d: D) -> Result<Option<NaiveTime>, D::Error> {
        let Some(text) = Option::<String>::deserialize(d)? else {
            return Ok(None);
        };
        text.contains(':')
            .then(|| super::timespan::parse(&text))
            .flatten()
            .and_then(|t| NaiveTime::from_num_seconds_from_midnight_opt(u32::try_from(t.as_secs()).ok()?, t.subsec_nanos()))
            .map(Some)
            .ok_or_else(|| D::Error::custom("invalid time"))
    }
}

/// .NET `DateTimeOffset?`: written as `yyyy-MM-ddTHH:mm:ss[.fffffff]+00:00`. A value without an offset is local time.
pub mod date_time_offset {
    use chrono::{DateTime, Local, NaiveDate, NaiveDateTime, NaiveTime, TimeDelta, Timelike, Utc};
    use serde::{Deserialize, Deserializer, Serializer, de::Error};

    pub fn format(value: &DateTime<Utc>) -> String {
        let ticks = value.nanosecond() % 1_000_000_000 / 100;
        let fraction = if ticks > 0 { format!(".{}", format!("{ticks:07}").trim_end_matches('0')) } else { String::new() };
        format!("{}{fraction}+00:00", value.format("%Y-%m-%dT%H:%M:%S"))
    }

    pub fn parse(text: &str) -> Option<DateTime<Utc>> {
        let shape = |t: &str, pattern: &str| {
            t.len() == pattern.len()
                && t.bytes().zip(pattern.bytes()).all(|(c, p)| if p == b'0' { c.is_ascii_digit() } else { c == p })
        };
        let local = |t: NaiveDateTime| t.and_local_timezone(Local).earliest().map(|t| t.with_timezone(&Utc));
        let (date, time) = text.split_once('T').map_or((text, None), |(d, t)| (d, Some(t)));
        if !shape(date, "0000-00-00") {
            return None;
        }
        let date = NaiveDate::parse_from_str(date, "%Y-%m-%d").ok()?;
        let Some(time) = time else {
            return local(date.and_time(NaiveTime::MIN));
        };
        let (clock, offset) = match time.find(['Z', '+', '-']) {
            Some(i) => (&time[..i], Some(&time[i..])),
            None => (time, None),
        };
        let (whole, fraction) = clock.split_once('.').map_or((clock, None), |(w, f)| (w, Some(f)));
        let mut clock = match whole {
            w if shape(w, "00:00:00") => NaiveTime::parse_from_str(w, "%H:%M:%S").ok().filter(|_| !w.ends_with("60"))?,
            w if fraction.is_none() && shape(w, "00:00") => NaiveTime::parse_from_str(w, "%H:%M").ok()?,
            _ => return None,
        };
        if let Some(f) = fraction {
            if f.is_empty() || f.len() > 16 || !f.bytes().all(|b| b.is_ascii_digit()) {
                return None;
            }
            clock = clock.with_nanosecond(format!("{f:0<7}")[..7].parse::<u32>().ok()? * 100)?;
        }
        let time = date.and_time(clock);
        match offset {
            None => local(time),
            Some("Z") => Some(time.and_utc()),
            Some(offset) => {
                let digits = &offset[1..];
                let minutes = match digits {
                    d if shape(d, "00") => d.parse::<i64>().ok()? * 60,
                    d if shape(d, "00:00") => {
                        d[..2].parse::<i64>().ok()? * 60 + d[3..].parse::<i64>().ok().filter(|m| *m < 60)?
                    }
                    _ => return None,
                };
                let minutes = if offset.starts_with('-') { -minutes } else { minutes };
                (minutes.abs() <= 14 * 60)
                    .then(|| time.checked_sub_signed(TimeDelta::minutes(minutes)))
                    .flatten()
                    .map(|t| t.and_utc())
            }
        }
    }

    pub fn serialize<S: Serializer>(value: &Option<DateTime<Utc>>, s: S) -> Result<S::Ok, S::Error> {
        match value {
            Some(t) => s.serialize_str(&format(t)),
            None => s.serialize_none(),
        }
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(d: D) -> Result<Option<DateTime<Utc>>, D::Error> {
        match Option::<String>::deserialize(d)? {
            Some(text) => parse(&text).map(Some).ok_or_else(|| D::Error::custom("invalid date")),
            None => Ok(None),
        }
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
        // The short forms System.Text.Json reads too.
        assert_eq!(parse("5"), Some(Duration::from_secs(5 * 86400)));
        assert_eq!(parse("0:5"), Some(Duration::from_secs(300)));
        assert_eq!(parse("1.02:03"), Some(Duration::from_secs(93780)));
        for bad in ["", " 5", "24:00:00", "25:00:00", "00:00:00.", "-00:05:00", "00:60:00", "a:b:c", "00:00:00.12345678"] {
            assert_eq!(parse(bad), None, "{bad}");
        }
    }

    #[test]
    fn date_time_offset_matches_dotnet() {
        use super::date_time_offset::{format, parse};
        for (text, written) in [
            ("2026-12-09T10:00:00.12+00:00", "2026-12-09T10:00:00.12+00:00"),
            ("2026-12-09T10:00:00Z", "2026-12-09T10:00:00+00:00"),
            ("2026-12-09T10:00:00.1234567+02:00", "2026-12-09T08:00:00.1234567+00:00"),
            ("2026-12-09T10:00-01", "2026-12-09T11:00:00+00:00"),
        ] {
            assert_eq!(parse(text).map(|t| format(&t)).as_deref(), Some(written));
        }
        // Without an offset the value is local time.
        assert!(parse("2026-12-09").is_some() && parse("2026-12-09T10:00:00").is_some());
        for bad in ["", "2026-13-09", "2026-12-9", "2026-12-09T1:00", "2026-12-09T10:00:00.", "2026-12-09T10:00:00+99:00", "x"] {
            assert!(parse(bad).is_none(), "{bad}");
        }
    }
}
