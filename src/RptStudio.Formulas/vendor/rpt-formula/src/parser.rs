//! Hand-written, error-recovering recursive-descent parser over the 17-level operator-precedence
//! ladder and the primary grammar. Crystal syntax is primary; the expression grammar is shared with
//! Basic. The parser never panics: on an unexpected token it records a [`Diagnostic`], emits
//! [`NodeKind::Error`], and makes progress, so it is safe to run on any formula and is a foundation for
//! eval/validation/LSP.
//!
//! Control flow (`If`/`Select…Case`, `For`/`While`/`Do` loops), declarations (`Local/Global/Shared
//! <Type>Var`, Basic `Dim`, including one-dimensional arrays), Basic `ReDim [Preserve]`, Basic
//! element assignment `name(index) = value`, and Basic statement bodies all parse to real AST
//! nodes. Crystal
//! `If`/`Select` are expressions; the loops are statements. `Exit For/While/Do` parses to a
//! [`NodeKind::Exit`] that breaks the innermost enclosing loop. Reference *extraction* never depends
//! on this parser (see [`super::refs`]).

use std::collections::HashMap;

use super::ast::{ExitKind, Node, NodeKind, Resize, VarKind, VarScope};
use super::lexer::tokenize;
use super::token::{Span, Syntax, Token, TokenKind, op};

/// A binary-operator node spanning both operands (`left.span ∪ right.span`).
fn binary(op: u8, left: Node, right: Node) -> Node {
    let span = left.span.to(right.span);
    Node::new(
        NodeKind::Binary {
            op,
            left: Box::new(left),
            right: Box::new(right),
        },
        span,
    )
}

/// A unary-operator node spanning `op_span` through its operand.
fn unary(op: u8, expr: Node, op_span: Span) -> Node {
    let span = op_span.to(expr.span);
    Node::new(
        NodeKind::Unary {
            op,
            expr: Box::new(expr),
        },
        span,
    )
}

/// The `<Type>Var` declaration keywords (Crystal syntax).
const TYPE_VAR_KWS: [(&str, VarKind); 7] = [
    ("numbervar", VarKind::Number),
    ("currencyvar", VarKind::Currency),
    ("booleanvar", VarKind::Boolean),
    ("datevar", VarKind::Date),
    ("timevar", VarKind::Time),
    ("datetimevar", VarKind::DateTime),
    ("stringvar", VarKind::String),
];

/// Diagnostic severity. Parser diagnostics are always [`Severity::Error`]; the semantic
/// [`validator`](mod@super::validate) also emits [`Severity::Warning`].
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum Severity {
    /// A hard error (invalid syntax or a semantic violation).
    #[default]
    Error,
    /// A non-fatal warning (semantic validator only).
    Warning,
}

/// A diagnostic with the source span it concerns. Produced by both the [`parser`](self) (syntactic
/// recovery) and the [`validator`](mod@super::validate) (semantic checks); the `severity` field
/// distinguishes hard errors from warnings for an LSP.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Diagnostic {
    /// The human-readable diagnostic message.
    pub message: String,
    /// Byte offset of the span's first byte in the source.
    pub start: usize,
    /// Byte offset one past the span's last byte in the source.
    pub end: usize,
    /// Whether this is an error or a warning.
    pub severity: Severity,
}

/// Parse `src` under `syntax`, returning the (possibly partial) AST and any diagnostics.
pub fn parse(src: &str, syntax: Syntax) -> (Node, Vec<Diagnostic>) {
    // Significant tokens only: comments are never syntactic; newlines are whitespace in Crystal
    // but a statement separator in Basic.
    let toks: Vec<Token> = tokenize(src, syntax)
        .into_iter()
        .filter(|t| {
            let drop = matches!(t.kind, TokenKind::Comment)
                || (matches!(t.kind, TokenKind::Newline) && syntax == Syntax::Crystal);
            !drop
        })
        .collect();
    let mut p = Parser {
        toks,
        pos: 0,
        syntax,
        diags: Vec::new(),
        depth: 0,
        declared: HashMap::new(),
    };
    let node = p.parse_stmt_seq();
    // In Basic syntax the return value is whatever was assigned to the implicit `formula` variable,
    // not the last statement — so read it back at the end when the body assigns it.
    let node = if syntax == Syntax::Basic && assigns_formula(&node) {
        let span = node.span;
        let formula = Node::new(NodeKind::Ident("formula".to_string()), span);
        Node::new(NodeKind::Seq(vec![node, formula]), span)
    } else {
        node
    };
    (node, p.diags)
}

/// Whether a (sub)tree contains an assignment to the Basic `formula` result variable.
fn assigns_formula(node: &Node) -> bool {
    match &node.kind {
        NodeKind::Assign { name, .. } => name.eq_ignore_ascii_case("formula"),
        NodeKind::Seq(stmts) => stmts.iter().any(assigns_formula),
        NodeKind::If {
            then, elifs, els, ..
        } => {
            assigns_formula(then)
                || elifs.iter().any(|(_, b)| assigns_formula(b))
                || els.as_deref().is_some_and(assigns_formula)
        }
        NodeKind::While { body, .. } | NodeKind::For { body, .. } => assigns_formula(body),
        _ => false,
    }
}

/// How deeply expressions may nest before the parser refuses to recurse further.
///
/// This is a recursive-descent parser, so nesting depth is stack depth. Formula text comes from an
/// arbitrary `.rpt`, and a deeply-nested expression would overflow the stack — which **aborts the
/// process** and cannot be caught, unlike a panic. Refusing with a diagnostic keeps the failure
/// reportable. The limit is far above the single-digit depth a real formula reaches, and well below
/// what the default stack can take.
const MAX_DEPTH: u32 = 128;
/// Crystal Reports diagnostic for a missing scalar expression.
pub const EXPRESSION_REQUIRED: &str =
    "A number, currency amount, boolean, date, time, date-time, or string is expected here.";

struct Parser {
    toks: Vec<Token>,
    pos: usize,
    syntax: Syntax,
    diags: Vec<Diagnostic>,
    /// Current expression-nesting depth, against [`MAX_DEPTH`].
    depth: u32,
    /// Basic declarations distinguish a subscript from a function call and give ReDim its element type.
    declared: HashMap<String, (VarKind, bool)>,
}

