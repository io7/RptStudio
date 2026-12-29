//! Shared value semantics — the operator, comparison, date-literal, and default-value logic that
//! **both** the bytecode [`vm`](crate::eval::vm) and the tree-walking `Evaluator` call, so the two
//! evaluators produce byte-identical results. Nothing here is evaluator-specific: it operates on
//! already-evaluated [`Value`]s.

use crate::ast::{Node, Resize, VarKind};
use crate::eval::{Date, EvalContext, EvalError, NullTreatment, Time, Value};
use crate::token::{RefKind, op};

/// Resolve a `{...}` reference for either evaluator. `Ok(None)` means that the formula ends here
/// without a value because of a null report reference under [`NullTreatment::Exception`].
/// `probe` marks the operand of `IsNull({field})` or of record navigation (`Previous({field})`, …),
/// which reads the null instead. Under
/// [`NullTreatment::DefaultValue`] a null takes the context's typed default, and stays null when the
/// context has none.
pub(super) fn load_reference(
    ctx: &dyn EvalContext,
    kind: RefKind,
    name: &str,
    nulls: NullTreatment,
    probe: bool,
) -> Result<Option<Value>, EvalError> {
    let v = ctx
        .resolve(kind, name)
        .ok_or_else(|| EvalError::UnknownName(format!("{{{name}}}")))?;
    if !v.is_null() {
        return Ok(Some(v));
    }
    Ok(match nulls {
        // Per-formula defaults preserve the original field for an explicit null test.
        // Report-wide conversion happens before the formula reads database fields.
        NullTreatment::DefaultValue if probe => Some(v),
        NullTreatment::ConvertDatabase if probe && kind == RefKind::Formula => Some(v),
        NullTreatment::DefaultValue | NullTreatment::ConvertDatabase => {
            Some(ctx.null_default(kind, name).unwrap_or(v))
        }
        NullTreatment::Exception if !probe && ctx.null_ends_formula(kind, name) => None,
        NullTreatment::Exception => Some(v),
    })
}

/// Whether the left operand alone decides `And`/`Or` (`False And …`, `True Or …`). SAP evaluates
/// both operators left to right and stops there, so neither evaluator runs the right operand.
pub(super) fn short_circuits(code: u8, left: &Value) -> bool {
    matches!(
        (code, left),
        (op::AND, Value::Bool(false)) | (op::OR, Value::Bool(true))
    )
}

/// Apply a unary operator to an already-evaluated value. Shared by the tree-walker
/// (`Evaluator::eval_unary`) and the bytecode VM so both have identical semantics.
pub(super) fn apply_unary(code: u8, v: Value) -> Result<Value, EvalError> {
    // A range operator is excluded from the null gate for the same reason the binary ones are: a null
    // operand is an OPEN END, not an absent value, so `UpFrom Null` is a range with no lower limit
    // rather than `Null`. That is the rule the stored `RangeBoundType::NoBound` already encodes.
    if v.is_null() && !op::is_unary_range(code) {
        return Ok(Value::Null);
    }
    match code {
        // The half-open ranges: the operand is one bound and the other end is left unbounded.
        c if op::is_unary_range(c) => {
            let up = c == op::RANGE_UP_FROM || c == op::RANGE_UP_FROM_EXCL;
            let incl = c == op::RANGE_UP_FROM || c == op::RANGE_UP_TO;
            let (lo, hi) = if up {
                (v, Value::Null)
            } else {
                (Value::Null, v)
            };
            Ok(Value::Range {
                lo: Box::new(lo),
                hi: Box::new(hi),
                lo_incl: up && incl,
                hi_incl: !up && incl,
            })
        }
        op::UNARY_MINUS => match v {
            Value::Number(n) => Ok(Value::Number(-n)),
            Value::Currency(n) => Ok(Value::Currency(-n)),
            v => Err(type_mismatch("unary `-`", &v)),
        },
        op::UNARY_PLUS => Ok(v),
        op::NOT => match v {
            Value::Bool(b) => Ok(Value::Bool(!b)),
            v => Err(type_mismatch("Not", &v)),
        },
        op::DOLLAR => match v.as_number() {
            Some(n) => Ok(Value::Currency(n)),
            None => Err(type_mismatch("`$`", &v)),
        },
        c => Err(EvalError::Unsupported(format!("unary operator 0x{c:02x}"))),
    }
}

