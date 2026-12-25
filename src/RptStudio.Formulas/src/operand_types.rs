//! Finds the calculations of a formula that cannot use the type of a field, a parameter or another formula, such as
//! `{sales.city} * 3` with a text. The library's own check knows the types of literals only. A type that is not known
//! passes. The report keeps such a formula: these problems count only for a formula that the user changes.

use super::{ranges, script_result_type, type_operand};
use rpt_formula::{
    Node, NodeKind, RefKind, ResultKind, Token, TokenKind, ValidationContext, op, validate,
};
use std::collections::HashMap;

pub(super) struct Problem {
    pub(super) message: String,
    pub(super) start: usize,
    end: usize,
}

// These calculate with a number, or with the numbers of a field.
const NUMBER_FUNCTIONS: &[&str] = &[
    "abs",
    "atn",
    "average",
    "ceiling",
    "choose",
    "correlation",
    "cos",
    "covariance",
    "exp",
    "fix",
    "floor",
    "int",
    "log",
    "median",
    "mround",
    "percentofaverage",
    "percentofsum",
    "popstddev",
    "popvariance",
    "remainder",
    "round",
    "roundup",
    "sgn",
    "sin",
    "sqr",
    "stddev",
    "sum",
    "tan",
    "truncate",
    "variance",
    "weightedaverage",
];

/// `untyped` tells whether a declaration names no type for the variable at this place in its list. The parser gives
/// a Basic `Dim x` the type Number, and in `Dim x, y As String` it gives both the type of y.
pub(super) fn problems(
    ast: &Node,
    lookup: &dyn Fn(RefKind, &str) -> Option<ResultKind>,
    untyped: &dyn Fn(&Node, usize) -> bool,
    custom: &dyn Fn(&str) -> bool,
    basic: bool,
) -> Vec<Problem> {
    let mut walk = Walk {
        lookup,
        untyped,
        custom,
        basic,
        variables: HashMap::new(),
        found: Vec::new(),
    };
    walk.visit(ast);
    walk.found
}

struct Walk<'a> {
    lookup: &'a dyn Fn(RefKind, &str) -> Option<ResultKind>,
    untyped: &'a dyn Fn(&Node, usize) -> bool,
    custom: &'a dyn Fn(&str) -> bool,
    basic: bool,
    variables: HashMap<String, ResultKind>,
    found: Vec<Problem>,
}