impl Parser {
    fn cur(&self) -> &Token {
        &self.toks[self.pos.min(self.toks.len() - 1)]
    }
    /// The end offset of the most recently consumed token (0 before any is consumed) — the closing
    /// bound for a span that starts at some earlier token.
    fn prev_end(&self) -> usize {
        if self.pos == 0 {
            0
        } else {
            self.toks[self.pos - 1].end
        }
    }
    /// A span from `start` to the end of the last consumed token — the extent of a construct whose
    /// leading token began at `start`.
    fn span_from(&self, start: usize) -> Span {
        Span::new(start, self.prev_end())
    }
    fn at_eof(&self) -> bool {
        matches!(self.cur().kind, TokenKind::Eof)
    }
    fn advance(&mut self) -> Token {
        let t = self.cur().clone();
        if self.pos < self.toks.len() - 1 {
            self.pos += 1;
        }
        t
    }
    fn is_op(&self, code: u8) -> bool {
        matches!(self.cur().kind, TokenKind::Op(c) if c == code)
    }
    fn eat_op(&mut self, code: u8) -> bool {
        if self.is_op(code) {
            self.advance();
            true
        } else {
            false
        }
    }
    /// If the current token is an identifier equal (case-insensitively) to `kw`, consume it.
    fn eat_kw(&mut self, kw: &str) -> bool {
        if self.is_kw(kw) {
            self.advance();
            true
        } else {
            false
        }
    }
    fn is_kw(&self, kw: &str) -> bool {
        matches!(&self.cur().kind, TokenKind::Ident if self.cur().text.eq_ignore_ascii_case(kw))
    }
    /// If the current ident is one of `names`, return its operator code (without consuming).
    /// Used for word operators (`And`, `Or`, `Mod`, …) which lex as identifiers.
    fn word_op(&self, names: &[(&str, u8)]) -> Option<u8> {
        if let TokenKind::Ident = self.cur().kind {
            let t = &self.cur().text;
            for (n, code) in names {
                if t.eq_ignore_ascii_case(n) {
                    return Some(*code);
                }
            }
        }
        None
    }
    fn diag(&mut self, message: impl Into<String>) {
        let t = self.cur();
        self.diags.push(Diagnostic {
            message: message.into(),
            start: t.start,
            end: t.end,
            severity: Severity::Error,
        });
    }

    // top-level statement sequence: stmt { (";" | newline) stmt }
    fn parse_stmt_seq(&mut self) -> Node {
        self.parse_stmt_seq_until(&[])
    }

    /// A statement sequence that stops (without consuming) at EOF or any block-terminator keyword in
    /// `terminators` (`End`/`Else`/`ElseIf`/`Wend`/`Loop`/`Next`/`Case`) — the foundation for Basic
    /// block bodies. Statement separators (`;`, and newlines in Basic) are skipped between statements.
    fn parse_stmt_seq_until(&mut self, terminators: &[&str]) -> Node {
        let mut stmts = Vec::new();
        loop {
            self.skip_separators();
            if self.at_eof() || self.at_terminator(terminators) {
                break;
            }
            let before = self.pos;
            stmts.push(self.parse_statement());
            if self.pos == before {
                // No progress (stray token) — recover by consuming it.
                self.diag("unexpected token");
                self.advance();
            }
        }
        match stmts.len() {
            0 => {
                let at = self.cur().start;
                Node::new(NodeKind::Empty, Span::new(at, at))
            }
            1 => stmts.pop().unwrap(),
            _ => {
                let span = stmts.first().unwrap().span.to(stmts.last().unwrap().span);
                Node::new(NodeKind::Seq(stmts), span)
            }
        }
    }

    /// The body of a parenthesised group: a statement **sequence**, not a single expression.
    ///
    /// Crystal treats `(…)` as a grouping construct that may hold several `;`-separated statements
    /// with an optional trailing separator, and the group's value is its last statement. This is how a
    /// loop body and a multi-statement `If … Then` branch are written:
    ///
    /// ```text
    /// For i := 1 To n Do ( If x[i] = "x" Then (c := c + 1;) Else (c := c;) );
    /// ```
    ///
    /// Parsing only a single expression here rejected that at the first `;`, and the recovery AST it
    /// produced then evaluated to a wrong value with nothing said about it.
    fn parse_paren_body(&mut self) -> Node {
        let start = self.cur().start;
        let mut stmts = Vec::new();
        loop {
            while self.eat_op(op::SEMI) {}
            if self.is_op(op::RPAREN) || self.at_eof() {
                break;
            }
            let before = self.pos;
            stmts.push(self.parse_statement());
            if self.pos == before {
                // No progress: leave the token for the caller's `)` check to report, rather than
                // consuming it here and losing the position.
                break;
            }
        }
        match stmts.len() {
            0 => Node::new(NodeKind::Empty, Span::new(start, self.cur().start)),
            1 => stmts.pop().unwrap(),
            _ => {
                let span = stmts.first().unwrap().span.to(stmts.last().unwrap().span);
                Node::new(NodeKind::Seq(stmts), span)
            }
        }
    }

    fn skip_separators(&mut self) {
        while self.eat_op(op::SEMI)
            || (self.syntax == Syntax::Basic && matches!(self.cur().kind, TokenKind::Newline))
        {
            if self.syntax == Syntax::Basic && matches!(self.cur().kind, TokenKind::Newline) {
                self.advance();
            }
        }
    }

    /// The current token is a block-terminator keyword the caller is waiting for.
    fn at_terminator(&self, terminators: &[&str]) -> bool {
        terminators.iter().any(|kw| self.is_kw(kw))
    }

    /// A single statement: the keyword-led control-flow forms (loops in both syntaxes; Basic
    /// `If`/`Select Case`/`Dim`/`Exit`), else an expression/assignment (Crystal `If`/`Select` are
    /// expressions handled in `parse_primary`).
    fn parse_statement(&mut self) -> Node {
        if self.is_kw("for") {
            return self.parse_for();
        }
        if self.is_kw("while") {
            return self.parse_while();
        }
        if self.is_kw("do") {
            return self.parse_do();
        }
        // Crystal has both in a branch of its `If` expression too, so they are atoms there.
        if self.at_exit_or_redim() {
            return self.parse_exit_or_redim();
        }
        if self.syntax == Syntax::Basic {
            if self.is_kw("if") {
                return self.parse_basic_if();
            }
            if self.is_kw("select") {
                return self.parse_select();
            }
            if self.is_kw("dim") {
                return self.parse_dim();
            }
            // Element assignment `name(index) = value` — recognised exactly where `name = value`
            // is (statement position, which includes the statements of a parenthesised group);
            // in a condition such as `If a(1) = 4 Then` the `=` stays equality.
            if self.at_index_assign() {
                return self.parse_assign_index();
            }
            // Assignment `name = expr` — only at statement position. Inside a condition or any
            // other expression a Basic `=` is the equality operator (see `parse_atom`). A
            // declaration (`[scope] <Type>Var name …`) never matches: its second token is the
            // variable name, not `=`.
            if matches!(self.cur().kind, TokenKind::Ident) && self.peek_op(1, op::EQ) {
                let start = self.cur().start;
                let name = self.advance().text;
                self.advance(); // `=`
                let value = self.parse_expr();
                return Node::new(
                    NodeKind::Assign {
                        name,
                        value: Box::new(value),
                    },
                    self.span_from(start),
                );
            }
        }
        self.parse_expr()
    }

