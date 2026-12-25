use super::{Formula, basic, syntax};
use rpt_formula::ast::{Resize, VarKind};
use rpt_formula::eval::{self, Value};
use rpt_formula::parser::EXPRESSION_REQUIRED;
use rpt_formula::{
    Node, NodeKind, RefKind, ResultKind, Severity, Span, Syntax, Token, TokenKind, VarScope, op,
    parse, tokenize,
};
use std::borrow::Cow;
use std::collections::{HashMap, HashSet};

struct Parameter {
    name: String,
    kind: VarKind,
    array: bool,
    range: bool,
    default: Option<Node>,
}

impl Parameter {
    fn type_sample(&self, span: Span) -> Node {
        let mut value = Node::new(
            NodeKind::Declare {
                scope: VarScope::Local,
                kind: self.kind,
                array: false,
                names: vec![],
                init: None,
            },
            span,
        );
        if self.range {
            value = Node::new(
                NodeKind::Binary {
                    op: op::RANGE_TO,
                    left: Box::new(value.clone()),
                    right: Box::new(value),
                },
                span,
            );
        }
        if self.array {
            value = Node::new(NodeKind::Array(vec![value]), span);
        }
        value
    }
}

struct Function {
    params: Vec<Parameter>,
    return_type: Option<(VarKind, bool)>,
    body: Node,
}

fn word(token: Option<&Token>, value: &str) -> bool {
    token.is_some_and(|t| t.kind == TokenKind::Ident && t.text.eq_ignore_ascii_case(value))
}

fn parse_body(text: &str, dialect: Syntax) -> Result<Node, String> {
    let (grouped, _) = basic::group_expressions(Cow::Borrowed(text), dialect);
    let (ast, diagnostics) = parse(&grouped, dialect);
    if let Some(error) = diagnostics.iter().find(|d| d.severity == Severity::Error) {
        return Err(error.message.clone());
    }
    Ok(ast)
}

fn kind(text: &str) -> Option<VarKind> {
    match text.to_lowercase().trim_end_matches("var") {
        "boolean" => Some(VarKind::Boolean),
        "currency" => Some(VarKind::Currency),
        "date" => Some(VarKind::Date),
        "datetime" => Some(VarKind::DateTime),
        "time" => Some(VarKind::Time),
        "number" => Some(VarKind::Number),
        "string" => Some(VarKind::String),
        _ => None,
    }
}

fn parameter(tokens: &[Token], text: &str, dialect: Syntax) -> Result<Parameter, String> {
    let equal = tokens
        .iter()
        .position(|t| matches!(t.kind, TokenKind::Op(op::EQ | op::ASSIGN)))
        .unwrap_or(tokens.len());
    let header = &tokens[..equal];
    let array = header.iter().any(|t| {
        word(Some(t), "array")
            || t.kind == TokenKind::Op(op::LBRACKET)
            || dialect == Syntax::Basic && t.kind == TokenKind::Op(op::LPAREN)
    });
    let range = header.iter().any(|t| word(Some(t), "range"));
    let names: Vec<_> = header
        .iter()
        .filter(|t| {
            t.kind == TokenKind::Ident
                && !["optional", "byval", "as", "array", "range"]
                    .iter()
                    .any(|s| t.text.eq_ignore_ascii_case(s))
        })
        .collect();
    let [first, second] = names.as_slice() else {
        return Err("Use a typed function parameter.".into());
    };
    let (name, type_name) = if dialect == Syntax::Basic {
        (*first, *second)
    } else {
        (*second, *first)
    };
    let kind = kind(&type_name.text)
        .ok_or_else(|| format!("Unknown parameter type '{}'.", type_name.text))?;
    if range && kind == VarKind::Boolean {
        return Err("Boolean parameters cannot be ranges.".into());
    }
    let default = if equal < tokens.len() {
        Some(parse_body(
            &text[tokens[equal].end..tokens.last().unwrap().end],
            dialect,
        )?)
    } else {
        None
    };
    Ok(Parameter {
        name: name.text.to_lowercase(),
        kind,
        array,
        range,
        default,
    })
}

fn definition(name: &str, formula: &Formula) -> Result<Function, String> {
    let dialect = syntax(formula);
    let logical = basic::logical_lines(&formula.text, dialect).map_err(|error| error.message)?;
    let text = logical.as_ref();
    let tokens: Vec<_> = tokenize(text, dialect)
        .into_iter()
        .filter(|t| {
            !matches!(
                t.kind,
                TokenKind::Comment | TokenKind::Newline | TokenKind::Eof
            )
        })
        .collect();
    if !word(tokens.first(), "function") {
        return Err("Begin a custom function with Function and its parameter list.".into());
    }
    let mut i = 1;
    if dialect == Syntax::Basic && word(tokens.get(i), name) {
        i += 1;
    }
    if tokens
        .get(i)
        .is_none_or(|t| t.kind != TokenKind::Op(op::LPAREN))
    {
        return Err(format!("Expected a parameter list for function '{name}'."));
    }
    let mut params = Vec::new();
    let mut start = i + 1;
    let mut depth = 0;
    i += 1;
    loop {
        let token = tokens
            .get(i)
            .ok_or("The function parameter list is missing a closing parenthesis.")?;
        match token.kind {
            TokenKind::Op(op::RPAREN | op::COMMA) if depth == 0 => {
                if i > start {
                    params.push(parameter(&tokens[start..i], text, dialect)?);
                } else if token.kind != TokenKind::Op(op::RPAREN) || !params.is_empty() {
                    return Err("Missing function parameter.".into());
                }
                start = i + 1;
                if token.kind == TokenKind::Op(op::RPAREN) {
                    break;
                }
            }
            TokenKind::Op(op::LPAREN | op::LBRACKET) => depth += 1,
            TokenKind::Op(op::RPAREN | op::RBRACKET) => depth -= 1,
            _ => {}
        }
        i += 1;
    }
    let mut seen = HashSet::new();
    if params.len() > 255 || params.iter().any(|p| !seen.insert(&p.name)) {
        return Err("Use distinct function parameters, up to 255 per function.".into());
    }
    let mut return_type = None;
    if dialect == Syntax::Basic && word(tokens.get(i + 1), "as") {
        i += 2;
        let result = tokens
            .get(i)
            .and_then(|t| kind(&t.text))
            .ok_or("Choose a function return type.")?;
        let array = word(tokens.get(i + 1), "array");
        return_type = Some((result, array));
        if array {
            i += 1;
        }
    }
    let end = if dialect == Syntax::Basic {
        let n = tokens.len();
        if n < 2 || !word(tokens.get(n - 2), "end") || !word(tokens.last(), "function") {
            return Err("End the Basic function with End Function.".into());
        }
        tokens[n - 2].start
    } else {
        text.len()
    };
    let body = text
        .get(tokens[i].end..end)
        .ok_or("Missing function body.")?
        .trim();
    if body.is_empty() {
        return Err("Enter a function body.".into());
    }
    let mut ast = parse_body(body, dialect)?;
    if dialect == Syntax::Basic {
        // Basic returns the last assignment to the function's own name.
        let span = ast.span;
        ast = Node::new(
            NodeKind::Seq(vec![
                ast,
                Node::new(NodeKind::Ident(name.to_lowercase()), span),
            ]),
            span,
        );
    }
    Ok(Function {
        params,
        return_type,
        body: ast,
    })
}

