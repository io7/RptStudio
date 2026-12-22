use crate::Formula;
use rpt_formula::{Node, NodeKind, op};
use serde::Serialize;
use std::collections::HashMap;

#[derive(Serialize)]
pub(super) struct RecordLayout {
    predicate: String,
    numbers: Option<[f64; 2]>,
}

// Basic's final expression reads the Formula variable. Unwrap its single assignment,
// keeping every other statement significant so a stateful script stays in print order.
fn body(mut node: &Node, basic: bool) -> Option<&Node> {
    loop {
        match &node.kind {
            NodeKind::Seq(items) => {
                let mut items = items.iter().filter(|n| !matches!(&n.kind, NodeKind::Empty)
                    && !matches!(&n.kind, NodeKind::Ident(id) if id.eq_ignore_ascii_case("whileprintingrecords")));
                let body = items.next()?;
                if let Some(result) = items.next()
                    && !(basic
                        && matches!(&result.kind, NodeKind::Ident(id) if id.eq_ignore_ascii_case("formula"))
                        && items.next().is_none())
                {
                    return None;
                }
                node = body;
            }
            NodeKind::Assign { name, value } if basic && name.eq_ignore_ascii_case("formula") => {
                node = value
            }
            _ => return Some(node),
        }
    }
}

// Resolve a pure formatting decision while the renderer can still measure a growing
// textbox. Only operators and numeric literals enter RDL; the caller binds the fields.
pub(super) fn analyze(
    node: &Node,
    basic: bool,
    functions: &HashMap<String, Formula>,
) -> Option<RecordLayout> {
    let node = body(node, basic)?;
    let branches = match &node.kind {
        NodeKind::If {
            cond,
            then,
            elifs,
            els: Some(other),
        } if elifs.is_empty() => Some((&**cond, &**then, &**other)),
        NodeKind::Call { name, args }
            if name.eq_ignore_ascii_case("iif")
                && !functions.contains_key(&name.to_lowercase()) =>
        {
            let [cond, yes, no] = args.as_slice() else {
                return None;
            };
            Some((cond, yes, no))
        }
        _ => None,
    };
    let (predicate, numbers) = if let Some((condition, yes, no)) = branches {
        let number = |n: &Node| {
            let NodeKind::Number(text) = &body(n, basic)?.kind else {
                return None;
            };
            text.parse::<f64>().ok().filter(|n| n.is_finite())
        };
        (condition, Some([number(yes)?, number(no)?]))
    } else {
        (node, None)
    };
    fn expression(
        node: &Node,
        index: &mut usize,
        functions: &HashMap<String, Formula>,
        depth: u8,
    ) -> Option<String> {
        if depth >= 64 {
            return None;
        }
        match &node.kind {
            NodeKind::Ident(id) if id.eq_ignore_ascii_case("recordnumber") => Some("{0}".into()),
            NodeKind::Ident(id) if id.eq_ignore_ascii_case("onfirstrecord") => Some("{1}".into()),
            NodeKind::Ident(id) if id.eq_ignore_ascii_case("onlastrecord") => Some("{2}".into()),
            NodeKind::Ident(id) if id.eq_ignore_ascii_case("groupnumber") => Some("{3}".into()),
            NodeKind::Bool(value) => Some(if *value { "True" } else { "False" }.into()),
            NodeKind::Number(n) => Some(n.parse::<i32>().ok()?.to_string()),
            NodeKind::Call { name, args }
                if (name.eq_ignore_ascii_case("previousisnull")
                    || name.eq_ignore_ascii_case("nextisnull"))
                    && !functions.contains_key(&name.to_lowercase())
                    && matches!(
                        args.as_slice(),
                        [Node {
                            kind: NodeKind::Reference { .. },
                            ..
                        }]
                    ) =>
            {
                let slot = *index;
                *index += 1;
                Some(format!("{{{slot}}}"))
            }
            NodeKind::Unary { op: op::NOT, expr } => Some(format!(
                "(Not {})",
                expression(expr, index, functions, depth + 1)?
            )),
            NodeKind::Binary { left, op, right } => {
                let operator = match *op {
                    op::AND => "And",
                    op::OR => "Or",
                    op::EQ | op::CASE_EQ => "=",
                    op::NE | op::CASE_NE => "<>",
                    op::LT => "<",
                    op::LE => "<=",
                    op::GT => ">",
                    op::GE => ">=",
                    op::MOD if matches!(&right.kind, NodeKind::Number(n) if n.parse::<u32>().is_ok_and(|v| v > 0)) => {
                        "Mod"
                    }
                    _ => return None,
                };
                Some(format!(
                    "({} {operator} {})",
                    expression(left, index, functions, depth + 1)?,
                    expression(right, index, functions, depth + 1)?
                ))
            }
            _ => None,
        }
    }
    let mut next_field = 4;
    let predicate = expression(predicate, &mut next_field, functions, 0)?;
    predicate
        .contains('{')
        .then_some(RecordLayout { predicate, numbers })
}
