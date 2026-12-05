mod basic;
mod currency;
mod functions;
mod ranges;
mod record_layout;

use rpt_formula::eval::{Date, EvalContext, NullTreatment, Time, eval_with};
use rpt_formula::refs::{is_aggregation_function, references_with_syntax};
use rpt_formula::{
    Node, NodeKind, RefKind, ResultKind, Severity, Syntax, TokenKind, ValidationContext, Value,
    VarScope, deduce_type, parse, parse_date_literal, split_reference, tokenize, validate,
};
use serde::{Deserialize, Serialize};
use serde_json::{Value as Json, json};
use std::cell::RefCell;
use std::collections::{BTreeMap, HashMap, HashSet};

#[derive(Deserialize)]
struct Formula {
    text: String,
    #[serde(default, rename = "functionName")]
    function_name: Option<String>,
    #[serde(default)]
    basic: bool,
    #[serde(default, rename = "defaultValuesForNulls")]
    default_values_for_nulls: bool,
    #[serde(default, rename = "resultKind")]
    result_kind: u8,
    #[serde(skip)]
    parsed: RefCell<Option<CompiledFormula>>,
}

// Untyped preview inputs can change from one row to the next. Reuse a compiled
// formula while the reference types used to resolve its operators stay the same.
struct CompiledFormula {
    ast: Result<Node, String>,
    references: HashMap<(RefKind, String), Option<ResultKind>>,
}

#[derive(Serialize)]
struct Variable {
    name: String,
    kind: u8,
    scope: u8,
    assigned: bool,
}

#[derive(Deserialize)]
struct Rule {
    id: String,
    formula: Formula,
    current: Option<String>,
}

#[derive(Serialize)]
struct AdjacentField {
    name: String,
    operation: String,
}

#[derive(Serialize)]
struct GroupField {
    name: String,
    period: String,
}

#[derive(Default)]
struct Bindings {
    numeric_picture: bool,
    array_operation: bool,
    groups: Vec<GroupField>,
    variables: Vec<Variable>,
    assigned_names: HashSet<String>,
    adjacent: Vec<AdjacentField>,
}

#[derive(Deserialize)]
struct PrintScript {
    name: String,
    formula: Formula,
    scope: usize,
    property: Option<String>,
    current: Option<String>,
}

#[derive(Deserialize)]
struct SelectionText {
    record: String,
    group: String,
}

#[derive(Deserialize)]
struct PrintPosition {
    number: u32,
    count: u32,
}

#[derive(Deserialize)]
struct PrintEvent {
    page: Option<PrintPosition>,
    record: Option<PrintPosition>,
    script: usize,
    instance: usize,
    reuse: Option<usize>,
    #[serde(rename = "earlierValues")]
    earlier_values: Option<HashMap<String, usize>>,
    values: BTreeMap<String, Json>,
    #[serde(default, rename = "usePlacedValue")]
    use_placed_value: bool,
}

#[derive(Deserialize)]
struct FormulaNulls {
    fields: HashMap<String, u8>,
    #[serde(rename = "convertDatabase")]
    convert_database: bool,
}

#[derive(Deserialize)]
struct Request {
    nulls: Option<FormulaNulls>,
    #[serde(default, rename = "printNulls")]
    print_nulls: Vec<Option<FormulaNulls>>,
    #[serde(default, rename = "printScripts")]
    print_scripts: Vec<PrintScript>,
    #[serde(default, rename = "printFunctions")]
    print_functions: Vec<HashMap<String, Formula>>,
    #[serde(default, rename = "printSelections")]
    print_selections: Vec<SelectionText>,
    selections: Option<SelectionText>,
    #[serde(default)]
    events: Vec<PrintEvent>,
    rows: Vec<BTreeMap<String, Json>>,
    #[serde(default, rename = "groupSelection")]
    group_selection: bool,
    #[serde(rename = "recordPositions")]
    record_positions: Option<Vec<PrintPosition>>,
    definitions: HashMap<String, Formula>,
    #[serde(default)]
    functions: HashMap<String, Formula>,
    rules: Vec<Rule>,
    #[serde(rename = "reportDate")]
    report_date: String,
    #[serde(rename = "preferInputs")]
    prefer_inputs: bool,
    #[serde(default)]
    checks: Vec<Formula>,
    #[serde(default)]
    types: Option<HashMap<String, u8>>,
    #[serde(default)]
    parameters: Vec<String>,
}

struct Row<'a> {
    page: Option<&'a PrintPosition>,
    record: Option<&'a PrintPosition>,
    has_group_order: bool,
    selections: Option<&'a SelectionText>,
    nulls: Option<&'a FormulaNulls>,
    shared: Option<&'a RefCell<HashMap<String, Value>>>,
    globals: Option<&'a RefCell<HashMap<String, Value>>>,
    values: HashMap<(RefKind, String), Value>,
    definitions: &'a HashMap<String, &'a Formula>,
    functions: &'a HashMap<String, Formula>,
    parameters: &'a HashSet<String>,
    report_date: &'a Value,
    prefer_inputs: bool,
    range_argument: RefCell<Option<Value>>,
    visiting: RefCell<HashSet<String>>,
    error: RefCell<Option<String>>,
    current: Option<&'a str>,
}