    /// `Exit` or `ReDim` starts a statement: always in Basic, and in Crystal with the words that belong to it.
    fn at_exit_or_redim(&self) -> bool {
        if self.syntax == Syntax::Basic {
            return self.is_kw("exit") || self.is_kw("redim");
        }
        self.is_kw("exit") && (self.peek_kw(1, "for") || self.peek_kw(1, "while"))
            || self.is_kw("redim")
                && self
                    .toks
                    .get(self.pos + 1)
                    .is_some_and(|t| matches!(t.kind, TokenKind::Ident))
    }

    fn parse_exit_or_redim(&mut self) -> Node {
        if self.is_kw("exit") {
            self.parse_exit()
        } else {
            self.parse_redim()
        }
    }

    fn parse_expr(&mut self) -> Node {
        if self.syntax == Syntax::Crystal && self.at_exit_or_redim() {
            return self.parse_exit_or_redim();
        }
        // Every nesting construct funnels through here, so one guard covers the whole ladder.
        if self.depth >= MAX_DEPTH {
            // Report once at the outermost refusal, not once per remaining token.
            if self.depth == MAX_DEPTH {
                self.diag("expression nests too deeply");
            }
            self.depth += 1;
            // Consume a token so the caller's loop still makes progress and cannot spin.
            let at = self.cur().span();
            if !self.at_eof() {
                self.advance();
            }
            self.depth -= 1;
            return Node::new(NodeKind::Empty, at);
        }
        self.depth += 1;
        let node = self.parse_imp();
        self.depth -= 1;
        node
    }

    // --- precedence ladder (low → high) ---

    /// Generic left-associative binary level over word operators (`And`/`Or`/… lex as idents).
    /// Node-kind == op code.
    fn left_assoc(&mut self, ops: &[(&str, u8)], next: fn(&mut Self) -> Node) -> Node {
        let mut left = next(self);
        while let Some(code) = self.word_op(ops) {
            self.advance();
            let right = next(self);
            left = binary(code, left, right);
        }
        left
    }

    /// [`left_assoc`](Self::left_assoc) for **symbol** operators (matched by [`is_op`](Self::is_op),
    /// tried in slice order). Node-kind == op code.
    fn left_assoc_ops(&mut self, ops: &[u8], next: fn(&mut Self) -> Node) -> Node {
        let mut left = next(self);
        while let Some(code) = ops.iter().copied().find(|&c| self.is_op(c)) {
            self.advance();
            let right = next(self);
            left = binary(code, left, right);
        }
        left
    }

    fn parse_imp(&mut self) -> Node {
        self.left_assoc(&[("imp", op::IMP)], Self::parse_eqv)
    }
    fn parse_eqv(&mut self) -> Node {
        self.left_assoc(&[("eqv", op::EQV)], Self::parse_xor)
    }
    fn parse_xor(&mut self) -> Node {
        self.left_assoc(&[("xor", op::XOR)], Self::parse_or)
    }
    fn parse_or(&mut self) -> Node {
        self.left_assoc(&[("or", op::OR)], Self::parse_and)
    }
    fn parse_and(&mut self) -> Node {
        self.left_assoc(&[("and", op::AND)], Self::parse_equality)
    }

    // level 6: `=` `<>` `In` `Like` `StartsWith` — non-associative (at most one)
    fn parse_equality(&mut self) -> Node {
        let left = self.parse_relational();
        let code = if self.eat_op(op::EQ) {
            Some(op::EQ)
        } else if self.eat_op(op::NE) {
            Some(op::NE)
        } else if let Some(c) = self.word_op(&[
            ("in", op::IN),
            ("like", op::LIKE),
            ("startswith", op::STARTS_WITH),
        ]) {
            self.advance();
            Some(c)
        } else {
            None
        };
        match code {
            Some(op) => {
                let right = self.parse_relational();
                binary(op, left, right)
            }
            None => left,
        }
    }

    // level 7: `<` `>` `>=` `<=` — non-associative
    fn parse_relational(&mut self) -> Node {
        let left = self.parse_concat();
        let code = [op::LT, op::GT, op::GE, op::LE]
            .into_iter()
            .find(|&c| self.is_op(c));
        match code {
            Some(op) => {
                self.advance();
                let right = self.parse_concat();
                binary(op, left, right)
            }
            None => left,
        }
    }

    // level 8: `&` concat — left
    fn parse_concat(&mut self) -> Node {
        self.left_assoc_ops(&[op::AMP], Self::parse_range)
    }

    // level 9: range `To` (+ half-open) — non-associative
    fn parse_range(&mut self) -> Node {
        // The unary range operators are prefixes at this level, not at the general prefix level:
        // `UpFrom 5 * 2` is a range over the product, matching the binary forms' operand grammar.
        if let Some(code) = self.word_op(&[
            ("upfrom", op::RANGE_UP_FROM),
            ("upfrombutnotincluding", op::RANGE_UP_FROM_EXCL),
            ("upfrom_", op::RANGE_UP_FROM_EXCL),
            ("upto", op::RANGE_UP_TO),
            ("uptobutnotincluding", op::RANGE_UP_TO_EXCL),
            ("upto_", op::RANGE_UP_TO_EXCL),
        ]) {
            let op_span = self.cur().span();
            self.advance();
            let expr = self.parse_additive();
            return unary(code, expr, op_span);
        }
        let left = self.parse_additive();
        if let Some(code) = self.word_op(&[
            ("to", op::RANGE_TO),
            ("_to", op::RANGE_LO_EXCL),
            ("to_", op::RANGE_HI_EXCL),
            ("_to_", op::RANGE_BOTH_EXCL),
        ]) {
            self.advance();
            let right = self.parse_additive();
            return binary(code, left, right);
        }
        left
    }

    // level 10: `+` `-` — left
    fn parse_additive(&mut self) -> Node {
        self.left_assoc_ops(&[op::PLUS, op::MINUS], Self::parse_mod)
    }

