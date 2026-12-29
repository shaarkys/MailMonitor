//! String operations that must give the same result as the .NET version (UTF-16 lengths, invariant lower case).
pub(crate) use mailmonitor_security::text::truncate_utf16;

/// `ToLowerInvariant`: one character maps to one character, independent of its context.
pub(crate) fn to_lower_invariant(text: &str) -> String {
    text.chars()
        .map(|c| {
            let mut lower = c.to_lowercase();
            match (lower.next(), lower.next()) {
                (Some(l), None) => l,
                _ => c,
            }
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn matches_dotnet() {
        // Values taken from the .NET version, see tests/fixtures.
        assert_eq!(to_lower_invariant("ŽLUŤOUČKÝ KŮŇ ΟΔΟΣ İ ẞ"), "žluťoučký kůň οδοσ İ ß");
        assert_eq!(truncate_utf16("ab", 2), "ab");
        assert_eq!(truncate_utf16("a😀b", 2), "a");
        assert_eq!(truncate_utf16("a😀b", 3), "a😀");
    }
}
