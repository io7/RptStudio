//! Type-conversion builtins (`Val`/`ToNumber`/`ToText`/`CCur`/`CBool`) and the `IsNumeric` predicate.

use super::{arg, bad_arg, mismatch};
use crate::eval::{EvalContext, EvalError, Value};
use rpt_format_value::{
    CurrencyFormat, CurrencyPosition, NumberFormat, format_number, format_picture,
    parse_number_picture,
};
use std::borrow::Cow;

/// SP40's message for a decimal-places argument that is negative, above 10 or fractional.
const DECIMAL_PLACES: &str = "The number of decimal places is too large or not an integer.";
/// SP40's message for a separator that is not a string, or a decimal-places argument that is
/// neither a number nor a picture string (`ToText(1234.5, True)`).
const STRING_REQUIRED: &str = "A string is required here.";
/// SP40's message for a numeric picture string without a digit placeholder (`""`, `"x"`).
const BAD_PICTURE: &str = "Bad number format string.";
/// The most decimal places SP40 accepts: `ToText(12.125, 10)` prints, `ToText(12.125, 11)` fails.
const MAX_DECIMALS: f64 = 10.0;

/// The conversion-family builtins. Wrapped by [`super::Builtin::Conversion`] in the dispatch table.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum ConversionFn {
    Val,
    IsNumeric,
    ToNumber,
    CCur,
    CBool,
    ToText,
}

/// Handle a conversion builtin (routed here from [`super::call`]).
pub(super) fn call(
    b: ConversionFn,
    name: &str,
    args: &[Value],
    ctx: &dyn EvalContext,
) -> Result<Value, EvalError> {
    use ConversionFn as B;
    match b {
        B::Val => {
            // Leading-prefix numeric parse (VB `Val`): longest numeric prefix, 0 if none.
            let s = super::str_arg(name, args, 0)?;
            let t = s.trim_start();
            let mut end = 0;
            for (i, c) in t.char_indices() {
                if c.is_ascii_digit()
                    || (c == '.' && !t[..i].contains('.'))
                    || ((c == '-' || c == '+') && i == 0)
                {
                    end = i + c.len_utf8();
                } else {
                    break;
                }
            }
            Ok(Value::Number(t[..end].parse().unwrap_or(0.0)))
        }
        B::IsNumeric => Ok(Value::Bool(match arg(name, args, 0)? {
            Value::Number(_) | Value::Currency(_) => true,
            Value::Str(s) => s.trim().parse::<f64>().is_ok(),
            _ => false,
        })),
        B::ToNumber => match arg(name, args, 0)? {
            Value::Number(n) | Value::Currency(n) => Ok(Value::Number(*n)),
            Value::Bool(b) => Ok(Value::Number(f64::from(*b))),
            Value::Str(s) => match s.trim().parse::<f64>() {
                Ok(n) => Ok(Value::Number(n)),
                Err(_) => Err(bad_arg(name, "string is not numeric")),
            },
            v => Err(mismatch(name, v)),
        },
        B::CCur => {
            let v = arg(name, args, 0)?;
            match v.as_number() {
                Some(n) => Ok(Value::Currency(n)),
                None => match v {
                    Value::Str(s) => {
                        match s.trim().trim_start_matches('$').replace(',', "").parse() {
                            Ok(n) => Ok(Value::Currency(n)),
                            Err(_) => Err(bad_arg(name, "string is not numeric")),
                        }
                    }
                    v => Err(mismatch(name, v)),
                },
            }
        }
        B::CBool => match arg(name, args, 0)? {
            Value::Bool(b) => Ok(Value::Bool(*b)),
            v => match v.as_number() {
                Some(n) => Ok(Value::Bool(n != 0.0)),
                None => Err(mismatch(name, v)),
            },
        },
        B::ToText => to_text(name, args, ctx),
    }
}

/// A separator argument of the numeric-decimals form. An omitted (or null) separator is the
/// shared formatter's default; a string is used verbatim, so `""` drops the separator and a
/// multi-character string (`"ab"`, `"01"`, any Unicode) is inserted whole. SP40 prints
/// `ToText(1234567.5, 2, "")` as `1234567.50` and `ToText(1234567.5, 2, "ab")` as
/// `1ab234ab567.50`.
fn separator<'a>(
    arg: Option<&'a Value>,
    default: char,
    local: Option<&'a str>,
) -> Result<Cow<'a, str>, EvalError> {
    match arg {
        None | Some(Value::Null) => {
            Ok(local.map_or_else(|| Cow::Owned(default.to_string()), Cow::Borrowed))
        }
        Some(Value::Str(s)) => Ok(Cow::Borrowed(s.as_str())),
        Some(_) => Err(EvalError::Formula(STRING_REQUIRED.into())),
    }
}