/// Apply a binary operator to two already-evaluated values. `And`/`Or` reach it only when the left
/// operand did not decide them ([`short_circuits`]). Shared by the tree-walker and the bytecode VM.
pub(super) fn apply_binary(
    code: u8,
    l: Value,
    r: Value,
    ctx: &dyn EvalContext,
) -> Result<Value, EvalError> {
    // `<>` against several values could mean "none of them" or "differs from any of them". Refuse
    // it, also where the single value is null.
    if code == op::NE && (single_against_array(&l, &r) || single_against_array(&r, &l)) {
        return Err(EvalError::Formula(
            "<> with several values is not supported. Write Not ({field} In {?param}) instead."
                .into(),
        ));
    }
    // Ranges are built even from null bounds; everything else propagates Null.
    if !op::is_range(code) && (l.is_null() || r.is_null()) {
        // Comparisons against Null are false (the engine's null comparisons never hold).
        if matches!(
            code,
            op::EQ
                | op::NE
                | op::CASE_EQ
                | op::CASE_NE
                | op::LT
                | op::GT
                | op::GE
                | op::LE
                | op::IN
                | op::LIKE
                | op::STARTS_WITH
        ) {
            return Ok(Value::Bool(false));
        }
        return Ok(Value::Null);
    }
    match code {
        op::PLUS => add(l, r),
        op::MINUS => sub(l, r),
        op::STAR => numeric(l, r, "`*`", |a, b| Ok(a * b)),
        op::SLASH => numeric(l, r, "`/`", |a, b| {
            if b == 0.0 {
                Err(EvalError::DivideByZero)
            } else {
                Ok(a / b)
            }
        }),
        // `\` and `Mod` round both operands to whole numbers first, half away from zero: 7.5 Mod 2 is 0.
        op::BACKSLASH => numeric(l, r, "`\\`", |a, b| {
            let (a, b) = (a.round(), b.round());
            if b == 0.0 {
                Err(EvalError::DivideByZero)
            } else {
                Ok((a / b).trunc())
            }
        }),
        op::MOD => numeric(l, r, "Mod", |a, b| {
            let (a, b) = (a.round(), b.round());
            if b == 0.0 {
                Err(EvalError::DivideByZero)
            } else {
                Ok(a % b)
            }
        }),
        op::CARET => numeric(l, r, "`^`", |a, b| {
            let value = a.powf(b);
            if value.abs() > f64::MAX / 100.0 {
                Err(EvalError::Formula("Numeric overflow.".into()))
            } else {
                Ok(value)
            }
        }),
        // Binary `%`: x percent of y — `x % y` = 100 * x / y.
        op::PERCENT => numeric(l, r, "`%`", |a, b| {
            if b == 0.0 {
                Err(EvalError::DivideByZero)
            } else {
                Ok(a * 100.0 / b)
            }
        }),
        op::AMP => {
            let (a, b) = (coerce_text(&l, ctx)?, coerce_text(&r, ctx)?);
            Ok(Value::Str(a + &b))
        }
        // The designer writes `{Field} = {?Param}` for a multiple-value parameter too, so a single
        // value against an array is membership. Its elements are values, ranges or both.
        op::EQ if single_against_array(&l, &r) => value_in(&l, &r, ctx),
        op::EQ if single_against_array(&r, &l) => value_in(&r, &l, ctx),
        op::EQ | op::CASE_EQ => Ok(Value::Bool(values_eq(&l, &r, ctx)?)),
        op::NE | op::CASE_NE => Ok(Value::Bool(!values_eq(&l, &r, ctx)?)),
        op::LT | op::GT | op::GE | op::LE => {
            let ord = compare(&l, &r, ctx)?;
            Ok(Value::Bool(match code {
                op::LT => ord.is_lt(),
                op::GT => ord.is_gt(),
                op::GE => ord.is_ge(),
                _ => ord.is_le(),
            }))
        }
        // `To` ranges: the `_`-marked side is exclusive.
        c if op::is_range(c) => Ok(Value::Range {
            lo: Box::new(l),
            hi: Box::new(r),
            lo_incl: code == op::RANGE_TO || code == op::RANGE_HI_EXCL,
            hi_incl: code == op::RANGE_TO || code == op::RANGE_LO_EXCL,
        }),
        op::IN => value_in(&l, &r, ctx),
        // {name} Like ["A*", "B*"] is true for any of them.
        op::LIKE | op::STARTS_WITH => match (&l, &r) {
            (Value::Str(_), Value::Array(patterns)) => {
                for pattern in patterns {
                    if text_matches(code, &l, pattern, ctx)? {
                        return Ok(Value::Bool(true));
                    }
                }
                Ok(Value::Bool(false))
            }
            _ => Ok(Value::Bool(text_matches(code, &l, &r, ctx)?)),
        },
        c if op::is_bool_op(c) => {
            let (Value::Bool(a), Value::Bool(b)) = (&l, &r) else {
                return Err(type_mismatch("boolean operator", &l));
            };
            let (a, b) = (*a, *b);
            Ok(Value::Bool(match code {
                op::AND => a && b,
                op::OR => a || b,
                op::XOR => a ^ b,
                op::EQV => a == b,
                _ => !a || b, // Imp
            }))
        }
        c => Err(EvalError::Unsupported(format!("binary operator 0x{c:02x}"))),
    }
}