impl Walk<'_> {
    fn report(&mut self, message: String, node: &Node) {
        let (start, end) = (node.span.start, node.span.end);
        // A Select Case compares its value once for each case.
        if !self
            .found
            .iter()
            .any(|p| p.start == start && p.end == end && p.message == message)
        {
            self.found.push(Problem {
                message,
                start,
                end,
            });
        }
    }

    // The type of an operator or a call, from the types of its operands.
    fn shallow(&self, kind: NodeKind, node: &Node) -> ResultKind {
        script_result_type(
            &Node::new(kind, node.span),
            self.lookup,
            &mut HashMap::new(),
        )
    }

    // The library's own rule, asked with operands of the types that were found.
    fn check(&mut self, kind: NodeKind, node: &Node) {
        let operation = Node::new(kind, node.span);
        for problem in validate(&operation, &ValidationContext::new()) {
            self.report(problem.message, node);
        }
    }

    fn condition(&mut self, node: &Node) {
        let kind = self.visit(node);
        self.condition_of(kind, node);
    }

    fn condition_of(&mut self, kind: ResultKind, node: &Node) {
        let kind = kind.to_scalar();
        if kind == ResultKind::String || temporal(kind) {
            self.report(format!("a condition cannot be {}", noun(kind)), node);
        }
    }

    fn alike(&mut self, first: ResultKind, next: ResultKind, node: &Node) {
        if let (Some(one), Some(other)) = (family(first), family(next))
            && one != other
        {
            self.report(format!("one branch gives {one} and another {other}"), node);
        }
    }

    // Every branch of an If or a Select in Crystal syntax gives the value of the formula, so all have one type.
    fn branch(
        &mut self,
        kind: ResultKind,
        value: bool,
        next: ResultKind,
        body: &Node,
    ) -> (ResultKind, bool) {
        let both = value && gives_value(body);
        if both && !self.basic {
            self.alike(kind, next, body);
        }
        let kind = if kind == ResultKind::Unknown {
            next
        } else {
            kind
        };
        (kind, both)
    }

    fn visit(&mut self, node: &Node) -> ResultKind {
        let operand = |kind| Box::new(type_operand(kind, node.span));
        match &node.kind {
            NodeKind::Seq(nodes) => nodes
                .iter()
                .fold(ResultKind::Unknown, |_, node| self.visit(node)),
            NodeKind::Unparsed(nodes) => {
                for node in nodes {
                    self.visit(node);
                }
                ResultKind::Unknown
            }
            NodeKind::Array(items) => {
                let kinds: Vec<_> = items.iter().map(|item| self.visit(item)).collect();
                kinds
                    .into_iter()
                    .find(|kind| *kind != ResultKind::Unknown)
                    .unwrap_or(ResultKind::Unknown)
                    .to_array()
            }
            NodeKind::Declare { names, init, .. } => {
                let assigned = init.as_ref().map(|value| self.visit(value));
                let declared = rpt_formula::deduce_type(node, self.lookup);
                let assigned = assigned.filter(|value| value.is_range() || value.is_range_array());
                for (place, name) in names.iter().enumerate() {
                    let kind = if (self.untyped)(node, names.len() - 1 - place) {
                        ResultKind::Unknown
                    } else {
                        declared
                    };
                    self.variables
                        .insert(name.to_lowercase(), assigned.unwrap_or(kind));
                }
                assigned.unwrap_or(declared)
            }
            NodeKind::Assign { name, value } => {
                let kind = self.visit(value);
                // Each value of `formula` in Basic syntax is a result of the formula, so all have one type.
                if self.basic
                    && name.eq_ignore_ascii_case("formula")
                    && let Some(first) = self.variables.get("formula").copied()
                {
                    self.alike(first, kind, node);
                }
                // A declared variable keeps its type. In Basic syntax a value gives one to the other variables.
                let known = self.variables.entry(name.to_lowercase()).or_insert(kind);
                if self.basic
                    && *known == ResultKind::Unknown
                    && name.eq_ignore_ascii_case("formula")
                {
                    *known = kind;
                }
                kind
            }
            NodeKind::Ident(name) => match self.variables.get(&name.to_lowercase()) {
                Some(kind) => *kind,
                None => rpt_formula::deduce_type(node, self.lookup),
            },
            NodeKind::ReDim { name, size, .. } => {
                if let Some(size) = size {
                    self.visit(size);
                }
                self.variables
                    .get(&name.to_lowercase())
                    .copied()
                    .unwrap_or(ResultKind::Unknown)
            }
            NodeKind::AssignIndex { index, value, .. } => {
                self.visit(index);
                self.visit(value)
            }
            NodeKind::Index { base, index } => {
                let base = self.visit(base);
                let index = self.visit(index);
                base.subscript_result(index)
            }
            NodeKind::Unary { op: code, expr } => {
                let kind = self.visit(expr);
                if op::is_unary_range(*code) {
                    return kind.to_range();
                }
                let shallow = NodeKind::Unary {
                    op: *code,
                    expr: operand(kind),
                };
                self.check(shallow.clone(), node);
                self.shallow(shallow, node)
            }
            NodeKind::Binary {
                op: code,
                left,
                right,
            } => {
                let l = self.visit(left);
                let r = self.visit(right);
                if op::is_range(*code) {
                    return l.to_range();
                }
                let shallow = NodeKind::Binary {
                    op: *code,
                    left: operand(l),
                    right: operand(r),
                };
                if *code == op::IN {
                    // A value and a list, a range or a text that hold values of another type.
                    let equal = NodeKind::Binary {
                        op: op::EQ,
                        left: operand(l),
                        right: operand(r),
                    };
                    let known = validate(&Node::new(equal, node.span), &ValidationContext::new());
                    if !known.is_empty() {
                        let (l, r) = (noun(l.to_scalar()), noun(r.to_scalar()));
                        self.report(
                            format!("operator `In` cannot be applied to {l} and {r}"),
                            node,
                        );
                    }
                } else {
                    let problems = |l: ResultKind, r: ResultKind| {
                        // Whether Crystal adds a date and a time, or orders True and False, is not known.
                        let (one, other) = (l.to_scalar(), r.to_scalar());
                        let unmeasured = match *code {
                            op::PLUS => temporal(one) && temporal(other),
                            op::LT | op::GT | op::GE | op::LE => {
                                one == ResultKind::Boolean && other == ResultKind::Boolean
                            }
                            _ => false,
                        };
                        if unmeasured {
                            return vec![];
                        }
                        let binary = NodeKind::Binary {
                            op: *code,
                            left: operand(l),
                            right: operand(r),
                        };
                        validate(&Node::new(binary, node.span), &ValidationContext::new())
                    };
                    for problem in problems(l, r) {
                        self.report(problem.message, node);
                    }
                    // No type of the other operand makes `"a" * x` right.
                    let other = |kind| match (l, r) {
                        (ResultKind::Unknown, known) => (known, problems(kind, known)),
                        (known, _) => (known, problems(known, kind)),
                    };
                    let known = other(ResultKind::Unknown).0;
                    if (l == ResultKind::Unknown || r == ResultKind::Unknown)
                        && family(known).is_some()
                        && ANY_TYPE.iter().all(|kind| !other(*kind).1.is_empty())
                    {
                        let message = format!(
                            "operator `{}` cannot be applied to {}",
                            op::symbol(*code),
                            noun(known)
                        );
                        self.report(message, node);
                    }
                }
                self.shallow(shallow, node)
            }
            NodeKind::Call { name, args } => {
                let kinds: Vec<_> = args.iter().map(|arg| self.visit(arg)).collect();
                let function = name.to_ascii_lowercase();
                // The report's own function comes before one of the language with the same name.
                if (self.custom)(&function) {
                    return ResultKind::Unknown;
                }
                if ranges::predicate(&function) {
                    return ResultKind::Boolean;
                }
                if let Some(kind) = kinds.first().map(|kind| kind.to_scalar())
                    && NUMBER_FUNCTIONS.contains(&function.as_str())
                    && (matches!(kind, ResultKind::String | ResultKind::Boolean) || temporal(kind))
                {
                    self.report(
                        format!("function `{name}` cannot be applied to {}", noun(kind)),
                        node,
                    );
                }
                for (place, (kind, arg)) in kinds.iter().zip(args).enumerate() {
                    if function == "iif" && place == 0 || function == "switch" && place % 2 == 0 {
                        self.condition_of(*kind, arg);
                    }
                }
                // The values that one of these functions chooses from. All have one type.
                let choices: Vec<_> = kinds
                    .iter()
                    .zip(args)
                    .enumerate()
                    .filter(|(place, _)| match function.as_str() {
                        "iif" | "choose" => *place > 0,
                        "switch" => place % 2 == 1,
                        _ => false,
                    })
                    .map(|(_, choice)| choice)
                    .collect();
                if let Some((first, _)) = choices.iter().find(|(kind, _)| family(**kind).is_some())
                {
                    for (kind, arg) in &choices {
                        self.alike(**first, **kind, arg);
                    }
                }
                let args = kinds.into_iter().map(|kind| *operand(kind)).collect();
                self.shallow(
                    NodeKind::Call {
                        name: name.clone(),
                        args,
                    },
                    node,
                )
            }
            NodeKind::If {
                cond,
                then,
                elifs,
                els,
            } => {
                self.condition(cond);
                let mut kind = self.visit(then);
                let mut value = gives_value(then);
                for (cond, body) in elifs {
                    self.condition(cond);
                    let next = self.visit(body);
                    (kind, value) = self.branch(kind, value, next, body);
                }
                if let Some(body) = els {
                    let next = self.visit(body);
                    (kind, _) = self.branch(kind, value, next, body);
                }
                kind
            }
            NodeKind::While { cond, body, .. } => {
                self.condition(cond);
                self.visit(body);
                ResultKind::Unknown
            }
            NodeKind::For {
                from,
                to,
                step,
                body,
                ..
            } => {
                self.visit(from);
                self.visit(to);
                if let Some(step) = step {
                    self.visit(step);
                }
                self.visit(body);
                ResultKind::Unknown
            }
            _ => rpt_formula::deduce_type(node, self.lookup),
        }
    }
}