/// The decimal-places argument of the numeric-decimals form: an integer 0 through 10, or the
/// shared formatter's default when omitted (or null). SP40 rejects `-1`, `1.5` and `11` with
/// [`DECIMAL_PLACES`]; the host reports a constant argument when the formula is checked, and
/// this check covers a variable one while printing.
fn decimal_places(arg: Option<&Value>, default: u32) -> Result<usize, EvalError> {
    let places = match arg {
        None | Some(Value::Null) => return Ok(default as usize),
        Some(Value::Number(n)) => *n,
        Some(_) => return Err(EvalError::Formula(STRING_REQUIRED.into())),
    };
    if places.fract() == 0.0 && (0.0..=MAX_DECIMALS).contains(&places) {
        Ok(places as usize)
    } else {
        Err(EvalError::Formula(DECIMAL_PLACES.into()))
    }
}

/// `value` rounded half away from zero to `decimals` places and written with `group` between
/// thousands and `point` before the fraction. Returns whether the shown value is negative, and
/// its unsigned text; `None` for a non-finite value.
///
/// The rounding works on the decimal digits of the number as written, not on its binary
/// expansion: SP40 prints `ToText(1.005, 2)` as `1.01`, although the nearest double is
/// 1.00499999999999989…, and multiplying by 100 in floating point gives 100.49999999999999.
/// The digits are the shortest decimal that reads back as the same double. SP40 keeps up to
/// fifteen significant digits and uses a scientific exponent from 10^17. A value that rounds
/// to zero has no sign.
fn numeric_display(
    value: f64,
    decimals: usize,
    group: &str,
    point: &str,
) -> Option<(bool, String)> {
    if value.is_nan() {
        return None;
    }
    // SP40 scales a number by at least 100 before printing it. Its Windows
    // formatter displays an overflowing magnitude with the legacy #INF spelling.
    if !(value.abs() * 10_f64.powi(decimals.max(2) as i32)).is_finite() {
        let mut text = String::from("1");
        if decimals > 0 {
            text.push_str(point);
            match decimals {
                1 => text.push('$'),
                2 => text.push_str("#J"),
                3 => text.push_str("#IO"),
                _ => {
                    text.push_str("#INF");
                    text.push_str(&"0".repeat(decimals - 4));
                }
            }
        }
        text.push_str("e+000");
        return Some((value.is_sign_negative(), text));
    }
    let scientific = format!("{:e}", value.abs());
    let (mantissa, exponent) = scientific.split_once('e')?;
    let mut exponent: i64 = exponent.parse().ok()?;
    // SP40 also prints the representable value immediately below 10^17 exponentially.
    // The next value down still rounds to a fixed "100,000,000,000,000,000.00".
    let exponential = value.abs() >= 1e17_f64.next_down();
    let mut digits: Vec<u8> = mantissa.bytes().filter(u8::is_ascii_digit).collect();
    if !exponential && exponent >= 15 {
        // SP40 reduces a large fixed number stored in hundredths to 15 significant digits.
        // For example, 9,999,999,999,999,994 displays as 10,000,000,000,000,000.
        let magnitude = 10_f64.powi(-(exponent as i32 + 2));
        let significant = (value.abs() * 100.0 * magnitude * 1e14).round() as u64;
        digits = significant.to_string().into_bytes();
        if digits.len() > 15 {
            exponent += 1;
        }
    }
    // The mantissa has one digit before its point, so the value has `1 + exponent` integer
    // digits. A value below 1 gets one leading zero as its integer part.
    let mut whole = if exponential { 1 } else { 1 + exponent };
    if whole < 1 {
        let mut padded = vec![b'0'; usize::try_from(1 - whole).ok()?];
        padded.append(&mut digits);
        digits = padded;
        whole = 1;
    }
    let mut whole = usize::try_from(whole).ok()?;
    // SP40 writes at most 15 significant digits, then pads to the requested scale.
    // Round once at the earlier cut so a value just below a half stays below it.
    let significant = digits.iter().position(|&digit| digit != b'0').unwrap_or(0);
    let kept = (whole + decimals).min(significant + 15);
    let round_up = digits.get(kept).is_some_and(|d| *d >= b'5');
    digits.resize(kept, b'0');
    if round_up {
        match digits.iter().rposition(|d| *d != b'9') {
            Some(i) => {
                digits[i] += 1;
                digits[i + 1..].fill(b'0');
            }
            None => {
                digits.fill(b'0');
                digits.insert(0, b'1');
                if exponential {
                    exponent += 1;
                } else {
                    whole += 1;
                }
            }
        }
    }
    digits.resize(whole + decimals, b'0');
    let negative = value.is_sign_negative() && digits.iter().any(|d| *d != b'0');
    let (integer, fraction) = digits.split_at(whole);
    let mut text = String::new();
    for (i, digit) in integer.iter().enumerate() {
        if i > 0 && (integer.len() - i).is_multiple_of(3) {
            text.push_str(group);
        }
        text.push(char::from(*digit));
    }
    if decimals > 0 {
        text.push_str(point);
        text.extend(fraction.iter().copied().map(char::from));
    }
    if exponential {
        text.push_str(&format!("e+{exponent:03}"));
    }
    Some((negative, text))
}