pub(super) fn parameter_count(name: &str, formula: &Formula) -> Result<usize, String> {
    Ok(definition(name, formula)?.params.len())
}

pub(super) fn compile(
    mut node: Node,
    functions: &HashMap<String, Formula>,
    dialect: Syntax,
    checking: Option<&str>,
    bindings: Option<&mut super::Bindings>,
    scopes: &HashMap<usize, VarScope>,
    lookup: &dyn Fn(RefKind, &str) -> Option<ResultKind>,
    culture: bool,
) -> Result<Node, String> {
    let mut state = Expansion {
        functions,
        dialect,
        stack: Vec::new(),
        nodes: 0,
        calls: 0,
        bindings,
        scopes,
        lookup,
        variable_types: HashMap::new(),
        declared_numeric: HashMap::new(),
        reads_records: false,
        uses_shared: false,
        culture,
    };
    if let Some(name) = checking {
        // A zero-value declaration for each formal lets us check an uncalled function's body.
        let key = name.to_lowercase();
        let function = definition(name, functions.get(&key).ok_or("Unknown custom function.")?)?;
        let args = function
            .params
            .iter()
            .map(|param| param.type_sample(Span::default()))
            .collect();
        node = Node::new(NodeKind::Call { name: key, args }, Span::default());
    }
    state.expand(&mut node, &mut HashMap::new())?;
    if state.reads_records && state.uses_shared {
        return Err("A shared variable can only be used while printing records.".into());
    }
    Ok(node)
}

struct Expansion<'a, 'b> {
    dialect: Syntax,
    functions: &'a HashMap<String, Formula>,
    stack: Vec<String>,
    nodes: usize,
    calls: usize,
    bindings: Option<&'b mut super::Bindings>,
    scopes: &'a HashMap<usize, VarScope>,
    lookup: &'a dyn Fn(RefKind, &str) -> Option<ResultKind>,
    variable_types: HashMap<String, ResultKind>,
    declared_numeric: HashMap<String, VarKind>,
    reads_records: bool,
    uses_shared: bool,
    // The request describes the current culture: text readers also read its forms (culture.rs).
    culture: bool,
}

impl Expansion<'_, '_> {
    fn coerce_numeric(&mut self, target: VarKind, value: &mut Node) -> Result<(), String> {
        if !matches!(target, VarKind::Number | VarKind::Currency) {
            return Ok(());
        }
        let source = super::script_result_type(value, self.lookup, &mut self.variable_types);
        if target == VarKind::Number && source == ResultKind::Currency {
            return Err("A number is required here. Use CDbl to convert a currency amount.".into());
        }
        if target == VarKind::Currency && matches!(source, ResultKind::Number | ResultKind::Unknown)
        {
            let argument = std::mem::replace(value, Node::new(NodeKind::Empty, value.span));
            value.kind = NodeKind::Call {
                name: "CCur".into(),
                args: vec![argument],
            };
        }
        Ok(())
    }

    // The element type of the array variable `name` (as renamed by `local`) that a ReDim or an
    // element assignment targets. Range arrays and scalars are not resizable arrays.
    fn array_element(&self, name: &str, missing: &str, required: &str) -> Result<VarKind, String> {
        let kind = self
            .variable_types
            .get(&name.to_lowercase())
            .copied()
            .ok_or(missing)?;
        match kind {
            ResultKind::NumberArray => Ok(VarKind::Number),
            ResultKind::CurrencyArray => Ok(VarKind::Currency),
            ResultKind::BooleanArray => Ok(VarKind::Boolean),
            ResultKind::DateArray => Ok(VarKind::Date),
            ResultKind::TimeArray => Ok(VarKind::Time),
            ResultKind::DateTimeArray => Ok(VarKind::DateTime),
            ResultKind::StringArray => Ok(VarKind::String),
            _ => Err(required.into()),
        }
    }

    // A subscript or an array size must be a number.
    fn require_number(&mut self, node: &Node) -> Result<(), String> {
        let kind = super::script_result_type(node, self.lookup, &mut self.variable_types);
        if !matches!(kind, ResultKind::Number | ResultKind::Unknown) {
            return Err("A number is required here.".into());
        }
        Ok(())
    }

    fn check_subscript(&mut self, base: &Node, index: &Node) -> Result<(), String> {
        let target = super::script_result_type(base, self.lookup, &mut self.variable_types);
        if !matches!(target, ResultKind::String | ResultKind::Unknown)
            && !target.is_array()
            && !target.is_range_array()
        {
            return Err("A string or an array of values is required here.".into());
        }
        let operand = super::script_result_type(index, self.lookup, &mut self.variable_types);
        if let NodeKind::Binary { op, right, .. } = &index.kind
            && op::is_range(*op)
        {
            // The lower bound determines the range's type. SAP checks the upper bound
            // against it before using the whole range as a subscript.
            let upper = super::script_result_type(right, self.lookup, &mut self.variable_types);
            if operand == ResultKind::StringRange
                && !matches!(upper, ResultKind::String | ResultKind::Unknown)
            {
                return Err("A string is required here.".into());
            }
            if !matches!(upper, ResultKind::Number | ResultKind::Unknown) {
                return Err("A number is required here.".into());
            }
        }
        if !matches!(
            operand,
            ResultKind::Number | ResultKind::NumberRange | ResultKind::Unknown
        ) {
            return Err("A number is required here.".into());
        }
        if let Some(bindings) = &mut self.bindings {
            // Use the same subscript semantics for record selection, preview and print.
            bindings.array_operation = true;
            if matches!(base.kind, NodeKind::Str(_)) && literal_expression(index, false) {
                let expr = Node::new(
                    NodeKind::Index {
                        base: Box::new(base.clone()),
                        index: Box::new(index.clone()),
                    },
                    base.span,
                );
                rpt_formula::eval::eval(&expr, &rpt_formula::eval::EmptyContext)
                    .map_err(|e| e.to_string())?;
            }
        }
        Ok(())
    }

