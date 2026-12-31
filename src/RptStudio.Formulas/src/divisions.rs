use super::functions::empty_text_test;
use super::{Formula, basic};
use rpt_formula::eval::is_summary_func;
use rpt_formula::{Node, NodeKind, RefKind, TokenKind, op, tokenize};

// The report engine prints a formula that reads a summary, and it prints a division by zero as the
// infinity sign or as nothing. Write a Crystal condition that holds when the formula reaches such a
// division, so that the print can name it. None: the formula has no division or cannot be followed.
pub(super) fn reached(ast: &Node, formula: &Formula, offsets: &basic::Offsets) -> Option<String> {
    // Basic Select Case statements use the converter's existing restatement.
    let mut cases = Vec::new();
    for token in tokenize(&formula.text, super::syntax(formula)) {
        if formula.basic && token.text.eq_ignore_ascii_case("select") {
            return None;
        }
        if token.text.eq_ignore_ascii_case("case") {
            cases.push(token.start);
        }
    }
    let source = Source {
        text: &formula.text,
        offsets,
        cases,
        basic: formula.basic,
        defaults: formula.default_values_for_nulls,
    };
    source.condition(ast).filter(|c| !c.is_empty())
}

struct Source<'a> {
    text: &'a str,
    offsets: &'a basic::Offsets,
    cases: Vec<usize>,
    basic: bool,
    // Null fields count as zero or as an empty text.
    defaults: bool,
}