// A numeric picture consumes the two-decimal display of the value. Each comma
// groups at its own position, and unused optional slots occupy a space.
fn digit_picture(value: f64, mask: &str) -> Option<(bool, String)> {
    let (integer, fraction) = mask.split_once('.').unwrap_or((mask, ""));
    if integer.is_empty()
        || !integer.bytes().all(|c| matches!(c, b'0' | b'#' | b','))
        || !integer.bytes().any(|c| matches!(c, b'0' | b'#'))
        || !fraction.bytes().all(|c| matches!(c, b'0' | b'#'))
    {
        return None;
    }
    let (negative, text) = numeric_display(value, 2, "", ".")?;
    let (number, exponent) = text.split_once('e').unwrap_or((&text, ""));
    let (whole, cents) = number.split_once('.')?;
    let mut digits = whole.chars().rev();
    let first_required = integer.find('0');
    let mut left = Vec::new();
    for (i, c) in integer.char_indices().rev() {
        match c {
            ',' if exponent.is_empty()
                && (digits.clone().next().is_some() || first_required.is_some_and(|slot| slot < i)) =>
            {
                left.push(',')
            }
            ',' => {}
            '0' => left.push(digits.next().unwrap_or('0')),
            _ => left.push(digits.next().unwrap_or(' ')),
        }
    }
    left.extend(digits);
    let mut formatted: String = left.into_iter().rev().collect();
    if !fraction.is_empty() {
        formatted.push('.');
        let mut digits = cents.chars();
        for c in fraction.chars() {
            formatted.push(digits.next().unwrap_or(if c == '0' { '0' } else { ' ' }));
        }
    }
    if !exponent.is_empty() {
        formatted.truncate(formatted.trim_end().len());
        formatted.push('e');
        formatted.push_str(exponent);
    }
    Some((negative, formatted))
}