// One of each kind of value that an operand of an unknown type can have.
const ANY_TYPE: [ResultKind; 7] = [
    ResultKind::Number,
    ResultKind::Currency,
    ResultKind::Boolean,
    ResultKind::String,
    ResultKind::Date,
    ResultKind::Time,
    ResultKind::DateTime,
];

fn temporal(kind: ResultKind) -> bool {
    matches!(
        kind,
        ResultKind::Date | ResultKind::Time | ResultKind::DateTime
    )
}

// What a single value is, or nothing for a list, a range or an unknown type.
fn family(kind: ResultKind) -> Option<&'static str> {
    let single = matches!(
        kind,
        ResultKind::Number | ResultKind::Currency | ResultKind::Boolean | ResultKind::String
    ) || temporal(kind);
    single.then(|| noun(kind))
}

// A branch can also be a step, such as an assignment. Whether its type counts is not known.
fn gives_value(node: &Node) -> bool {
    match &node.kind {
        NodeKind::Assign { .. }
        | NodeKind::AssignIndex { .. }
        | NodeKind::Declare { .. }
        | NodeKind::ReDim { .. }
        | NodeKind::For { .. }
        | NodeKind::While { .. } => false,
        // The last step of a list gives its value.
        NodeKind::Seq(nodes) => nodes.last().is_some_and(gives_value),
        NodeKind::If {
            then, elifs, els, ..
        } => {
            gives_value(then)
                && elifs.iter().all(|(_, body)| gives_value(body))
                && els.as_ref().is_none_or(|body| gives_value(body))
        }
        _ => true,
    }
}

