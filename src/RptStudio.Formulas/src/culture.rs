// Text that the print writes in the machine's culture, read back by the text conversions.
//
// The print writes some values as text in the current culture: GroupName of a number group is
// "94,0" under nb-NO, and of a monthly group "januar - 2026". The engine reads numbers and dates
// only in its own invariant forms, so ToNumber stopped the print and IsDate was false. When the
// host describes a culture, the number readers (ToNumber, CDbl, IsNumeric) and the date readers
// (IsDate, CDate, DateValue and the other text-to-date conversions) also read that culture's
// forms. Text that the engine reads already keeps its reading: under de-DE "94.0" stays 94.
//
// The host describes only what differs from the invariant culture. The formula engine uses
// the same separators and date order when converting numbers and dates back to text.

use rpt_formula::{Node, NodeKind, RefKind, Value, VarScope, ast::VarKind, parse_date_literal};
use serde::Deserialize;

pub(super) const QUERY: &str = "\u{1}culture:";
pub(super) const NUMBER: &str = "number";
pub(super) const DATE: &str = "date";

/// The current culture's forms that differ from the invariant ones, as the .NET host sends them.
/// The three number symbols come together or not at all; so do the two AM/PM designators.
#[derive(Deserialize, Default)]
pub(super) struct Culture {
    #[serde(default)]
    pub(super) decimal: Option<String>,
    #[serde(default)]
    pub(super) group: Option<String>,
    #[serde(default)]
    negative: Option<String>,
    /// Twelve lists, January first: each month's full, genitive and abbreviated names.
    #[serde(default)]
    months: Option<Vec<Vec<String>>>,
    #[serde(default)]
    am: Option<String>,
    #[serde(default)]
    pm: Option<String>,
    #[serde(default, rename = "shortDate")]
    pub(super) short_date: Option<String>,
    #[serde(default)]
    pub(super) time: Option<String>,
}

const ENGLISH_MONTHS: [&str; 12] = [
    "January",
    "February",
    "March",
    "April",
    "May",
    "June",
    "July",
    "August",
    "September",
    "October",
    "November",
    "December",
];

// The VM passes the evaluated operand to the host through the same scoped variable write as a range
// query, and the following reference returns it as the reader should see it.
pub(super) fn wrap(argument: Node, reader: &str) -> Node {
    let span = argument.span;
    Node::new(
        NodeKind::Seq(vec![
            Node::new(
                NodeKind::Declare {
                    scope: VarScope::Global,
                    kind: VarKind::Number,
                    array: false,
                    names: vec![super::ranges::ARGUMENT.into()],
                    init: Some(Box::new(argument)),
                },
                span,
            ),
            Node::new(
                NodeKind::Reference {
                    kind: RefKind::Field,
                    name: format!("{QUERY}{reader}"),
                },
                span,
            ),
        ]),
        span,
    )
}

/// The value a number or date reader gets: text in the culture's form, in the form the engine
/// reads; anything else unchanged, so the reader keeps its own answer and its own error.
pub(super) fn read(culture: Option<&Culture>, reader: &str, value: Value) -> Value {
    let Value::Str(text) = &value else {
        return value;
    };
    let normalized = if reader == NUMBER {
        culture.and_then(|c| number(c, text))
    } else {
        short_date(culture, text).or_else(|| culture.and_then(|c| date(c, text)))
    };
    normalized.map_or(value, Value::Str)
}

fn digits(text: &str) -> &str {
    &text[..text
        .find(|c: char| !c.is_ascii_digit())
        .unwrap_or(text.len())]
}

// .NET accepts a space where the culture separates groups with a no-break space (nb-NO, sv-SE and
// fi-FI write U+00A0, fr-FR U+202F), and "-" where its minus sign is U+2212.
fn group_separators(group: &str) -> Vec<&str> {
    if matches!(group, "\u{a0}" | "\u{202f}") {
        vec!["\u{a0}", "\u{202f}", " "]
    } else {
        vec![group]
    }
}

