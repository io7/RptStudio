use rpt_formula::{Node, NodeKind, ResultKind, Span, op};

struct Expression(Span);
impl Expression {
    fn node(&self, kind: NodeKind) -> Node {
        Node::new(kind, self.0)
    }
    fn read(&self, name: &str) -> Node {
        self.node(NodeKind::Ident(name.into()))
    }
    fn text(&self, text: &str) -> Node {
        self.node(NodeKind::Str(text.into()))
    }
    fn number(&self, value: usize) -> Node {
        self.node(NodeKind::Number(value.to_string()))
    }
    fn call(&self, name: &str, args: Vec<Node>) -> Node {
        self.node(NodeKind::Call {
            name: name.into(),
            args,
        })
    }
    fn binary(&self, op: u8, left: Node, right: Node) -> Node {
        self.node(NodeKind::Binary {
            op,
            left: Box::new(left),
            right: Box::new(right),
        })
    }
    fn assign(&self, name: &str, value: Node) -> Node {
        self.node(NodeKind::Assign {
            name: name.into(),
            value: Box::new(value),
        })
    }
    fn choose(&self, condition: Node, yes: Node, no: Node) -> Node {
        self.node(NodeKind::If {
            cond: Box::new(condition),
            then: Box::new(yes),
            elifs: vec![],
            els: Some(Box::new(no)),
        })
    }
}

// SAP applies a digit picture to the two-decimal representation of the amount.
// Extra zero slots pad it, extra optional slots have no digits to consume.
struct NumericPicture {
    decimals: usize,
    integer: String,
    grouped: bool,
}
impl NumericPicture {
    fn parse(mask: &str) -> Option<Self> {
        let (integer, fraction) = mask.split_once('.').unwrap_or((mask, ""));
        if integer.is_empty()
            || mask.len() > 128
            || !integer.bytes().all(|c| matches!(c, b'0' | b'#' | b','))
            || !integer.bytes().any(|c| matches!(c, b'0' | b'#'))
            || !fraction.bytes().all(|c| matches!(c, b'0' | b'#'))
        {
            return None;
        }
        let required = integer.bytes().filter(|c| *c == b'0').count();
        let grouped = integer.contains(',');
        let mut pad = String::new();
        for remaining in (0..required).rev() {
            pad.push('0');
            if grouped && remaining > 0 && remaining % 3 == 0 {
                pad.push(',');
            }
        }
        let decimals = fraction
            .rfind('0')
            .map_or(0, |i| i + 1)
            .max(2.min(fraction.len()));
        Some(Self {
            decimals,
            integer: pad,
            grouped,
        })
    }
    fn format(&self, exp: &Expression, source: Node, kind: ResultKind, sequence: usize) -> Node {
        let amount = format!("\u{1}picture{sequence}");
        let read = || exp.read(&amount);
        let rounded = exp.call("Round", vec![exp.call("CDbl", vec![source]), exp.number(2)]);
        let magnitude = exp.call("Abs", vec![read()]);
        let displayed = if self.decimals < 2 {
            exp.call("Truncate", vec![magnitude, exp.number(self.decimals)])
        } else {
            magnitude
        };
        let format_number = |number, places| {
            let text = exp.call("ToText", vec![number, exp.number(places)]);
            if self.grouped {
                text
            } else {
                exp.call("Replace", vec![text, exp.text(","), exp.text("")])
            }
        };
        let mut value = format_number(displayed, self.decimals);
        if self.integer.len() > 1 {
            let whole = exp.call("Fix", vec![exp.call("Abs", vec![read()])]);
            let digits = format_number(whole, 0);
            let missing = exp.binary(
                op::MINUS,
                exp.number(self.integer.len()),
                exp.call("Len", vec![digits]),
            );
            let pad = exp.call(
                "Left",
                vec![
                    exp.text(&self.integer),
                    exp.choose(
                        exp.binary(op::GT, missing.clone(), exp.number(0)),
                        missing,
                        exp.number(0),
                    ),
                ],
            );
            value = exp.binary(op::AMP, pad, value);
        }
        let negative = exp.binary(op::LT, read(), exp.number(0));
        let (prefix, suffix) = if kind == ResultKind::Currency {
            ("($", ")")
        } else {
            ("-", "")
        };
        let positive = if kind == ResultKind::Currency {
            "$"
        } else {
            ""
        };
        let signed = exp.binary(
            op::AMP,
            exp.choose(negative.clone(), exp.text(prefix), exp.text(positive)),
            value,
        );
        let result = if suffix.is_empty() {
            signed
        } else {
            exp.binary(
                op::AMP,
                signed,
                exp.choose(negative, exp.text(suffix), exp.text("")),
            )
        };
        exp.node(NodeKind::Seq(vec![exp.assign(&amount, rounded), result]))
    }
}