impl Row<'_> {
    fn reference_type(&self, kind: RefKind, name: &str) -> Option<ResultKind> {
        let key = name.to_lowercase();
        let known = match kind {
            RefKind::Formula => self
                .definitions
                .get(&key)
                .and_then(|f| ResultKind::from_raw(f.result_kind)),
            RefKind::Field | RefKind::SqlExpr => self
                .nulls
                .and_then(|n| n.fields.get(&key))
                .and_then(|k| ResultKind::from_raw(*k)),
            _ => None,
        };
        if known.is_some_and(|k| k != ResultKind::Unknown) {
            return known;
        }
        match self.values.get(&(kind, key))? {
            Value::Date(_) => Some(ResultKind::Date),
            Value::Time(_) => Some(ResultKind::Time),
            Value::DateTime(..) => Some(ResultKind::DateTime),
            Value::Number(_) => Some(ResultKind::Number),
            Value::Currency(_) => Some(ResultKind::Currency),
            Value::Str(_) => Some(ResultKind::String),
            Value::Bool(_) => Some(ResultKind::Boolean),
            _ => None,
        }
    }

    fn variables(&self, scope: VarScope, name: &str) -> Option<&RefCell<HashMap<String, Value>>> {
        let store = match scope {
            VarScope::Local => return None,
            VarScope::Shared => self.shared,
            VarScope::Global => self.globals,
        };
        if store.is_none() {
            self.error.borrow_mut().get_or_insert_with(|| {
                format!("{scope:?} variable '{name}' needs the report's evaluation order.")
            });
        }
        store
    }
}

impl EvalContext for Row<'_> {
    fn var_get(&self, scope: VarScope, name: &str) -> Option<Value> {
        self.variables(scope, name)?
            .borrow()
            .get(&name.to_lowercase())
            .cloned()
    }

    fn var_set(&self, scope: VarScope, name: &str, value: Value) -> bool {
        if name == ranges::ARGUMENT {
            self.range_argument.replace(Some(value));
            return true;
        }
        if let Some(store) = self.variables(scope, name) {
            store.borrow_mut().insert(name.to_lowercase(), value);
            return true;
        }
        false
    }

    fn null_default(&self, kind: RefKind, name: &str) -> Option<Value> {
        if !matches!(kind, RefKind::Field | RefKind::SqlExpr) {
            return None;
        }
        match self.nulls?.fields.get(&name.to_lowercase())? {
            1 => Some(Value::Number(0.0)),
            2 => Some(Value::Currency(0.0)),
            3 => Some(Value::Bool(false)),
            4 => Some(Value::Date(Date::from_ole_days(0))),
            5 => Some(Value::Time(Time::from_seconds(0))),
            6 => Some(Value::DateTime(
                Date::from_ole_days(0),
                Time::from_seconds(0),
            )),
            7 => Some(Value::Str(String::new())),
            _ => None,
        }
    }

    fn resolve(&self, kind: RefKind, name: &str) -> Option<Value> {
        if let Some(query) = name.strip_prefix(ranges::QUERY) {
            let argument = self.range_argument.take()?;
            return match ranges::query(query, argument) {
                Ok(value) => Some(value),
                Err(message) => {
                    self.error.borrow_mut().get_or_insert(message);
                    None
                }
            };
        }
        if name.starts_with("\u{1}groupname:") {
            if !self.has_group_order {
                *self.error.borrow_mut() =
                    Some("GroupName needs the report's printed groups.".into());
                return None;
            }
            return self.values.get(&(kind, name.to_lowercase())).cloned();
        }
        if name.starts_with('\u{1}') && self.record.is_none() {
            *self.error.borrow_mut() =
                Some("Previous and Next need the neighboring records in print preview.".into());
            return None;
        }
        let key = name.to_lowercase();
        if self.prefer_inputs
            && kind == RefKind::Formula
            && let Some(value) = self.values.get(&(kind, key.clone()))
        {
            return Some(
                match (self.definitions.get(&key).map(|f| f.result_kind), value) {
                    (Some(2), Value::Number(n)) => Value::Currency(*n),
                    _ => value.clone(),
                },
            );
        }
        if kind == RefKind::Formula
            && let Some(formula) = self.definitions.get(&key)
        {
            let mut visiting = self.visiting.borrow_mut();
            if visiting.len() >= 48 || !visiting.insert(key.clone()) {
                *self.error.borrow_mut() =
                    Some(format!("Circular or excessively nested formula: {name}"));
                return None;
            }
            drop(visiting);
            let result = evaluate(formula, self);
            self.visiting.borrow_mut().remove(&key);
            match result {
                Ok(value) => return Some(value),
                Err(error) => {
                    self.error.borrow_mut().get_or_insert(error);
                    return None;
                }
            }
        }
        if let Some(value) = self.values.get(&(kind, key.clone())) {
            return Some(value.clone());
        }
        if kind == RefKind::Parameter && self.parameters.contains(&key) {
            return Some(Value::Null);
        }
        None
    }

    fn special(&self, name: &str) -> Option<Value> {
        if let Some(selection) = self.selections {
            match name {
                "recordselection" => return Some(Value::Str(selection.record.clone())),
                "groupselection" => return Some(Value::Str(selection.group.clone())),
                _ => {}
            }
        }
        if name == "groupnumber" {
            if !self.has_group_order {
                *self.error.borrow_mut() =
                    Some("GroupNumber needs the printed group order.".into());
                return None;
            }
            return self
                .values
                .get(&(RefKind::Field, "\u{1}groupnumber".into()))
                .cloned();
        }
        if let Some(record) = self.record {
            match name {
                "recordnumber" => return Some(Value::Number(f64::from(record.number))),
                "onfirstrecord" => return Some(Value::Bool(record.number == 1)),
                "onlastrecord" => return Some(Value::Bool(record.number == record.count.max(1))),
                _ => {}
            }
        }
        if let Some(page) = self.page {
            match name {
                "pagenumber" => return Some(Value::Number(f64::from(page.number))),
                "totalpagecount" => return Some(Value::Number(f64::from(page.count))),
                "pagenofm" => {
                    return Some(Value::Str(format!(
                        "Page {} of {}",
                        page.number, page.count
                    )));
                }
                _ => {}
            }
        }
        if name.eq_ignore_ascii_case("currentdate") || name.eq_ignore_ascii_case("today") {
            return Some(self.report_date.clone());
        }
        if !name.eq_ignore_ascii_case("currentfieldvalue") {
            return None;
        }
        let (kind, field) = split_reference(self.current?);
        self.resolve(kind, field)
    }
}