/// `ToText`/`CStr`. Forms: bare scalars; Number/Currency with either a **picture string**
/// (`ToText(x, "#,##0.00")`, via [`parse_number_picture`]) or a numeric `decimals` arg (+ optional
/// thousands/decimal separator strings); date/time with a **picture string**
/// (`ToText(d, "dd-MMM-yyyy")`, via [`format_picture`]) or, bare, the default pattern.
pub(in crate::eval) fn to_text(
    name: &str,
    args: &[Value],
    ctx: &dyn EvalContext,
) -> Result<Value, EvalError> {
    let v = args
        .first()
        .ok_or_else(|| EvalError::BadArg(format!("{name}: missing argument")))?;
    match v {
        Value::Number(_) | Value::Currency(_) => {
            let n = v.as_number().unwrap();
            let currency = matches!(v, Value::Currency(_));
            // Currency uses its own format. Number pictures use comma and point
            // as placeholders, even when the machine displays different separators.
            let local = if currency {
                None
            } else {
                ctx.number_separators()
            };
            let (negative, body) = if let Some(Value::Str(picture)) = args.get(1) {
                if args.len() != 2 {
                    return Err(EvalError::Formula("A number is required here.".into()));
                }
                if !picture.chars().any(|c| matches!(c, '0' | '#')) {
                    return Err(EvalError::Formula(BAD_PICTURE.into()));
                }
                let (negative, body) = if let Some(formatted) = digit_picture(n, picture) {
                    formatted
                } else {
                    let spec = parse_number_picture(picture).ok_or_else(|| {
                        EvalError::Unsupported(format!("ToText picture string `{picture}`"))
                    })?;
                    let rendered = format_number(n.abs(), &spec);
                    (n.is_sign_negative(), rendered)
                };
                let body = if let Some((group, point)) = local {
                    let mut output = String::with_capacity(body.len());
                    for ch in body.chars() {
                        match ch {
                            ',' => output.push_str(group),
                            '.' => output.push_str(point),
                            _ => output.push(ch),
                        }
                    }
                    output
                } else {
                    body
                };
                (negative, body)
            } else {
                let defaults = NumberFormat::default();
                let decimals = decimal_places(args.get(1), defaults.decimals)?;
                let group = separator(args.get(2), defaults.thousands_sep, local.map(|s| s.0))?;
                let point = separator(args.get(3), defaults.decimal_sep, local.map(|s| s.1))?;
                numeric_display(n, decimals, &group, &point)
                    .ok_or_else(|| bad_arg(name, "the number is not finite"))?
            };
            let amount = if currency {
                // Keep the symbol in the region selected by the currency format.
                let spec = CurrencyFormat::default();
                match spec.position {
                    CurrencyPosition::LeadingNoSpace => format!("{}{body}", spec.symbol),
                    CurrencyPosition::LeadingSpace => format!("{} {body}", spec.symbol),
                    CurrencyPosition::TrailingNoSpace => format!("{body}{}", spec.symbol),
                    CurrencyPosition::TrailingSpace => format!("{body} {}", spec.symbol),
                }
            } else {
                body
            };
            Ok(Value::Str(if currency && negative {
                format!("({amount})")
            } else if negative {
                format!("-{amount}")
            } else {
                amount
            }))
        }
        Value::Date(_) | Value::Time(_) | Value::DateTime(..) => {
            // Picture-string form: `ToText(<date/time>, "dd-MMM-yyyy")`. One pattern resolves date
            // tokens (`d`/`M`/`y`) and time tokens (`H`/`h`/`m`/`s`/`t`); a bare date/time carries
            // only its own tokens.
            if let Some(Value::Str(picture)) = args.get(1) {
                let (date, time) = match v {
                    Value::Date(d) => (Some(*d), None),
                    Value::Time(t) => (None, Some(*t)),
                    Value::DateTime(d, t) => (Some(*d), Some(*t)),
                    // The enclosing arm already narrowed `v` to exactly these three.
                    other => {
                        debug_assert!(false, "temporal arm reached with {other:?}");
                        return Err(EvalError::Internal("ToText temporal narrowing"));
                    }
                };
                return Ok(Value::Str(format_picture(date, time, picture)));
            }
            let (day, clock) = ctx.date_and_time();
            match (v, day, clock) {
                (Value::Date(d), Some(date), _) => {
                    return Ok(Value::Str(format_picture(Some(*d), None, date)));
                }
                (Value::Time(t), _, Some(time)) => {
                    return Ok(Value::Str(format_picture(None, Some(*t), time)));
                }
                (Value::DateTime(d, t), _, _) if day.is_some() || clock.is_some() => {
                    let picture = format!(
                        "{} {}",
                        day.unwrap_or("M/d/yyyy"),
                        clock.unwrap_or("h:mm:sstt")
                    );
                    return Ok(Value::Str(format_picture(Some(*d), Some(*t), &picture)));
                }
                _ => {}
            }
            // A date/time always has a default text form; if that ever stops holding, report it
            // rather than unwrapping into a panic.
            match v.to_text_default() {
                Some(s) => Ok(Value::Str(s)),
                None => Err(mismatch(name, v)),
            }
        }
        Value::Str(_) | Value::Bool(_) | Value::Null => Ok(Value::Str(
            v.to_text_default().ok_or_else(|| mismatch(name, v))?,
        )),
        v => Err(mismatch(name, v)),
    }
}

#[cfg(test)]
mod tests {
    use crate::eval::{EmptyContext, EvalError, Value, eval};
    use crate::{Syntax, parse};