/// Whether a text has the pattern of `Like`, or begins with the text of `StartsWith`.
fn text_matches(
    code: u8,
    text: &Value,
    pattern: &Value,
    ctx: &dyn EvalContext,
) -> Result<bool, EvalError> {
    match (text, pattern) {
        (Value::Str(s), Value::Str(p)) if code == op::LIKE => {
            Ok(like_match(&folded(s, ctx), &folded(p, ctx)))
        }
        (Value::Str(s), Value::Str(p)) => Ok(folded(s, ctx).starts_with(folded(p, ctx).as_ref())),
        _ => Err(type_mismatch(op::symbol(code), text)),
    }
}

/// Apply a one-based character, element or range subscript in either evaluator.
pub(super) fn apply_index(b: Value, i: Value) -> Result<Value, EvalError> {
    if b.is_null() || i.is_null() {
        return Ok(Value::Null);
    }
    match b {
        Value::Str(text) => {
            let length = text.chars().count();
            let span = subscript_span(&i, length, 65_534, string_subscript_error)?;
            Ok(Value::Str(
                text.chars().skip(span.start).take(span.len()).collect(),
            ))
        }
        Value::Array(items) if matches!(i, Value::Range { .. }) => {
            let span = subscript_span(&i, items.len(), items.len(), subscript_out_of_range)?;
            if span.is_empty() {
                return Err(subscript_out_of_range());
            }
            Ok(Value::Array(items[span].to_vec()))
        }
        Value::Array(items) => Ok(items[array_index(&i, items.len())?].clone()),
        _ => Err(EvalError::Formula(
            "A string or an array of values is required here.".into(),
        )),
    }
}

fn string_subscript_error() -> EvalError {
    EvalError::Formula("A subscript must be between 1 and the length of the string.".into())
}

// SAP counts a negative index from the end. A positive string subscript may exceed
// the text length up to the engine's string limit. The resulting substring is empty.
fn subscript_position(
    value: &Value,
    len: usize,
    limit: usize,
    invalid: fn() -> EvalError,
) -> Result<usize, EvalError> {
    let Value::Number(number) = value else {
        return Err(EvalError::Formula("A number is required here.".into()));
    };
    let n = number.round();
    if !(1.0..=limit as f64).contains(&n.abs()) || n < -(len as f64) {
        return Err(invalid());
    }
    Ok(if n < 0.0 {
        len - (-n) as usize
    } else {
        n as usize - 1
    })
}

fn array_index(index: &Value, len: usize) -> Result<usize, EvalError> {
    if index.is_null() {
        return Err(subscript_out_of_range());
    }
    subscript_position(index, len, len, subscript_out_of_range)
}

fn subscript_span(
    index: &Value,
    len: usize,
    limit: usize,
    invalid: fn() -> EvalError,
) -> Result<std::ops::Range<usize>, EvalError> {
    let position = |v: &Value| subscript_position(v, len, limit, invalid);
    let Value::Range {
        lo,
        hi,
        lo_incl,
        hi_incl,
    } = index
    else {
        let start = position(index)?;
        return Ok(start.min(len)..(start + 1).min(len));
    };
    let mut first = if lo.is_null() {
        (0, true)
    } else {
        (position(lo)?, *lo_incl)
    };
    let mut last = if hi.is_null() {
        (len.saturating_sub(1), true)
    } else {
        (position(hi)?, *hi_incl)
    };
    if !lo.is_null() && !hi.is_null() && first.0 > last.0 {
        std::mem::swap(&mut first, &mut last);
    }
    let start = (first.0 + usize::from(!first.1)).min(len);
    let end = (last.0 + usize::from(last.1)).min(len);
    Ok(start..end.max(start))
}