// Basic declares report-wide variables as "Shared n As Number" or "Global n As Number".
// Parse those declarations through the Basic Dim grammar. Equal-width replacements keep all
// original spans and diagnostics valid. Restore each scope on its declaration node.
fn parse_script(
    text: &str,
    dialect: Syntax,
) -> (
    Node,
    Vec<rpt_formula::Diagnostic>,
    HashMap<usize, VarScope>,
    basic::Offsets,
) {
    let mut scopes = HashMap::new();
    let joined = match basic::logical_lines(text, dialect) {
        Ok(source) => source,
        Err(error) => {
            return (
                Node::new(NodeKind::Error, Default::default()),
                vec![error],
                scopes,
                Default::default(),
            );
        }
    };
    let (mut normalized, offsets) = basic::group_expressions(joined, dialect);
    if dialect == Syntax::Basic {
        let mut start = true;
        let mut tokens = tokenize(&normalized, dialect).into_iter().peekable();
        while let Some(token) = tokens.next() {
            if start && token.kind == TokenKind::Ident {
                let scope = match token.text.to_ascii_lowercase().as_str() {
                    "shared" => Some(VarScope::Shared),
                    "global" => Some(VarScope::Global),
                    _ => None,
                };
                if let Some(scope) = scope
                    && !tokens.peek().is_some_and(|t| {
                        matches!(
                            t.text.to_ascii_lowercase().as_str(),
                            "numbervar"
                                | "currencyvar"
                                | "booleanvar"
                                | "datevar"
                                | "timevar"
                                | "datetimevar"
                                | "stringvar"
                        )
                    })
                {
                    normalized
                        .to_mut()
                        .replace_range(token.start..token.end, "Dim   ");
                    scopes.insert(token.start, scope);
                }
            }
            start = matches!(
                token.kind,
                TokenKind::Newline | TokenKind::Op(rpt_formula::op::SEMI)
            );
        }
    }
    let (ast, diagnostics) = parse(&normalized, dialect);
    (ast, diagnostics, scopes, offsets)
}

// EvaluateAfter names a scheduling dependency. Evaluating its argument here would run the
// referenced formula again and could increment a print variable twice.
fn order_directives(ast: &mut Node, print_order: bool) -> Result<(), String> {
    match &mut ast.kind {
        NodeKind::Seq(parts) => {
            for part in parts {
                order_directives(part, print_order)?;
            }
        }
        NodeKind::Call { name, args } if name.eq_ignore_ascii_case("evaluateafter") => {
            if !matches!(
                args.as_slice(),
                [Node {
                    kind: NodeKind::Reference {
                        kind: RefKind::Formula,
                        ..
                    },
                    ..
                }]
            ) {
                return Err("EvaluateAfter takes one formula field, for example EvaluateAfter({@SetVariable}).".into());
            }
            if !print_order {
                return Err("EvaluateAfter needs the report's evaluation order.".into());
            }
            ast.kind = NodeKind::Empty;
        }
        _ => {}
    }
    Ok(())
}

fn evaluate(formula: &Formula, row: &Row) -> Result<Value, String> {
    let current = formula.parsed.borrow().as_ref().is_some_and(|saved| {
        saved
            .references
            .iter()
            .all(|((kind, name), expected)| row.reference_type(*kind, name) == *expected)
    });
    if !current {
        let refs = RefCell::new(HashMap::new());
        let lookup = |kind, name: &str| {
            let result = row.reference_type(kind, name);
            refs.borrow_mut().insert((kind, name.to_owned()), result);
            result
        };
        let (mut ast, diagnostics, scopes, _) = parse_script(&formula.text, syntax(formula));
        let compiled = order_directives(&mut ast, row.globals.is_some()).and_then(|()| {
            if let Some(issue) = diagnostics.iter().find(|d| d.severity == Severity::Error) {
                return Err(issue.message.clone());
            }
            functions::compile(
                ast,
                row.functions,
                syntax(formula),
                None,
                None,
                &scopes,
                &lookup,
            )
        });
        formula.parsed.replace(Some(CompiledFormula {
            ast: compiled,
            references: refs.into_inner(),
        }));
    }
    let saved = formula.parsed.borrow();
    let ast = saved.as_ref().unwrap().ast.as_ref().map_err(Clone::clone)?;
    let nulls = if formula.default_values_for_nulls || row.nulls.is_some_and(|n| n.convert_database)
    {
        NullTreatment::DefaultValue
    } else {
        NullTreatment::Exception
    };
    let result = eval_with(ast, row, nulls).map_err(|e| e.to_string())?;
    Ok(match (formula.result_kind, result) {
        (2, Value::Number(n)) => Value::Currency(n),
        (_, value) => value,
    })
}

fn value(input: &Json) -> Result<Value, String> {
    Ok(match input {
        Json::Null => Value::Null,
        Json::Bool(v) => Value::Bool(*v),
        Json::Number(v) => Value::Number(v.as_f64().ok_or("Invalid number")?),
        Json::String(v) => Value::Str(v.clone()),
        Json::Array(list) => Value::Array(list.iter().map(value).collect::<Result<_, _>>()?),
        Json::Object(obj) if obj.len() == 1 && obj.get("currency").is_some_and(Json::is_number) => {
            Value::Currency(obj["currency"].as_f64().ok_or("Invalid currency amount")?)
        }
        Json::Object(obj) if obj.len() == 1 && obj.get("date").and_then(Json::as_str).is_some() => {
            parse_date_literal(obj["date"].as_str().unwrap()).map_err(|e| e.to_string())?
        }
        Json::Object(obj) if obj.contains_key("lower") || obj.contains_key("upper") => {
            if obj.keys().any(|k| {
                !matches!(
                    k.as_str(),
                    "lower" | "upper" | "includeLower" | "includeUpper"
                )
            }) {
                return Err("Unknown range property.".into());
            }
            let bound = |key| obj.get(key).map_or(Ok(Value::Null), value);
            let inclusive = |key| {
                obj.get(key).map_or(Ok(true), |v| {
                    v.as_bool().ok_or("A range inclusion flag must be Boolean.")
                })
            };
            Value::Range {
                lo: Box::new(bound("lower")?),
                hi: Box::new(bound("upper")?),
                lo_incl: inclusive("includeLower")?,
                hi_incl: inclusive("includeUpper")?,
            }
        }
        Json::Object(_) => {
            return Err("Use a scalar, array, range, date or currency value.".into());
        }
    })
}