impl Source<'_> {
    // The parser lowers each Case to a comparison with a copy of the subject.
    // The span between the operands can include every earlier Case and its result.
    fn case_test(&self, code: u8, left: &Node, right: &Node) -> bool {
        match code {
            op::CASE_EQ | op::CASE_NE => true,
            // A comma-separated list becomes an Or whose tests share their subject.
            op::OR => left.span.start == right.span.start,
            // Relational and range tests share the operators of ordinary expressions.
            op::LT | op::LE | op::GT | op::GE | op::IN => {
                let next = self.cases.partition_point(|&start| start < left.span.end);
                self.cases
                    .get(next)
                    .is_some_and(|&start| start < right.span.start)
            }
            _ => false,
        }
    }

    // A Basic comment, a continued line or the value so far has no place in the condition. The text of a node leaves out
    // the brackets around it, also where they are around a part of it alone, as in (a) Or (b).
    fn text(&self, node: &Node) -> Option<String> {
        if !self.cases.is_empty()
            && !self.basic
            && let NodeKind::Binary { op, left, right } = &node.kind
            && self.case_test(*op, left, right)
        {
            let lhs = self.text(left)?;
            let rhs = self.text(right)?;
            return Some(if *op == op::IN {
                format!("({lhs}) In {rhs}")
            } else {
                format!("({lhs}) {} ({rhs})", op::symbol(*op))
            });
        }
        let text = self
            .text
            .get(self.offsets.original(node.span.start)..self.offsets.original(node.span.end))
            .filter(|text| !self.basic || !text.contains('\n'))?;
        let (mut before, mut open) = (0, 0);
        for token in tokenize(text, super::dialect(self.basic)) {
            match token.kind {
                TokenKind::Op(op::LPAREN) => open += 1,
                TokenKind::Op(op::RPAREN) if open > 0 => open -= 1,
                TokenKind::Op(op::RPAREN) => before += 1,
                TokenKind::Comment if self.basic => return None,
                TokenKind::Ident if self.basic && super::is_result(&token.text) => return None,
                _ => {}
            }
        }
        Some(format!("{}{text}{}", "(".repeat(before), ")".repeat(open)))
    }

    // The conditions of nodes that are evaluated one after the other, and then of `last`. A null
    // field ends the formula, so what follows it is not reached.
    fn sequence<'n>(
        &self,
        nodes: impl IntoIterator<Item = &'n Node>,
        last: String,
    ) -> Option<String> {
        let (mut parts, mut read) = (vec![], vec![]);
        for node in nodes {
            parts.push(guarded(&read, self.condition(node)?));
            self.reads(node, &mut read)?;
        }
        parts.push(guarded(&read, last));
        Some(either(parts))
    }

    // The fields that end the formula where they are null, whatever the branches of the node do.
    fn reads(&self, node: &Node, fields: &mut Vec<String>) -> Option<()> {
        if self.defaults {
            return Some(());
        }
        match &node.kind {
            NodeKind::Reference {
                kind: RefKind::Field,
                ..
            } => {
                let field = self.text(node)?;
                if !fields.contains(&field) {
                    fields.push(field);
                }
            }
            // A null field counts as an empty text here.
            NodeKind::Binary { op, left, right } if empty_text_test(*op, left, right) => {}
            NodeKind::Binary { op, left, right } => {
                self.reads(left, fields)?;
                if !matches!(*op, op::AND | op::OR) {
                    self.reads(right, fields)?;
                }
            }
            NodeKind::If { cond, .. } => self.reads(cond, fields)?,
            NodeKind::Assign { value, .. } => self.reads(value, fields)?,
            NodeKind::Seq(nodes) => {
                for node in nodes {
                    self.reads(node, fields)?;
                }
            }
            NodeKind::Unary { expr, .. } => self.reads(expr, fields)?,
            NodeKind::Call { name, args } => match name.to_lowercase().as_str() {
                "iif" | "switch" | "choose" => self.reads(args.first()?, fields)?,
                // Another record can be missing or null, and the condition cannot tell.
                "previous" | "next" => return None,
                // A null group has a name, and a null test reads no value.
                "groupname" => {}
                name if name.ends_with("isnull") || summarizes(name, args) => {}
                _ => {
                    for arg in args {
                        self.reads(arg, fields)?;
                    }
                }
            },
            _ => {}
        }
        Some(())
    }

    // `then` counts where `cond` holds and `otherwise` where it does not.
    fn branch(&self, cond: &Node, then: String, otherwise: String) -> Option<String> {
        let mut parts = vec![];
        if !then.is_empty() {
            parts.push(format!("(({}) And {then})", self.text(cond)?));
        }
        if !otherwise.is_empty() {
            parts.push(format!("(Not ({}) And {otherwise})", self.text(cond)?));
        }
        self.sequence([cond], either(parts))
    }

    // An empty text: no division here.
    fn condition(&self, node: &Node) -> Option<String> {
        match &node.kind {
            NodeKind::Binary { op, left, right } => match *op {
                op::AND => self.branch(left, self.condition(right)?, String::new()),
                op::OR => self.branch(left, String::new(), self.condition(right)?),
                op::SLASH | op::BACKSLASH | op::MOD | op::PERCENT => {
                    // Mod and \ round the divisor first.
                    let rounds = matches!(*op, op::BACKSLASH | op::MOD);
                    let constant = match &right.kind {
                        NodeKind::Number(n) => n.parse::<f64>().ok(),
                        _ => None,
                    };
                    let divisor = self.text(right)?;
                    // The sequence below already guards a plain field.
                    let present = match &right.kind {
                        NodeKind::Reference {
                            kind: RefKind::Field,
                            ..
                        } => String::new(),
                        _ => format!("Not IsNull({divisor}) And "),
                    };
                    let zero = match constant.map(|n| if rounds { n.round() } else { n }) {
                        Some(n) if n != 0.0 => String::new(),
                        _ if rounds => {
                            format!("({present}Round({divisor}) = 0)")
                        }
                        _ => format!("({present}({divisor}) = 0)"),
                    };
                    self.sequence([&**left, &**right], zero)
                }
                // A long sum is one sequence. Pair by pair, the fields of its first part are read again for each other part.
                _ => {
                    let (mut first, mut parts) = (&**left, vec![&**right]);
                    while let NodeKind::Binary { op, left, right } = &first.kind
                        && matches!(*op, op::PLUS | op::MINUS | op::AMP)
                    {
                        parts.push(right);
                        first = left;
                    }
                    parts.push(first);
                    self.sequence(parts.into_iter().rev(), String::new())
                }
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
            // These evaluate only the value that they return.
            NodeKind::Call { name, args } if name.eq_ignore_ascii_case("iif") => {
                let [cond, then, otherwise] = args.as_slice() else {
                    return None;
                };
                self.branch(cond, self.condition(then)?, self.condition(otherwise)?)
            }
            NodeKind::Call { name, args } if name.eq_ignore_ascii_case("switch") => {
                let mut otherwise = String::new();
                for pair in args.chunks(2).rev() {
                    let [cond, value] = pair else { return None };
                    otherwise = self.branch(cond, self.condition(value)?, otherwise)?;
                }
                Some(otherwise)
            }
            NodeKind::Call { name, args } if name.eq_ignore_ascii_case("choose") => {
                let (index, values) = args.split_first()?;
                let mut parts = vec![];
                for (i, value) in values.iter().enumerate() {
                    let value = self.condition(value)?;
                    if !value.is_empty() {
                        parts.push(format!("(({}) = {} And {value})", self.text(index)?, i + 1));
                    }
                }
                self.sequence([index], either(parts))
            }
            NodeKind::Call { args, .. } => self.sequence(args, String::new()),
            NodeKind::Unary { expr, .. } => self.condition(expr),
            NodeKind::Index { base, index } => self.sequence([&**base, &**index], String::new()),
            NodeKind::Array(nodes) | NodeKind::Seq(nodes) => self.sequence(nodes, String::new()),
            // A Basic formula returns its value this way. Another variable cannot be followed.
            NodeKind::Assign { name, value } if name.eq_ignore_ascii_case("formula") => {
                self.condition(value)
            }
            // The caller fills in the condition of the other formula.
            NodeKind::Reference {
                kind: RefKind::Formula,
                name,
            } => Some(format!("\u{1}@{}\u{1}", name.trim_start_matches('@'))),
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

fn summarizes(name: &str, args: &[Node]) -> bool {
    let first = args.first().map(|n| &n.kind);
    is_summary_func(name) && matches!(first, Some(NodeKind::Reference { .. }))
}

fn guarded(read: &[String], condition: String) -> String {
    if read.is_empty() || condition.is_empty() {
        return condition;
    }
    let present: Vec<_> = read.iter().map(|f| format!("Not IsNull({f})")).collect();
    format!("({} And {condition})", present.join(" And "))
}

fn either(mut parts: Vec<String>) -> String {
    parts.retain(|p| !p.is_empty());
    match parts.len() {
        0 => String::new(),
        1 => parts.remove(0),
        _ => format!("({})", parts.join(" Or ")),
    }
}