/// The largest number of elements a Basic `Dim`/`ReDim` may give an array.
pub(crate) const MAX_ARRAY_SIZE: usize = 1000;

/// The engine's error for an element write outside the array (`a(0) = 1` on any array).
pub(super) fn subscript_out_of_range() -> EvalError {
    EvalError::Formula("A subscript must be between 1 and the size of the array.".into())
}

/// The engine's error for a `Dim`/`ReDim` size outside 1..=[`MAX_ARRAY_SIZE`].
pub(super) fn bad_dimension() -> EvalError {
    EvalError::Formula("An array's dimension must be an integer between 1 and 1000.".into())
}

/// A declared or resized dimension must be an integer between 1 and [`MAX_ARRAY_SIZE`].
fn array_size(size: &Value) -> Result<usize, EvalError> {
    let n = match size {
        Value::Null => return Err(bad_dimension()),
        Value::Number(n) => *n,
        _ => return Err(EvalError::Formula("A number is required here.".into())),
    };
    if n.fract() == 0.0 && (1.0..=MAX_ARRAY_SIZE as f64).contains(&n) {
        Ok(n as usize)
    } else {
        Err(bad_dimension())
    }
}

/// The default that fills new elements: the declared element type's, else one taken from the type
/// of an element the array already holds.
fn element_default(kind: Option<VarKind>, existing: &[Value]) -> Result<Value, EvalError> {
    if let Some(kind) = kind {
        return Ok(var_default(kind));
    }
    match existing.iter().find(|v| !v.is_null()) {
        Some(Value::Number(_)) => Ok(Value::Number(0.0)),
        Some(Value::Currency(_)) => Ok(Value::Currency(0.0)),
        Some(Value::Bool(_)) => Ok(Value::Bool(false)),
        Some(Value::Str(_)) => Ok(Value::Str(String::new())),
        // Dates and times start out null, as a declared date/time variable does.
        Some(_) => Ok(Value::Null),
        None => Err(EvalError::Unsupported(
            "ReDim of an array whose element type is unknown".into(),
        )),
    }
}

/// The value a Basic array variable holds after a [`NodeKind::ReDim`](crate::ast::NodeKind::ReDim),
/// given its current value (`None` when unset). Shared by both evaluators.
///
/// `size` is the evaluated size, `None` only for the dynamic `Dim a()` (an empty array).
/// Returns `None` when the variable keeps its current value: a [`Resize::Initial`] sizing of a
/// variable that already holds an array (a non-empty one when a size is given).
pub(super) fn redim(
    cur: Option<&Value>,
    size: Option<&Value>,
    mode: Resize,
    kind: Option<VarKind>,
) -> Result<Option<Value>, EvalError> {
    let existing: &[Value] = match cur {
        Some(Value::Array(items)) => items,
        _ => &[],
    };
    let Some(size) = size else {
        let keep = mode == Resize::Initial && matches!(cur, Some(Value::Array(_)));
        return Ok(if keep {
            None
        } else {
            Some(Value::Array(Vec::new()))
        });
    };
    if mode == Resize::Initial && !existing.is_empty() {
        return Ok(None);
    }
    let n = array_size(size)?;
    let mut items: Vec<Value> = match mode {
        Resize::Preserve => existing.iter().take(n).cloned().collect(),
        Resize::Initial | Resize::Clear => Vec::with_capacity(n),
    };
    if items.len() < n {
        let fill = element_default(kind, existing)?;
        items.resize(n, fill);
    }
    Ok(Some(Value::Array(items)))
}

/// Basic element assignment uses the same subscript as an array read.
pub(super) fn store_index(
    target: &mut Value,
    index: &Value,
    value: Value,
) -> Result<(), EvalError> {
    let Value::Array(items) = target else {
        return Err(EvalError::Formula(
            "An array variable is required here.".into(),
        ));
    };
    let index = array_index(index, items.len())?;
    items[index] = value;
    Ok(())
}

/// The maximum iterations a single loop runs before evaluation aborts — a guard against a
/// pathological or non-terminating formula hanging the evaluator. Shared by both evaluators (the
/// tree-walker and the [`vm`](crate::eval::vm)) so a formula aborts at the same point in each.
pub(crate) const LOOP_LIMIT: usize = 5_000_000;

pub(crate) fn loop_limit() -> EvalError {
    EvalError::Unsupported("loop iteration limit exceeded".into())
}