    // The value written to an element must have the array's element type. Number and
    // Currency elements share the numeric conversions of a declared numeric variable.
    fn check_element(&mut self, element: VarKind, value: &mut Node) -> Result<(), String> {
        let source = super::script_result_type(value, self.lookup, &mut self.variable_types);
        if source.is_array() || source.is_range_array() {
            return Err("This array must be subscripted.  For example: Array [i].".into());
        }
        let (fits, required) = match element {
            VarKind::Number => (source.is_numeric(), "A number is required here."),
            VarKind::Currency => (source.is_numeric(), "A currency amount is required here."),
            VarKind::Boolean => (source == ResultKind::Boolean, "A boolean is required here."),
            VarKind::Date => (source == ResultKind::Date, "A date is required here."),
            VarKind::Time => (source == ResultKind::Time, "A time is required here."),
            VarKind::DateTime => (
                matches!(source, ResultKind::DateTime | ResultKind::Date),
                "A date-time is required here.",
            ),
            VarKind::String => (source == ResultKind::String, "A string is required here."),
        };
        if source != ResultKind::Unknown && !fits {
            return Err(required.into());
        }
        self.coerce_numeric(element, value)
    }

    // SP40 checks a numeric ToText or CStr when the formula is checked: the argument count, the
    // argument types, a picture without digit placeholders and a constant number of decimal
    // places. A variable number of decimal places fails only while printing, so the evaluator
    // checks that one. Other first-argument types keep the general checks.
    fn check_numeric_text(&mut self, args: &[Node]) -> Result<(), String> {
        const STRING_REQUIRED: &str = "A string is required here.";
        let Some(value) = args.first() else {
            return Err("Not enough arguments have been given to this function.".into());
        };
        let value = super::script_result_type(value, self.lookup, &mut self.variable_types);
        if !value.is_numeric() {
            return Ok(());
        }
        if let Some(bindings) = &mut self.bindings {
            bindings.numeric_text = true;
        }
        if args.len() > 4 {
            return Err("Too many arguments have been given to this function.".into());
        }
        let Some(format) = args.get(1) else {
            return Ok(());
        };
        match super::script_result_type(format, self.lookup, &mut self.variable_types) {
            ResultKind::String => {
                if args.len() != 2 {
                    return Err("A number is required here.".into());
                }
                if let Some(Value::Str(picture)) = constant_value(format)
                    && !picture.chars().any(|c| matches!(c, '0' | '#'))
                {
                    return Err("Bad number format string.".into());
                }
                return Ok(());
            }
            ResultKind::Currency
            | ResultKind::Boolean
            | ResultKind::Date
            | ResultKind::Time
            | ResultKind::DateTime => {
                return Err(STRING_REQUIRED.into());
            }
            _ => {}
        }
        let whole_places = |n: f64| n.fract() == 0.0 && (0.0..=10.0).contains(&n);
        if let Some(Value::Number(places)) = constant_value(format)
            && !whole_places(places)
        {
            return Err("The number of decimal places is too large or not an integer.".into());
        }
        for separator in &args[2..] {
            let kind = super::script_result_type(separator, self.lookup, &mut self.variable_types);
            if matches!(
                kind,
                ResultKind::Number
                    | ResultKind::Currency
                    | ResultKind::Boolean
                    | ResultKind::Date
                    | ResultKind::Time
                    | ResultKind::DateTime
            ) {
                return Err(STRING_REQUIRED.into());
            }
        }
        Ok(())
    }

    // Name what the print's own report engine evaluates differently, so that the print uses this one.
    fn note_operation(&mut self, code: u8, left: &Node, right: &Node) {
        if self.bindings.is_none() {
            return;
        }
        let literal = |node: &Node| matches!(node.kind, NodeKind::Str(_));
        // The report engine handles equality with a literal itself.
        let compares = matches!(
            code,
            op::LT
                | op::GT
                | op::GE
                | op::LE
                | op::IN
                | op::LIKE
                | op::STARTS_WITH
                | op::CASE_EQ
                | op::CASE_NE
        ) || matches!(code, op::EQ | op::NE) && !literal(left) && !literal(right);
        let mut is_text = |node: &Node| {
            super::script_result_type(node, self.lookup, &mut self.variable_types).to_scalar()
                == ResultKind::String
        };
        let text_comparison = compares && (is_text(left) || is_text(right));
        let literal_equality = matches!(code, op::EQ | op::NE) && (literal(left) || literal(right));
        // Mod and \ round the divisor first.
        let rounds = matches!(code, op::BACKSLASH | op::MOD);
        let zero_divisor = (rounds || matches!(code, op::SLASH | op::PERCENT))
            && constant_value(right)
                .and_then(|v| v.as_number())
                .is_none_or(|n| if rounds { n.round() } else { n } == 0.0);
        if let Some(bindings) = &mut self.bindings {
            bindings.text_comparison |= text_comparison;
            bindings.literal_equality |= literal_equality;
            bindings.excluded_text |= literal_equality && code == op::NE;
            bindings.zero_divisor |= zero_divisor;
        }
    }