/// The names that a formula or a custom function declares itself: its variables and its parameters. Such a name stands
/// before a function or a special field of the language.
pub(super) fn declared(tokens: &[Token], basic: bool) -> Vec<String> {
    let word = |at: Option<usize>, words: &[&str]| {
        at.and_then(|at| tokens.get(at)).is_some_and(|token| {
            token.kind == TokenKind::Ident
                && words
                    .iter()
                    .any(|word| token.text.eq_ignore_ascii_case(word))
        })
    };
    let mut names: Vec<_> = (0..tokens.len())
        .filter(|at| {
            let mut before = at.checked_sub(1);
            // `NumberVar Range Array x` in Crystal syntax, `Dim x` and `x() As Number` in Basic.
            while word(before, &["range", "array"]) {
                before = before.and_then(|at| at.checked_sub(1));
            }
            let empty = tokens.get(at + 1).map(|t| &t.kind) == Some(&TokenKind::Op(op::LPAREN))
                && tokens.get(at + 2).map(|t| &t.kind) == Some(&TokenKind::Op(op::RPAREN));
            tokens[*at].kind == TokenKind::Ident
                && !word(Some(*at), &["range", "array"])
                && (word(before, &VARIABLE_TYPES)
                    || basic
                        && !word(Some(*at), &VARIABLE_TYPES)
                        && (word(before, &SCOPES)
                            || word(Some(if empty { at + 3 } else { at + 1 }), &["as"]))
                    || !word(Some(*at), &VARIABLE_TYPES) && listed(tokens, *at, basic))
        })
        .map(|at| tokens[at].text.to_lowercase())
        .collect();
    names.sort();
    names.dedup();
    names
}