/// The error an `Exit` outside any loop raises (both evaluators emit it identically).
pub(super) fn exit_outside_loop() -> EvalError {
    EvalError::BadArg("`Exit` outside a loop".into())
}

/// A Crystal array has no elements until assigned or sized.
pub(super) fn declaration_default(kind: VarKind, array: bool) -> Value {
    if array {
        Value::Array(Vec::new())
    } else {
        var_default(kind)
    }
}

/// The default value of a scalar or a newly allocated array element.
pub(super) fn var_default(kind: VarKind) -> Value {
    match kind {
        VarKind::Number => Value::Number(0.0),
        VarKind::Currency => Value::Currency(0.0),
        VarKind::Boolean => Value::Bool(false),
        VarKind::String => Value::Str(String::new()),
        // Date/time variables start out null-ish; the engine errors on use-before-set.
        VarKind::Date | VarKind::Time | VarKind::DateTime => Value::Null,
    }
}

/// The default an `If` without `Else` yields, from the then-branch's statically deduced type.
pub(super) fn branch_default(then: &Node) -> Value {
    use crate::types::ResultKind as K;
    match crate::types::deduce_type(then, &|_, _| None) {
        K::String => Value::Str(String::new()),
        K::Number => Value::Number(0.0),
        K::Currency => Value::Currency(0.0),
        K::Boolean => Value::Bool(false),
        _ => Value::Null,
    }
}

pub(super) fn type_mismatch(what: &str, got: &Value) -> EvalError {
    EvalError::TypeMismatch {
        what: what.to_string(),
        got: got.type_name().to_string(),
    }
}

/// Format a joined number or date only after the operator has propagated nulls.
fn coerce_text(v: &Value, ctx: &dyn EvalContext) -> Result<String, EvalError> {
    if matches!(
        v,
        Value::Number(_) | Value::Date(_) | Value::Time(_) | Value::DateTime(..)
    ) {
        if let Value::Str(s) = super::builtins::to_text("ToText", std::slice::from_ref(v), ctx)? {
            return Ok(s);
        }
    }
    v.to_text_default()
        .ok_or_else(|| type_mismatch("text coercion", v))
}

/// Numeric binary operator with Currency promotion (Currency if either side is).
fn numeric(
    l: Value,
    r: Value,
    what: &str,
    f: impl Fn(f64, f64) -> Result<f64, EvalError>,
) -> Result<Value, EvalError> {
    let (a, b) = match (l.as_number(), r.as_number()) {
        (Some(a), Some(b)) => (a, b),
        _ => {
            return Err(type_mismatch(
                what,
                if l.as_number().is_none() { &l } else { &r },
            ));
        }
    };
    let n = f(a, b)?;
    if matches!(l, Value::Currency(_)) || matches!(r, Value::Currency(_)) {
        Ok(Value::Currency(n))
    } else {
        Ok(Value::Number(n))
    }
}

/// A DateTime as fractional civil days.
fn dt_to_f(d: Date, t: Time) -> f64 {
    d.to_days() as f64 + t.to_seconds() as f64 / 86_400.0
}

fn f_to_dt(f: f64) -> (Date, Time) {
    let days = f.floor() as i64;
    let secs = ((f - f.floor()) * 86_400.0).round() as i64;
    // A rounded-up full day carries into the date.
    let (days, secs) = if secs >= 86_400 {
        (days + 1, 0)
    } else {
        (days, secs)
    };
    (Date::from_days(days), Time::from_seconds(secs))
}

fn add(l: Value, r: Value) -> Result<Value, EvalError> {
    match (&l, &r) {
        (Value::Str(a), Value::Str(b)) => Ok(Value::Str(format!("{a}{b}"))),
        (Value::Date(d), _) | (_, Value::Date(d)) if other(&l, &r).as_number().is_some() => {
            let n = other(&l, &r).as_number().unwrap();
            Ok(Value::Date(Date::from_days(d.to_days() + n.trunc() as i64)))
        }
        (Value::DateTime(d, t), _) | (_, Value::DateTime(d, t))
            if other(&l, &r).as_number().is_some() =>
        {
            let n = other(&l, &r).as_number().unwrap();
            let (nd, nt) = f_to_dt(dt_to_f(*d, *t) + n);
            Ok(Value::DateTime(nd, nt))
        }
        (Value::Time(t), _) | (_, Value::Time(t)) if other(&l, &r).as_number().is_some() => {
            let n = other(&l, &r).as_number().unwrap();
            Ok(Value::Time(Time::from_seconds(
                t.to_seconds() + n.trunc() as i64,
            )))
        }
        _ => numeric(l, r, "`+`", |a, b| Ok(a + b)),
    }
}