    // A computed or invalid start or length in a text function. A valid constant needs no check.
    fn note_text_function(&mut self, name: &str, args: &[Node]) {
        if self.bindings.is_none() {
            return;
        }
        let valid = |node: &Node, least: f64| {
            constant_value(node)
                .and_then(|v| v.as_number())
                .is_some_and(|n| n >= least && n.fract() == 0.0)
        };
        let computed = match (name, args) {
            ("left" | "right", [_, length]) => !valid(length, 0.0),
            ("mid", [_, start]) | ("instrrev", [_, _, start, ..]) => !valid(start, 1.0),
            ("mid", [_, start, length]) => !valid(start, 1.0) || !valid(length, 0.0),
            // The start comes first. A text there is the shorter form without one.
            ("instr", [first, _, _, ..]) => {
                super::script_result_type(first, self.lookup, &mut self.variable_types)
                    != ResultKind::String
                    && !valid(first, 1.0)
            }
            _ => false,
        };
        if let Some(bindings) = &mut self.bindings {
            bindings.computed_position |= computed;
            // The report engine has no StrCmp.
            bindings.text_comparison |= name == "strcmp";
        }
    }

    fn format_concatenated_currency(&mut self, node: &mut Node) {
        let kind = super::script_result_type(node, self.lookup, &mut self.variable_types);
        if let Some(bindings) = &mut self.bindings {
            bindings.numeric_text |= kind == ResultKind::Currency;
            return;
        }
        if matches!(kind, ResultKind::Currency | ResultKind::Unknown) {
            // The value must be evaluated once, even when it is a currency assignment.
            let value = std::mem::replace(node, Node::new(NodeKind::Empty, node.span));
            node.kind = NodeKind::Call {
                name: "ToText".into(),
                args: vec![value],
            };
        }
    }