fn sign<'t>(text: &'t str, negative: &str) -> (&'static str, &'t str) {
    if let Some(rest) = text.strip_prefix(negative).filter(|_| !negative.is_empty()) {
        ("-", rest)
    } else if let Some(rest) = text.strip_prefix('-') {
        ("-", rest)
    } else if let Some(rest) = text.strip_prefix('+') {
        ("", rest)
    } else {
        ("", text)
    }
}

/// "94,0", "1 234,5" (no-break space) or "−5" in the culture's form, written as "94.0", "1234.5"
/// and "-5". None when the engine reads the text already or it is not a number in this culture.
fn number(culture: &Culture, text: &str) -> Option<String> {
    let (Some(decimal), Some(group), Some(negative)) = (
        culture.decimal.as_deref(),
        culture.group.as_deref(),
        culture.negative.as_deref(),
    ) else {
        return None;
    };
    let text = text.trim();
    if decimal.is_empty() || decimal == group || text.parse::<f64>().is_ok() {
        return None;
    }
    let groups = group_separators(group);
    let (minus, mut rest) = sign(text, negative);
    let mut whole = String::new();
    loop {
        let run = digits(rest);
        if run.is_empty() {
            break;
        }
        whole.push_str(run);
        rest = &rest[run.len()..];
        // A group separator belongs to the number only between two digits.
        match groups
            .iter()
            .find_map(|separator| rest.strip_prefix(separator))
            .filter(|after| after.starts_with(|c: char| c.is_ascii_digit()))
        {
            Some(after) => rest = after,
            None => break,
        }
    }
    let mut fraction = "";
    if let Some(after) = rest.strip_prefix(decimal) {
        fraction = digits(after);
        rest = &after[fraction.len()..];
    }
    if whole.is_empty() && fraction.is_empty() {
        return None;
    }
    let mut exponent = String::new();
    if let Some(after) = rest.strip_prefix(['e', 'E']) {
        let (exponent_sign, after) = sign(after, negative);
        let power = digits(after);
        if power.is_empty() {
            return None;
        }
        exponent = format!("e{exponent_sign}{power}");
        rest = &after[power.len()..];
    }
    if !rest.is_empty() {
        return None;
    }
    let whole = if whole.is_empty() { "0" } else { &whole };
    let mut written = format!("{minus}{whole}");
    if !fraction.is_empty() {
        written.push('.');
        written.push_str(fraction);
    }
    written.push_str(&exponent);
    written.parse::<f64>().is_ok().then_some(written)
}

// The English month whose name, in any of the culture's forms, is this word.
fn month(culture: &Culture, word: &str) -> Option<&'static str> {
    let word = word.to_lowercase();
    culture
        .months
        .as_ref()?
        .iter()
        .zip(ENGLISH_MONTHS)
        .find_map(|(names, english)| {
            names
                .iter()
                .any(|name| !name.is_empty() && name.to_lowercase() == word)
                .then_some(english)
        })
}

// Prefer the machine's order for its own short date (05/03/2026 in en-GB means 5 March).
// Periods also use that order. Leave other separators, ISO dates and valid fallback forms
// such as 12/25/2026 to the original reader.
fn short_date(culture: Option<&Culture>, text: &str) -> Option<String> {
    use rpt_formula::eval::Date;
    let text = text.trim();
    let (day_text, clock) = text.split_once(char::is_whitespace).unwrap_or((text, ""));
    let picture = culture
        .and_then(|c| c.short_date.as_deref())
        .unwrap_or("M/d/yyyy");
    let separator = day_text.chars().find(|c| !c.is_ascii_digit())?;
    if separator != '.'
        && !(matches!(separator, '/' | '-')
            && picture.starts_with('d')
            && picture.contains(separator))
    {
        return None;
    }
    let (first, rest) = day_text.split_once(separator)?;
    let (second, year) = rest.split_once(separator)?;
    if !(1..=2).contains(&first.len())
        || !(1..=2).contains(&second.len())
        || year.len() != 4
        || ![first, second, year]
            .iter()
            .all(|s| s.bytes().all(|b| b.is_ascii_digit()))
    {
        return None;
    }
    let (day, month) = if picture.starts_with('d') {
        (first, second)
    } else {
        (second, first)
    };
    let (y, m, d) = (year.parse().ok()?, month.parse().ok()?, day.parse().ok()?);
    if y == 0 || !(1..=12).contains(&m) || !(1..=31).contains(&d) {
        return None;
    }
    let day = Date::new(y, m, d);
    if Date::from_days(day.to_days()) != day {
        return None;
    }
    let mut written = format!("{year}-{m:02}-{d:02}");
    if !clock.is_empty() {
        // The literal parser also accepts multiple clocks or out-of-range parts.
        // A timestamp written by the machine has one real time of day.
        let local = culture.and_then(|c| date(c, clock));
        let clock = local.as_deref().unwrap_or(clock).trim();
        let Value::Time(t) = parse_date_literal(clock).ok()? else {
            return None;
        };
        if t.hour > 23
            || t.minute > 59
            || t.second > 59
            || clock.split_whitespace().filter(|s| s.contains(':')).count() != 1
        {
            return None;
        }
        written.push(' ');
        written.push_str(clock);
    }
    Some(written)
}