/// The non-temporal operand of a mixed temporal/number pair.
fn other<'v>(l: &'v Value, r: &'v Value) -> &'v Value {
    if matches!(l, Value::Date(_) | Value::DateTime(..) | Value::Time(_)) {
        r
    } else {
        l
    }
}

fn sub(l: Value, r: Value) -> Result<Value, EvalError> {
    match (&l, &r) {
        (Value::Date(a), Value::Date(b)) => Ok(Value::Number((a.to_days() - b.to_days()) as f64)),
        // A date in a difference is midnight. Subtract whole seconds before dividing
        // so an exact hour is not lost to rounding two large fractional day numbers.
        (Value::DateTime(ad, at), Value::Date(bd)) => Ok(days_between(*ad, *bd, at.to_seconds())),
        (Value::Date(ad), Value::DateTime(bd, bt)) => Ok(days_between(*ad, *bd, -bt.to_seconds())),
        (Value::DateTime(ad, at), Value::DateTime(bd, bt)) => {
            Ok(days_between(*ad, *bd, at.to_seconds() - bt.to_seconds()))
        }
        (Value::Time(a), Value::Time(b)) => {
            Ok(Value::Number((a.to_seconds() - b.to_seconds()) as f64))
        }
        (Value::Date(d), _) if r.as_number().is_some() => Ok(Value::Date(Date::from_days(
            d.to_days() - r.as_number().unwrap().trunc() as i64,
        ))),
        (Value::DateTime(d, t), _) if r.as_number().is_some() => {
            let (nd, nt) = f_to_dt(dt_to_f(*d, *t) - r.as_number().unwrap());
            Ok(Value::DateTime(nd, nt))
        }
        (Value::Time(t), _) if r.as_number().is_some() => Ok(Value::Time(Time::from_seconds(
            t.to_seconds() - r.as_number().unwrap().trunc() as i64,
        ))),
        _ => numeric(l, r, "`-`", |a, b| Ok(a - b)),
    }
}

fn days_between(a: Date, b: Date, seconds: i64) -> Value {
    let elapsed = (a.to_days() - b.to_days()) * 86_400 + seconds;
    Value::Number(elapsed as f64 / 86_400.0)
}

/// Whether a comparison sets one value, `l`, against a list of them, `r`. A `Case` test never does: it has its
/// own codes and keeps plain equality.
fn single_against_array(l: &Value, r: &Value) -> bool {
    matches!(r, Value::Array(_)) && !matches!(l, Value::Array(_) | Value::Range { .. })
}

/// Text as `Like`, `StartsWith` and a substring `In` see it, in lower case when the context ignores case.
fn folded<'t>(text: &'t str, ctx: &dyn EvalContext) -> std::borrow::Cow<'t, str> {
    if ctx.ignores_text_case() {
        text.to_lowercase().into()
    } else {
        text.into()
    }
}

/// Equality across the scalar types (Number/Currency compare numerically; strings follow the
/// context's rule, or are case-sensitive without one).
///
/// A range operand makes `=` a **membership** test rather than a comparison. That is not a
/// convenience: it is the shape the designer generates for a range parameter, `{Field} = {?Param}`,
/// so treating it as a type mismatch fails the record-selection formula on every row. Selection fails
/// open, so the report then renders with no detail rows at all — an empty document is the symptom, and
/// nothing in it says why.
fn values_eq(l: &Value, r: &Value, ctx: &dyn EvalContext) -> Result<bool, EvalError> {
    match (l, r) {
        (Value::Bool(a), Value::Bool(b)) => Ok(a == b),
        // Either side may hold the range: `=` is symmetric, and a formula is free to write the
        // parameter first.
        (_, Value::Range { .. }) => Ok(matches!(value_in(l, r, ctx)?, Value::Bool(true))),
        (Value::Range { .. }, _) => Ok(matches!(value_in(r, l, ctx)?, Value::Bool(true))),
        _ => Ok(compare(l, r, ctx)?.is_eq()),
    }
}