    fn expand(
        &mut self,
        node: &mut Node,
        locals: &mut HashMap<String, String>,
    ) -> Result<(), String> {
        if matches!(
            node.kind,
            NodeKind::AssignIndex { .. } | NodeKind::ReDim { .. }
        ) && let Some(bindings) = &mut self.bindings
        {
            bindings.array_operation = true;
        }
        self.nodes += 1;
        if self.nodes > 16000 {
            return Err("The expanded custom functions exceed the formula size limit.".into());
        }
        let local = |name: &mut String, vars: &HashMap<String, String>| {
            if let Some(bound) = vars.get(&name.to_lowercase()) {
                *name = bound.clone();
            }
        };
        if self.stack.is_empty()
            && let NodeKind::Declare { scope, .. } = &mut node.kind
            && let Some(restored) = self.scopes.get(&node.span.start)
        {
            *scope = *restored;
        }
        if self.stack.is_empty() {
            match &node.kind {
                NodeKind::Declare {
                    scope: VarScope::Shared,
                    ..
                } => self.uses_shared = true,
                NodeKind::Ident(name) | NodeKind::Call { name, .. }
                    if name.eq_ignore_ascii_case("BeforeReadingRecords")
                        || name.eq_ignore_ascii_case("WhileReadingRecords") =>
                {
                    self.reads_records = true
                }
                _ => {}
            }
        }
        if self.stack.is_empty()
            && let Some(bindings) = &mut self.bindings
        {
            match &node.kind {
                NodeKind::Declare {
                    names, scope, init, ..
                } if *scope != VarScope::Local => {
                    let kind = rpt_formula::deduce_type(node, &|_, _| None).raw();
                    let scope = u8::from(*scope == VarScope::Global);
                    bindings
                        .variables
                        .extend(names.iter().map(|name| super::Variable {
                            name: name.clone(),
                            kind,
                            scope,
                            assigned: init.is_some(),
                            own: false,
                        }));
                }
                NodeKind::Assign { name, .. }
                | NodeKind::For { var: name, .. }
                | NodeKind::AssignIndex { name, .. } => {
                    bindings.assigned_names.insert(name.to_lowercase());
                }
                // The sizing in `Shared a(2) As Number` only initialises, like a declaration.
                NodeKind::ReDim { name, mode, .. } if *mode != Resize::Initial => {
                    bindings.assigned_names.insert(name.to_lowercase());
                }
                _ => {}
            }
        }
        match &mut node.kind {
            NodeKind::Call { name, args } => {
                for (position, arg) in args.iter_mut().enumerate() {
                    if matches!(&arg.kind, NodeKind::Ident(name) if name.eq_ignore_ascii_case("null"))
                        && !locals.contains_key("null")
                        && !self.variable_types.contains_key("null")
                    {
                        return Err(if position == 0
                            && (self.dialect == Syntax::Crystal
                                || arg.span.end - arg.span.start == "Null".len())
                        {
                            "The ) is missing."
                        } else {
                            EXPRESSION_REQUIRED
                        }
                        .into());
                    }
                    self.expand(arg, locals)?;
                }
                let key = name.to_lowercase();
                let bound = locals.get(&key).map(String::as_str).unwrap_or(&key);
                if self.dialect == Syntax::Basic && self.variable_types.contains_key(bound) {
                    if args.is_empty() {
                        return Err("A number, currency amount, boolean, date, time, date-time, or string is expected here.".into());
                    }
                    if args.len() != 1 {
                        return Err("The ) is missing.".into());
                    }
                    let base = Node::new(NodeKind::Ident(bound.to_owned()), node.span);
                    self.check_subscript(&base, &args[0])?;
                    node.kind = NodeKind::Index {
                        base: Box::new(base),
                        index: Box::new(args.remove(0)),
                    };
                    return Ok(());
                }
                let Some(source) = self.functions.get(&key) else {
                    if key == "array" && self.dialect == Syntax::Basic {
                        node.kind = NodeKind::Array(std::mem::take(args));
                        return Ok(());
                    }
                    if let [Node { kind: NodeKind::Reference { kind: RefKind::Parameter, name }, .. }] = args.as_slice()
                        && (self.lookup)(RefKind::Parameter, name).is_some_and(ResultKind::is_scalar)
                    {
                        match key.as_str() {
                            "ubound" => return Err("An array is required here.".into()),
                            "sum" | "count" | "minimum" | "maximum" => {
                                return Err("This field cannot be summarized.".into());
                            }
                            _ => {}
                        }
                    }
                    if super::ranges::predicate(&key) {
                        if args.len() != 1 {
                            return Err(format!("{name} requires one range or array."));
                        }
                        let operand = super::script_result_type(
                            &args[0],
                            self.lookup,
                            &mut self.variable_types,
                        );
                        if operand.to_scalar() == ResultKind::Boolean
                            || matches!(&args[0].kind, NodeKind::Array(items) if items.is_empty())
                        {
                            return Err(format!("{name} requires a typed range or array."));
                        }
                        if self.bindings.is_none() {
                            let argument = args.remove(0);
                            super::ranges::call(node, &key, argument);
                        }
                        return Ok(());
                    }
                    if !args.is_empty() && super::PrintClock::function(&key).is_some() {
                        return Err("Too many arguments have been given to this function.".into());
                    }
                    if key == "groupname" {
                        return group_name(node, self.bindings.as_deref_mut());
                    }
                    if rpt_formula::is_record_nav(&key) {
                        return adjacent_call(node, self.dialect, self.bindings.as_deref_mut());
                    }
                    self.note_text_function(&key, args);
                    if key == "numerictext" && self.bindings.is_none() {
                        // It asks the same of a text.
                        *name = "IsNumeric".into();
                    }
                    if key == "fix" && args.len() == 2 {
                        // The evaluator's Fix has no decimal places, and its Truncate does the same with them.
                        *name = "Truncate".into();
                    }
                    if matches!(key.as_str(), "totext" | "cstr") {
                        self.check_numeric_text(args)?;
                        return Ok(());
                    }
                    let scalar_argument = match key.as_str() {
                        "len" | "length" => Some((ResultKind::String, "A string is required here.")),
                        "year" | "month" | "day" => {
                            Some((ResultKind::Date, "A date is required here."))
                        }
                        "hour" | "minute" | "second" => {
                            Some((ResultKind::Time, "A time is required here."))
                        }
                        _ => None,
                    };
                    if let (Some((expected, message)), [value]) = (scalar_argument, args.as_slice()) {
                        let actual =
                            super::script_result_type(value, self.lookup, &mut self.variable_types);
                        let accepts_datetime = matches!(expected, ResultKind::Date | ResultKind::Time);
                        if actual != ResultKind::Unknown && actual != expected
                            && !(accepts_datetime && actual == ResultKind::DateTime)
                        {
                            return Err(message.into());
                        }
                    }
                    // Only an evaluation reads the culture; a check keeps the formula as written.
                    let culture = self.culture && self.bindings.is_none();
                    if culture && args.len() == 1 {
                        let reader = match key.as_str() {
                            "tonumber" | "cdbl" | "isnumeric" | "numerictext" => {
                                Some(super::culture::NUMBER)
                            }
                            "isdatetime" | "istime" => Some(super::culture::DATE),
                            _ => None,
                        };
                        if let Some(reader) = reader {
                            let argument = args.remove(0);
                            args.push(super::culture::wrap(argument, reader));
                        }
                    }
                    return calendar_call(node, self.dialect, self.nodes, culture);
                };
                if self.stack.contains(&key) || self.stack.len() >= 24 {
                    return Err(format!(
                        "Circular or excessively nested custom function '{name}'."
                    ));
                }
                let function = definition(&key, source).map_err(|e| format!("{name}: {e}"))?;
                if args.len() > function.params.len() {
                    return Err(format!("Too many arguments for '{name}'."));
                }
                self.calls += 1;
                let prefix = format!("\u{1}{}_{}", self.calls, key);
                let mut bindings = HashMap::from([(key.clone(), format!("{prefix}_return"))]);
                let mut body = function.body;
                let mut statements = Vec::new();
                if let Some((kind, array)) = function.return_type {
                    // A Basic function may concatenate or add to its own default return value.
                    statements.push(Node::new(
                        NodeKind::Declare {
                            scope: VarScope::Local,
                            kind,
                            array,
                            names: vec![bindings[&key].clone()],
                            init: array
                                .then(|| Box::new(Node::new(NodeKind::Array(vec![]), node.span))),
                        },
                        node.span,
                    ));
                }
                let mut actual = std::mem::take(args).into_iter();
                for mut param in function.params {
                    let mut argument =
                        actual
                            .next()
                            .or_else(|| param.default.take())
                            .ok_or_else(|| {
                                format!("Missing argument '{}' for '{name}'.", param.name)
                            })?;
                    let variable = format!("{prefix}_{}", param.name);
                    if !param.array
                        && !param.range
                        && matches!(param.kind, VarKind::Currency | VarKind::Number)
                    {
                        self.coerce_numeric(param.kind, &mut argument)?;
                        self.declared_numeric.insert(variable.clone(), param.kind);
                    }
                    if param.range {
                        let sample = param.type_sample(node.span);
                        let required = super::script_result_type(
                            &sample,
                            self.lookup,
                            &mut self.variable_types,
                        );
                        let received = super::script_result_type(
                            &argument,
                            self.lookup,
                            &mut self.variable_types,
                        );
                        if received != ResultKind::Unknown
                            && (received.to_scalar() != required.to_scalar()
                                || !param.array
                                    && (received.is_array() || received.is_range_array()))
                        {
                            return Err(format!(
                                "Argument '{}' requires a {required:?}.",
                                param.name
                            ));
                        }
                        if self.bindings.is_some() {
                            argument = Node::new(NodeKind::Seq(vec![argument, sample]), node.span);
                        } else {
                            let mut normalized = Node::new(NodeKind::Empty, node.span);
                            super::ranges::call(
                                &mut normalized,
                                if param.array { "range array" } else { "range" },
                                argument,
                            );
                            argument = normalized;
                        }
                    }
                    bindings.insert(param.name, variable.clone());
                    let declaration = Node::new(
                        NodeKind::Declare {
                            scope: VarScope::Local,
                            kind: param.kind,
                            array: param.array,
                            names: vec![variable],
                            init: Some(Box::new(argument)),
                        },
                        node.span,
                    );
                    super::script_result_type(&declaration, self.lookup, &mut self.variable_types);
                    statements.push(declaration);
                }
                self.stack.push(key);
                let caller = std::mem::replace(&mut self.dialect, syntax(source));
                self.expand(&mut body, &mut bindings)?;
                self.dialect = caller;
                self.stack.pop();
                statements.push(body);
                node.kind = NodeKind::Seq(statements);
            }
            NodeKind::Ident(name) => {
                local(name, locals);
                if name.eq_ignore_ascii_case("null") && !self.variable_types.contains_key("null") {
                    return Err(if self.dialect == Syntax::Basic {
                        EXPRESSION_REQUIRED
                    } else {
                        "The remaining text does not appear to be part of the formula."
                    }
                    .into());
                }
            }
            NodeKind::Assign { name, value } => {
                self.expand(value, locals)?;
                local(name, locals);
                if let Some(target) = self.declared_numeric.get(&name.to_lowercase()).copied() {
                    self.coerce_numeric(target, value)?;
                }
            }
            NodeKind::Declare {
                names,
                scope,
                init,
                kind,
                array,
            } => {
                if let Some(init) = init {
                    self.expand(init, locals)?;
                    if !*array {
                        self.coerce_numeric(*kind, init)?;
                    }
                }
                if !self.stack.is_empty() {
                    *scope = VarScope::Local;
                    for name in names.iter_mut() {
                        let key = name.to_lowercase();
                        *name = locals
                            .entry(key.clone())
                            .or_insert_with(|| format!("\u{1}{}_{}", self.calls, key))
                            .clone();
                    }
                }
                if !*array && matches!(kind, VarKind::Currency | VarKind::Number) {
                    for name in names.iter() {
                        self.declared_numeric.insert(name.to_lowercase(), *kind);
                    }
                }
            }
            NodeKind::ReDim {
                name, size, kind, ..
            } => {
                if let Some(size) = size {
                    self.expand(size, locals)?;
                    self.require_number(size)?;
                }
                local(name, locals);
                *kind = Some(self.array_element(
                    name,
                    "A variable name is expected here.",
                    "An array is required here.",
                )?);
            }
            NodeKind::AssignIndex { name, index, value } => {
                self.expand(index, locals)?;
                self.expand(value, locals)?;
                local(name, locals);
                let missing = match self.dialect {
                    Syntax::Crystal => {
                        "The remaining text does not appear to be part of the formula."
                    }
                    Syntax::Basic => "A statement is expected here.",
                };
                let element =
                    self.array_element(name, missing, "An array variable is required here.")?;
                self.require_number(index)?;
                self.check_element(element, value)?;
            }
            NodeKind::Unary { op, expr } => {
                let negates = *op == op::NOT;
                self.expand(expr, locals)?;
                if let Some(bindings) = &mut self.bindings {
                    bindings.excluded_text |= negates && bindings.literal_equality;
                }
            }
            NodeKind::Binary {
                left,
                op: comparison,
                right,
            } if matches!(&left.kind, NodeKind::Ident(name) if name.eq_ignore_ascii_case("is")) => {
                let op = match *comparison {
                    op::GT => op::RANGE_UP_FROM_EXCL,
                    op::GE => op::RANGE_UP_FROM,
                    op::LT => op::RANGE_UP_TO_EXCL,
                    op::LE => op::RANGE_UP_TO,
                    _ => return Err("Use >, >=, < or <= for an open range.".into()),
                };
                self.expand(right, locals)?;
                let expr =
                    std::mem::replace(right, Box::new(Node::new(NodeKind::Empty, node.span)));
                node.kind = NodeKind::Unary { op, expr };
            }
            NodeKind::Binary { op, left, right } => {
                self.expand(left, locals)?;
                self.expand(right, locals)?;
                self.note_operation(*op, left, right);
                if matches!(*op, op::LIKE | op::STARTS_WITH)
                    && self.bindings.is_none()
                    && let NodeKind::Array(patterns) = &mut right.kind
                    && !patterns.is_empty()
                {
                    // {name} Like ["A*", "B*"] is true for any of them.
                    let (op, span) = (*op, node.span);
                    let left = std::mem::replace(&mut **left, Node::new(NodeKind::Empty, span));
                    let mut tests = std::mem::take(patterns).into_iter().map(|pattern| {
                        let kind = NodeKind::Binary {
                            op,
                            left: Box::new(left.clone()),
                            right: Box::new(pattern),
                        };
                        Node::new(kind, span)
                    });
                    let first = tests.next().unwrap();
                    *node = tests.fold(first, |any, test| {
                        let kind = NodeKind::Binary {
                            op: op::OR,
                            left: Box::new(any),
                            right: Box::new(test),
                        };
                        Node::new(kind, span)
                    });
                    return Ok(());
                }
                if self.bindings.is_none() && empty_text_test(*op, left, right) {
                    accept_null(node);
                    return Ok(());
                }
                if *op == op::AMP {
                    self.format_concatenated_currency(left);
                    self.format_concatenated_currency(right);
                }
                if *op == op::PERCENT {
                    if self.dialect == Syntax::Basic {
                        return Err("The percent operator requires Crystal syntax.".into());
                    }
                    let value = std::mem::replace(node, Node::new(NodeKind::Empty, node.span));
                    node.kind = NodeKind::Call {
                        name: "CDbl".into(),
                        args: vec![value],
                    };
                    return Ok(());
                }
                if matches!(*op, op::PLUS | op::CARET) {
                    let first =
                        super::script_result_type(left, self.lookup, &mut self.variable_types);
                    let second =
                        super::script_result_type(right, self.lookup, &mut self.variable_types);
                    if *op == op::CARET {
                        if first == ResultKind::Currency || second == ResultKind::Currency {
                            return Err("Exponentiation requires Number operands. Use CDbl to convert a currency amount.".into());
                        }
                        if let (Some(Value::Number(base)), Some(Value::Number(exponent))) =
                            (constant_value(left), constant_value(right))
                            && base.powf(exponent).abs() > f64::MAX / 100.0
                        {
                            return Err("Numeric overflow.".into());
                        }
                    } else if first == ResultKind::Date && second == ResultKind::Time {
                        let NodeKind::Binary { left, right, .. } =
                            std::mem::replace(&mut node.kind, NodeKind::Empty)
                        else {
                            unreachable!()
                        };
                        node.kind = NodeKind::Call {
                            name: "CDateTime".into(),
                            args: vec![*left, *right],
                        };
                    } else if first.is_temporal() && second.is_temporal() {
                        return Err("Only Date + Time combines two calendar values.".into());
                    }
                }
            }
            NodeKind::Index { base, index } => {
                self.expand(base, locals)?;
                self.expand(index, locals)?;
                self.check_subscript(base, index)?;
            }
            NodeKind::Seq(nodes) | NodeKind::Array(nodes) | NodeKind::Unparsed(nodes) => {
                for child in nodes {
                    self.expand(child, locals)?;
                }
            }
            NodeKind::If {
                cond,
                then,
                elifs,
                els,
            } => {
                self.expand(cond, locals)?;
                self.expand(then, locals)?;
                for (cond, body) in elifs {
                    self.expand(cond, locals)?;
                    self.expand(body, locals)?;
                }
                if let Some(body) = els {
                    self.expand(body, locals)?;
                } else if self.bindings.is_none()
                    && rpt_formula::deduce_type(then, &|_, _| None) == ResultKind::Unknown
                {
                    // Without an Else, the value is the default of the first one's type. The evaluator
                    // does not know the type of a field or a variable there.
                    let kind =
                        super::script_result_type(then, self.lookup, &mut self.variable_types);
                    *els = default_value(kind).map(|kind| Box::new(Node::new(kind, node.span)));
                }
            }
            NodeKind::For {
                var,
                from,
                to,
                step,
                body,
            } => {
                local(var, locals);
                self.expand(from, locals)?;
                self.expand(to, locals)?;
                if let Some(step) = step {
                    self.expand(step, locals)?;
                }
                self.expand(body, locals)?;
            }
            NodeKind::While { cond, body, .. } => {
                self.expand(cond, locals)?;
                self.expand(body, locals)?;
            }
            NodeKind::Reference { .. } if !self.stack.is_empty() => {
                return Err("Pass a report field to a custom function as an argument.".into());
            }
            _ => {}
        }
        if matches!(
            node.kind,
            NodeKind::Declare { .. } | NodeKind::Assign { .. }
        ) {
            super::script_result_type(node, self.lookup, &mut self.variable_types);
        }
        Ok(())
    }
}