fn result(value: Value) -> Json {
    match value {
        Value::Bool(x) => json!(x),
        Value::Number(x) | Value::Currency(x) => json!(x),
        Value::Str(x) => json!(x),
        Value::Array(xs) => Json::Array(xs.into_iter().map(result).collect()),
        Value::Null => Json::Null,
        other => json!(other.to_string()),
    }
}

// Keep civil dates typed until the fixed-size cell has applied its native print format.
fn print_result(value: Value) -> Result<Json, String> {
    let iso = match &value {
        Value::Date(d) => format!("{:04}-{:02}-{:02}T00:00:00", d.year, d.month, d.day),
        Value::Time(t) => format!("0001-01-01T{:02}:{:02}:{:02}", t.hour, t.minute, t.second),
        Value::DateTime(d, t) => format!(
            "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}",
            d.year, d.month, d.day, t.hour, t.minute, t.second
        ),
        Value::Array(_) | Value::Bytes(_) | Value::Range { .. } => {
            return Err("A placed print formula must return a scalar value.".into());
        }
        Value::Number(n) | Value::Currency(n) if !n.is_finite() => {
            return Err("The print formula produced a non-finite number.".into());
        }
        _ => return Ok(result(value)),
    };
    Ok(json!({"iso":iso, "display":value.to_string()}))
}

fn syntax(formula: &Formula) -> Syntax {
    if formula.basic {
        Syntax::Basic
    } else {
        Syntax::Crystal
    }
}

fn sigil(kind: RefKind) -> &'static str {
    match kind {
        RefKind::Field => "",
        RefKind::Parameter => "?",
        RefKind::Formula => "@",
        RefKind::RunningTotal => "#",
        RefKind::SqlExpr => "%",
    }
}

// Give the library's operator and built-in return rules the types of evaluated
// operands, including local variables. These declarations are never executed.
fn type_operand(kind: ResultKind, span: rpt_formula::Span) -> Node {
    use rpt_formula::ast::VarKind;
    let scalar = kind.to_scalar();
    let variable = match scalar {
        ResultKind::Number => VarKind::Number,
        ResultKind::Currency => VarKind::Currency,
        ResultKind::Boolean => VarKind::Boolean,
        ResultKind::Date => VarKind::Date,
        ResultKind::Time => VarKind::Time,
        ResultKind::DateTime => VarKind::DateTime,
        ResultKind::String => VarKind::String,
        _ => return Node::new(NodeKind::Empty, span),
    };
    Node::new(
        NodeKind::Declare {
            kind: variable,
            array: scalar != kind,
            scope: VarScope::Local,
            names: vec![],
            init: None,
        },
        span,
    )
}

fn script_result_type(
    node: &Node,
    lookup: &dyn Fn(RefKind, &str) -> Option<ResultKind>,
    variables: &mut HashMap<String, ResultKind>,
) -> ResultKind {
    let operand = |node: &Node, variables: &mut HashMap<String, ResultKind>| {
        type_operand(script_result_type(node, lookup, variables), node.span)
    };
    match &node.kind {
        NodeKind::Seq(nodes) => nodes.iter().fold(ResultKind::Unknown, |_, n| {
            script_result_type(n, lookup, variables)
        }),
        NodeKind::Declare { names, init, .. } => {
            let declared = deduce_type(node, lookup);
            let assigned = init
                .as_ref()
                .map(|v| script_result_type(v, lookup, variables));
            let kind = assigned
                .filter(|k| k.is_range() || k.is_range_array())
                .unwrap_or(declared);
            for name in names {
                variables.insert(name.to_lowercase(), kind);
            }
            kind
        }
        NodeKind::Assign { name, value } => {
            let kind = script_result_type(value, lookup, variables);
            if kind != ResultKind::Unknown {
                variables.insert(name.to_lowercase(), kind);
            }
            kind
        }
        NodeKind::Ident(name) | NodeKind::ReDim { name, .. } => variables
            .get(&name.to_lowercase())
            .copied()
            .unwrap_or_else(|| deduce_type(node, lookup)),
        // An element write keeps the array's type; its value is the assigned value.
        NodeKind::AssignIndex { value, .. } => script_result_type(value, lookup, variables),
        NodeKind::Unary { op, expr } if rpt_formula::op::is_unary_range(*op) => {
            script_result_type(expr, lookup, variables).to_range()
        }
        NodeKind::Binary { op, left, .. } if rpt_formula::op::is_range(*op) => {
            script_result_type(left, lookup, variables).to_range()
        }
        NodeKind::Unary { op, expr } => deduce_type(
            &Node::new(
                NodeKind::Unary {
                    op: *op,
                    expr: Box::new(operand(expr, variables)),
                },
                node.span,
            ),
            lookup,
        ),
        NodeKind::Binary { op, left, right } => deduce_type(
            &Node::new(
                NodeKind::Binary {
                    op: *op,
                    left: Box::new(operand(left, variables)),
                    right: Box::new(operand(right, variables)),
                },
                node.span,
            ),
            lookup,
        ),
        NodeKind::Call { name, .. } if ranges::predicate(&name.to_ascii_lowercase()) => {
            ResultKind::Boolean
        }
        NodeKind::Call { name, args } => deduce_type(
            &Node::new(
                NodeKind::Call {
                    name: name.clone(),
                    args: args.iter().map(|arg| operand(arg, variables)).collect(),
                },
                node.span,
            ),
            lookup,
        ),
        NodeKind::Index { base, index } => {
            let kind = script_result_type(base, lookup, variables);
            kind.subscript_result(script_result_type(index, lookup, variables))
        }
        NodeKind::Array(items) => {
            let mut kind = ResultKind::Unknown;
            for item in items {
                let next = script_result_type(item, lookup, variables);
                if next.is_range() {
                    kind = next;
                } else if kind == ResultKind::Unknown {
                    kind = next;
                }
            }
            kind.to_array()
        }
        NodeKind::If {
            then, elifs, els, ..
        } => {
            let first = script_result_type(then, lookup, variables);
            for (_, body) in elifs {
                script_result_type(body, lookup, variables);
            }
            if let Some(body) = els {
                script_result_type(body, lookup, variables);
            }
            first
        }
        NodeKind::For { body, .. } | NodeKind::While { body, .. } => {
            script_result_type(body, lookup, variables);
            ResultKind::Unknown
        }
        _ => deduce_type(node, lookup),
    }
}