pub(crate) fn compare(
    l: &Value,
    r: &Value,
    ctx: &dyn EvalContext,
) -> Result<std::cmp::Ordering, EvalError> {
    use std::cmp::Ordering;
    match (l, r) {
        (Value::Str(a), Value::Str(b)) => Ok(ctx.compare_text(a, b).unwrap_or_else(|| a.cmp(b))),
        (Value::Date(a), Value::Date(b)) => Ok(a.cmp(b)),
        (Value::Time(a), Value::Time(b)) => Ok(a.cmp(b)),
        (Value::DateTime(ad, at), Value::DateTime(bd, bt)) => Ok((ad, at).cmp(&(bd, bt))),
        // A date counts as its midnight. Group selection gets a DateTime at midnight as a date.
        (Value::Date(a), Value::DateTime(bd, bt)) => Ok((a, &Time::from_seconds(0)).cmp(&(bd, bt))),
        (Value::DateTime(ad, at), Value::Date(b)) => Ok((ad, at).cmp(&(b, &Time::from_seconds(0)))),
        (Value::Bool(a), Value::Bool(b)) => Ok(a.cmp(b)),
        _ => match (l.as_number(), r.as_number()) {
            (Some(a), Some(b)) => a
                .partial_cmp(&b)
                .ok_or_else(|| EvalError::BadArg("NaN comparison".into())),
            _ => Err(EvalError::TypeMismatch {
                what: "comparison".into(),
                got: format!("{} vs {}", l.type_name(), r.type_name()),
            }),
        },
    }
    .map(|o: Ordering| o)
}

/// `x In y`: substring for strings, membership for arrays, bounds for ranges.
fn value_in(l: &Value, r: &Value, ctx: &dyn EvalContext) -> Result<Value, EvalError> {
    match r {
        Value::Str(hay) => match l {
            Value::Str(needle) => Ok(Value::Bool(
                folded(hay, ctx).contains(folded(needle, ctx).as_ref()),
            )),
            v => Err(type_mismatch("In (string)", v)),
        },
        Value::Array(items) => {
            for item in items {
                // An array of ranges tests range membership per element.
                if let Value::Range { .. } = item {
                    if let Value::Bool(true) = value_in(l, item, ctx)? {
                        return Ok(Value::Bool(true));
                    }
                } else if values_eq(l, item, ctx)? {
                    return Ok(Value::Bool(true));
                }
            }
            Ok(Value::Bool(false))
        }
        Value::Range {
            lo,
            hi,
            lo_incl,
            hi_incl,
        } => {
            // A null value belongs to no range, however open: the engine's null comparisons never
            // hold.
            if l.is_null() {
                return Ok(Value::Bool(false));
            }
            let lo_ok = bound_holds(l, lo, *lo_incl, std::cmp::Ordering::Greater, ctx)?;
            let hi_ok = bound_holds(l, hi, *hi_incl, std::cmp::Ordering::Less, ctx)?;
            Ok(Value::Bool(lo_ok && hi_ok))
        }
        v => Err(type_mismatch("In", v)),
    }
}

/// Whether `v` satisfies one end of a range. `inside` is the ordering of `v` against the bound that
/// lies strictly within the range (`Greater` for the low end, `Less` for the high end), and `incl`
/// decides the `Equal` case.
///
/// A [`Value::Null`] bound is an **open** end (the SDK's `RangeBoundType::NoBound`, and what the `To`
/// operator builds from a null operand): it constrains nothing, so that side always holds. Comparing
/// against it instead would be a type mismatch, failing the whole record-selection formula.
fn bound_holds(
    v: &Value,
    bound: &Value,
    incl: bool,
    inside: std::cmp::Ordering,
    ctx: &dyn EvalContext,
) -> Result<bool, EvalError> {
    if bound.is_null() {
        return Ok(true);
    }
    let ord = compare(v, bound, ctx)?;
    Ok(if ord == std::cmp::Ordering::Equal {
        incl
    } else {
        ord == inside
    })
}

/// VB-style `Like`: `*` = any run, `?` = any one character.
fn like_match(s: &str, pat: &str) -> bool {
    fn rec(s: &[char], p: &[char]) -> bool {
        match p.split_first() {
            None => s.is_empty(),
            Some(('*', rest)) => (0..=s.len()).any(|i| rec(&s[i..], rest)),
            Some(('?', rest)) => s.split_first().is_some_and(|(_, srest)| rec(srest, rest)),
            Some((c, rest)) => s
                .split_first()
                .is_some_and(|(sc, srest)| sc == c && rec(srest, rest)),
        }
    }
    let sc: Vec<char> = s.chars().collect();
    let pc: Vec<char> = pat.chars().collect();
    rec(&sc, &pc)
}