// SAP diagnoses invalid subscripts on literal strings when the formula is checked.
// A variable or a field can supply a different string for each record.
fn default_value(kind: ResultKind) -> Option<NodeKind> {
    match kind {
        ResultKind::Number => Some(NodeKind::Number("0".into())),
        ResultKind::Currency => Some(NodeKind::Call {
            name: "CCur".into(),
            args: vec![Node::new(
                NodeKind::Number("0".into()),
                rpt_formula::Span::default(),
            )],
        }),
        ResultKind::Boolean => Some(NodeKind::Bool(false)),
        ResultKind::String => Some(NodeKind::Str(String::new())),
        _ => None,
    }
}

fn literal_expression(node: &Node, strings: bool) -> bool {
    match &node.kind {
        NodeKind::Number(_) => true,
        NodeKind::Str(_) => strings,
        NodeKind::Unary { expr, .. } => literal_expression(expr, strings),
        NodeKind::Binary { left, right, .. } => {
            literal_expression(left, strings) && literal_expression(right, strings)
        }
        _ => false,
    }
}

// Checking a constant count or picture must never read a record or run a user function.
fn constant_value(node: &Node) -> Option<Value> {
    if literal_expression(node, true) {
        eval::eval(node, &eval::EmptyContext).ok()
    } else {
        None
    }
}

