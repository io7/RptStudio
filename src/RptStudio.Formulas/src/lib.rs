mod basic;
mod culture;
mod divisions;
mod earlier_values;
mod functions;
mod operand_types;
mod print_state;
mod ranges;
mod record_layout;
mod report_clock;

use report_clock::{PrintClock, SavedReportClock};
use rpt_formula::eval::{Date, EvalContext, EvalError, NullTreatment, Time, eval_with};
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
    // The formula sets it before it reads it, so no earlier value counts.
    own: bool,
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
    numeric_text: bool,
    joined_number: bool,
    formats_number: bool,
    array_operation: bool,
    text_comparison: bool,
    zero_divisor: bool,
    literal_equality: bool,
    excluded_text: bool,
    computed_position: bool,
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
    index: Option<usize>,
    page: Option<PrintPosition>,
    record: Option<PrintPosition>,
    script: usize,
    instance: usize,
    #[serde(rename = "placedValue")]
    placed_value: Option<usize>,
    #[serde(rename = "earlierValues")]
    earlier_values: Option<HashMap<String, usize>>,
    values: BTreeMap<String, Json>,
}

#[derive(Deserialize)]
struct FormulaNulls {
    fields: HashMap<String, u8>,
    #[serde(rename = "convertDatabase")]
    convert_database: bool,
}

#[derive(Deserialize)]
struct Request {
    modification: Option<SavedReportClock>,
    #[serde(default, rename = "printModifications")]
    print_modifications: Vec<Option<SavedReportClock>>,
    nulls: Option<FormulaNulls>,
    // The report's case option. Text comparisons follow it, and none is made without it.
    #[serde(rename = "ignoreCase")]
    ignore_case: Option<bool>,
    #[serde(default, rename = "printIgnoreCase")]
    print_ignore_case: Vec<Option<bool>>,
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
    #[serde(default, rename = "printState")]
    print_state: print_state::State,
    #[serde(rename = "saveValues")]
    save_values: Option<Vec<usize>>,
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
    report_date: Option<String>,
    #[serde(rename = "fixedPrint")]
    fixed_print: Option<SavedReportClock>,
    #[serde(rename = "reportTime")]
    report_time: Option<String>,
    #[serde(rename = "nowText")]
    now_text: Option<String>,
    #[serde(rename = "preferInputs")]
    prefer_inputs: bool,
    #[serde(default, rename = "traceReads")]
    trace_reads: bool,
    #[serde(default)]
    checks: Vec<Formula>,
    #[serde(default)]
    types: Option<HashMap<String, u8>>,
    #[serde(default)]
    parameters: Vec<String>,
    #[serde(default)]
    culture: Option<culture::Culture>,
}

struct Row<'a> {
    page: Option<&'a PrintPosition>,
    record: Option<&'a PrintPosition>,
    has_group_order: bool,
    selections: Option<&'a SelectionText>,
    nulls: Option<&'a FormulaNulls>,
    ignore_case: Option<bool>,
    shared: Option<&'a RefCell<HashMap<String, Value>>>,
    globals: Option<&'a RefCell<HashMap<String, Value>>>,
    values: HashMap<(RefKind, String), Value>,
    definitions: &'a HashMap<String, &'a Formula>,
    functions: &'a HashMap<String, Formula>,
    parameters: &'a HashSet<String>,
    print_clock: &'a PrintClock,
    modification: Option<&'a SavedReportClock>,
    prefer_inputs: bool,
    reads: Option<RefCell<Reads>>,
    range_argument: RefCell<Option<Value>>,
    visiting: RefCell<HashSet<String>>,
    error: RefCell<Option<RowError>>,
    current: Option<&'a str>,
    culture: Option<&'a culture::Culture>,
}

// A loop can use the same input many times. Keep the first read and the last write,
// in evaluation order, so a later input does not affect an earlier assignment.
#[derive(Default)]
struct Reads {
    order: HashMap<String, usize>,
    next: usize,
    declaring: bool,
}

impl Reads {
    fn input(&mut self, name: String) {
        self.order.entry(name).or_insert(self.next);
        self.next += 1;
    }

    fn finish(self) -> Vec<String> {
        let mut items: Vec<_> = self.order.into_iter().collect();
        items.sort_unstable_by_key(|(_, index)| *index);
        items.into_iter().map(|(name, _)| name).collect()
    }
}

// Retain a native formula failure across named references. An unsupported operation
// or a missing print context still allows the print engine to evaluate the expression.
struct RowError {
    message: String,
    native: bool,
}

impl From<String> for RowError {
    fn from(message: String) -> Self {
        Self {
            message,
            native: false,
        }
    }
}

impl From<&str> for RowError {
    fn from(message: &str) -> Self {
        message.to_owned().into()
    }
}

impl RowError {
    fn answer(self) -> Json {
        if self.native {
            json!({"error": self.message, "nativeError": true})
        } else {
            json!({"error": self.message})
        }
    }
}

impl Row<'_> {
    // A read or print event has no definitions. The kinds of the formulas stand beside those of the fields.
    fn formula_kind(&self, key: &str) -> Option<u8> {
        match self.definitions.get(key) {
            Some(formula) => Some(formula.result_kind),
            None => self.nulls?.fields.get(&format!("@{key}")).copied(),
        }
    }

    fn reference_type(&self, kind: RefKind, name: &str) -> Option<ResultKind> {
        let key = name.to_lowercase();
        let known = match kind {
            RefKind::Formula => self.formula_kind(&key).and_then(ResultKind::from_raw),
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
                format!("{scope:?} variable '{name}' needs the report's evaluation order.").into()
            });
        }
        store
    }
}

// The host orders text, so that a formula and the print's own ranges share one definition: trailing
// spaces do not count, and case counts only when the report heeds it.
#[cfg(target_arch = "wasm32")]
fn compare_text(left: &str, right: &str, ignore_case: bool) -> std::cmp::Ordering {
    #[link(wasm_import_module = "rptstudio")]
    unsafe extern "C" {
        fn compare_text(
            left: *const u8,
            left_length: usize,
            right: *const u8,
            right_length: usize,
            ignore_case: u32,
        ) -> i32;
    }
    // SAFETY: the host reads the two strings and returns. It keeps no pointer.
    let order = unsafe {
        compare_text(
            left.as_ptr(),
            left.len(),
            right.as_ptr(),
            right.len(),
            u32::from(ignore_case),
        )
    };
    order.cmp(&0)
}

// Native tests have no host. They get the same rule in plain character order.
#[cfg(not(target_arch = "wasm32"))]
fn compare_text(left: &str, right: &str, ignore_case: bool) -> std::cmp::Ordering {
    let (left, right) = (left.trim_end_matches(' '), right.trim_end_matches(' '));
    if ignore_case {
        left.to_lowercase().cmp(&right.to_lowercase())
    } else {
        left.cmp(right)
    }
}