/// Parse a `#...#` date/time literal. Forms: numeric `#m/d/yyyy#` / `#yyyy-m-d#`, the textual
/// `#Month d, yyyy#` (full or abbreviated English month name), an optional `hh:mm[:ss] [AM|PM]`
/// time tail, or a bare time.
pub(crate) fn parse_date_literal(src: &str) -> Result<Value, EvalError> {
    let inner = src.trim().trim_matches('#').trim();
    let bad = || EvalError::BadArg(format!("date literal `{src}`"));
    // Split off a trailing AM/PM designator (attached or spaced).
    let lower = inner.to_ascii_lowercase();
    let (body, pm) = if let Some(stripped) = lower.strip_suffix("pm") {
        (stripped.trim_end(), Some(true))
    } else if let Some(stripped) = lower.strip_suffix("am") {
        (stripped.trim_end(), Some(false))
    } else {
        (lower.as_str(), None)
    };
    let mut date: Option<Date> = None;
    let mut time: Option<Time> = None;
    // Textual `Month d, yyyy` accumulators: a month name plus the bare integers (day then year)
    // that follow it. Populated only when a month name appears.
    let mut month_name: Option<u8> = None;
    let mut bare_nums: Vec<i32> = Vec::new();
    for part in body.split_whitespace() {
        if part.contains(':') {
            let nums: Vec<&str> = part.split(':').collect();
            if nums.len() < 2 || nums.len() > 3 {
                return Err(bad());
            }
            let mut hour: u8 = nums[0].parse().map_err(|_| bad())?;
            let minute: u8 = nums[1].parse().map_err(|_| bad())?;
            let second: u8 = nums
                .get(2)
                .map_or(Ok(0), |s| s.parse())
                .map_err(|_| bad())?;
            match pm {
                Some(true) if hour < 12 => hour += 12,
                Some(false) if hour == 12 => hour = 0,
                _ => {}
            }
            time = Some(Time::new(hour, minute, second));
        } else if part.contains('/') || part.contains('-') {
            let sep = if part.contains('/') { '/' } else { '-' };
            let nums: Vec<&str> = part.split(sep).collect();
            if nums.len() != 3 {
                return Err(bad());
            }
            // `yyyy-m-d` when the first component is 4 digits, else US `m/d/y`.
            let (y, m, d) = if nums[0].len() == 4 {
                (nums[0], nums[1], nums[2])
            } else {
                (nums[2], nums[0], nums[1])
            };
            date = Some(Date::new(
                y.parse().map_err(|_| bad())?,
                m.parse().map_err(|_| bad())?,
                d.parse().map_err(|_| bad())?,
            ));
        } else if let Some(m) = month_from_name(part) {
            if month_name.is_some() {
                return Err(bad());
            }
            month_name = Some(m);
        } else if let Ok(n) = part.trim_end_matches(',').parse::<i32>() {
            // A bare integer (day / year) of the textual form; the trailing comma after the day
            // (`March 1, 2024`) is optional.
            bare_nums.push(n);
        } else {
            return Err(bad());
        }
    }
    // Assemble the textual `Month d, yyyy` date, if a month name was seen.
    if let Some(m) = month_name {
        if date.is_some() || bare_nums.len() != 2 {
            return Err(bad());
        }
        let day = u8::try_from(bare_nums[0]).map_err(|_| bad())?;
        date = Some(Date::new(bare_nums[1], m, day));
    } else if !bare_nums.is_empty() {
        // Bare integers with no month name are not a valid date form.
        return Err(bad());
    }
    match (date, time) {
        (Some(d), Some(t)) => Ok(Value::DateTime(d, t)),
        (Some(d), None) => Ok(Value::Date(d)),
        (None, Some(t)) => Ok(Value::Time(t)),
        (None, None) => Err(bad()),
    }
}

/// Map a full or three-letter-abbreviated English month name (already lowercased) to its 1-based
/// number, for the textual `#Month d, yyyy#` literal form.
fn month_from_name(s: &str) -> Option<u8> {
    const MONTHS: [&str; 12] = [
        "january",
        "february",
        "march",
        "april",
        "may",
        "june",
        "july",
        "august",
        "september",
        "october",
        "november",
        "december",
    ];
    MONTHS
        .iter()
        .position(|full| *full == s || (s.len() == 3 && full.starts_with(s)))
        .map(|i| i as u8 + 1)
}