pub(super) fn has_numeric_picture(node: &Node) -> bool {
    matches!(&node.kind, NodeKind::Call { args, .. } if matches!(args.as_slice(),
        [_, Node { kind: NodeKind::Str(mask), .. }] if NumericPicture::parse(mask).is_some()))
}

pub(super) fn format(node: &mut Node, concatenate: bool, kind: ResultKind, sequence: usize) {
    let exp = Expression(node.span);
    if !concatenate
        && kind.is_numeric()
        && let NodeKind::Call { args, .. } = &mut node.kind
        && let [source, mask] = args.as_mut_slice()
        && let NodeKind::Str(text) = &mask.kind
        && let Some(picture) = NumericPicture::parse(text)
    {
        let input = std::mem::replace(source, exp.node(NodeKind::Empty));
        *node = picture.format(&exp, input, kind, sequence);
        return;
    }
    if !matches!(kind, ResultKind::Currency | ResultKind::Unknown) {
        return;
    }

    // The interpreter uses "-$" or "$-" for negative currency. SP40 encloses
    // the entire amount in parentheses. Keep strings such as "-$1" intact.
    let amount = format!("\u{1}amount{sequence}");
    let rendered = format!("\u{1}moneytext{sequence}");
    let mut conversion = std::mem::replace(node, exp.node(NodeKind::Empty));
    if concatenate {
        conversion = exp.call("ToText", vec![conversion]);
    }
    let NodeKind::Call { args, .. } = &mut conversion.kind else {
        unreachable!()
    };
    let source = std::mem::replace(&mut args[0], exp.read(&amount));
    let places = match args.get(1).map(|n| &n.kind) {
        None => Some(2),
        Some(NodeKind::Number(n)) => n.parse::<usize>().ok().filter(|n| *n <= 15),
        _ => None,
    };
    let prefix = || exp.call("Left", vec![exp.read(&rendered), exp.number(2)]);
    let signed = exp.binary(
        op::OR,
        exp.binary(op::EQ, prefix(), exp.text("-$")),
        exp.binary(op::EQ, prefix(), exp.text("$-")),
    );
    let test = if kind == ResultKind::Unknown {
        exp.binary(
            op::AND,
            exp.call("IsNumeric", vec![exp.read(&amount)]),
            signed,
        )
    } else {
        signed
    };
    let magnitude = exp.call("Mid", vec![exp.read(&rendered), exp.number(3)]);
    let bracketed = exp.binary(
        op::AMP,
        exp.binary(op::AMP, exp.text("($"), magnitude.clone()),
        exp.text(")"),
    );
    let negative = if let Some(decimals) = places {
        let rounded = exp.call("Round", vec![exp.read(&amount), exp.number(decimals)]);
        exp.choose(
            exp.binary(op::EQ, rounded, exp.number(0)),
            exp.binary(op::AMP, exp.text("$"), magnitude),
            bracketed,
        )
    } else {
        bracketed
    };
    let result = exp.choose(test, negative, exp.read(&rendered));
    node.kind = NodeKind::Seq(vec![
        exp.assign(&amount, source),
        exp.assign(&rendered, conversion),
        result,
    ]);
}