    // level 11: `Mod` — left
    fn parse_mod(&mut self) -> Node {
        self.left_assoc(&[("mod", op::MOD)], Self::parse_intdiv)
    }

    // level 12: `\` integer division — left
    fn parse_intdiv(&mut self) -> Node {
        self.left_assoc_ops(&[op::BACKSLASH], Self::parse_mul)
    }

    // level 13: `*` `/` `%` — left
    fn parse_mul(&mut self) -> Node {
        self.left_assoc_ops(&[op::STAR, op::SLASH, op::PERCENT], Self::parse_unary)
    }

    // level 14: prefix `-` `+` `$` `Not` — right associative
    fn parse_unary(&mut self) -> Node {
        let code = if self.is_op(op::MINUS) {
            Some(op::UNARY_MINUS)
        } else if self.is_op(op::PLUS) {
            Some(op::UNARY_PLUS)
        } else if self.is_op(op::DOLLAR) {
            if self.syntax == Syntax::Basic {
                self.diag(EXPRESSION_REQUIRED);
            }
            Some(op::DOLLAR)
        } else if self.word_op(&[("not", op::NOT)]).is_some() {
            Some(op::NOT)
        } else {
            None
        };
        match code {
            Some(op) => {
                let op_span = self.cur().span();
                self.advance();
                let expr = self.parse_unary();
                unary(op, expr, op_span)
            }
            None => self.parse_power(),
        }
    }

    // level 15: `^` power — left
    fn parse_power(&mut self) -> Node {
        let mut left = self.parse_subscript();
        while self.is_op(op::CARET) {
            self.advance();
            let right = self.parse_subscript();
            left = binary(op::CARET, left, right);
        }
        left
    }

    // level 16: Crystal expr[index], Basic expr(index), including chained subscripts.
    fn parse_subscript(&mut self) -> Node {
        let mut base = self.parse_primary();
        let basic = self.syntax == Syntax::Basic;
        while self.is_op(op::LBRACKET) || basic && self.is_op(op::LPAREN) {
            let bracket = self.is_op(op::LBRACKET);
            if basic && bracket {
                self.diag("The remaining text does not appear to be part of the formula.");
            }
            self.advance();
            let close = if bracket { op::RBRACKET } else { op::RPAREN };
            let index = if self.is_op(close) {
                self.diag("A number, currency amount, boolean, date, time, date-time, or string is expected here.");
                Node::new(NodeKind::Error, self.cur().span())
            } else {
                self.parse_expr()
            };
            if !self.eat_op(close) {
                self.diag(if bracket {
                    "expected `]`"
                } else {
                    "The ) is missing."
                });
            }
            if !basic && self.is_op(op::ASSIGN) {
                let start = base.span.start;
                let target = match base.kind {
                    NodeKind::Ident(name) => Some(name),
                    _ => {
                        self.diag("The remaining text does not appear to be part of the formula.");
                        None
                    }
                };
                self.advance();
                let value = self.parse_expr();
                let kind = match target {
                    Some(name) => NodeKind::AssignIndex {
                        name,
                        index: Box::new(index),
                        value: Box::new(value),
                    },
                    None => NodeKind::Error,
                };
                return Node::new(kind, self.span_from(start));
            }
            let span = Span::new(base.span.start, self.prev_end());
            base = Node::new(
                NodeKind::Index {
                    base: Box::new(base),
                    index: Box::new(index),
                },
                span,
            );
        }
        base
    }

    // level 17: primary atoms
    fn parse_primary(&mut self) -> Node {
        match self.cur().kind.clone() {
            TokenKind::Number => {
                let t = self.advance();
                let span = t.span();
                Node::new(NodeKind::Number(t.text), span)
            }
            TokenKind::Str => {
                let t = self.advance();
                let span = t.span();
                Node::new(NodeKind::Str(t.text), span)
            }
            TokenKind::DateLit => {
                let t = self.advance();
                // Validate the internals now so a malformed literal surfaces as a diagnostic; the
                // node keeps the raw text and the value is parsed at eval time.
                if let Err(e) = crate::eval::parse_date_literal(&t.text) {
                    self.diags.push(Diagnostic {
                        message: format!("invalid date/time literal: {e}"),
                        start: t.start,
                        end: t.end,
                        severity: Severity::Error,
                    });
                }
                let span = t.span();
                Node::new(NodeKind::DateLit(t.text), span)
            }
            TokenKind::Reference(kind) => {
                let t = self.advance();
                let span = t.span();
                Node::new(NodeKind::Reference { kind, name: t.text }, span)
            }
            TokenKind::Op(op::LPAREN) => {
                let start = self.cur().start;
                self.advance();
                let mut inner = self.parse_paren_body();
                if !self.eat_op(op::RPAREN) {
                    self.diag("expected `)`");
                } else if matches!(inner.kind, NodeKind::Ident(_)) {
                    // An unbound name in parentheses is a required expression in Basic.
                    inner.span = self.span_from(start);
                }
                inner
            }
            TokenKind::Op(op::LBRACKET) => {
                if self.syntax == Syntax::Basic {
                    self.diag("The ) is missing.");
                }
                let start = self.cur().start;
                self.advance();
                let mut items = Vec::new();
                if !self.is_op(op::RBRACKET) {
                    items.push(self.parse_expr());
                    while self.eat_op(op::COMMA) {
                        items.push(self.parse_expr());
                    }
                }
                if !self.eat_op(op::RBRACKET) {
                    self.diag("expected `]`");
                }
                Node::new(NodeKind::Array(items), self.span_from(start))
            }
            TokenKind::Ident => self.parse_ident_primary(),
            TokenKind::Eof => {
                self.diag("unexpected end of input");
                let at = self.cur().start;
                Node::new(NodeKind::Error, Span::new(at, at))
            }
            _ => {
                let span = self.cur().span();
                self.diag("unexpected token");
                self.advance();
                Node::new(NodeKind::Error, span)
            }
        }
    }