/// "januar 1, 2026", "März 1, 2026" or "2026-01-02 9:00p.m." with the month in English and the
/// designator "AM" or "PM", as the engine reads them. None when the engine reads the text already or
/// still cannot read it.
fn date(culture: &Culture, text: &str) -> Option<String> {
    if parse_date_literal(text).is_ok() {
        return None;
    }
    let mut text = text.trim_end().to_owned();
    if let (Some(am), Some(pm)) = (culture.am.as_deref(), culture.pm.as_deref()) {
        // The engine reads a designator only at the end of the text, attached or after a space.
        let lower = text.to_lowercase();
        for (designator, english) in [(am, "AM"), (pm, "PM")] {
            let designator = designator.to_lowercase();
            if !designator.is_empty() && lower.ends_with(&designator) {
                let cut = text.len() - designator.len();
                if lower.len() == text.len() && text.is_char_boundary(cut) {
                    text.truncate(cut);
                    text.push_str(english);
                }
                break;
            }
        }
    }
    let mut written = String::with_capacity(text.len());
    let mut rest = text.as_str();
    while let Some(c) = rest.chars().next() {
        if !c.is_alphabetic() {
            written.push(c);
            rest = &rest[c.len_utf8()..];
            continue;
        }
        let end = rest
            .find(|c: char| !c.is_alphabetic())
            .unwrap_or(rest.len());
        let word = &rest[..end];
        // An abbreviation can end in a period ("jan.", "févr."): read it with its period first.
        let dotted = rest[end..].starts_with('.');
        if let Some(english) = dotted.then(|| month(culture, &rest[..=end])).flatten() {
            written.push_str(english);
            rest = &rest[end + 1..];
        } else {
            written.push_str(month(culture, word).unwrap_or(word));
            rest = &rest[end..];
        }
    }
    parse_date_literal(&written).is_ok().then_some(written)
}

#[cfg(test)]
mod tests {
    use super::{Culture, date, number, short_date};

    #[test]
    fn periods_follow_the_calendar_order_and_require_a_real_date() {
        assert_eq!(
            short_date(None, "05.03.2026").as_deref(),
            Some("2026-05-03")
        );
        let day_first = Some(&norwegian());
        assert_eq!(
            short_date(day_first, "05.03.2026").as_deref(),
            Some("2026-03-05")
        );
        assert_eq!(
            short_date(day_first, "29.2.2024").as_deref(),
            Some("2024-02-29")
        );
        for invalid in [
            "29.2.2026",
            "31.04.2026",
            "1.13.2026",
            "0.3.2026",
            "1.234.567",
            "1.1.0000",
        ] {
            assert_eq!(short_date(day_first, invalid), None, "{invalid}");
        }
    }

    #[test]
    fn short_dates_keep_their_clocks_and_other_dates_keep_their_reading() {
        let mut culture = norwegian();
        assert_eq!(
            short_date(Some(&culture), "05.03.2026 9:04p.m.").as_deref(),
            Some("2026-03-05 9:04PM")
        );
        assert_eq!(short_date(Some(&culture), "05/03/2026"), None);
        culture.short_date = Some("dd-MM-yyyy".into());
        assert_eq!(
            short_date(Some(&culture), "05-03-2026 13:00").as_deref(),
            Some("2026-03-05 13:00")
        );
        assert_eq!(short_date(Some(&culture), "2026-03-05 13:00"), None);
        assert_eq!(short_date(Some(&culture), "12-25-2026"), None);
    }

