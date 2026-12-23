use rpt_formula::{Node, NodeKind, RefKind, Value, VarScope, ast::VarKind};
use std::cmp::Ordering;

pub(super) const ARGUMENT: &str = "\u{1}range argument";
pub(super) const QUERY: &str = "\u{1}range:";

pub(super) fn predicate(name: &str) -> bool {
    matches!(
        name,
        "haslowerbound" | "hasupperbound" | "includeslowerbound" | "includesupperbound"
    )
}

// The VM passes an evaluated operand to its host through a scoped variable write.
// The immediately following reference consumes it. Row owns the temporary, even
// when two nested calls or different report instances use the same function.
pub(super) fn call(node: &mut Node, name: &str, argument: Node) {
    let span = node.span;
    node.kind = NodeKind::Seq(vec![
        Node::new(
            NodeKind::Declare {
                scope: VarScope::Global,
                kind: VarKind::Number,
                array: false,
                names: vec![ARGUMENT.into()],
                init: Some(Box::new(argument)),
            },
            span,
        ),
        Node::new(
            NodeKind::Reference {
                kind: RefKind::Field,
                name: format!("{QUERY}{name}"),
            },
            span,
        ),
    ]);
}

type TextOrder<'a> = &'a dyn Fn(&str, &str) -> Ordering;

fn order(left: &Value, right: &Value, text: TextOrder) -> Result<Ordering, String> {
    let result = match (left, right) {
        (Value::Str(a), Value::Str(b)) => Some(text(a, b)),
        (Value::Date(a), Value::Date(b)) => Some(a.cmp(b)),
        (Value::Time(a), Value::Time(b)) => Some(a.cmp(b)),
        (Value::DateTime(ad, at), Value::DateTime(bd, bt)) => Some((ad, at).cmp(&(bd, bt))),
        _ => left
            .as_number()
            .zip(right.as_number())
            .and_then(|(a, b)| a.partial_cmp(&b)),
    };
    result.ok_or_else(|| "Use the same value type for all range bounds.".into())
}

fn endpoint(value: &Value, lower: bool) -> Result<Option<(&Value, bool)>, String> {
    let (bound, included) = match value {
        Value::Range {
            lo,
            hi,
            lo_incl,
            hi_incl,
        } => {
            if lower {
                (&**lo, *lo_incl)
            } else {
                (&**hi, *hi_incl)
            }
        }
        Value::Number(_)
        | Value::Currency(_)
        | Value::Str(_)
        | Value::Date(_)
        | Value::Time(_)
        | Value::DateTime(..) => (value, true),
        Value::Null => return Ok(None),
        _ => {
            return Err(
                "A number, currency, date, time, date-time or string range is required.".into(),
            );
        }
    };
    Ok((!bound.is_null()).then_some((bound, included)))
}

pub(super) fn query(name: &str, argument: Value, text: TextOrder) -> Result<Value, String> {
    if name == "range" || name == "range array" {
        fn single(value: Value) -> Result<Value, String> {
            if matches!(value, Value::Range { .. } | Value::Null) {
                return Ok(value);
            }
            endpoint(&value, true)?;
            Ok(Value::Range {
                lo: Box::new(value.clone()),
                hi: Box::new(value),
                lo_incl: true,
                hi_incl: true,
            })
        }
        if name == "range" {
            return single(argument);
        }
        let items = match argument {
            Value::Array(items) => items,
            v => vec![v],
        };
        return items
            .into_iter()
            .map(single)
            .collect::<Result<Vec<_>, _>>()
            .map(Value::Array);
    }
    let lower = matches!(name, "haslowerbound" | "includeslowerbound");
    let includes = matches!(name, "includeslowerbound" | "includesupperbound");
    let items = match &argument {
        Value::Array(items) => items.as_slice(),
        Value::Null => return Ok(Value::Null),
        value => std::slice::from_ref(value),
    };
    let mut outer = None;
    for item in items {
        let Some((value, included)) = endpoint(item, lower)? else {
            return Ok(Value::Bool(false));
        };
        outer = match outer {
            None => Some((value, included)),
            Some((current, was_included)) => match order(value, current, text)? {
                Ordering::Equal => Some((current, included || was_included)),
                Ordering::Less if lower => Some((value, included)),
                Ordering::Greater if !lower => Some((value, included)),
                _ => Some((current, was_included)),
            },
        };
    }
    Ok(Value::Bool(
        outer.is_some_and(|(_, included)| !includes || included),
    ))
}