// A later name of `NumberVar a, b` or `Dim a, b`.
fn listed(tokens: &[Token], at: usize, basic: bool) -> bool {
    let comma = |token: &Token| token.kind == TokenKind::Op(op::COMMA);
    let is =
        |token: &Token, words: &[&str]| words.iter().any(|w| token.text.eq_ignore_ascii_case(w));
    at > 0
        && !is(&tokens[at], &["optional", "byval"])
        && comma(&tokens[at - 1])
        && tokens[..at]
            .iter()
            .rev()
            .take_while(|t| t.kind == TokenKind::Ident || comma(t))
            .any(|t| is(t, &VARIABLE_TYPES) || basic && is(t, &SCOPES))
}

const SCOPES: [&str; 4] = ["dim", "local", "global", "shared"];
const VARIABLE_TYPES: [&str; 7] = [
    "numbervar",
    "currencyvar",
    "booleanvar",
    "datevar",
    "timevar",
    "datetimevar",
    "stringvar",
];

fn noun(kind: ResultKind) -> &'static str {
    match kind {
        ResultKind::Number | ResultKind::Currency => "a number",
        ResultKind::Boolean => "a boolean",
        ResultKind::String => "a string",
        _ => "a date/time",
    }
}

#[cfg(test)]
mod tests {
    use crate::preview;
    use serde_json::json;

    fn declared(text: &str, basic: bool) -> serde_json::Value {
        let request = json!({"rows": [], "definitions": {}, "rules": [], "preferInputs": false,
            "checks": [{"text": text, "basic": basic}]});
        preview(request.to_string().as_bytes()).expect("the check runs")["checks"][0]["declared"]
            .clone()
    }

    #[test]
    fn a_formula_names_what_it_declares() {
        for (text, basic, names) in [
            (
                "Local NumberVar Timer := 5; Timer + Rnd",
                false,
                json!(["timer"]),
            ),
            (
                "Global StringVar Range Array a; NumberVar b := 1; b",
                false,
                json!(["a", "b"]),
            ),
            (
                "Function (StringVar filename, optional NumberVar Array n := [1]) filename",
                false,
                json!(["filename", "n"]),
            ),
            (
                "Dim Timer As Number\nShared a() As String\nformula = Timer",
                true,
                json!(["a", "timer"]),
            ),
            (
                "Function F (filename As String, optional n() As Number)\nF = filename\nEnd Function",
                true,
                json!(["filename", "n"]),
            ),
            ("Rnd * Timer", false, json!([])),
            (
                "Local NumberVar a, Timer; Timer",
                false,
                json!(["a", "timer"]),
            ),
            (
                "Dim i, Timer, j As Number\nformula = Timer",
                true,
                json!(["i", "j", "timer"]),
            ),
            ("NumberVar a := Choose(1, 2, Timer); a", false, json!(["a"])),
            (
                "Dim i, Timer\nTimer = 1\nformula = Timer",
                true,
                json!(["i", "timer"]),
            ),
        ] {
            assert_eq!(declared(text, basic), names, "{text}");
        }
    }

    fn problems(text: &str, basic: bool) -> Vec<String> {
        problems_beside(json!({}), text, basic)
    }

    fn problems_beside(functions: serde_json::Value, text: &str, basic: bool) -> Vec<String> {
        let request = json!({
            "rows": [], "definitions": {}, "rules": [], "preferInputs": false,
            "functions": functions,
            "types": {"sales.city": 7, "sales.amount": 1, "sales.day": 4, "sales.clock": 5, "sales.paid": 3, "@num": 1,
                "@text": 7, "?names": 21, "?limits": 22},
            "checks": [{"text": text, "basic": basic}],
        });
        let answer = preview(request.to_string().as_bytes()).expect("the check runs");
        assert_eq!(answer["checks"][0]["error"], json!(null), "{text}");
        answer["checks"][0]["typeProblems"]
            .as_array()
            .expect("a list")
            .iter()
            .map(|p| p["message"].as_str().unwrap_or("").to_owned())
            .collect()
    }