// Recognize a numeric accumulator followed by a separate display expression. The PDF
// converter handles the accumulator in actual print order. Return its original source and
// a display formula that can be wrapped around the resulting running aggregate.
fn formatted_balance(ast: &Node, formula: &Formula, offsets: &basic::Offsets) -> Option<Json> {
    let ast = if formula.basic {
        let NodeKind::Seq(wrapper) = &ast.kind else {
            return None;
        };
        let [body, result] = wrapper.as_slice() else {
            return None;
        };
        if !matches!(&result.kind, NodeKind::Ident(name) if name.eq_ignore_ascii_case("formula")) {
            return None;
        }
        body
    } else {
        ast
    };
    let NodeKind::Seq(statements) = &ast.kind else {
        return None;
    };
    let mut parts = statements
        .iter()
        .filter(|n| !matches!(n.kind, NodeKind::Empty));
    let first = parts.next()?;
    let declaration = if matches!(&first.kind, NodeKind::Ident(s) if s.eq_ignore_ascii_case("whileprintingrecords"))
    {
        parts.next()?
    } else {
        first
    };
    let NodeKind::Declare {
        scope,
        kind,
        array: false,
        names,
        init: None,
    } = &declaration.kind
    else {
        return None;
    };
    if *scope == VarScope::Local
        || names.len() != 1
        || !matches!(
            kind,
            rpt_formula::ast::VarKind::Number | rpt_formula::ast::VarKind::Currency
        )
    {
        return None;
    }
    let name = &names[0];
    let assign = parts.next()?;
    if !matches!(&assign.kind, NodeKind::Assign { name: target, value } if target.eq_ignore_ascii_case(name) && matches!(&value.kind,
        NodeKind::Binary { left, op: rpt_formula::op::PLUS, .. } if matches!(&left.kind,NodeKind::Ident(n) if n.eq_ignore_ascii_case(name))))
    {
        return None;
    }
    let mut output = parts.next()?;
    if parts.next().is_some() {
        return None;
    }
    if formula.basic {
        let NodeKind::Assign {
            name: target,
            value,
        } = &output.kind
        else {
            return None;
        };
        if !target.eq_ignore_ascii_case("formula") {
            return None;
        }
        output = value;
    }
    if matches!(output.kind, NodeKind::Ident(_)) {
        return None;
    }
    let dialect = syntax(formula);
    let snippet = formula
        .text
        .get(offsets.original(output.span.start)..offsets.original(output.span.end))?;
    let tokens = tokenize(snippet, dialect);
    if tokens
        .iter()
        .any(|t| matches!(t.kind, TokenKind::Reference(_)))
    {
        return None;
    }
    let mut display = snippet.to_owned();
    let mut seen = false;
    for token in tokens
        .iter()
        .rev()
        .filter(|t| t.kind == TokenKind::Ident && t.text.eq_ignore_ascii_case(name))
    {
        display.replace_range(token.start..token.end, "{@RptStudioCarriedValue}");
        seen = true;
    }
    if !seen {
        return None;
    }
    let mut numeric = formula
        .text
        .get(..offsets.original(assign.span.end))?
        .to_owned();
    if formula.basic {
        numeric.push_str(&format!("\r\nFormula = {name}"));
    }
    Some(
        json!({ "source": numeric, "display": display, "currency": matches!(kind, rpt_formula::ast::VarKind::Currency) }),
    )
}