    fn run(src: &str) -> Result<Value, EvalError> {
        let (ast, diags) = parse(src, Syntax::Crystal);
        assert!(diags.is_empty(), "parse diagnostics for `{src}`: {diags:?}");
        eval(&ast, &EmptyContext)
    }
    fn num(src: &str) -> f64 {
        match run(src) {
            Ok(Value::Number(n)) => n,
            other => panic!("`{src}` → {other:?}"),
        }
    }
    fn text(src: &str) -> String {
        match run(src) {
            Ok(Value::Str(s)) => s,
            other => panic!("`{src}` → {other:?}"),
        }
    }
    fn boolean(src: &str) -> bool {
        match run(src) {
            Ok(Value::Bool(b)) => b,
            other => panic!("`{src}` → {other:?}"),
        }
    }

    #[test]
    fn val_and_tonumber() {
        assert_eq!(num(r#"Val("12.5abc")"#), 12.5);
        assert_eq!(num(r#"Val("abc")"#), 0.0);
        assert_eq!(num(r#"Val("-3.2")"#), -3.2);
        assert_eq!(num(r#"ToNumber("42")"#), 42.0);
        assert_eq!(num("ToNumber(true)"), 1.0);
    }

    #[test]
    fn is_numeric_and_cbool_ccur() {
        assert!(boolean(r#"IsNumeric("3.14")"#));
        assert!(!boolean(r#"IsNumeric("pi")"#));
        assert!(boolean("IsNumeric(5)"));
        assert!(!boolean("CBool(0)"));
        assert!(boolean("CBool(5)"));
        assert!(boolean("CBool(-1)"));
        assert_eq!(run("CCur(5)"), Ok(Value::Currency(5.0)));
        assert_eq!(run(r#"CCur("$1,234.50")"#), Ok(Value::Currency(1234.5)));
        // Currency keeps full precision — the engine snaps no value, only the display format is 2dp.
        assert_eq!(run("CCur(1.23456)"), Ok(Value::Currency(1.23456)));
    }

    #[test]
    fn totext_forms() {
        assert_eq!(text("ToText(1234.5)"), "1,234.50");
        assert_eq!(text("ToText(1234.5, 0)"), "1,235");
        assert_eq!(text(r#"ToText(1234.5, 1, ".", ",")"#), "1.234,5");
        assert_eq!(text("ToText(true)"), "True");
        assert_eq!(text(r#"ToText("x")"#), "x");
        assert_eq!(text("ToText($1)"), "$1.00");
        assert_eq!(text("ToText(#1/3/2004#)"), "1/3/2004");
        assert_eq!(text("ToText(1234.5, \"#,##0.00\")"), "1,234.50");
        assert_eq!(text("ToText(12, \"###\")"), " 12");
    }

    #[test]
    fn numeric_pictures_follow_each_native_slot() {
        assert_eq!(text(r##"ToText(1234567, "#,##0.00")"##), "1234,567.00");
        assert_eq!(text(r##"CStr(12345678, "#,##0.00")"##), "12345,678.00");
        assert_eq!(text(r##"ToText(12, "#,##0.00")"##), "  12.00");
        assert_eq!(text(r##"ToText(-12, "#,##0.00")"##), "-  12.00");
        let mask = "0".repeat(140);
        assert_eq!(text(&format!("ToText(12, \"{mask}\")")), format!("{:0140}", 12));
    }

    #[test]
    fn totext_date_picture() {
        assert_eq!(
            text(r#"ToText(Date(2023,1,31), "dd-MMM-yyyy")"#),
            "31-Jan-2023"
        );
        assert_eq!(
            text(r#"ToText(Date(2023,1,31), "yyyy-MM-dd")"#),
            "2023-01-31"
        );
        assert_eq!(text(r#"ToText(Date(2023,1,31), "M/d/yyyy")"#), "1/31/2023");
        assert_eq!(text(r#"ToText(Date(2023,1,31), "dddd")"#), "Tuesday");
        // DateTime picture mixing date + time tokens (24h and 12h/AM-PM).
        assert_eq!(
            text(r#"ToText(DateTime(2023,1,31,14,5,9), "yyyy-MM-dd HH:mm:ss")"#),
            "2023-01-31 14:05:09"
        );
        assert_eq!(
            text(r#"ToText(DateTime(2023,1,31,14,5,9), "hh:mm tt")"#),
            "02:05 PM"
        );
        // Bare Time value with a time-only picture.
        assert_eq!(text(r#"ToText(Time(9,7,0), "H:mm")"#), "9:07");
        // Regression: an Unsupported sub-call used to blank the whole enclosing concatenation.
        assert_eq!(
            text(r#""As of " & ToText(Date(2023,1,31), "yyyy-MM-dd")"#),
            "As of 2023-01-31"
        );
    }

    fn formula_error(src: &str) -> String {
        match run(src) {
            Err(EvalError::Formula(message)) => message,
            other => panic!("`{src}` → {other:?}, expected a formula error"),
        }
    }

    /// Separators are strings: omitted takes the default, `""` drops it, and a multi-character,
    /// digit or Unicode string is inserted whole. Expected values are SAP Crystal Reports for VS
    /// SP40 output (sap-sp40-comparison.json), except the Unicode rows, which apply the same rule.
    #[test]
    fn totext_separators_match_sp40() {
        for name in ["ToText", "CStr"] {
            let cases = [
                ("(1234567.5, 2, \"\")", "1234567.50"),
                ("(-1234.125, 3, \"\", \",\")", "-1234,125"),
                ("(1234567.5, 2, \",\")", "1,234,567.50"),
                ("(1234567.5, 2, \"_\", \":\")", "1_234_567:50"),
                ("(1234567.5, 2, \" \")", "1 234 567.50"),
                ("(1234.56, 2, \",\", \"\")", "1,23456"),
                ("(1234.56, 2, \"\", \"\")", "123456"),
                ("(1234567.5, 2, \"ab\")", "1ab234ab567.50"),
                ("(1234.5, 2, \"_\", \"ab\")", "1_234ab50"),
                ("(1234.5, 2, \".\", \".\")", "1.234.50"),
                ("(1234567.89, 4, \"\")", "1234567.8900"),
                ("(1000, 0, \"\")", "1000"),
                ("(1234.5, 2, \"01\", \"20\")", "1012342050"),
                (
                    "(1234567.5, 2, \"\u{202f}\", \"\u{2396}\")",
                    "1\u{202f}234\u{202f}567\u{2396}50",
                ),
                ("(-9876543.25, 1, \"’’\", \"·\")", "-9’’876’’543·3"),
            ];
            for (call, expected) in cases {
                assert_eq!(text(&format!("{name}{call}")), expected, "{name}{call}");
            }
        }
    }

    /// Half away from zero on the decimal digits, so `1.005` keeps its written half; a value that
    /// rounds to zero loses its sign. Expected values are SP40 output.
    #[test]
    fn totext_rounding_matches_sp40() {
        let cases = [
            ("ToText(999)", "999.00"),
            ("ToText(1000)", "1,000.00"),
            ("ToText(1234567.895)", "1,234,567.90"),
            ("ToText(2.5, 0)", "3"),
            ("ToText(3.5, 0)", "4"),
            ("ToText(-2.5, 0)", "-3"),
            ("ToText(-3.5, 0)", "-4"),
            ("ToText(2.25, 1)", "2.3"),
            ("ToText(2.35, 1)", "2.4"),
            ("ToText(-2.25, 1)", "-2.3"),
            ("ToText(2.675, 2)", "2.68"),
            ("CStr(1.005, 2)", "1.01"),
            ("CStr(-0.004, 2)", "0.00"),
            ("ToText(999.5, 0)", "1,000"),
            ("ToText(-1234.56, 1)", "-1,234.6"),
            ("ToText(12.125, 10)", "12.1250000000"),
            ("ToText(1234.5, 0)", "1,235"),
        ];
        for (src, expected) in cases {
            assert_eq!(text(src), expected, "{src}");
        }
    }

    #[test]
    fn totext_uses_scientific_notation_above_the_native_threshold() {
        for (expression, expected) in [
            ("ToText(0.996, 2)", "1.00"),
            ("ToText(-0.0)", "0.00"),
            ("ToText(-0.4, 0)", "0"),
            ("ToText(0.000001, 2)", "0.00"),
            ("ToText(0.5, 0)", "1"),
            (r#"ToText(99999.995, 2, "")"#, "100000.00"),
            ("ToText(9007199254740992, 0)", "9,007,199,254,740,990"),
            ("ToText(9999999999999994, 2)", "10,000,000,000,000,000.00"),
            ("CStr(-9999999999999984, 2)", "-9,999,999,999,999,990.00"),
            ("ToText(1234567890123454, 2)", "1,234,567,890,123,450.00"),
            ("ToText(99999999999999968, 2)", "100,000,000,000,000,000.00"),
            ("ToText(99999999999999984, 2)", "1.00e+017"),
            ("ToText(-99999999999999984, 2)", "-1.00e+017"),
            ("ToText(100000000000000000, 1)", "1.0e+017"),
            (r#"ToText(123456789012345678, 4, "_", ":")"#, "1:2346e+017"),
            ("ToText(0.000000000001, 10)", "0.0000000000"),
            ("ToText(0.00000000005, 10)", "0.0000000001"),
        ] {
            assert_eq!(text(expression), expected, "{expression}");
        }
        for (power, expected) in [(40, "1.00e+040"), (306, "1.00e+306"), (307, "1.#Je+000")] {
            let number = format!("1{}", "0".repeat(power));
            assert_eq!(text(&format!("ToText({number}, 2)")), expected);
        }
    }

    /// The default currency format survives the new numeric path: `$` leads, the sign leads both,
    /// and a currency amount that rounds to zero has no sign either.
    #[test]
    fn totext_currency_defaults() {
        assert_eq!(text("ToText($1234.5)"), "$1,234.50");
        assert_eq!(text("CStr($1234.5)"), "$1,234.50");
        assert_eq!(text("ToText(-$1234.5)"), "($1,234.50)");
        assert_eq!(text("ToText($1.005, 2)"), "$1.01");
        assert_eq!(text("ToText(-$0.004, 2)"), "$0.00");
        assert_eq!(text("ToText($1234567.5, 0, \"\")"), "$1234568");
    }

    /// Decimal places must be an integer from 0 through 10. A variable is checked when the value
    /// is printed (SP40 reports `Local NumberVar d := -1; ToText(1234.5, d)` while printing).
    #[test]
    fn totext_decimal_places_are_checked() {
        let message = "The number of decimal places is too large or not an integer.";
        for src in [
            "ToText(1234.56, -1)",
            "ToText(12345.6, -2)",
            "ToText(1234.567, 1.5)",
            "ToText(12.125, 11)",
            "CStr(12.125, 12)",
            "Local NumberVar d := -1; ToText(1234.5, d)",
            "Local NumberVar d := 1.5; CStr(1234.5, d)",
            "ToText($5, 11)",
        ] {
            assert_eq!(formula_error(src), message, "{src}");
        }
        assert_eq!(
            text("Local NumberVar d := 3; ToText(1234.5, d)"),
            "1,234.500"
        );
        assert_eq!(text("ToText(12.125, 0)"), "12");
    }

    /// The argument types SP40 rejects: a Boolean decimal-places argument and a number where a
    /// separator string belongs; a numeric picture without a digit placeholder.
    #[test]
    fn totext_argument_and_picture_errors() {
        let string = "A string is required here.";
        assert_eq!(formula_error("ToText(1234.5, True)"), string);
        assert_eq!(formula_error("ToText(1234.5, 2, 4)"), string);
        assert_eq!(formula_error("CStr(1234.5, 2, \",\", 4)"), string);
        let picture = "Bad number format string.";
        assert_eq!(formula_error("ToText(1234.5, \"\")"), picture);
        assert_eq!(formula_error("CStr(1234.5, \"x\")"), picture);
        assert_eq!(
            formula_error("Local StringVar p := \"\"; ToText(1234.5, p)"),
            picture
        );
        assert_eq!(text("ToText(1234.5, \"0.00\")"), "1234.50");
        assert_eq!(text("CStr(1234.5, \"#,##0.00\")"), "1,234.50");
    }

    /// Text, Boolean and date/time overloads are untouched by the numeric checks.
    #[test]
    fn totext_other_overloads_unchanged() {
        assert_eq!(text("ToText(\"\")"), "");
        assert_eq!(text("CStr(false)"), "False");
        assert_eq!(text("ToText(#1/3/2004#)"), "1/3/2004");
        assert_eq!(text("ToText(Date(2023,1,31), \"x yyyy\")"), "x 2023");
    }

    #[test]
    fn error_cases() {
        assert!(matches!(run(r#"ToNumber("x")"#), Err(EvalError::BadArg(_))));
        assert!(matches!(
            run("CBool(\"x\")"),
            Err(EvalError::TypeMismatch { .. })
        ));
        assert!(matches!(
            run(r#"ToText(12, "0.0%")"#),
            Err(EvalError::Unsupported(_))
        ));
    }
}