    #[test]
    fn a_function_of_the_report_has_no_type_of_its_own() {
        let own = |text: &str| {
            let functions = json!({"Twice": {"text": "Function (NumberVar n) n * 2", "basic": false},
                "Round": {"text": "Function (StringVar s) Length(s)", "basic": false}});
            problems_beside(functions, text, false)
        };
        for text in [
            "Round({sales.city}) * 2",
            "Twice({sales.amount}) & {sales.city}",
            "Twice({sales.amount}) > {sales.city}",
        ] {
            assert_eq!(own(text), [] as [&str; 0], "{text}");
        }
        // No type that it can have makes this one right.
        assert_eq!(
            own("Round({sales.city}) * {sales.city}"),
            ["operator `*` cannot be applied to a string"]
        );
    }

    #[test]
    fn an_operand_of_an_unknown_type_can_be_the_right_one() {
        for text in [
            "{sales.day} + {#days}",
            "{#days} + {sales.day}",
            "CurrentDate + RecordNumber",
            "{sales.day} - {#days}",
            "{sales.city} + {#days}",
            "{sales.day} > {#days}",
        ] {
            assert_eq!(problems(text, false), [] as [&str; 0], "{text}");
        }
        assert_eq!(
            problems("{sales.day} * {#days}", false),
            ["operator `*` cannot be applied to a date/time"]
        );
        assert_eq!(
            problems("{#days} - {sales.city}", false),
            ["operator `-` cannot be applied to a string"]
        );
        assert_eq!(
            problems("{sales.paid} * {#days}", false),
            ["operator `*` cannot be applied to a boolean"]
        );
        assert_eq!(
            problems("{sales.paid} * {sales.paid}", false),
            ["operator `*` cannot be applied to a boolean and a boolean"]
        );
        for text in [
            "{sales.paid} > {#days}",
            "{sales.paid} And {#days}",
            "{sales.amount} In {#days}",
        ] {
            assert_eq!(problems(text, false), [] as [&str; 0], "{text}");
        }
    }

    #[test]
    fn each_calculation_counts() {
        let message = "operator `*` cannot be applied to a number and a string";
        assert_eq!(
            problems("{sales.amount} * {sales.city} * {@text}", false),
            [message, message]
        );
    }

    #[test]
    fn the_branches_of_a_formula_give_one_type() {
        let message = "one branch gives a number and another a string";
        assert_eq!(
            problems("If {sales.paid} Then 0 Else {@text}", false),
            [message]
        );
        assert_eq!(
            problems(
                "If {sales.paid} Then 0 Else If {sales.amount} > 1 Then 1 Else {@text}",
                false
            ),
            [message]
        );
        assert_eq!(
            problems("Select {sales.amount} Case 1: 0 Default: {@text}", false),
            [message]
        );
        for text in [
            "IIf({sales.paid}, 0, {@text})",
            "Switch({sales.amount} > 1, 0, True, {@text})",
            "Choose({sales.amount}, 0, 1, {@text})",
            "If {sales.paid} Then 0 Else (1; {@text})",
        ] {
            assert_eq!(problems(text, false), [message], "{text}");
        }
        let basic = "If {sales.paid} Then\nformula = 0\nElse\nformula = {@text}\nEnd If";
        assert_eq!(problems(basic, true), [message]);
        let basic = "If {sales.paid} Then\nformula = {#days}\nElseIf {sales.amount} > 1 Then\nformula = {@text}\nElse\nformula = 0\nEnd If";
        assert_eq!(
            problems(basic, true),
            ["one branch gives a string and another a number"]
        );
        for text in [
            "IIf({sales.city}, 1, 2)",
            "Switch({sales.city}, 1, True, 2)",
        ] {
            assert_eq!(
                problems(text, false),
                ["a condition cannot be a string"],
                "{text}"
            );
        }
        assert_eq!(
            problems("Choose({sales.city}, 1, 2)", false),
            ["function `Choose` cannot be applied to a string"]
        );
        for text in [
            "If {sales.paid} Then 0 Else {@num}",
            "If {sales.paid} Then 0 Else CCur(1)",
            "If {sales.paid} Then CurrentDate Else CurrentDateTime",
            "IIf({sales.paid}, 0, {@num})",
            "Switch({sales.amount} > 1, {@text}, True, \"a\")",
            "Choose({sales.amount}, {@num}, CCur(2))",
            "NumberVar n; StringVar s; If {sales.paid} Then n := 1 Else s := \"a\"; n",
        ] {
            assert_eq!(problems(text, false), Vec::<String>::new(), "{text}");
        }
        assert_eq!(
            problems(
                "If {sales.paid} Then\nformula = 1\nElse\nformula = 2\nEnd If",
                true
            ),
            Vec::<String>::new()
        );
    }