fn check(
    formula: &Formula,
    types: Option<&HashMap<String, u8>>,
    functions: &HashMap<String, Formula>,
) -> Json {
    let syntax = syntax(formula);
    let custom = formula.function_name.as_deref();
    let (mut ast, mut diagnostics, scopes, offsets) =
        parse_script(if custom.is_some() { "" } else { &formula.text }, syntax);
    let record_layout = record_layout::analyze(&ast, formula.basic, functions);
    let lookup = |kind, name: &str| {
        types
            .and_then(|t| t.get(&format!("{}{}", sigil(kind), name.to_lowercase())))
            .and_then(|code| ResultKind::from_raw(*code))
    };
    let mut bindings = Bindings::default();
    let compiled = order_directives(&mut ast, true).and_then(|_| {
        functions::compile(
            ast,
            functions,
            syntax,
            custom,
            Some(&mut bindings),
            &scopes,
            &lookup,
        )
    });
    for variable in &mut bindings.variables {
        variable.assigned |= bindings
            .assigned_names
            .contains(&variable.name.to_lowercase());
    }
    let count = custom
        .map(|name| functions::parameter_count(name, formula))
        .transpose();
    let function_error = compiled.as_ref().err().or(count.as_ref().err()).cloned();
    let ast = compiled.unwrap_or_else(|_| Node::new(NodeKind::Error, Default::default()));
    let balance = formatted_balance(&ast, formula, &offsets);
    if types.is_some() {
        diagnostics.extend(validate(
            &ast,
            &ValidationContext::new().with_functions(functions.keys().cloned()),
        ));
    }
    let result_kind = script_result_type(&ast, &lookup, &mut HashMap::new());
    let error = diagnostics
        .iter()
        .find(|d| d.severity == Severity::Error)
        .map(|d| {
            if types.is_none() {
                return d.message.clone();
            }
            let prefix = formula.text.get(..offsets.original(d.start)).unwrap_or("");
            let line = prefix.bytes().filter(|c| *c == b'\n').count() + 1;
            let col = prefix.rsplit('\n').next().unwrap_or("").chars().count() + 1;
            format!("Line {line}, column {col}: {}", d.message)
        });
    let logical = basic::logical_lines(&formula.text, syntax)
        .unwrap_or_else(|_| std::borrow::Cow::Borrowed(&formula.text));
    let references: Vec<Json> = references_with_syntax(&logical, syntax)
        .into_iter()
        .map(|r| {
            let after = r.enclosing_fn.as_deref().is_some_and(|name| name.eq_ignore_ascii_case("evaluateafter"));
            let summary = r
                .enclosing_fn
                .filter(|f| is_aggregation_function(f))
                .map(|f| f.to_lowercase());
            json!({"name": format!("{}{}", sigil(r.kind), r.name), "summary": summary, "after": after})
        })
        .collect();
    let tokens: Vec<_> = tokenize(&logical, syntax)
        .into_iter()
        .filter(|t| !matches!(t.kind, TokenKind::Comment | TokenKind::Newline))
        .collect();
    let mut calls: Vec<_> = tokens
        .windows(2)
        .enumerate()
        .filter_map(|(i, pair)| {
            (pair[0].kind == TokenKind::Ident
                && pair[1].kind == TokenKind::Op(rpt_formula::op::LPAREN)
                && !(i > 0 && tokens[i - 1].text.eq_ignore_ascii_case("function")))
            .then(|| pair[0].text.to_lowercase())
        })
        .collect();
    calls.sort();
    calls.dedup();
    let mut identifiers: Vec<String> = tokens
        .into_iter()
        .filter(|t| t.kind == TokenKind::Ident)
        .map(|t| t.text.to_lowercase())
        .collect();
    identifiers.sort();
    identifiers.dedup();
    json!({"error": function_error.or(error), "references": references, "identifiers": identifiers, "resultKind": result_kind.raw(), "parameterCount":count.ok().flatten(), "calls":calls, "variables":bindings.variables, "adjacent":bindings.adjacent, "groups":bindings.groups, "recordLayout":record_layout, "balance":balance, "numericPicture":bindings.numeric_picture, "arrayOperation":bindings.array_operation})
}

fn preview(input: &[u8]) -> Result<Json, String> {
    let request: Request = serde_json::from_slice(input).map_err(|e| e.to_string())?;
    let functions: HashMap<_, _> = request
        .functions
        .into_iter()
        .map(|(name, f)| (name.to_lowercase(), f))
        .collect();
    if !request.checks.is_empty() {
        return Ok(
            json!({"results": [], "checks": request.checks.iter().map(|f| check(f, request.types.as_ref(), &functions)).collect::<Vec<_>>()}),
        );
    }
    let definitions = request
        .definitions
        .iter()
        .map(|(name, expr)| (name.to_lowercase(), expr))
        .collect();
    let report_date = parse_date_literal(&request.report_date).map_err(|e| e.to_string())?;
    let parameters: HashSet<String> = request
        .parameters
        .iter()
        .map(|p| p.trim_start_matches('?').to_lowercase())
        .collect();
    if !request.print_scripts.is_empty() {
        // The PDF renderer supplies only the events that actually printed, across all
        // linked subreport instances. A new request owns a new shared variable store.
        let shared = RefCell::new(HashMap::new());
        let mut report_globals = HashMap::new();
        let libraries: Vec<HashMap<_, _>> = request
            .print_functions
            .into_iter()
            .map(|lib| {
                lib.into_iter()
                    .map(|(n, f)| (n.to_lowercase(), f))
                    .collect()
            })
            .collect();
        let mut results = Vec::with_capacity(request.events.len());
        let mut placed_value: Option<Value> = None;
        let needed: HashSet<usize> = request
            .events
            .iter()
            .filter_map(|e| e.earlier_values.as_ref())
            .flat_map(|m| m.values().copied())
            .chain(request.events.iter().filter_map(|e| e.reuse))
            .collect();
        let mut printed_values = HashMap::<usize, Value>::new();
        for (index, event) in request.events.into_iter().enumerate() {
            let script = request
                .print_scripts
                .get(event.script)
                .ok_or("Unknown print formula.")?;
            let library = libraries.get(script.scope).ok_or("Unknown print scope.")?;
            if let Some(earlier) = event.reuse {
                let value = printed_values
                    .get(&earlier)
                    .ok_or("The before-reading formula has not run.")?;
                placed_value = Some(value.clone());
                results.push(print_result(value.clone())?);
                continue;
            }
            let mut values = row_values(&event.values)?;
            for (name, earlier) in event.earlier_values.into_iter().flatten() {
                let value = printed_values
                    .get(&earlier)
                    .ok_or("A referenced print formula has not run.")?;
                values.insert((RefKind::Formula, name.to_lowercase()), value.clone());
            }
            if event.use_placed_value {
                let current = script
                    .current
                    .as_deref()
                    .ok_or("No current field for this condition.")?;
                let (kind, name) = split_reference(current);
                let value = placed_value
                    .as_ref()
                    .ok_or("No printed field value for this condition.")?;
                values.insert((kind, name.to_lowercase()), value.clone());
            }
            let row = Row {
                page: event.page.as_ref(),
                record: event.record.as_ref(),
                has_group_order: event.record.is_some(),
                selections: request.print_selections.get(script.scope),
                nulls: request
                    .print_nulls
                    .get(script.scope)
                    .and_then(Option::as_ref),
                values,
                shared: Some(&shared),
                globals: Some(
                    report_globals
                        .entry((script.scope, event.instance))
                        .or_default(),
                ),
                definitions: &definitions,
                functions: library,
                parameters: &parameters,
                report_date: &report_date,
                prefer_inputs: true,
                range_argument: RefCell::default(),
                visiting: RefCell::default(),
                error: RefCell::default(),
                current: script.current.as_deref(),
            };
            let answer = evaluate(&script.formula, &row);
            let result = match row.error.take().map_or(answer, Err) {
                Ok(value) => {
                    if script.property.is_none() {
                        if needed.contains(&index) {
                            printed_values.insert(index, value.clone());
                        }
                        placed_value = Some(value.clone());
                    }
                    print_result(value)
                }
                Err(error)
                    if script.property.is_some()
                        && error.eq_ignore_ascii_case("unsupported: defaultattribute") =>
                {
                    Ok(json!({"default": true}))
                }
                Err(error) => Err(error),
            };
            results.push(result.map_err(|e| format!("@{}: {e}", script.name))?);
        }
        return Ok(json!({"results": results}));
    }
    let mut results = Vec::with_capacity(request.rows.len());
    if let Some(positions) = &request.record_positions
        && positions.len() != request.rows.len()
    {
        return Err("Expected one print position per row.".into());
    }
    for (index, record) in request.rows.iter().enumerate() {
        let mut row = Row {
            page: None,
            record: request
                .record_positions
                .as_ref()
                .map(|positions| &positions[index]),
            has_group_order: request.group_selection,
            selections: request.selections.as_ref(),
            nulls: request.nulls.as_ref(),
            values: row_values(record)?,
            shared: None,
            globals: None,
            definitions: &definitions,
            functions: &functions,
            parameters: &parameters,
            report_date: &report_date,
            prefer_inputs: request.prefer_inputs,
            range_argument: RefCell::default(),
            visiting: RefCell::default(),
            error: RefCell::default(),
            current: None,
        };
        results.push(evaluate_rules(&mut row, &request.rules));
    }
    Ok(json!({"results": results}))
}