    fn parse_ident_primary(&mut self) -> Node {
        // boolean literals
        if self.is_kw("true") || self.is_kw("yes") {
            let t = self.advance();
            return Node::new(NodeKind::Bool(true), t.span());
        }
        if self.is_kw("false") || self.is_kw("no") {
            let t = self.advance();
            return Node::new(NodeKind::Bool(false), t.span());
        }
        // Crystal If-expression
        if self.is_kw("if") {
            return self.parse_if();
        }
        // Variable declarations: `[Local|Global|Shared] <Type>Var [Array] name[, …] [:= init]`.
        // A scope keyword or a bare `<Type>Var` keyword starts one; a scope keyword NOT followed
        // by a `<Type>Var` falls back to the deferred path (keeps the tree total on bad input).
        if self.is_kw("local") || self.is_kw("global") || self.is_kw("shared") {
            if self.toks.get(self.pos + 1).is_some_and(
                |t| matches!(&t.kind, TokenKind::Ident if type_var_kind(&t.text).is_some()),
            ) {
                return self.parse_declare();
            }
            return self.parse_unparsed_to_stmt_end();
        }
        if type_var_kind(&self.cur().text).is_some() {
            return self.parse_declare();
        }
        // Crystal `Select … Case` is an expression.
        if self.is_kw("select") {
            return self.parse_select();
        }
        let start = self.cur().start;
        let name = self.advance().text;
        if self.syntax == Syntax::Basic && self.declared.contains_key(&name.to_lowercase()) {
            return Node::new(NodeKind::Ident(name), self.span_from(start));
        }
        // call: name(args)
        if self.is_op(op::LPAREN) {
            self.advance();
            let mut args = Vec::new();
            if !self.is_op(op::RPAREN) {
                loop {
                    if self.is_op(op::COMMA) || self.is_op(op::RPAREN) {
                        self.diag(if args.is_empty() {
                            "The ) is missing."
                        } else {
                            EXPRESSION_REQUIRED
                        });
                        args.push(Node::new(NodeKind::Error, self.cur().span()));
                    } else {
                        if args.is_empty() && self.syntax == Syntax::Basic && self.is_op(op::DOLLAR)
                        {
                            self.diag("The ) is missing.");
                        }
                        args.push(self.parse_expr());
                    }
                    if !self.eat_op(op::COMMA) {
                        break;
                    }
                }
            }
            if !self.eat_op(op::RPAREN) {
                self.diag("The ) is missing.");
            }
            let kind = if self.syntax == Syntax::Basic && name.eq_ignore_ascii_case("Array") {
                NodeKind::Array(args)
            } else {
                NodeKind::Call { name, args }
            };
            return Node::new(kind, self.span_from(start));
        }
        // Assignment `name := value` (Crystal). In Basic, `=` at statement position is an
        // assignment handled in `parse_statement`; the atom is reached only in expression
        // position, where a Basic `=` is the equality operator (left for `parse_equality`),
        // so the atom never consumes `=` as an assignment.
        if self.syntax == Syntax::Crystal && self.eat_op(op::ASSIGN) {
            let value = self.parse_expr();
            return Node::new(
                NodeKind::Assign {
                    name,
                    value: Box::new(value),
                },
                self.span_from(start),
            );
        }
        Node::new(NodeKind::Ident(name), self.span_from(start))
    }

    /// `[Local|Global|Shared] <Type>Var [Array] name[, name…] [:= init]`. The caller has verified
    /// the shape up to the `<Type>Var` keyword.
    fn parse_declare(&mut self) -> Node {
        let start = self.cur().start;
        let scope = if self.eat_kw("local") {
            VarScope::Local
        } else if self.eat_kw("shared") {
            VarScope::Shared
        } else {
            self.eat_kw("global");
            VarScope::Global
        };
        // The `<Type>Var` keyword (verified present by the caller).
        let kind = type_var_kind(&self.advance().text).unwrap_or(VarKind::Number);
        let array = self.eat_kw("array");
        let mut names = Vec::new();
        loop {
            if let TokenKind::Ident = self.cur().kind {
                names.push(self.advance().text);
            } else {
                self.diag("expected variable name");
                break;
            }
            if !self.eat_op(op::COMMA) {
                break;
            }
        }
        // A later ReDim takes the element type from here.
        if self.syntax == Syntax::Crystal {
            for name in &names {
                self.declared
                    .insert(name.to_lowercase(), (kind, array));
            }
        }
        let assign = if self.syntax == Syntax::Crystal {
            self.eat_op(op::ASSIGN)
        } else {
            self.eat_op(op::EQ)
        };
        let init = assign.then(|| Box::new(self.parse_expr()));
        Node::new(
            NodeKind::Declare {
                scope,
                kind,
                array,
                names,
                init,
            },
            self.span_from(start),
        )
    }

    fn parse_if(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // `If`
        let cond = self.parse_expr();
        if !self.eat_kw("then") {
            self.diag("expected `Then`");
        }
        let then = self.parse_expr();
        let mut elifs = Vec::new();
        loop {
            // `Else If` (two words) or `ElseIf` (one word)
            let is_elif = self.is_kw("elseif") || {
                if self.is_kw("else") && self.peek_kw(1, "if") {
                    self.advance(); // else
                    true
                } else {
                    false
                }
            };
            if !is_elif {
                break;
            }
            self.advance(); // `If` / `ElseIf`
            let econd = self.parse_expr();
            if !self.eat_kw("then") {
                self.diag("expected `Then`");
            }
            let ethen = self.parse_expr();
            elifs.push((econd, ethen));
        }
        let els = if self.eat_kw("else") {
            Some(Box::new(self.parse_expr()))
        } else {
            None
        };
        Node::new(
            NodeKind::If {
                cond: Box::new(cond),
                then: Box::new(then),
                elifs,
                els,
            },
            self.span_from(start),
        )
    }

    /// `While cond Wend` (Basic) or `While cond Do stmt` (Crystal). A pre-test loop.
    fn parse_while(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // While
        let cond = self.parse_expr();
        let body = if self.syntax == Syntax::Basic {
            let b = self.parse_stmt_seq_until(&["wend"]);
            if !self.eat_kw("wend") {
                self.diag("expected `Wend`");
            }
            b
        } else {
            if !self.eat_kw("do") {
                self.diag("expected `Do`");
            }
            self.parse_statement()
        };
        Node::new(
            NodeKind::While {
                cond: Box::new(cond),
                body: Box::new(body),
                test_after: false,
            },
            self.span_from(start),
        )
    }

