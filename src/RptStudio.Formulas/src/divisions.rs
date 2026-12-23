use super::{Formula, basic};
use rpt_formula::{Node, NodeKind, op, tokenize};

// The report engine prints a formula that reads a summary, and it prints a division by zero as the
// infinity sign or as nothing. Write a Crystal condition that holds when the formula reaches such a
// division, so that the print can name it. None: the formula has no division or cannot be followed.
pub(super) fn reached(ast: &Node, formula: &Formula, offsets: &basic::Offsets) -> Option<String> {
    let source = Source {
        text: &formula.text,
        offsets,
    };
    // A Case test has no text of its own.
    if tokenize(&formula.text, super::syntax(formula))
        .iter()
        .any(|t| t.text.eq_ignore_ascii_case("select"))
    {
        return None;
    }
    source.condition(ast).filter(|c| !c.is_empty())
}

struct Source<'a> {
    text: &'a str,
    offsets: &'a basic::Offsets,
}

impl Source<'_> {
    fn text(&self, node: &Node) -> Option<&str> {
        self.text
            .get(self.offsets.original(node.span.start)..self.offsets.original(node.span.end))
    }

    fn any<'n>(&self, nodes: impl IntoIterator<Item = &'n Node>) -> Option<String> {
        let parts: Vec<_> = nodes
            .into_iter()
            .map(|n| self.condition(n))
            .collect::<Option<_>>()?;
        Some(either(parts))
    }

    // `then` counts where `cond` holds and `otherwise` where it does not.
    fn branch(&self, cond: &Node, then: String, otherwise: String) -> Option<String> {
        let mut parts = vec![self.condition(cond)?];
        if !then.is_empty() {
            parts.push(format!("(({}) And {then})", self.text(cond)?));
        }
        if !otherwise.is_empty() {
            parts.push(format!("(Not ({}) And {otherwise})", self.text(cond)?));
        }
        Some(either(parts))
    }

    // An empty text: no division here.
    fn condition(&self, node: &Node) -> Option<String> {
        match &node.kind {
            NodeKind::Binary { op, left, right } => match *op {
                op::AND => self.branch(left, self.condition(right)?, String::new()),
                op::OR => self.branch(left, String::new(), self.condition(right)?),
                op::SLASH | op::BACKSLASH | op::MOD | op::PERCENT => {
                    let mut parts = vec![self.condition(left)?, self.condition(right)?];
                    let divisor = self.text(right)?;
                    if !matches!(&right.kind, NodeKind::Number(n) if n.parse::<f64>().is_ok_and(|n| n.round() != 0.0))
                    {
                        parts.push(if matches!(*op, op::SLASH | op::PERCENT) {
                            format!("(Not IsNull({divisor}) And ({divisor}) = 0)")
                        } else {
                            format!("(Not IsNull({divisor}) And Round({divisor}) = 0)")
                        });
                    }
                    Some(either(parts))
                }
                _ => self.any([&**left, &**right]),
            },
            NodeKind::If {
                cond,
                then,
                elifs,
                els,
            } => {
                let mut otherwise = els
                    .as_ref()
                    .map_or(Some(String::new()), |e| self.condition(e))?;
                for (cond, body) in elifs.iter().rev() {
                    otherwise = self.branch(cond, self.condition(body)?, otherwise)?;
                }
                self.branch(cond, self.condition(then)?, otherwise)
            }
            NodeKind::Call { name, args } if name.eq_ignore_ascii_case("iif") => {
                let [cond, then, otherwise] = args.as_slice() else {
                    return None;
                };
                self.branch(cond, self.condition(then)?, self.condition(otherwise)?)
            }
            NodeKind::Call { args, .. } => self.any(args),
            NodeKind::Unary { expr, .. } => self.condition(expr),
            NodeKind::Index { base, index } => self.any([&**base, &**index]),
            NodeKind::Array(nodes) | NodeKind::Seq(nodes) => self.any(nodes),
            // A Basic formula returns its value this way. Another variable cannot be followed.
            NodeKind::Assign { name, value } if name.eq_ignore_ascii_case("formula") => {
                self.condition(value)
            }
            NodeKind::Number(_)
            | NodeKind::Str(_)
            | NodeKind::Bool(_)
            | NodeKind::DateLit(_)
            | NodeKind::Ident(_)
            | NodeKind::Reference { .. }
            | NodeKind::Empty => Some(String::new()),
            _ => None,
        }
    }
}

fn either(mut parts: Vec<String>) -> String {
    parts.retain(|p| !p.is_empty());
    match parts.len() {
        0 => String::new(),
        1 => parts.remove(0),
        _ => format!("({})", parts.join(" Or ")),
    }
}