fn row_values(
    record: &BTreeMap<String, Json>,
) -> Result<HashMap<(RefKind, String), Value>, String> {
    let mut values = HashMap::new();
    for (key, item) in record {
        let (kind, name) = split_reference(key);
        if values
            .insert(
                (kind, name.to_lowercase()),
                value(item).map_err(|e| format!("{key}: {e}"))?,
            )
            .is_some()
        {
            return Err(format!("Duplicate input field: {key}"));
        }
    }
    Ok(values)
}

fn evaluate_rules<'a>(row: &mut Row<'a>, rules: &'a [Rule]) -> Json {
    let mut results = BTreeMap::new();
    for rule in rules {
        row.current = rule.current.as_deref();
        let evaluated = evaluate(&rule.formula, row);
        let answer = match (evaluated, row.error.take()) {
            (_, Some(error)) => json!({"error": error}),
            (Err(error), None) if error.eq_ignore_ascii_case("unsupported: defaultattribute") => {
                json!({"value": null, "default": true})
            }
            (Err(error), None) => json!({"error": error}),
            (Ok(v), None) => json!({"value": result(v)}),
        };
        results.insert(&rule.id, answer);
    }
    json!(results)
}

// Each .NET preview owns its own Wasm instance. Only these two bounded, linear
// memory buffers cross the boundary. The module has no host imports.
thread_local! {
    static INPUT: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
    static OUTPUT: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
}