// The renderer supplies the field at its sorted position in the containing table.
// The operand identifies a report group. Reading the underlying field here would
// lose date intervals, formula groups and the caption of a Top N remainder.
fn group_name(node: &mut Node, bindings: Option<&mut super::Bindings>) -> Result<(), String> {
    let NodeKind::Call { args, .. } = &node.kind else {
        return Ok(());
    };
    let (field, period) = match args.as_slice() {
        [field] => (field, String::new()),
        [field, period] => match &period.kind {
            NodeKind::Str(value) => (field, value.to_lowercase()),
            _ => return Err("GroupName needs the name of the grouping interval in quotes.".into()),
        },
        _ => return Err("GroupName takes a group field and an optional grouping interval.".into()),
    };
    let NodeKind::Reference {
        kind: kind @ (rpt_formula::RefKind::Field | rpt_formula::RefKind::Formula),
        name,
    } = &field.kind
    else {
        return Err("GroupName needs a database or formula field used by a report group.".into());
    };
    let name = format!("{}{}", super::sigil(*kind), name);
    if let Some(bindings) = bindings {
        bindings.groups.push(super::GroupField { name, period });
        node.kind = NodeKind::Str(String::new());
    } else {
        node.kind = NodeKind::Reference {
            kind: rpt_formula::RefKind::Field,
            name: format!("\u{1}groupname:{period}:{name}"),
        };
    }
    Ok(())
}

fn adjacent_call(
    node: &mut Node,
    dialect: Syntax,
    bindings: Option<&mut super::Bindings>,
) -> Result<(), String> {
    let NodeKind::Call { name, args } = &mut node.kind else {
        return Ok(());
    };
    let operation = match (name.to_ascii_lowercase().as_str(), dialect) {
        ("previous", Syntax::Crystal) | ("previousvalue", Syntax::Basic) => "Previous",
        ("next", Syntax::Crystal) | ("nextvalue", Syntax::Basic) => "Next",
        ("previousisnull", _) => "PreviousIsNull",
        ("nextisnull", _) => "NextIsNull",
        _ => {
            return Err(format!(
                "Use Previous or Next in Crystal syntax and PreviousValue or NextValue in Basic syntax here, instead of {name}."
            ));
        }
    };
    let [field] = args.as_slice() else {
        return Err(format!("{name} takes one field."));
    };
    let NodeKind::Reference {
        kind: kind @ (rpt_formula::RefKind::Field | rpt_formula::RefKind::Formula),
        name: source,
    } = &field.kind
    else {
        return Err(format!("{name} needs a database or formula field."));
    };
    let source = format!("{}{}", super::sigil(*kind), source);
    if let Some(bindings) = bindings {
        bindings.adjacent.push(super::AdjacentField {
            name: source,
            operation: operation.into(),
        });
        // Check the actual field type. Null tests always have a Boolean result.
        node.kind = if operation.ends_with("IsNull") {
            NodeKind::Call {
                name: "IsNull".into(),
                args: vec![field.clone()],
            }
        } else {
            field.kind.clone()
        };
    } else {
        node.kind = NodeKind::Reference {
            kind: rpt_formula::RefKind::Field,
            name: format!("\u{1}{operation}:{source}"),
        };
    }
    Ok(())
}