    #[test]
    fn a_calculation_with_a_field_of_another_type_is_a_problem() {
        for (text, message) in [
            (
                "{sales.city} * 3",
                "operator `*` cannot be applied to a string and a number",
            ),
            (
                "{@text} > 5",
                "operator `>` cannot be applied to a string and a number",
            ),
            (
                "If {@text} > 5 Then 1 Else 2",
                "operator `>` cannot be applied to a string and a number",
            ),
            (
                "{sales.amount} + \"x\"",
                "operator `+` cannot be applied to a number and a string",
            ),
            (
                "-{sales.city}",
                "operator `-` cannot be applied to a string",
            ),
            (
                "{sales.paid} = 1",
                "operator `=` cannot be applied to a boolean and a number",
            ),
            (
                "{sales.city} in 1 to 5",
                "operator `In` cannot be applied to a string and a number",
            ),
            (
                "{sales.amount} in {?names}",
                "operator `In` cannot be applied to a number and a string",
            ),
            (
                "Round({sales.city}) & \"x\"",
                "function `Round` cannot be applied to a string",
            ),
            (
                "Sum({@text})",
                "function `Sum` cannot be applied to a string",
            ),
            (
                "Local StringVar x := {sales.city}; x * 2",
                "operator `*` cannot be applied to a string and a number",
            ),
            (
                "If {sales.city} Then 1 Else 2",
                "a condition cannot be a string",
            ),
        ] {
            assert_eq!(problems(text, false), [message], "{text}");
        }
        assert_eq!(
            problems("Dim x\nx = {sales.city}\nformula = x * 2", true),
            [] as [&str; 0]
        );
        // A report from Crystal compares m with a number: only s has the type.
        assert_eq!(
            problems(
                "Dim m, s As String\ns = {sales.city}\nm = InStr(s, \"a\")\nformula = m * 2 + s * 3",
                true
            ),
            ["operator `*` cannot be applied to a string and a number"]
        );
        assert_eq!(
            problems("Dim x As String\nx = {sales.city}\nformula = x * 2", true),
            ["operator `*` cannot be applied to a string and a number"]
        );
    }

    #[test]
    fn a_calculation_that_crystal_accepts_or_that_has_an_unknown_type_passes() {
        for text in [
            "{@num} * 3",
            "{sales.city} & {sales.amount}",
            "{sales.city} + \"x\"",
            "{sales.day} + 3",
            "{sales.day} - {sales.day}",
            "{sales.day} + {sales.clock}",
            "{sales.unknown} * 3",
            "{sales.city} in {?names}",
            "{sales.city} = {?names}",
            "{sales.amount} in {?limits}",
            "{sales.city} in \"Oslo Bergen\"",
            "{sales.city} in [\"Oslo\", \"Bergen\"]",
            "Not {sales.paid} And {sales.paid} = True",
            "Count({sales.city}) * 2",
            "Maximum({sales.city}) & \"x\"",
            "Length({sales.city}) * 2",
            "{sales.city}[1 to 2] = \"Os\"",
            "Local NumberVar x := {sales.amount}; x := x + 1; x * 2",
            "Select {sales.city} Case \"Oslo\": 1 Case \"Bergen\", \"Voss\": 2 Default: 3",
        ] {
            assert_eq!(problems(text, false), [] as [&str; 0], "{text}");
        }
        let text = "Dim s\nDim i\nFor i = 1 To 3\n s = s + {sales.city}\nNext i\nformula = s";
        assert_eq!(problems(text, true), [] as [&str; 0]);
    }
}