    /// `Do [While|Until cond] … Loop [While|Until cond]` (Basic). The condition may lead (pre-test)
    /// or trail (post-test); `Until` desugars to a `Not`-wrapped condition. Crystal has
    /// `Do stmt While cond`.
    fn parse_do(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // Do
        if self.syntax == Syntax::Crystal {
            let body = self.parse_statement();
            if !self.eat_kw("while") {
                self.diag("expected `While`");
            }
            let cond = self.parse_expr();
            return Node::new(
                NodeKind::While {
                    cond: Box::new(cond),
                    body: Box::new(body),
                    test_after: true,
                },
                self.span_from(start),
            );
        }
        let pre = self.parse_loop_cond();
        let body = self.parse_stmt_seq_until(&["loop"]);
        if !self.eat_kw("loop") {
            self.diag("expected `Loop`");
        }
        let post = self.parse_loop_cond();
        let (cond, test_after) = match (pre, post) {
            (Some(c), None) => (c, false),
            (None, Some(c)) => (c, true),
            // A bare `Do … Loop` with no guard is an infinite loop, exited via `Exit Do`
            // (the loop cap in the evaluator guards against a missing `Exit`).
            (None, None) => (
                Node::new(NodeKind::Bool(true), Span::new(start, start)),
                false,
            ),
            (Some(c), Some(_)) => {
                self.diag("`Do` has both a leading and a trailing condition");
                (c, false)
            }
        };
        Node::new(
            NodeKind::While {
                cond: Box::new(cond),
                body: Box::new(body),
                test_after,
            },
            self.span_from(start),
        )
    }

    /// A `While cond` / `Until cond` loop condition; `Until` desugars to `Not (cond)`.
    fn parse_loop_cond(&mut self) -> Option<Node> {
        if self.eat_kw("while") {
            Some(self.parse_expr())
        } else if self.eat_kw("until") {
            // `Until c` desugars to `Not c`; the synthetic `Not` spans its operand.
            let c = self.parse_expr();
            Some(unary(op::NOT, c, Span::default()))
        } else {
            None
        }
    }

    /// `For i := a To b [Step s] Do stmt` (Crystal) or `For i = a To b [Step s] … Next [i]` (Basic).
    /// The bounds parse at additive precedence so the `To` isn't consumed as a range operator.
    fn parse_for(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // For
        let var = if let TokenKind::Ident = self.cur().kind {
            self.advance().text
        } else {
            self.diag("expected loop variable");
            String::new()
        };
        let assigned = if self.syntax == Syntax::Crystal {
            self.eat_op(op::ASSIGN)
        } else {
            self.eat_op(op::EQ)
        };
        if !assigned {
            self.diag("expected loop-variable assignment");
        }
        let from = self.parse_additive();
        if !self.eat_kw("to") {
            self.diag("expected `To`");
        }
        let to = self.parse_additive();
        let step = self.eat_kw("step").then(|| Box::new(self.parse_additive()));
        let body = if self.syntax == Syntax::Basic {
            let b = self.parse_stmt_seq_until(&["next"]);
            if !self.eat_kw("next") {
                self.diag("expected `Next`");
            }
            // An optional loop variable may follow `Next` (on the same line).
            if let TokenKind::Ident = self.cur().kind {
                self.advance();
            }
            b
        } else {
            if !self.eat_kw("do") {
                self.diag("expected `Do`");
            }
            self.parse_statement()
        };
        Node::new(
            NodeKind::For {
                var,
                from: Box::new(from),
                to: Box::new(to),
                step,
                body: Box::new(body),
            },
            self.span_from(start),
        )
    }

    /// Basic `If cond Then …`. Block form when a newline follows `Then` (`… [ElseIf] [Else] End If`),
    /// else a single-line `If cond Then stmt [Else stmt]`. Both lower to [`NodeKind::If`].
    fn parse_basic_if(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // If
        let cond = self.parse_expr();
        if !self.eat_kw("then") {
            self.diag("expected `Then`");
        }
        if matches!(self.cur().kind, TokenKind::Newline) {
            return self.parse_basic_if_block(start, cond);
        }
        // Single-line form.
        let then = self.parse_statement();
        let els = self
            .eat_kw("else")
            .then(|| Box::new(self.parse_statement()));
        Node::new(
            NodeKind::If {
                cond: Box::new(cond),
                then: Box::new(then),
                elifs: Vec::new(),
                els,
            },
            self.span_from(start),
        )
    }

    fn parse_basic_if_block(&mut self, start: usize, cond: Node) -> Node {
        let then = self.parse_stmt_seq_until(&["elseif", "else", "end"]);
        let mut elifs = Vec::new();
        loop {
            let is_elif = self.is_kw("elseif") || (self.is_kw("else") && self.peek_kw(1, "if"));
            if !is_elif {
                break;
            }
            if self.is_kw("elseif") {
                self.advance();
            } else {
                self.advance(); // Else
                self.advance(); // If
            }
            let econd = self.parse_expr();
            if !self.eat_kw("then") {
                self.diag("expected `Then`");
            }
            let ebody = self.parse_stmt_seq_until(&["elseif", "else", "end"]);
            elifs.push((econd, ebody));
        }
        let els = if self.eat_kw("else") {
            Some(Box::new(self.parse_stmt_seq_until(&["end"])))
        } else {
            None
        };
        if !self.eat_kw("end") {
            self.diag("expected `End If`");
        }
        self.eat_kw("if");
        Node::new(
            NodeKind::If {
                cond: Box::new(cond),
                then: Box::new(then),
                elifs,
                els,
            },
            self.span_from(start),
        )
    }

    /// `Select expr … Case … [Default|Case Else]` — a Crystal expression or a Basic `Select Case …
    /// End Select` statement. Lowered to an `If`/`ElseIf` chain: each case's test list becomes a
    /// boolean condition on the (re-evaluated) subject.
    fn parse_select(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // Select
        if self.syntax == Syntax::Basic {
            self.eat_kw("case"); // `Select Case`
        }
        let subject = self.parse_expr();
        let mut clauses: Vec<(Node, Node)> = Vec::new();
        let mut default: Option<Node> = None;
        loop {
            self.skip_separators();
            if !self.is_kw("case") {
                break;
            }
            self.advance(); // Case
            if self.is_kw("else") {
                self.advance();
                self.eat_op(op::COLON);
                default = Some(self.parse_case_body());
                break;
            }
            let mut cond = self.parse_case_test(&subject);
            while self.eat_op(op::COMMA) {
                let t = self.parse_case_test(&subject);
                cond = binary(op::OR, cond, t);
            }
            self.eat_op(op::COLON);
            clauses.push((cond, self.parse_case_body()));
        }
        if self.syntax == Syntax::Crystal && self.is_kw("default") {
            self.advance();
            self.eat_op(op::COLON);
            default = Some(self.parse_case_body());
        }
        if self.syntax == Syntax::Basic {
            if !self.eat_kw("end") {
                self.diag("expected `End Select`");
            }
            self.eat_kw("select");
        }
        if clauses.is_empty() {
            return default.unwrap_or_else(|| Node::new(NodeKind::Empty, self.span_from(start)));
        }
        let (cond, then) = clauses.remove(0);
        Node::new(
            NodeKind::If {
                cond: Box::new(cond),
                then: Box::new(then),
                elifs: clauses,
                els: default.map(Box::new),
            },
            self.span_from(start),
        )
    }