impl EvalContext for Row<'_> {
    fn number_separators(&self) -> Option<(&str, &str)> {
        let culture = self.culture?;
        Some((culture.group.as_deref()?, culture.decimal.as_deref()?))
    }

    fn date_and_time(&self) -> (Option<&str>, Option<&str>) {
        self.culture
            .map_or((None, None), |c| (c.short_date.as_deref(), c.time.as_deref()))
    }

    fn compare_text(&self, left: &str, right: &str) -> Option<std::cmp::Ordering> {
        self.ignore_case
            .map(|ignore_case| compare_text(left, right, ignore_case))
    }

    fn ignores_text_case(&self) -> bool {
        self.ignore_case == Some(true)
    }

    fn var_get(&self, scope: VarScope, name: &str) -> Option<Value> {
        let value = self
            .variables(scope, name)?
            .borrow()
            .get(&name.to_lowercase())
            .cloned();
        if let Some(reads) = &self.reads
            && !reads.borrow().declaring
        {
            let mut reads = reads.borrow_mut();
            let key = format!("{scope:?}:{}", name.to_lowercase());
            if !reads.order.contains_key(&format!("set:{key}")) {
                reads.input(format!("get:{key}"));
            }
        }
        value
    }

    fn var_set(&self, scope: VarScope, name: &str, value: Value) -> bool {
        if name == ranges::ARGUMENT {
            self.range_argument.replace(Some(value));
            return true;
        }
        if let Some(store) = self.variables(scope, name) {
            if let Some(reads) = &self.reads
                && !reads.borrow().declaring
            {
                let mut reads = reads.borrow_mut();
                let next = reads.next;
                reads
                    .order
                    .insert(format!("set:{scope:?}:{}", name.to_lowercase()), next);
                reads.next += 1;
            }
            store.borrow_mut().insert(name.to_lowercase(), value);
            return true;
        }
        false
    }

    fn null_default(&self, kind: RefKind, name: &str) -> Option<Value> {
        let key = name.to_lowercase();
        let result_kind = match kind {
            RefKind::Formula => self.formula_kind(&key)?,
            RefKind::Field | RefKind::SqlExpr => *self.nulls?.fields.get(&key)?,
            _ => return None,
        };
        match result_kind {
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

    // SP40 stops the caller when a referenced report formula returns null. Synthetic
    // fields for Previous, Next, GroupName and range queries have their own null handling.
    fn null_ends_formula(&self, kind: RefKind, name: &str) -> bool {
        kind == RefKind::Formula
            || matches!(kind, RefKind::Field | RefKind::SqlExpr) && !name.starts_with('\u{1}')
    }

    fn resolve(&self, kind: RefKind, name: &str) -> Option<Value> {
        if let Some(reads) = &self.reads
            && matches!(name, DECLARE_START | DECLARE_END)
        {
            reads.borrow_mut().declaring = name == DECLARE_START;
            return Some(Value::Bool(false));
        }
        // An empty subreport needs the inputs actually read on this path. A reference
        // in an untaken branch cannot explain why the selection kept no records.
        if let Some(reads) = &self.reads
            && matches!(kind, RefKind::Formula | RefKind::Parameter)
        {
            reads.borrow_mut().input(format!("{}{name}", sigil(kind)));
        }
        if let Some(query) = name.strip_prefix(ranges::QUERY) {
            let argument = self.range_argument.take()?;
            let text = |a: &str, b: &str| self.compare_text(a, b).unwrap_or_else(|| a.cmp(b));
            return match ranges::query(query, argument, &text) {
                Ok(value) => Some(value),
                Err(message) => {
                    self.error.borrow_mut().get_or_insert(message.into());
                    None
                }
            };
        }
        if let Some(reader) = name.strip_prefix(culture::QUERY) {
            let argument = self.range_argument.take()?;
            return Some(culture::read(self.culture, reader, argument));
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
                    Some(format!("Circular or excessively nested formula: {name}").into());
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
        if matches!(name, "modificationdate" | "modificationtime") {
            let Some(clock) = self.modification else {
                *self.error.borrow_mut() =
                    Some("The report has no saved modification timestamp.".into());
                return None;
            };
            if name == "modificationdate" {
                return Some(Value::Date(clock.date()));
            }
            return clock.time().map(Value::Time).or_else(|| {
                *self.error.borrow_mut() =
                    Some("The report's saved modification time is out of range.".into());
                None
            });
        }
        if let Some(read) = PrintClock::function(name) {
            return read(self.print_clock)
                .map_err(|message| {
                    *self.error.borrow_mut() = Some(message.into());
                })
                .ok();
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

fn is_result(name: &str) -> bool {
    name.eq_ignore_ascii_case("formula")
}

// The type of what a Basic formula assigns to Formula.
fn result_type(
    ast: &Node,
    lookup: &dyn Fn(RefKind, &str) -> Option<ResultKind>,
) -> Option<ResultKind> {
    let mut variables = HashMap::new();
    script_result_type(ast, lookup, &mut variables);
    variables.get("formula").copied()
}

// Formula is a variable in Basic syntax. One without a value has the default of its type, as an If without an Else has in
// Crystal syntax. Give it that value first where a statement can read it, or the end can, before every path sets it.
fn start_result(ast: &mut Node, kind: Option<ResultKind>, scopes: &HashMap<usize, VarScope>) {
    if !earlier_values::read(ast, scopes).iter().any(|name| is_result(name)) {
        return;
    }
    let span = ast.span;
    let NodeKind::Seq(parts) = &mut ast.kind else {
        return;
    };
    let [_, result] = parts.as_slice() else {
        return;
    };
    if !matches!(&result.kind, NodeKind::Ident(name) if is_result(name)) {
        return;
    }
    let value = match kind {
        Some(ResultKind::Number) => NodeKind::Number("0".into()),
        Some(ResultKind::Currency) => NodeKind::Call {
            name: "CCur".into(),
            args: vec![Node::new(NodeKind::Number("0".into()), span)],
        },
        Some(ResultKind::Boolean) => NodeKind::Bool(false),
        Some(ResultKind::String) => NodeKind::Str(String::new()),
        _ => NodeKind::Empty,
    };
    let start = NodeKind::Assign {
        name: "formula".into(),
        value: Box::new(Node::new(value, span)),
    };
    parts.insert(0, Node::new(start, span));
}

const DECLARE_START: &str = "\u{1}declare:start";
const DECLARE_END: &str = "\u{1}declare:end";

// The VM loads the old value to initialize a persistent variable, even if the
// next statement replaces it. Ignore those loads only for a declaration whose
// result is discarded. An initializer or a returned declaration is a real use.
fn mark_declarations(ast: &mut Node) {
    let NodeKind::Seq(statements) = &mut ast.kind else {
        return;
    };
    // Basic wraps its statements and the final read of Formula in an outer sequence.
    // Visit the original sequences before adding any diagnostic markers.
    for statement in statements.iter_mut() {
        if matches!(statement.kind, NodeKind::Seq(_)) {
            mark_declarations(statement);
        }
    }
    for statement in statements.iter_mut().rev().skip(1) {
        if let NodeKind::Declare {
            scope, init: None, ..
        } = &statement.kind
            && *scope != VarScope::Local
        {
            let marker = |name: &str| {
                Node::new(
                    NodeKind::Reference {
                        kind: RefKind::Field,
                        name: name.into(),
                    },
                    statement.span,
                )
            };
            statement.kind = NodeKind::Seq(vec![
                marker(DECLARE_START),
                statement.clone(),
                marker(DECLARE_END),
            ]);
        }
    }
}

fn evaluate(formula: &Formula, row: &Row) -> Result<Value, RowError> {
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
            let named = result_type(&ast, &lookup);
            let mut ast = functions::compile(
                ast,
                row.functions,
                syntax(formula),
                None,
                None,
                &scopes,
                &lookup,
                row.culture.is_some(),
            )?;
            // A condition has no type of its own. A custom function has one once its body stands in its place, and it can have the
            // name of a function of Crystal. What stands in the place of some functions of Crystal has none.
            if formula.basic {
                let kind = ResultKind::from_raw(formula.result_kind)
                    .filter(|kind| *kind != ResultKind::Unknown)
                    .or_else(|| result_type(&ast, &lookup).or(named));
                start_result(&mut ast, kind, &scopes);
            }
            if row.reads.is_some() && row.globals.is_some() {
                mark_declarations(&mut ast);
            }
            Ok(ast)
        });
        formula.parsed.replace(Some(CompiledFormula {
            ast: compiled,
            references: refs.into_inner(),
        }));
    }
    let saved = formula.parsed.borrow();
    let ast = saved.as_ref().unwrap().ast.as_ref().map_err(Clone::clone)?;
    let nulls = if row.nulls.is_some_and(|n| n.convert_database) {
        NullTreatment::ConvertDatabase
    } else if formula.default_values_for_nulls {
        NullTreatment::DefaultValue
    } else {
        NullTreatment::Exception
    };
    let result = eval_with(ast, row, nulls).map_err(|error| RowError {
        native: matches!(error, EvalError::Formula(_) | EvalError::DivideByZero),
        message: error.to_string(),
    })?;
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
        // A zero has no sign in print, also after -{amount}.
        Value::Number(x) | Value::Currency(x) => json!(x + 0.0),
        Value::Str(x) => json!(x),
        Value::Array(xs) => Json::Array(xs.into_iter().map(result).collect()),
        Value::Null => Json::Null,
        other => json!(other.to_string()),
    }
}

// Accessors see the raw stored hour. Crystal wraps it at midnight only for display.
fn civil_result(value: &Value) -> Option<(String, String)> {
    let wall_time = |t: &Time| Time {
        hour: t.hour % 24,
        ..*t
    };
    let (iso, display) = match value {
        Value::Date(d) => (
            format!("{:04}-{:02}-{:02}T00:00:00", d.year, d.month, d.day),
            value.to_string(),
        ),
        // The date that every time has in the report engine: TimeValues.Day.
        Value::Time(t) => {
            let t = wall_time(t);
            (
                format!("1899-12-30T{:02}:{:02}:{:02}", t.hour, t.minute, t.second),
                Value::Time(t).to_string(),
            )
        }
        Value::DateTime(d, t) => {
            let t = wall_time(t);
            (
                format!(
                    "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}",
                    d.year, d.month, d.day, t.hour, t.minute, t.second
                ),
                Value::DateTime(*d, t).to_string(),
            )
        }
        _ => return None,
    };
    Some((iso, display))
}

// Keep civil dates typed until the fixed-size cell has applied its native print format.
fn print_result(value: Value) -> Result<Json, String> {
    if let Some((iso, display)) = civil_result(&value) {
        return Ok(json!({"iso": iso, "display": display}));
    }
    match value {
        Value::Array(_) | Value::Bytes(_) | Value::Range { .. } => {
            Err("A placed print formula must return a scalar value.".into())
        }
        Value::Number(n) | Value::Currency(n) if !n.is_finite() => {
            Err("The print formula produced a non-finite number.".into())
        }
        _ => Ok(result(value)),
    }
}

fn syntax(formula: &Formula) -> Syntax {
    dialect(formula.basic)
}

fn dialect(basic: bool) -> Syntax {
    if basic {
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
    let zero_division = divisions::reached(&ast, formula, &offsets);
    let record_layout = record_layout::analyze(&ast, formula.basic, functions);
    let lookup = |kind, name: &str| {
        types
            .and_then(|t| t.get(&format!("{}{}", sigil(kind), name.to_lowercase())))
            .and_then(|code| ResultKind::from_raw(*code))
    };
    let place = |start: usize| {
        let prefix = formula.text.get(..offsets.original(start)).unwrap_or("");
        let line = prefix.bytes().filter(|c| *c == b'\n').count() + 1;
        let col = prefix.rsplit('\n').next().unwrap_or("").chars().count() + 1;
        format!("Line {line}, column {col}: ")
    };
    // A custom function reads no field.
    let type_problems: Vec<Json> = if types.is_some() && custom.is_none() {
        let untyped = |node: &Node, following: usize| {
            formula.basic
                && (following > 0
                    || !formula
                        .text
                        .get(offsets.original(node.span.start)..offsets.original(node.span.end))
                        .is_some_and(|text| text.to_lowercase().contains(" as ")))
        };
        let own = |name: &str| functions.keys().any(|key| key.eq_ignore_ascii_case(name));
        operand_types::problems(&ast, &lookup, &untyped, &own, formula.basic)
            .into_iter()
            .map(|p| json!({"message": p.message, "place": place(p.start)}))
            .collect()
    } else {
        vec![]
    };
    let mut bindings = Bindings::default();
    let earlier = earlier_values::read(&ast, &scopes);
    let compiled = order_directives(&mut ast, true).and_then(|_| {
        functions::compile(
            ast,
            functions,
            syntax,
            custom,
            Some(&mut bindings),
            &scopes,
            &lookup,
            false,
        )
    });
    for variable in &mut bindings.variables {
        variable.assigned |= bindings
            .assigned_names
            .contains(&variable.name.to_lowercase());
        variable.own = !earlier.contains(&variable.name.to_lowercase());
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
            format!("{}{}", place(d.start), d.message)
        });
    let logical = basic::logical_lines(&formula.text, syntax)
        .unwrap_or_else(|_| std::borrow::Cow::Borrowed(&formula.text));
    let references: Vec<Json> = references_with_syntax(&logical, syntax)
        .into_iter()
        .map(|r| {
            let after = r.enclosing_fn.as_deref().is_some_and(|name| name.eq_ignore_ascii_case("evaluateafter"));
            let summary = r
                .enclosing_fn
                .filter(|f| r.kind != RefKind::Parameter && is_aggregation_function(f))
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
    let declared = operand_types::declared(&tokens, formula.basic);
    let mut identifiers: Vec<String> = tokens
        .into_iter()
        .filter(|t| t.kind == TokenKind::Ident)
        .map(|t| t.text.to_lowercase())
        .collect();
    identifiers.sort();
    identifiers.dedup();
    json!({"error": function_error.or(error), "references": references, "identifiers": identifiers, "resultKind": result_kind.raw(), "parameterCount":count.ok().flatten(), "calls":calls, "variables":bindings.variables, "adjacent":bindings.adjacent, "groups":bindings.groups, "recordLayout":record_layout, "balance":balance, "numericText":bindings.numeric_text, "joinedNumber":bindings.joined_number, "formatsNumber":bindings.formats_number, "arrayOperation":bindings.array_operation, "textComparison":bindings.text_comparison, "literalEquality":bindings.literal_equality, "excludedText":bindings.excluded_text, "zeroDivisor":bindings.zero_divisor, "zeroDivision":zero_division, "computedPosition":bindings.computed_position, "typeProblems":type_problems, "declared":declared, "parameterKinds":custom.and_then(|name| functions::parameter_kinds(name, formula))})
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
    let print_clock = PrintClock::new(
        request.report_date.as_deref(),
        request.report_time.as_deref(),
        request.fixed_print.as_ref(),
        request.now_text,
    )?;
    let parameters: HashSet<String> = request
        .parameters
        .iter()
        .map(|p| p.trim_start_matches('?').to_lowercase())
        .collect();
    if !request.print_scripts.is_empty() {
        // A shared variable spans the print run. Globals belong to one report instance.
        let mut state = request.print_state.restore();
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
        let mut reads = Vec::new();
        let needed: HashSet<usize> = request
            .events
            .iter()
            .filter_map(|e| e.earlier_values.as_ref())
            .flat_map(|m| m.values().copied())
            .chain(request.events.iter().filter_map(|e| e.placed_value))
            .chain(request.save_values.iter().flatten().copied())
            .collect();
        for (index, event) in request.events.into_iter().enumerate() {
            let index = event.index.unwrap_or(index);
            let script = request
                .print_scripts
                .get(event.script)
                .ok_or("Unknown print formula.")?;
            let library = libraries.get(script.scope).ok_or("Unknown print scope.")?;
            let mut values = row_values(&event.values)?;
            for (name, earlier) in event.earlier_values.into_iter().flatten() {
                let value = state
                    .values
                    .get(&earlier)
                    .ok_or("A referenced print formula has not run.")?;
                values.insert((RefKind::Formula, name.to_lowercase()), value.clone());
            }
            if let Some(earlier) = event.placed_value {
                let current = script
                    .current
                    .as_deref()
                    .ok_or("No current field for this condition.")?;
                let (kind, name) = split_reference(current);
                let value = state
                    .values
                    .get(&earlier)
                    .ok_or("No printed field value for this condition.")?;
                values.insert((kind, name.to_lowercase()), value.clone());
            }
            let row = Row {
                page: event.page.as_ref(),
                record: event.record.as_ref(),
                has_group_order: event.record.is_some(),
                selections: request.print_selections.get(script.scope),
                modification: request
                    .print_modifications
                    .get(script.scope)
                    .and_then(Option::as_ref),
                nulls: request
                    .print_nulls
                    .get(script.scope)
                    .and_then(Option::as_ref),
                ignore_case: request
                    .print_ignore_case
                    .get(script.scope)
                    .copied()
                    .flatten(),
                values,
                shared: Some(&state.shared),
                globals: Some(
                    state
                        .globals
                        .entry((script.scope, event.instance))
                        .or_default(),
                ),
                definitions: &definitions,
                functions: library,
                parameters: &parameters,
                print_clock: &print_clock,
                prefer_inputs: true,
                reads: request.trace_reads.then(RefCell::default),
                range_argument: RefCell::default(),
                visiting: RefCell::default(),
                error: RefCell::default(),
                current: script.current.as_deref(),
                culture: request.culture.as_ref(),
            };
            let answer = evaluate(&script.formula, &row);
            if let Some(event_reads) = row.reads {
                reads.push(event_reads.into_inner().finish());
            }
            let result = match row.error.take().map_or(answer, Err) {
                Ok(value) => {
                    if script.property.is_none() && needed.contains(&index) {
                        state.values.insert(index, value.clone());
                    }
                    print_result(value)
                }
                Err(error)
                    if script.property.is_some()
                        && error
                            .message
                            .eq_ignore_ascii_case("unsupported: defaultattribute") =>
                {
                    Ok(json!({"default": true}))
                }
                Err(error) => Err(error.message),
            };
            match result {
                Ok(value) => results.push(value),
                // The caller loses every result of this request, so it needs to know which event failed.
                Err(e) => {
                    return Ok(json!({"error": format!("@{}: {e}", script.name), "event": index}));
                }
            }
        }
        let mut response = json!({"results": results});
        if let Some(keep) = request.save_values {
            response["state"] = json!(state.save(&keep));
        }
        if request.trace_reads {
            response["reads"] = json!(reads);
        }
        return Ok(response);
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
            modification: request.modification.as_ref(),
            nulls: request.nulls.as_ref(),
            ignore_case: request.ignore_case,
            values: row_values(record)?,
            shared: None,
            globals: None,
            definitions: &definitions,
            functions: &functions,
            parameters: &parameters,
            print_clock: &print_clock,
            prefer_inputs: request.prefer_inputs,
            reads: request.trace_reads.then(RefCell::default),
            range_argument: RefCell::default(),
            visiting: RefCell::default(),
            error: RefCell::default(),
            current: None,
            culture: request.culture.as_ref(),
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
        let mut answer = match (evaluated, row.error.take()) {
            (_, Some(error)) => error.answer(),
            (Err(error), None)
                if error
                    .message
                    .eq_ignore_ascii_case("unsupported: defaultattribute") =>
            {
                json!({"value": null, "default": true})
            }
            (Err(error), None) => error.answer(),
            (Ok(v), None) => match civil_result(&v) {
                Some((iso, display)) => json!({"value": display, "iso": iso}),
                None => json!({"value": result(v)}),
            },
        };
        if let Some(reads) = &row.reads {
            answer["reads"] = json!(reads.take().finish());
        }
        results.insert(&rule.id, answer);
    }
    json!(results)
}

// Each .NET preview owns its own Wasm instance. Only these two bounded, linear
// memory buffers cross the boundary. Its one host import orders two strings.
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
    #[test]
    fn a_basic_result_without_a_value_has_the_default_of_its_type() {
        for (value, expected) in [
            ("7", json!(0.0)),
            ("\"x\"", json!("")),
            ("True", json!(false)),
            ("HasLowerBound(2 To 8)", json!(false)),
        ] {
            let text = format!("If 1 > 2 Then\n formula = {value}\nEnd If");
            assert_eq!(record(&text)["value"], expected, "{text}");
            assert_eq!(record(&text)["error"], Json::Null, "{text}");
        }
        for (text, expected) in [
            ("Dim i As Number\nFor i = 1 To 0\n formula = i\nNext i", json!(0.0)),
            // An assignment can read the value before it.
            ("If 1 > 2 Then formula = 5\nformula = formula + 1", json!(1.0)),
            ("If formula = 0 Then formula = 3 Else formula = 4", json!(3.0)),
            ("If _\n formula = 0 Then formula = 3 Else formula = 4", json!(3.0)),
            ("formula = formula & \"x\" ' formula", json!("x")),
            ("formula = 1\nformula = CStr(formula, 0)", json!("1")),
        ] {
            assert_eq!(record(text)["value"], expected, "{text}");
        }
        let request = json!({
            "rows": [{}], "definitions": {}, "reportDate": "2026-01-01", "preferInputs": false,
            "functions": {"isbig": {"text": "Function (NumberVar n) n > 20", "basic": false}, "space": {"text": "Function (NumberVar n) n * 2", "basic": false}},
            "rules": [
                {"id": "case", "formula": {"text": "If 1 > 2 Then formula = IsBig(5)", "basic": true}},
                {"id": "own", "formula": {"text": "If 1 > 2 Then formula = Space(5)", "basic": true}},
                {"id": "test", "formula": {"text": "If IsBig(5) Then formula = HasLowerBound(2 To 8)", "basic": true}},
                {"id": "typed", "formula": {"text": "If 1 > 2 Then formula = {@Other}", "basic": true, "resultKind": 1}},
            ],
        });
        let answer = preview(request.to_string().as_bytes()).expect("the preview runs");
        assert_eq!(answer["results"][0]["case"]["value"], json!(false));
        assert_eq!(answer["results"][0]["own"]["value"], json!(0.0));
        assert_eq!(answer["results"][0]["test"]["value"], json!(false));
        assert_eq!(answer["results"][0]["typed"]["value"], json!(0.0));
        let text = "If 1 > 2 Then\n formula = 1\nElseIf 2 > 1 Then\n formula = 2\nEnd If";
        assert_eq!(record(text)["value"], json!(2.0));
    }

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
        let answer = preview(request.to_string().as_bytes())?;
        match answer["error"].as_str() {
            Some(error) => Err(error.into()),
            None => Ok(answer["results"][0].clone()),
        }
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
            assert_eq!(record(text)["error"], expected, "{name}");
        }
    }

    #[test]
    fn nested_record_formulas_retain_the_native_runtime_diagnostic() {
        let request = json!({
            "rows": [{"items.word": "East"}],
            "definitions": {"Initial": {"text": "{items.word}[Len({items.word}) - 4]"}},
            "rules": [{"id": "bound", "formula": {"text": "{@Initial}"}},
                      {"id": "missing", "formula": {"text": "{items.missing}"}}],
            "reportDate": "2026-01-01", "preferInputs": true
        });
        let response = preview(request.to_string().as_bytes()).unwrap();
        let row = &response["results"][0];
        assert_eq!(
            row["bound"],
            json!({"error": "A subscript must be between 1 and the length of the string.", "nativeError": true})
        );
        assert!(row["missing"]["error"].is_string());
        assert!(row["missing"].get("nativeError").is_none());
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

// SAP "Exceptions for Nulls", verified on 13 native files after an SP40 save and reopen. A null
// database field ends the formula without a value: a selection excludes the record and a plotted
// field prints blank. The records follow sp40-cases.json: Bound has no tier, Missing has no name.
#[cfg(test)]
mod null_tests {
    use super::preview;
    use serde_json::{Value as Json, json};

    // Bound, Eagle, Missing and Beta, in that order. The amount range is open below.
    fn records() -> Json {
        json!([
            {"customer.name": "Echo", "customer.tier": null, "customer.balance": 5,
             "customer.credit": {"currency": 5}, "customer.since": {"date": "2019-05-01"},
             "?amount": {"upper": 100}},
            {"customer.name": "Eagle", "customer.tier": "AB", "customer.balance": 150,
             "customer.credit": {"currency": 150}, "customer.since": {"date": "2021-03-02"},
             "?amount": {"upper": 100}},
            {"customer.name": null, "customer.tier": "AB", "customer.balance": null,
             "customer.credit": null, "customer.since": null,
             "?amount": {"upper": 100}},
            {"customer.name": "Beta", "customer.tier": "ABC", "customer.balance": 50,
             "customer.credit": {"currency": 50}, "customer.since": {"date": "2018-01-01"},
             "?amount": {"upper": 100}}
        ])
    }

    // The report's field types: 1 number, 2 currency, 4 date, 7 string.
    fn typed() -> Json {
        json!({
            "fields": {
                "customer.name": 7,
                "customer.tier": 7,
                "customer.balance": 1,
                "customer.credit": 2,
                "customer.since": 4
            },
            "convertDatabase": false
        })
    }

    // One rule on each record, as the record preview runs a selection or a plotted formula.
    fn each(formula: Json, nulls: &Json) -> Vec<Json> {
        each_with_definitions(formula, nulls, json!({}))
    }

    fn each_with_definitions(formula: Json, nulls: &Json, definitions: Json) -> Vec<Json> {
        let request = json!({
            "rows": records(),
            "nulls": nulls,
            "definitions": definitions,
            "rules": [{"id": "case", "formula": formula}],
            "reportDate": "2026-01-01",
            "preferInputs": false,
            "parameters": ["?optional"]
        });
        let answer = preview(request.to_string().as_bytes()).expect("the preview runs");
        answer["results"]
            .as_array()
            .expect("one result per record")
            .iter()
            .map(|record| record["case"].clone())
            .collect()
    }

    fn values(items: impl IntoIterator<Item = Json>) -> Vec<Json> {
        items.into_iter().map(|v| json!({ "value": v })).collect()
    }

    // One letter per record: T true, F false, - no value (a selection excludes the record).
    fn flags(letters: &str) -> Vec<Json> {
        values(letters.chars().map(|c| match c {
            'T' => json!(true),
            'F' => json!(false),
            _ => Json::Null,
        }))
    }

    #[test]
    fn sp40_cases_with_full_sparse_or_no_field_types() {
        let cases = [
            ("Positive", r#"{customer.name}[1] = "E""#, "TT-F"),
            ("Negative", r#"Not ({customer.name}[1] = "E")"#, "FF-T"),
            ("NotEqual", r#"{customer.name}[1] <> "E""#, "FF-T"),
            (
                "NegNested",
                r#"Not (Not (Not ({customer.name}[1] = "E")))"#,
                "FF-T",
            ),
            (
                "OrGuard",
                r#"IsNull({customer.name}) Or Not ({customer.name}[1] = "E")"#,
                "FFTT",
            ),
            (
                "PreGuard",
                r#"If IsNull({customer.name}) Then True Else Not ({customer.name}[1] = "E")"#,
                "FFTT",
            ),
            (
                "NegGuard",
                r#"Not IsNull({customer.name}) And Not ({customer.name}[1] = "E")"#,
                "FFFT",
            ),
            (
                "BoundLower",
                r#""ABCDE"[1 to Len({customer.tier})] = "ABCDE""#,
                "-FFF",
            ),
            (
                "BoundUpper",
                r#""ABCDE"[Len({customer.tier}) to 5] = "ABCDE""#,
                "-FFF",
            ),
            (
                "BoundNegated",
                r#"Not ("ABCDE"[1 to Len({customer.tier})] = "ABCDE")"#,
                "-TTT",
            ),
            ("Number", "{customer.balance} > 100", "FT-F"),
            ("Currency", "{customer.credit} >= CCur(100)", "FT-F"),
            ("Date", "Year({customer.since}) >= 2020", "FT-F"),
            ("Member", "{customer.balance} In [5, 50]", "TF-T"),
            ("RangeMember", "{customer.balance} = {?amount}", "TF-T"),
        ];
        let bound = r#""ABCDE"[1 to Len({customer.tier})]"#;
        let bound_values = values([Json::Null, json!("AB"), json!("AB"), json!("ABC")]);
        // Typed fields come from the report. A sparse report types only some of them, and the
        // generic preview has no report. A {table.field} reference is a database field in all three.
        let typed = typed();
        let sparse = json!({"fields": {"customer.name": 7}, "convertDatabase": false});
        for nulls in [&typed, &sparse, &Json::Null] {
            for (name, text, expected) in &cases {
                let answers = each(json!({ "text": text }), nulls);
                assert_eq!(answers, flags(expected), "{name} with {nulls}");
            }
            let answers = each(json!({ "text": bound }), nulls);
            assert_eq!(answers, bound_values, "BoundValue with {nulls}");
        }
    }

    #[test]
    fn a_plotted_string_of_a_null_comparison_is_blank() {
        let text = r#"CStr(Not ({customer.name}[1] = "E"))"#;
        let answers = each(json!({ "text": text }), &typed());
        assert_eq!(answers[2], json!({"value": null}));
        for (i, answer) in answers.iter().enumerate() {
            assert_eq!(answer["value"].is_string(), i != 2, "record {i}");
        }
    }

    #[test]
    fn a_null_named_formula_stops_its_caller_unless_the_caller_tests_for_null() {
        let definitions = json!({
            "first": {"text": "{customer.name}[1]", "resultKind": 7},
            "alias": {"text": "{@first}", "resultKind": 7},
            "tierlen": {"text": "Len({customer.tier})", "resultKind": 1}
        });
        let checked = |text: &str, basic: bool| {
            each_with_definitions(
                json!({"text": text, "basic": basic}),
                &typed(),
                definitions.clone(),
            )
        };
        assert_eq!(checked(r#"Not ({@alias} = "E")"#, false), flags("FF-T"));
        assert_eq!(checked(r#"Formula = {@first} = "E""#, true), flags("TT-F"));
        assert_eq!(checked("IsNull({@first})", false), flags("FFTF"));
        assert_eq!(
            checked(r#""ABCDE"[{@tierlen} to 5] = "ABCDE""#, false),
            flags("-FFF")
        );
        let defaults = |text: &str| {
            each_with_definitions(
                json!({"text": text, "defaultValuesForNulls": true}),
                &typed(),
                definitions.clone(),
            )
        };
        assert_eq!(defaults(r#"{@first} = """#), flags("FFTF"));
        assert_eq!(defaults("IsNull({@first})"), flags("FFTF"));
        assert_eq!(defaults("{@tierlen} + 1")[0], json!({"value": 1.0}));
    }

    #[test]
    fn basic_branches_and_iif_guard_the_null_field() {
        let typed = typed();
        let basic = |text: &str| each(json!({"text": text, "basic": true}), &typed);
        let branches = [
            "If IsNull({customer.name}) Then",
            "    Formula = \"none\"",
            "Else",
            "    Formula = {customer.name}",
            "End If",
        ]
        .join("\n");
        assert_eq!(
            basic(branches.as_str()),
            values([json!("Echo"), json!("Eagle"), json!("none"), json!("Beta")])
        );
        assert_eq!(
            basic("Formula = Not ({customer.name}(1) = \"E\")"),
            flags("FF-T")
        );
        assert_eq!(
            basic("Formula = IsNull({customer.name}) Or Not ({customer.name}(1) = \"E\")"),
            flags("FFTT")
        );
        assert_eq!(
            basic("Formula = \"ABCDE\"(1 To Len({customer.tier}))"),
            values([Json::Null, json!("AB"), json!("AB"), json!("ABC")])
        );
        let iif = json!({"text": "IIf(IsNull({customer.balance}), -1, {customer.balance})"});
        assert_eq!(
            each(iif, &typed),
            values([json!(5.0), json!(150.0), json!(-1.0), json!(50.0)])
        );
    }

    #[test]
    fn default_values_for_nulls_substitute_instead_of_ending_the_formula() {
        let text = r#"Not ({customer.name}[1] = "E")"#;
        let formula = json!({"text": text, "defaultValuesForNulls": true});
        assert_eq!(each(formula, &typed()), flags("FFTT"));
        let mut converted = typed();
        converted["convertDatabase"] = json!(true);
        let guard = json!({"text": "IsNull({customer.balance})", "defaultValuesForNulls": true});
        assert_eq!(each(guard.clone(), &typed()), flags("FFTF"));
        assert_eq!(each(guard, &converted), flags("FFFF"));
        assert_eq!(each(json!({ "text": text }), &converted), flags("FFTT"));
        let sum = json!({"text": "{customer.balance} + 1", "defaultValuesForNulls": true});
        assert_eq!(
            each(sum, &typed()),
            values([json!(6.0), json!(151.0), json!(1.0), json!(51.0)])
        );
    }

    // Print events of one placed Crystal formula, one per record name, as the PDF renderer runs it.
    fn printed(text: &str, names: &[Json]) -> Vec<Json> {
        let events: Vec<Json> = names
            .iter()
            .map(|name| json!({"script": 0, "instance": 0, "values": {"customer.name": name}}))
            .collect();
        let request = json!({
            "rows": [],
            "definitions": {},
            "rules": [],
            "reportDate": "2026-01-01",
            "preferInputs": true,
            "printScripts": [{"name": "Plotted", "formula": {"text": text}, "scope": 0}],
            "printFunctions": [{}],
            "printNulls": [{"fields": {"customer.name": 7}, "convertDatabase": false}],
            "events": events
        });
        let answer = preview(request.to_string().as_bytes()).expect("the print preview runs");
        answer["results"]
            .as_array()
            .expect("one result per event")
            .clone()
    }

    #[test]
    fn printing_stops_at_the_null_field_and_keeps_earlier_assignments() {
        let names = [json!("Eagle"), Json::Null, json!("Beta")];
        let plotted = printed(r#"CStr(Not ({customer.name}[1] = "E"))"#, &names);
        assert_eq!(plotted[1], Json::Null);
        // The null record counts as started but not as finished.
        let text = "Shared NumberVar started; Shared NumberVar finished; \
                    started := started + 1; If {customer.name}[1] = \"E\" Then 0; \
                    finished := finished + 1; started * 10 + finished";
        assert_eq!(
            printed(text, &names),
            vec![json!(11.0), Json::Null, json!(32.0)]
        );
    }

    #[test]
    fn an_event_knows_the_kind_of_a_null_formula() {
        let run = |text: &str, defaults: bool, fields: Json| {
            let request = json!({
                "rows": [], "definitions": {}, "rules": [], "reportDate": "2026-01-01", "preferInputs": true,
                "printScripts": [{"name": "zero", "scope": 0, "formula": {"text": text, "defaultValuesForNulls": defaults}}],
                "printFunctions": [{}],
                "printNulls": [{"fields": fields, "convertDatabase": false}],
                "events": [{"script": 0, "instance": 0, "values": {"@Amount": null}}],
            });
            preview(&serde_json::to_vec(&request).unwrap()).unwrap()["results"][0].clone()
        };
        let kinds = || json!({"@amount": 1});
        assert_eq!(run("{@Amount} = 0", true, kinds()), json!(true));
        assert_eq!(run("{@Amount} + 1", true, kinds()), json!(1.0));
        assert_eq!(run("IsNull({@Amount})", true, kinds()), json!(true));
        assert_eq!(run("{@Amount} + 1", false, kinds()), Json::Null);
        assert_eq!(run("{@Amount} + 1", true, json!({})), Json::Null);
    }

    // The compiler supplies PreviousIsNull and range queries as fields named with \u{1}. The row
    // has no Previous value: the decided Or never reads it.
    #[test]
    fn synthetic_and_parameter_inputs_are_not_database_fields() {
        let request = json!({
            "rows": [{
                "customer.name": "Eagle",
                "\u{1}previousisnull:customer.name": true,
                "?amount": {"upper": 100}
            }],
            "recordPositions": [{"number": 1, "count": 1}],
            "nulls": {"fields": {"customer.name": 7}, "convertDatabase": false},
            "definitions": {},
            "rules": [
                {"id": "guard", "formula": {"text":
                    "PreviousIsNull({customer.name}) Or Previous({customer.name}) = \"Eagle\""}},
                {"id": "optional", "formula": {"text":
                    "Not HasValue({?optional}) Or {customer.name} = {?optional}"}},
                {"id": "lower", "formula": {"text": "HasLowerBound({?amount})"}},
                {"id": "unset", "formula": {"text": "IsNull(HasLowerBound({?optional}))"}},
                {"id": "open", "formula": {"text": "50 In {?amount}"}}
            ],
            "reportDate": "2026-01-01",
            "preferInputs": false,
            "parameters": ["?optional"]
        });
        let answer = preview(request.to_string().as_bytes()).expect("the preview runs");
        assert_eq!(
            answer["results"][0],
            json!({
                "guard": {"value": true},
                "optional": {"value": true},
                "lower": {"value": false},
                "unset": {"value": true},
                "open": {"value": true}
            })
        );
    }
}

// Numeric ToText and CStr, from sap-sp40-comparison.json: native reports saved and reopened in
// SAP Crystal Reports for Visual Studio SP40. Each case runs through the formula check (the
// "compile" phase), the record preview, and a print event.
#[cfg(test)]
mod numeric_text_tests {
    use super::preview;
    use serde_json::{Value as Json, json};

    const DECIMALS: &str = "The number of decimal places is too large or not an integer.";
    const STRING: &str = "A string is required here.";
    const PICTURE: &str = "Bad number format string.";
    const TOO_MANY: &str = "Too many arguments have been given to this function.";
    const NOT_ENOUGH: &str = "Not enough arguments have been given to this function.";

    // The formula check the editor runs, with report types supplied as the worker does.
    fn checked(text: &str, basic: bool) -> Json {
        let request = json!({
            "rows": [], "definitions": {}, "rules": [], "reportDate": "2026-01-01",
            "preferInputs": false, "types": {},
            "checks": [{"text": text, "basic": basic}],
        });
        let answer = preview(request.to_string().as_bytes()).expect("the check runs");
        answer["checks"][0]["error"].clone()
    }

    // One rule on one empty record, as the record preview runs a formula.
    fn record(text: &str, basic: bool) -> Json {
        let request = json!({
            "rows": [{}], "definitions": {}, "reportDate": "2026-01-01", "preferInputs": false,
            "rules": [{"id": "case", "formula": {"text": text, "basic": basic}}],
        });
        let answer = preview(request.to_string().as_bytes()).expect("the preview runs");
        answer["results"][0]["case"].clone()
    }

    // One print event of one placed formula, as the PDF renderer runs it.
    fn printed(text: &str, basic: bool) -> Result<Json, String> {
        let request = json!({
            "rows": [], "definitions": {}, "rules": [], "reportDate": "2026-01-01",
            "preferInputs": true,
            "printScripts": [{"name": "Amount", "formula": {"text": text, "basic": basic}, "scope": 0}],
            "printFunctions": [{}],
            "events": [{"script": 0, "instance": 0, "values": {}}]
        });
        let answer = preview(request.to_string().as_bytes())?;
        match answer["error"].as_str() {
            Some(error) => Err(error.into()),
            None => Ok(answer["results"][0].clone()),
        }
    }

    // The same call as a Crystal ToText, a Crystal CStr, a Basic CStr and a Basic ToText.
    fn spellings(arguments: &str) -> [(String, bool); 4] {
        [
            (format!("ToText{arguments}"), false),
            (format!("CStr{arguments}"), false),
            (format!("Formula = CStr{arguments}"), true),
            (format!("Formula = ToText{arguments}"), true),
        ]
    }

    #[test]
    fn numeric_text_values_match_sp40() {
        let cases = [
            (r#"(123456789.12345679, 8, "")"#, "123456789.12345700"),
            (r#"(1234567890123456.5, 1, "")"#, "1234567890123460.0"),
            (r#"(1.0049999999999997, 2, "")"#, "1.00"),
            (r#"(1.005, "0.00")"#, "1.01"),
            (r#"(-0.004, "0.00")"#, "0.00"),
            ("(999)", "999.00"),
            ("(1000)", "1,000.00"),
            ("(1234567.895)", "1,234,567.90"),
            ("(1234.5, 0)", "1,235"),
            ("(1234.5, 2)", "1,234.50"),
            ("(1234567.5, 2, \"\")", "1234567.50"),
            ("(1234567.5, 2, \",\")", "1,234,567.50"),
            ("(1234567.5, 2, \"_\", \":\")", "1_234_567:50"),
            ("(1234567.5, 2, \" \")", "1 234 567.50"),
            ("(-1234.125, 3, \"\", \",\")", "-1234,125"),
            ("(2.5, 0)", "3"),
            ("(3.5, 0)", "4"),
            ("(-2.5, 0)", "-3"),
            ("(-3.5, 0)", "-4"),
            ("(2.25, 1)", "2.3"),
            ("(2.35, 1)", "2.4"),
            ("(-2.25, 1)", "-2.3"),
            ("(2.675, 2)", "2.68"),
            ("(1.005, 2)", "1.01"),
            ("(-0.004, 2)", "0.00"),
            ("(999.5, 0)", "1,000"),
            ("(-1234.56, 1)", "-1,234.6"),
            ("(1234.56, 2, \",\", \"\")", "1,23456"),
            ("(1234.56, 2, \"\", \"\")", "123456"),
            ("(1234567.5, 2, \"ab\")", "1ab234ab567.50"),
            ("(1234.5, 2, \"_\", \"ab\")", "1_234ab50"),
            ("(1234.5, 2, \".\", \".\")", "1.234.50"),
            ("(1234.5, \"#,##0.00\")", "1,234.50"),
            ("(1234.5, \"0.00\")", "1234.50"),
            ("(1234567.89, 4, \"\")", "1234567.8900"),
            ("(12.125, 4)", "12.1250"),
            ("(12.125, 5)", "12.12500"),
            ("(12.125, 6)", "12.125000"),
            ("(12.125, 7)", "12.1250000"),
            ("(12.125, 8)", "12.12500000"),
            ("(12.125, 9)", "12.125000000"),
            ("(12.125, 10)", "12.1250000000"),
            ("(1000, 0, \"\")", "1000"),
            ("(1234.5, 2, \"01\", \"20\")", "1012342050"),
        ];
        for (arguments, expected) in cases {
            for (text, basic) in spellings(arguments) {
                assert_eq!(checked(&text, basic), Json::Null, "{text}");
                assert_eq!(record(&text, basic), json!({"value": expected}), "{text}");
                assert_eq!(printed(&text, basic), Ok(json!(expected)), "{text}");
            }
        }
    }

    #[test]
    fn crystal_currency_keeps_its_default_format() {
        assert_eq!(
            record("ToText($1234.5)", false),
            json!({"value": "$1,234.50"})
        );
        assert_eq!(
            record("CStr(-$1234.5)", false),
            json!({"value": "($1,234.50)"})
        );
        assert_eq!(
            record("ToText(-$0.004, 2)", false),
            json!({"value": "$0.00"})
        );
        assert_eq!(
            record("ToText($1.005, 2, \"\")", false),
            json!({"value": "$1.01"})
        );
    }

    // SP40 reports these when the formula is checked, so neither preview evaluates them.
    #[test]
    fn constant_argument_errors_match_sp40() {
        let cases = [
            ("(1234.56, -1)", DECIMALS),
            ("(12345.6, -2)", DECIMALS),
            ("(1234.567, 1.5)", DECIMALS),
            ("(12.125, 11)", DECIMALS),
            ("(12, 6*2)", DECIMALS),
            ("(12, CCur(2))", STRING),
            (r#"(12, "bad" & "format")"#, PICTURE),
            (r#"(12, "0.00", "X")"#, "A number is required here."),
            (r#"(12, , "")"#, rpt_formula::parser::EXPRESSION_REQUIRED),
            ("(, 0)", "The ) is missing."),
            ("(Null)", "The ) is missing."),
            ("(12.125, 12)", DECIMALS),
            ("(1234.5, True)", STRING),
            ("(1234.5, 2, 4)", STRING),
            ("(1234.5, 2, \",\", 4)", STRING),
            ("(1234.5, 2, \",\", \".\", 0)", TOO_MANY),
            ("()", NOT_ENOUGH),
            ("(1234.5, \"\")", PICTURE),
            ("(1234.5, \"x\")", PICTURE),
        ];
        for (arguments, expected) in cases {
            for (text, basic) in spellings(arguments) {
                assert!(
                    checked(&text, basic)
                        .as_str()
                        .is_some_and(|e| e.ends_with(expected)),
                    "{text}"
                );
                assert!(
                    record(&text, basic)["error"]
                        .as_str()
                        .is_some_and(|e| e.ends_with(expected)),
                    "{text}"
                );
            }
        }
    }

    // A variable number of decimal places passes the check and fails while printing.
    #[test]
    fn variable_decimal_places_fail_while_printing() {
        let crystal = |places: &str| format!("Local NumberVar d := {places}; ToText(1234.5, d)");
        let basic =
            |places: &str| format!("Dim d As Number\nd = {places}\nFormula = CStr(1234.5, d)");
        for (text, is_basic) in [
            (crystal("-1"), false),
            (crystal("1.5"), false),
            (basic("-1"), true),
            (basic("1.5"), true),
        ] {
            assert_eq!(checked(&text, is_basic), Json::Null, "{text}");
            assert_eq!(
                record(&text, is_basic),
                json!({"error": DECIMALS, "nativeError": true}),
                "{text}"
            );
            assert_eq!(
                printed(&text, is_basic),
                Err(format!("@Amount: {DECIMALS}")),
                "{text}"
            );
        }
        for (text, is_basic) in [(crystal("3"), false), (basic("3"), true)] {
            assert_eq!(checked(&text, is_basic), Json::Null, "{text}");
            assert_eq!(printed(&text, is_basic), Ok(json!("1,234.500")), "{text}");
        }
    }

    // A picture longer than ten decimal places still pads through the host's picture rewrite.
    #[test]
    fn long_pictures_still_pad_their_zero_slots() {
        assert_eq!(
            record("ToText(1234.5, \"0.000000000000\")", false),
            json!({"value": "1234.500000000000"})
        );
    }

    #[test]
    fn other_overloads_are_unchanged() {
        assert_eq!(
            record("ToText(#1/3/2004#)", false),
            json!({"value": "1/3/2004"})
        );
        assert_eq!(
            record("Formula = CStr(True)", true),
            json!({"value": "True"})
        );
        assert_eq!(record("ToText(\"abc\")", false), json!({"value": "abc"}));
        let picture = "ToText(#1/31/2023#, \"x yyyy\")";
        assert_eq!(checked(picture, false), Json::Null);
        assert_eq!(record(picture, false), json!({"value": "x 2023"}));
    }
}

#[cfg(test)]
mod operation_tests {
    use super::preview;
    use serde_json::{Value as Json, json};

    fn record(text: &str, basic: bool, ignore_case: bool) -> Json {
        over(&json!({"crew.name": "iris  ", "crew.low": 0.0}), text, basic, ignore_case)
    }

    fn over(row: &Json, text: &str, basic: bool, ignore_case: bool) -> Json {
        let request = json!({
            "rows": [row],
            "definitions": {},
            "rules": [{"id": "case", "formula": {"text": text, "basic": basic}}],
            "reportDate": "2026-01-01",
            "preferInputs": false,
            "ignoreCase": ignore_case
        });
        let answer = preview(request.to_string().as_bytes()).expect("the preview runs");
        answer["results"][0]["case"].clone()
    }

    #[test]
    fn a_list_after_like_and_startswith_holds_for_any_of_its_texts() {
        let row = json!({"crew.name": "iris", "crew.low": 0.0});
        for (text, answer) in [
            ("{crew.name} Like [\"a*\", \"*s\"]", json!(true)),
            ("{crew.name} Like [\"a*\", \"b*\"]", json!(false)),
            ("{crew.name} StartsWith [\"x\", \"ir\"]", json!(true)),
            ("Not ({crew.name} StartsWith [\"x\"])", json!(true)),
            // The left side is calculated once.
            (
                "Local StringVar s := \"\"; (s := s & {crew.name}) Like [\"a*\", \"iris\"]",
                json!(true),
            ),
        ] {
            assert_eq!(over(&row, text, false, false)["value"], answer, "{text}");
        }
        let null = json!({"crew.name": null, "crew.low": 0.0});
        assert_eq!(over(&null, "{crew.name} Like [\"a*\", \"b*\"]", false, false)["value"], Json::Null);
    }

    #[test]
    fn numbers_print_as_crystal_gives_them() {
        let row = json!({"crew.name": "12", "crew.low": 0.0});
        for (text, answer) in [
            ("-{crew.low}", "0.0"),
            ("Fix(12.349, 2)", "12.34"),
            ("Fix(-12.349, 1)", "-12.3"),
            ("If {crew.low} > 1 Then 5", "0.0"),
            ("If {crew.low} > 1 Then CCur(5)", "0.0"),
            ("If {crew.low} > 1 Then \"a\"", "\"\""),
            ("If {crew.low} > 1 Then {crew.low} > 0", "false"),
            ("Sum([1, 2, {crew.low}])", "3.0"),
            ("NumericText({crew.name})", "true"),
            ("NumericText(\"twelve\")", "false"),
        ] {
            assert_eq!(over(&row, text, false, false)["value"].to_string(), answer, "{text}");
        }
    }

    #[test]
    fn text_follows_the_report_option_and_ignores_trailing_spaces() {
        let null = json!({"crew.name": null});
        for (text, answer) in [
            ("{crew.name} = \"\"", json!(true)),
            ("\"\" <> {crew.name}", json!(false)),
            ("{crew.name} = \"\" Or {crew.name} In [\"ADA\"]", json!(true)),
            ("{crew.name} In [\"ADA\"] Or {crew.name} = \"\"", Json::Null),
        ] {
            assert_eq!(over(&null, text, false, true)["value"], answer, "{text}");
        }
        for (text, ignoring, heeding) in [
            ("{crew.name} = \"IRIS\"", true, false),
            ("{crew.name} In [\"ADA\", \"IRIS\"]", true, false),
            ("{crew.name} In [\"ada\", \"iris\"]", true, true),
            ("{crew.name} In \"IRA\" To \"IRIS\"", true, false),
            ("{crew.name} StartsWith \"IR\"", true, false),
            ("{crew.name} Like \"IR*\"", true, false),
            ("StrCmp({crew.name}, \"IRIS\") = 0", false, false),
        ] {
            assert_eq!(record(text, false, true), json!({"value": ignoring}), "{text}");
            assert_eq!(record(text, false, false), json!({"value": heeding}), "{text}");
        }
    }

    #[test]
    fn a_refused_operand_names_the_reason() {
        let zero = "Division by zero.";
        let start = "Start position is less than 1 or not an integer.";
        let length = "String length is less than 0 or not an integer.";
        for (text, error) in [
            ("1 / {crew.low}", zero),
            ("7 Mod 0.4", zero),
            ("7 \\ 0.4", zero),
            ("Mid(\"abc\", {crew.low})", start),
            ("Mid(\"abc\", 1.5)", start),
            ("Left(\"abc\", {crew.low} - 1)", length),
        ] {
            for (text, basic) in [(text.to_string(), false), (format!("Formula = {text}"), true)] {
                assert_eq!(
                    record(&text, basic, true),
                    json!({"error": error, "nativeError": true}),
                    "{text}"
                );
            }
        }
        assert_eq!(record("7.5 Mod 2.5", false, true), json!({"value": 2.0}));
        assert_eq!(record("1 / 0.4", false, true), json!({"value": 2.5}));
        assert_eq!(record("30 % 40", false, true), json!({"value": 75.0}));
    }

    #[test]
    fn select_cases_guard_the_same_rows_as_the_formula() {
        for text in [
            "Select {t.a} Case 1, 3: 1 / {t.b} Default: 0",
            "Select {t.a} Case 1, 3, 4: 1 / {t.b} Default: 0",
            "Select {t.a} Case 1: 0 Case 1 To 3: 1 / {t.b} Default: 0",
            "Select {t.a} Case (1 + 1) To (1 + 2): 1 / {t.b} Default: 0",
            "Select {t.a} Case Is <= 1: 0 Case Is = 3: 1 / {t.b} Default: 0",
            "Select {t.a} Case Is < 2: 0 Case Is >= 4: 0 Default: 1 / {t.b}",
            "Select {t.a} Case 2: 1 / {t.b}",
            "Select {t.a} Case 1: 0 Case 2, 3 To 4: 1 / {t.b} Default: 0",
            "Select {t.a} Case 1: 1 / {t.b} Case 2: 0 Default: 1 / {t.b}",
            "Select ({t.a} + 1) Case 2: 0 Case Is <> 3: 1 / {t.b} Default: 0",
            "Select {t.a} Case 2: (Select {t.b} Case 0: 1 / {t.b} Default: 2) Default: 0",
            "If {t.a} In 1 To 2 Then 1 / {t.b} Else 0",
        ] {
            let request = json!({
                "rows": [], "definitions": {}, "rules": [], "reportDate": "2026-01-01",
                "preferInputs": false, "types": {"t.a": 6, "t.b": 6},
                "checks": [{"text": text, "basic": false}],
            });
            let answer = preview(request.to_string().as_bytes()).unwrap();
            let guard = answer["checks"][0]["zeroDivision"].as_str().unwrap();
            for a in [None, Some(0), Some(1), Some(2), Some(3), Some(4)] {
                for b in [0, 1] {
                    let row = json!({"t.a": a, "t.b": b});
                    let result = over(&row, text, false, false);
                    let failed = result["error"] == "Division by zero.";
                    assert!(failed || result["error"].is_null(), "{text}: {result}");
                    assert_eq!(over(&row, guard, false, false), json!({"value": failed}), "{row} {text} -> {guard}");
                }
            }
        }
    }

    // The condition reaches a division only where the formula does.
    #[test]
    fn the_division_condition_follows_the_branches() {
        let zero = |divisor: &str| format!("(Not IsNull({divisor}) And (({divisor}) = 0))");
        for (text, basic, condition) in [
            ("1 / {t.a}", false, json!(zero("{t.a}"))),
            ("Formula = 1 / {t.a}", true, json!(zero("{t.a}"))),
            ("If {t.a} = 0 Then 0 Else 1 / {t.a}", false, json!(format!("(Not IsNull({{t.a}}) And (Not ({{t.a}} = 0) And {}))", zero("{t.a}")))),
            ("{t.a} > 0 And 1 / {t.a} > 2", false, json!(format!("(Not IsNull({{t.a}}) And (({{t.a}} > 0) And {}))", zero("{t.a}")))),
            ("{@Margin} * 2", false, json!("\u{1}@Margin\u{1}")),
            ("{t.a} / 0.4", false, Json::Null),
            // A null field ends the formula before the division.
            ("{t.b} / {t.a}", false, json!("(Not IsNull({t.b}) And Not IsNull({t.a}) And (({t.a}) = 0))")),
            ("{t.a} / Sum({t.b})", false, json!("(Not IsNull({t.a}) And (Not IsNull(Sum({t.b})) And (Sum({t.b})) = 0))")),
            ("Sum({t.b}) / {t.a}", false, json!(zero("{t.a}"))),
            ("Switch({t.a} = 0, 7, True, 1 / {t.a})", false, json!(format!("(Not IsNull({{t.a}}) And (Not ({{t.a}} = 0) And ((True) And {})))", zero("{t.a}")))),
            ("Choose({t.b}, 1, 1 / {t.a})", false, json!(format!("(Not IsNull({{t.b}}) And (({{t.b}}) = 2 And {}))", zero("{t.a}")))),
            ("If {t.b} = \"\" Then 1 / {t.a} Else 0", false, json!(format!("(({{t.b}} = \"\") And {})", zero("{t.a}")))),
            // The brackets of a part stay with it.
            ("If ({t.a} > 0) Or ({t.b} = \"\") Then 1 / {t.a}", false, json!(format!("(Not IsNull({{t.a}}) And ((({{t.a}} > 0) Or ({{t.b}} = \"\")) And {}))", zero("{t.a}")))),
            ("1 / ((Sum({t.a}) - 1) * (2))", false, json!("(Not IsNull((Sum({t.a}) - 1) * (2)) And ((Sum({t.a}) - 1) * (2)) = 0)")),
            ("Previous({t.b}) / {t.a}", false, Json::Null),
            ("Select {t.a} Case 1: 1 / {t.a} Default: 0", false, json!(format!("(Not IsNull({{t.a}}) And ((({{t.a}}) = (1)) And {}))", zero("{t.a}")))),
            ("Select Case {t.a}\nCase 1\n Formula = 1 / {t.a}\nEnd Select", true, Json::Null),
            // The report engine has no value for the word Formula.
            ("Formula = {t.a}\nFormula = 1 / Formula", true, Json::Null),
            ("Formula = {t.a}\nIf Formula > 5 Then Formula = 1 / {t.a}", true, Json::Null),
            // The name of a field and a text can have the mark of a comment.
            ("Formula = 1 / Sum({t.a})\nFormula = {t.it's}", true, json!("(Not IsNull(Sum({t.a})) And (Sum({t.a})) = 0)")),
            ("If {t.b} <> \"it's\" Then Formula = 1 / {t.a}", true, json!(format!("(Not IsNull({{t.b}}) And (({{t.b}} <> \"it's\") And {}))", zero("{t.a}")))),
            ("If {t.b} = 1 Then ' it's one\n Formula = 1 / {t.a}\nEnd If", true, json!(format!("(Not IsNull({{t.b}}) And (({{t.b}} = 1) And {}))", zero("{t.a}")))),
            // A null that an earlier statement reads ends the formula too.
            ("Formula = {t.b}\nFormula = 1 / Sum({t.a})", true, json!("(Not IsNull({t.b}) And (Not IsNull(Sum({t.a})) And (Sum({t.a})) = 0))")),
        ] {
            let request = json!({
                "rows": [], "definitions": {}, "rules": [], "reportDate": "2026-01-01",
                "preferInputs": false, "types": {"t.a": 6},
                "checks": [{"text": text, "basic": basic}],
            });
            let answer = preview(request.to_string().as_bytes()).expect("the check runs");
            assert_eq!(answer["checks"][0]["zeroDivision"], condition, "{text}");
        }
    }
}