    fn norwegian() -> Culture {
        let names = [
            ["januar", "jan", "jan."],
            ["februar", "feb", "feb."],
            ["mars", "mar", "mars"],
            ["april", "apr", "apr."],
            ["mai", "mai", "mai"],
            ["juni", "jun", "juni"],
            ["juli", "jul", "juli"],
            ["august", "aug", "aug."],
            ["september", "sep", "sep."],
            ["oktober", "okt", "okt."],
            ["november", "nov", "nov."],
            ["desember", "des", "des."],
        ];
        Culture {
            decimal: Some(",".into()),
            group: Some("\u{a0}".into()),
            negative: Some("\u{2212}".into()),
            months: Some(
                names
                    .iter()
                    .map(|month| month.iter().map(|name| (*name).to_owned()).collect())
                    .collect(),
            ),
            am: Some("a.m.".into()),
            pm: Some("p.m.".into()),
            short_date: Some("dd.MM.yyyy".into()),
            time: Some("HH:mm:ss".into()),
        }
    }

    fn german() -> Culture {
        let names = [
            "Januar",
            "Februar",
            "März",
            "April",
            "Mai",
            "Juni",
            "Juli",
            "August",
            "September",
            "Oktober",
            "November",
            "Dezember",
        ];
        Culture {
            decimal: Some(",".into()),
            group: Some(".".into()),
            negative: Some("-".into()),
            months: Some(names.iter().map(|name| vec![(*name).to_owned()]).collect()),
            am: None,
            pm: None,
            short_date: Some("dd.MM.yyyy".into()),
            time: Some("HH:mm:ss".into()),
        }
    }

    #[test]
    fn norwegian_numbers_read_as_the_engine_writes_them() {
        let culture = norwegian();
        for (text, expected) in [
            ("94,0", "94.0"),
            ("1\u{a0}234,5", "1234.5"),
            ("1 234,5", "1234.5"),
            ("1\u{202f}234\u{a0}567", "1234567"),
            ("\u{2212}1\u{a0}234,5", "-1234.5"),
            ("-94,25", "-94.25"),
            (" 85,0 ", "85.0"),
            (",5", "0.5"),
            ("1,5E+20", "1.5e20"),
            ("1,5E\u{2212}3", "1.5e-3"),
        ] {
            assert_eq!(number(&culture, text).as_deref(), Some(expected), "{text}");
        }
    }

    #[test]
    fn text_the_engine_reads_or_no_culture_reads_stays_as_it_is() {
        let culture = norwegian();
        for text in [
            "94.0", "94", "-5", "1e3", "abc", "", ",", "1\u{a0}", "\u{a0}1", "1,2,3", "94,0kr",
        ] {
            assert_eq!(number(&culture, text), None, "{text}");
        }
        let german = german();
        assert_eq!(number(&german, "94.0"), None);
        assert_eq!(number(&german, "1.234,5").as_deref(), Some("1234.5"));
        assert_eq!(number(&Culture::default(), "94,0"), None);
    }

    #[test]
    fn culture_month_names_and_designators_read_as_english() {
        let culture = norwegian();
        for (text, expected) in [
            ("januar 1, 2026", "January 1, 2026"),
            ("Januar 1, 2026", "January 1, 2026"),
            ("jan. 1, 2026", "January 1, 2026"),
            ("des 31, 2025", "December 31, 2025"),
            ("2026-01-02 9:00p.m.", "2026-01-02 9:00PM"),
            ("2026-01-02 9:00 A.M.", "2026-01-02 9:00 AM"),
        ] {
            assert_eq!(date(&culture, text).as_deref(), Some(expected), "{text}");
        }
        assert_eq!(
            date(&german(), "März 1, 2026").as_deref(),
            Some("March 1, 2026")
        );
        for text in ["January 1, 2026", "1/2/2026", "januar - 2026", "mandag", ""] {
            assert_eq!(date(&culture, text), None, "{text}");
        }
        assert_eq!(date(&Culture::default(), "januar 1, 2026"), None);
    }
}