    /// A single `Case` test, lowered to a boolean condition on `subject`: `Is <rel> v` →
    /// `subject <rel> v`, `lo To hi` → `subject In (lo To hi)`, bare `v` → `subject = v`.
    fn parse_case_test(&mut self, subject: &Node) -> Node {
        if self.is_kw("is") {
            self.advance();
            let code = if self.eat_op(op::LT) {
                op::LT
            } else if self.eat_op(op::LE) {
                op::LE
            } else if self.eat_op(op::GT) {
                op::GT
            } else if self.eat_op(op::GE) {
                op::GE
            } else if self.eat_op(op::NE) {
                op::CASE_NE
            } else if self.eat_op(op::EQ) {
                op::CASE_EQ
            } else {
                self.diag("expected a comparison after `Is`");
                op::CASE_EQ
            };
            let rhs = self.parse_additive();
            return binary(code, subject.clone(), rhs);
        }
        let lo = self.parse_additive();
        if self.eat_kw("to") {
            let hi = self.parse_additive();
            let range = binary(op::RANGE_TO, lo, hi);
            binary(op::IN, subject.clone(), range)
        } else {
            binary(op::CASE_EQ, subject.clone(), lo)
        }
    }

    /// A `Case` clause body: a single expression in Crystal, a statement sequence in Basic.
    fn parse_case_body(&mut self) -> Node {
        if self.syntax == Syntax::Basic {
            self.parse_stmt_seq_until(&["case", "end"])
        } else {
            self.parse_expr()
        }
    }

    /// Basic `Dim name[(size)][, name…] [As Type]` — lowered to a `Local` [`NodeKind::Declare`].
    ///
    /// An array name (`name(size)` or the dynamic `name()`) also gets its start value from a
    /// [`Resize::Initial`] [`NodeKind::ReDim`] after the declaration: `size` typed defaults, or an
    /// empty array for `()`. Every declaration node of the statement spans the whole statement, so a
    /// host that keys declarations by their start offset finds each of them.
    fn parse_dim(&mut self) -> Node {
        let start = self.cur().start;
        self.advance();
        // Each name has its declarator span and, for an array, its optional initial size.
        let mut decls: Vec<(String, Option<Option<Node>>, Span)> = Vec::new();
        loop {
            let name_start = self.cur().start;
            let name = if let TokenKind::Ident = self.cur().kind {
                self.advance().text
            } else {
                self.diag("expected variable name");
                break;
            };
            let dims = if self.eat_op(op::LPAREN) {
                Some(self.parse_array_size(&name, false))
            } else {
                None
            };
            decls.push((name, dims, self.span_from(name_start)));
            if !self.eat_op(op::COMMA) {
                break;
            }
        }
        let kind = if self.eat_kw("as") {
            let k = dim_type_kind(&self.cur().text);
            if matches!(self.cur().kind, TokenKind::Ident) {
                self.advance();
            }
            k
        } else {
            VarKind::Number
        };
        let span = self.span_from(start);
        for (name, dims, _) in &decls {
            self.declared
                .insert(name.to_lowercase(), (kind, dims.is_some()));
        }
        let declare = |names: Vec<String>, array: bool| {
            Node::new(
                NodeKind::Declare {
                    scope: VarScope::Local,
                    kind,
                    array,
                    names,
                    init: None,
                },
                span,
            )
        };
        let any_array = decls.iter().any(|(_, dims, _)| dims.is_some());
        if !any_array {
            let names = decls.into_iter().map(|(name, ..)| name).collect();
            return declare(names, false);
        }
        let mut stmts = Vec::new();
        if decls.iter().all(|(_, dims, _)| dims.is_some()) {
            stmts.push(declare(
                decls.iter().map(|(n, ..)| n.clone()).collect(),
                true,
            ));
        } else {
            // `Dim a(2), n`: each name keeps its own shape.
            for (name, dims, _) in &decls {
                stmts.push(declare(vec![name.clone()], dims.is_some()));
            }
        }
        for (name, dims, item_span) in decls {
            if let Some(size) = dims {
                stmts.push(Node::new(
                    NodeKind::ReDim {
                        name,
                        size: size.map(Box::new),
                        mode: Resize::Initial,
                        kind: Some(kind),
                    },
                    item_span,
                ));
            }
        }
        Node::new(NodeKind::Seq(stmts), span)
    }

    /// Parse `ReDim [Preserve] name(size)[, name(size)…]`, which has square brackets in Crystal. The
    /// array declaration supplies the element type.
    fn parse_redim(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // ReDim
        // `Preserve` is the keyword only when a variable name follows it.
        let mode = if self.is_kw("preserve")
            && self
                .toks
                .get(self.pos + 1)
                .is_some_and(|t| matches!(t.kind, TokenKind::Ident))
        {
            self.advance();
            Resize::Preserve
        } else {
            Resize::Clear
        };
        let mut items: Vec<(String, Option<Node>, Span)> = Vec::new();
        loop {
            let name_start = self.cur().start;
            let name = if let TokenKind::Ident = self.cur().kind {
                self.advance().text
            } else {
                self.diag("expected variable name");
                break;
            };
            let size = if self.eat_op(self.array_open()) {
                self.parse_array_size(&name, true)
            } else {
                self.diag(match self.syntax {
                    Syntax::Basic => format!("expected `(`: ReDim {name}(size)"),
                    Syntax::Crystal => format!("expected `[`: ReDim {name}[size]"),
                });
                None
            };
            items.push((name, size, self.span_from(name_start)));
            if !self.eat_op(op::COMMA) {
                break;
            }
        }
        if self.is_kw("as") {
            self.diag("The remaining text does not appear to be part of the formula.");
        }
        let mut stmts: Vec<Node> = items
            .into_iter()
            .map(|(name, size, span)| {
                let kind = self
                    .declared
                    .get(&name.to_lowercase())
                    .and_then(|&(kind, array)| array.then_some(kind));
                match size {
                    Some(size) => Node::new(
                        NodeKind::ReDim {
                            name,
                            size: Some(Box::new(size)),
                            mode,
                            kind,
                        },
                        span,
                    ),
                    // Already diagnosed; keep the tree total.
                    None => Node::new(NodeKind::Error, span),
                }
            })
            .collect();
        match stmts.len() {
            0 => Node::new(NodeKind::Error, self.span_from(start)),
            1 => stmts.pop().unwrap(),
            _ => Node::new(NodeKind::Seq(stmts), self.span_from(start)),
        }
    }