#[unsafe(no_mangle)]
pub extern "C" fn input(length: u32) -> u32 {
    INPUT.with_borrow_mut(|buffer| {
        buffer.resize(length as usize, 0);
        buffer.as_mut_ptr() as u32
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn calculate() -> u64 {
    let answer = INPUT.with_borrow(|bytes| preview(bytes).unwrap_or_else(|e| json!({"error":e})));
    OUTPUT.with_borrow_mut(|bytes| {
        *bytes = answer.to_string().into_bytes();
        ((bytes.as_ptr() as u64) << 32) | bytes.len() as u64
    })
}

// The expected values were printed and reopened in SAP Crystal Reports for Visual Studio SP40.
#[cfg(test)]
mod array_tests {
    use super::preview;
    use serde_json::{Value as Json, json};

    const SUBSCRIPT: &str = "A subscript must be between 1 and the size of the array.";
    const DIMENSION: &str = "An array's dimension must be an integer between 1 and 1000.";

    // One rule on one empty record, as the record preview runs a formula.
    fn record(text: &str) -> Json {
        let request = json!({
            "rows": [{}],
            "definitions": {},
            "rules": [{"id": "case", "formula": {"text": text, "basic": true}}],
            "reportDate": "2026-01-01",
            "preferInputs": false
        });
        let answer = preview(request.to_string().as_bytes()).expect("the preview runs");
        answer["results"][0]["case"].clone()
    }

    // One print event of one placed formula, as the PDF renderer runs it.
    fn printed(text: &str) -> Result<Json, String> {
        let request = json!({
            "rows": [],
            "definitions": {},
            "rules": [],
            "reportDate": "2026-01-01",
            "preferInputs": true,
            "printScripts": [{"name": "ArrayAnswer", "formula": {"text": text, "basic": true}, "scope": 0}],
            "printFunctions": [{}],
            "events": [{"script": 0, "instance": 0, "values": {}}]
        });
        preview(request.to_string().as_bytes()).map(|answer| answer["results"][0].clone())
    }

    #[test]
    fn local_arrays_match_sp40() {
        let cases = [
            (
                "Unallocated",
                "Dim a() As Number\nFormula = UBound(a)",
                json!(0.0),
            ),
            (
                "NegativeWrite",
                "Dim a() As Number\na=Array(11,22,33)\na(-1.6)=7\nFormula=a(2)",
                json!(7.0),
            ),
            (
                "HalfRead",
                "Dim a() As Number\na=Array(11,22,33)\nFormula=a(2.5)",
                json!(33.0),
            ),
            (
                "Bounds",
                "Dim a(3) As Number\nFormula = UBound(a)",
                json!(3.0),
            ),
            (
                "Assign",
                "Dim a(3) As Number\na(2) = 41\nFormula = a(2) + 1",
                json!(42.0),
            ),
            (
                "EmptyString",
                "Dim words(2) As String\nFormula = \"[\" & words(1) & \"]\"",
                json!("[]"),
            ),
            (
                "StringWrite",
                "Dim words(2) As String\nwords(1) = \"north\"\nwords(2) = \"star\"\nFormula = words(1) & words(2)",
                json!("northstar"),
            ),
            (
                "ComputeIndex",
                "Dim a(3) As Number\nDim i As Number\ni = 1\na(i+1) = 35\nFormula = a(2)",
                json!(35.0),
            ),
            (
                "Dynamic",
                "Dim a() As Number\nReDim a(3)\na(2) = 41\nFormula = a(2) + UBound(a)",
                json!(44.0),
            ),
            (
                "KeepGrow",
                "Dim a(2) As Number\na(2) = 41\nReDim Preserve a(4)\nFormula = a(2) + a(4)",
                json!(41.0),
            ),
            (
                "KeepShrink",
                "Dim a(3) As Number\na(1) = 41\na(3) = 99\nReDim Preserve a(1)\nFormula = a(1) + UBound(a)",
                json!(42.0),
            ),
            (
                "Reset",
                "Dim a(2) As Number\na(2) = 41\nReDim a(3)\nFormula = a(2)",
                json!(0.0),
            ),
            (
                "FromLiteral",
                "Dim a() As Number\na = Array(5,6,7)\na(2) = 40\nFormula = a(2) + UBound(a)",
                json!(43.0),
            ),
            (
                "Relation",
                "Dim a(1) As Number\na(1) = 4\nIf a(1) = 4 Then\n Formula = 7\nElse\n Formula = 8\nEnd If",
                json!(7.0),
            ),
            (
                "Fraction",
                "Dim a(3) As Number\na(1.6) = 3\nFormula = a(1) + 10 * a(2)",
                json!(30.0),
            ),
        ];
        for (name, text, expected) in cases {
            assert_eq!(record(text), json!({"value": expected}), "{name}");
        }
    }

    #[test]
    fn array_errors_match_sp40() {
        let cases = [
            (
                "FractionalSize",
                "Dim a() As Number\nReDim a(2.5)\nFormula = UBound(a)",
                DIMENSION,
            ),
            (
                "Large",
                "Dim a(1001) As Number\nFormula = UBound(a)",
                DIMENSION,
            ),
            (
                "NegativeBounds",
                "Dim a(3) As Number\nFormula=a(-4)",
                SUBSCRIPT,
            ),
            (
                "IndexZero",
                "Dim a(2) As Number\na(0) = 41\nFormula = a(1)",
                SUBSCRIPT,
            ),
            (
                "IndexLarge",
                "Dim a(2) As Number\na(3) = 41\nFormula = a(1)",
                SUBSCRIPT,
            ),
            (
                "ZeroLength",
                "Dim a() As Number\nReDim a(0)\nFormula = UBound(a)",
                DIMENSION,
            ),
            (
                "WrongType",
                "Dim a(2) As Number\na(1) = \"west\"\nFormula = a(1)",
                "A number is required here.",
            ),
        ];
        for (name, text, expected) in cases {
            assert_eq!(record(text), json!({"error": expected}), "{name}");
        }
    }

    #[test]
    fn shared_and_global_arrays_match_sp40_while_printing() {
        for scope in ["Shared", "Global"] {
            let text = format!("{scope} a() As Number\nReDim a(2)\na(1) = 41\nFormula = a(1) + 1");
            assert_eq!(printed(&text), Ok(json!(42.0)), "{scope}");
            // The record preview has no evaluation order for report variables, as before.
            assert_eq!(
                record(&text),
                json!({"error": format!("{scope} variable 'a' needs the report's evaluation order.")}),
                "{scope}"
            );
        }
    }

    #[test]
    fn element_equality_inside_parentheses_stays_a_comparison() {
        let text = "Dim a(1) As Number\na(1) = 4\nDim b As Boolean\nb = (a(1) = 4)\nFormula = b";
        assert_eq!(record(text), json!({"value": true}));
    }

    #[test]
    fn checker_distinguishes_string_reads_from_array_writes() {
        let target = "A string or an array of values is required here.";
        let array = "An array variable is required here.";
        let index = "A number is required here.";
        let bounds = "A subscript must be between 1 and the length of the string.";
        let cases = [
            (
                false,
                r#"Local StringVar s := "abc"; s[2] := "B"; s"#,
                Some(array),
            ),
            (
                true,
                "Dim s As String\ns(2 To 3)=\"BC\"\nFormula=s",
                Some(array),
            ),
            (false, "Local NumberVar n:=42; n[1]", Some(target)),
            (
                true,
                "Dim d As Date\nd=CDate(2025,1,1)\nFormula=d(1)",
                Some(target),
            ),
            (true, "Formula=True(1)", Some(target)),
            (false, r#""abc"[1 to "2"]"#, Some(index)),
            (
                false,
                r#""abc"["1" to 2]"#,
                Some("A string is required here."),
            ),
            (true, "Formula=\"abc\"(1 To CCur(2))", Some(index)),
            (
                false,
                r#"Local NumberVar Array a:=[1,2]; a[1 to 2]:=3"#,
                Some(index),
            ),
            (
                true,
                "Dim a(1) As String\na(CCur(1))=\"Z\"\nFormula=a(1)",
                Some(index),
            ),
            (false, r#""abc"[65535]"#, Some(bounds)),
            (false, r#"Local StringVar s:="abc"; s[65535]"#, None),
        ];
        let checks: Vec<_> = cases
            .iter()
            .map(|(basic, text, _)| json!({"basic": basic, "text": text}))
            .collect();
        let request = json!({
            "rows": [], "definitions": {}, "rules": [], "reportDate": "2026-01-01",
            "preferInputs": false, "checks": checks,
        });
        let answer = preview(request.to_string().as_bytes()).unwrap();
        let checks = answer["checks"].as_array().unwrap();
        assert_eq!(checks.len(), cases.len());
        for ((_, text, expected), check) in cases.iter().zip(checks) {
            assert_eq!(check["error"].as_str(), *expected, "{text}");
        }
    }
}