// SAP exposes Date/Time/DateTime as constructors only in Crystal syntax. Both dialects
// accept the C-prefixed conversions. The native source stays intact in the report.
// With `culture`, the text a conversion reads also takes the current culture's forms (culture.rs).
fn calendar_call(
    node: &mut Node,
    dialect: Syntax,
    sequence: usize,
    culture: bool,
) -> Result<(), String> {
    let NodeKind::Call { name, args } = &mut node.kind else {
        return Ok(());
    };
    let key = name.to_ascii_lowercase();
    let (canonical, allowed) = match key.as_str() {
        "isdate" => ("IsDate", args.len() == 1),
        "date" | "cdate" | "datevalue" => ("CDate", matches!(args.len(), 1 | 3)),
        "time" | "ctime" | "timevalue" => ("CTime", matches!(args.len(), 1 | 3)),
        "datetime" | "cdatetime" | "datetimevalue" => {
            ("CDateTime", matches!(args.len(), 1 | 2 | 3 | 6))
        }
        _ => return Ok(()),
    };
    if dialect == Syntax::Basic && matches!(key.as_str(), "date" | "time" | "datetime") {
        return Err(format!("Use {canonical} in Basic syntax."));
    }
    if !allowed {
        return Err(format!("Invalid number of arguments for {name}."));
    }
    *name = canonical.to_owned();
    let text = |argument: Node| {
        if culture {
            super::culture::wrap(argument, super::culture::DATE)
        } else {
            argument
        }
    };
    if args.len() != 1 || canonical == "CDateTime" {
        if canonical == "CDateTime" && args.len() == 1 {
            let argument = args.remove(0);
            args.push(text(argument));
        }
        return Ok(());
    }
    let span = node.span;
    let mut argument = args.pop().unwrap();
    let arg_kind = rpt_formula::deduce_type(&argument, &|_, _| None);
    if matches!(canonical, "CDate" | "IsDate") {
        argument = monthly_date_text(argument, arg_kind, sequence);
    }
    if canonical == "IsDate" {
        args.push(text(argument));
        return Ok(());
    }
    let call = |func: &str, arg: Node| {
        Node::new(
            NodeKind::Call {
                name: func.to_owned(),
                args: vec![arg],
            },
            span,
        )
    };
    let serial = |arg| {
        if canonical == "CDate" {
            // A fractional date serial is truncated toward zero, including before 1899-12-30.
            call("CDate", call("Fix", arg))
        } else {
            // A numeric time is measured in days. CDateTime extracts its fraction as a clock.
            call("CTime", call("CDateTime", arg))
        }
    };
    use rpt_formula::ResultKind;
    *node = match arg_kind {
        ResultKind::Number | ResultKind::Currency => serial(argument),
        ResultKind::Unknown => {
            // An untyped field or function argument can be a number, string or date-time.
            // Bind once because a statement expression can change report variables.
            let temp = format!("\u{1}calendar{sequence}");
            let read = || Node::new(NodeKind::Ident(temp.clone()), span);
            let assign = Node::new(
                NodeKind::Assign {
                    name: temp.clone(),
                    value: Box::new(argument),
                },
                span,
            );
            let choose = Node::new(
                NodeKind::If {
                    cond: Box::new(call("IsNumeric", read())),
                    then: Box::new(serial(read())),
                    elifs: vec![],
                    els: Some(Box::new(call(canonical, text(read())))),
                },
                span,
            );
            Node::new(NodeKind::Seq(vec![assign, choose]), span)
        }
        _ => call(canonical, text(argument)),
    };
    Ok(())
}

// Crystal accepts the monthly group caption "May - 1998" as May 1, 1998.
// Leave other values in their original type and evaluate the operand only once.
fn monthly_date_text(arg: Node, kind: rpt_formula::ResultKind, sequence: usize) -> Node {
    use rpt_formula::ResultKind;
    if !matches!(kind, ResultKind::Unknown | ResultKind::String) {
        return arg;
    }
    let span = arg.span;
    let string = |text: &str| Node::new(NodeKind::Str(text.into()), span);
    let call = |name: &str, args: Vec<Node>| {
        Node::new(
            NodeKind::Call {
                name: name.into(),
                args,
            },
            span,
        )
    };
    let replace = |value| call("Replace", vec![value, string(" - "), string(" 1, ")]);
    if kind == ResultKind::String {
        return replace(arg);
    }
    let name = format!("\u{1}month{sequence}");
    let read = || Node::new(NodeKind::Ident(name.clone()), span);
    let assign = Node::new(
        NodeKind::Assign {
            name: name.clone(),
            value: Box::new(arg),
        },
        span,
    );
    let contains_separator = Node::new(
        NodeKind::Binary {
            left: Box::new(call(
                "InStr",
                vec![call("ToText", vec![read()]), string(" - ")],
            )),
            op: op::GT,
            right: Box::new(Node::new(NodeKind::Number("0".into()), span)),
        },
        span,
    );
    let converted = Node::new(
        NodeKind::If {
            cond: Box::new(call("IsNull", vec![read()])),
            then: Box::new(read()),
            elifs: vec![(contains_separator, replace(read()))],
            els: Some(Box::new(read())),
        },
        span,
    );
    Node::new(NodeKind::Seq(vec![assign, converted]), span)
}

// `{field} = ""` and `{field} <> ""`, in either order.
pub(super) fn empty_text_test(code: u8, left: &Node, right: &Node) -> bool {
    let field = |n: &Node| {
        matches!(
            n.kind,
            NodeKind::Reference {
                kind: RefKind::Field,
                ..
            }
        )
    };
    let empty = |n: &Node| matches!(&n.kind, NodeKind::Str(text) if text.is_empty());
    matches!(code, op::EQ | op::NE) && (field(left) && empty(right) || empty(left) && field(right))
}

// SP40 takes a null field for an empty text in this one test. Any other read of it ends the formula.
fn accept_null(node: &mut Node) {
    let span = node.span;
    let test = std::mem::replace(node, Node::new(NodeKind::Empty, span));
    let NodeKind::Binary { op, left, right } = &test.kind else {
        return;
    };
    let field = if matches!(left.kind, NodeKind::Str(_)) { right } else { left };
    let null = Node::new(
        NodeKind::Call {
            name: "IsNull".into(),
            args: vec![(**field).clone()],
        },
        span,
    );
    let (left, op) = if *op == op::EQ {
        (null, op::OR)
    } else {
        let expr = Box::new(null);
        (Node::new(NodeKind::Unary { op: op::NOT, expr }, span), op::AND)
    };
    node.kind = NodeKind::Binary {
        op,
        left: Box::new(left),
        right: Box::new(test),
    };
}