    /// The dimension of `name(…)` after its `(`, through the closing `)`: `None` for `()`, else the
    /// single size expression. Basic formula arrays have one dimension, so a second one is reported
    /// and skipped; `required` (a `ReDim`) also reports an empty `()`.
    fn parse_array_size(&mut self, name: &str, required: bool) -> Option<Node> {
        let close = self.array_open() + (op::RPAREN - op::LPAREN);
        if self.is_op(close) {
            if required {
                self.diag(format!("expected the array size: ReDim {name}(size)"));
            }
            self.advance();
            return None;
        }
        let size = self.parse_expr();
        if !self.is_op(close) {
            if self.is_op(op::COMMA) {
                self.diag(format!("Use one dimension for array '{name}'."));
            } else {
                self.diag(match self.syntax {
                    Syntax::Basic => "expected `)`",
                    Syntax::Crystal => "expected `]`",
                });
            }
            // Resume after the dimension list so the rest of the statement still parses.
            while !self.is_op(close)
                && !self.at_eof()
                && !matches!(self.cur().kind, TokenKind::Newline)
            {
                self.advance();
            }
        }
        self.eat_op(close);
        Some(size)
    }

    /// The bracket before the size of an array.
    fn array_open(&self) -> u8 {
        match self.syntax {
            Syntax::Basic => op::LPAREN,
            Syntax::Crystal => op::LBRACKET,
        }
    }

    /// Whether the cursor starts the Basic element assignment `name(index) = value`: an identifier,
    /// a balanced `( … )` on the same line holding a single argument, then `=`. A call with several
    /// arguments (`f(a, b) = c`) keeps its old reading as an expression.
    fn at_index_assign(&self) -> bool {
        if !matches!(self.cur().kind, TokenKind::Ident)
            || self.is_kw("not")
            || !self.peek_op(1, op::LPAREN)
        {
            return false;
        }
        let mut depth = 0usize;
        for (i, t) in self.toks.iter().enumerate().skip(self.pos + 1) {
            match t.kind {
                TokenKind::Op(op::LPAREN) | TokenKind::Op(op::LBRACKET) => depth += 1,
                TokenKind::Op(op::RPAREN) | TokenKind::Op(op::RBRACKET) => {
                    depth = depth.saturating_sub(1);
                    if depth == 0 {
                        return self
                            .toks
                            .get(i + 1)
                            .is_some_and(|n| matches!(n.kind, TokenKind::Op(c) if c == op::EQ));
                    }
                }
                TokenKind::Op(op::COMMA) if depth == 1 => return false,
                TokenKind::Op(op::SEMI) | TokenKind::Newline | TokenKind::Eof => return false,
                _ => {}
            }
        }
        false
    }

    /// Basic element assignment `name(index) = value`; the caller checked the shape with
    /// [`at_index_assign`](Self::at_index_assign).
    fn parse_assign_index(&mut self) -> Node {
        let start = self.cur().start;
        let name = self.advance().text;
        self.advance(); // `(`
        let index = self.parse_expr();
        if !self.eat_op(op::RPAREN) {
            self.diag("expected `)`");
        }
        if !self.eat_op(op::EQ) {
            self.diag("expected `=`");
        }
        let value = self.parse_expr();
        Node::new(
            NodeKind::AssignIndex {
                name,
                index: Box::new(index),
                value: Box::new(value),
            },
            self.span_from(start),
        )
    }

    /// `Exit For`/`Exit While`/`Exit Do` — breaks the innermost enclosing loop. The loop keyword is
    /// captured for AST fidelity (`For` when absent/unknown); evaluation breaks regardless of kind.
    fn parse_exit(&mut self) -> Node {
        let start = self.cur().start;
        self.advance(); // Exit
        let kind = if matches!(self.cur().kind, TokenKind::Ident) {
            let k = match self.cur().text.to_ascii_lowercase().as_str() {
                "while" => ExitKind::While,
                "do" => ExitKind::Do,
                _ => ExitKind::For,
            };
            self.advance(); // For / While / Do
            k
        } else {
            ExitKind::For
        };
        Node::new(NodeKind::Exit(kind), self.span_from(start))
    }

    fn peek_kw(&self, ahead: usize, kw: &str) -> bool {
        self.toks
            .get(self.pos + ahead)
            .is_some_and(|t| matches!(&t.kind, TokenKind::Ident if t.text.eq_ignore_ascii_case(kw)))
    }

    /// Whether the token `ahead` of the cursor is the operator `code` (without consuming).
    fn peek_op(&self, ahead: usize, code: u8) -> bool {
        self.toks
            .get(self.pos + ahead)
            .is_some_and(|t| matches!(t.kind, TokenKind::Op(c) if c == code))
    }

    /// Best-effort recovery for a deferred construct: collect primaries until a statement end.
    fn parse_unparsed_to_stmt_end(&mut self) -> Node {
        let start = self.cur().start;
        let mut children = Vec::new();
        while !self.at_eof() && !self.is_op(op::SEMI) {
            if matches!(self.cur().kind, TokenKind::Newline) {
                break;
            }
            let before = self.pos;
            match self.cur().kind {
                TokenKind::Reference(_) | TokenKind::Number | TokenKind::Str => {
                    children.push(self.parse_primary());
                }
                _ => {
                    self.advance();
                }
            }
            if self.pos == before {
                self.advance();
            }
        }
        Node::new(NodeKind::Unparsed(children), self.span_from(start))
    }
}

/// Map a `<Type>Var` keyword (case-insensitive) to its [`VarKind`].
fn type_var_kind(text: &str) -> Option<VarKind> {
    TYPE_VAR_KWS
        .iter()
        .find(|(kw, _)| text.eq_ignore_ascii_case(kw))
        .map(|(_, k)| *k)
}

/// Map a Basic `Dim … As <Type>` type name to its [`VarKind`] (unknown/absent → Number).
fn dim_type_kind(text: &str) -> VarKind {
    match text.to_ascii_lowercase().as_str() {
        "string" => VarKind::String,
        "currency" => VarKind::Currency,
        "boolean" => VarKind::Boolean,
        "date" => VarKind::Date,
        "time" => VarKind::Time,
        "datetime" => VarKind::DateTime,
        _ => VarKind::Number,
    }
}
