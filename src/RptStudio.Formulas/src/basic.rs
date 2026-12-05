use rpt_formula::{Diagnostic, Severity, Syntax, Token, TokenKind, op, tokenize};
use std::borrow::Cow;

fn ends_with_marker(line: &str) -> bool {
    line.trim_end_matches([' ', '\t', '\r'])
        .strip_suffix('_')
        .is_some_and(|prefix| prefix.ends_with([' ', '\t']))
}

fn blank(source: &mut Cow<'_, str>, start: usize, end: usize) {
    source
        .to_mut()
        .replace_range(start..end, &" ".repeat(end - start));
}

fn error(message: &str, start: usize, end: usize) -> Diagnostic {
    Diagnostic {
        severity: Severity::Error,
        message: message.to_owned(),
        start,
        end,
    }
}

// Basic statements end at a physical newline unless a space and underscore continue
// them. Preserve byte positions so Workshop diagnostics refer to the authored text.
pub(super) fn logical_lines(text: &str, dialect: Syntax) -> Result<Cow<'_, str>, Diagnostic> {
    let mut source = Cow::Borrowed(text);
    if dialect != Syntax::Basic {
        return Ok(source);
    }
    let mut base = 0;
    let mut continued_comment = false;
    let mut statement_start = true;
    let mut case_header = false;
    let mut seen_then = false;
    for line in text.split_inclusive('\n') {
        let content = line.strip_suffix('\n').unwrap_or(line);
        let has_newline = content.len() < line.len();
        let joins = has_newline && ends_with_marker(content);
        if continued_comment {
            blank(&mut source, base, base + content.len());
            continued_comment = joins;
            statement_start = true;
        } else {
            let mut continued_code = false;
            for token in tokenize(content, dialect) {
                let start = base + token.start;
                let end = base + token.end;
                match token.kind {
                    TokenKind::Eof => break,
                    TokenKind::Comment => {
                        if token.text.starts_with("//") {
                            return Err(error(
                                "Use an apostrophe or Rem for a Basic comment.",
                                start,
                                end,
                            ));
                        }
                        if !statement_start && !token.text.starts_with('\'') {
                            return Err(error(
                                "Start Rem on a new line or after a colon.",
                                start,
                                end,
                            ));
                        }
                        continued_comment = joins;
                        break;
                    }
                    TokenKind::Str
                        if text[start..end].bytes().filter(|&c| c == b'"').count() % 2 != 0 =>
                    {
                        return Err(error("Close the string on the same line.", start, end));
                    }
                    TokenKind::Ident if token.text == "_" => {
                        if !joins
                            || !content[token.end..]
                                .trim_matches([' ', '\t', '\r'])
                                .is_empty()
                        {
                            return Err(error(
                                "Put a space before the line continuation and end the line after it.",
                                start,
                                end,
                            ));
                        }
                        blank(&mut source, start, base + line.len());
                        continued_code = true;
                    }
                    TokenKind::Ident => {
                        if statement_start {
                            case_header = token.text.eq_ignore_ascii_case("case")
                                || token.text.eq_ignore_ascii_case("select");
                        }
                        if seen_then && token.text.eq_ignore_ascii_case("elseif") {
                            return Err(error("Start ElseIf on its own line.", start, end));
                        }
                        seen_then |= token.text.eq_ignore_ascii_case("then");
                        statement_start = false;
                    }
                    TokenKind::Op(op::COLON) => {
                        if case_header {
                            return Err(error(
                                "Start the Select Case or Case body on a new line.",
                                start,
                                end,
                            ));
                        }
                        source.to_mut().replace_range(start..end, ";");
                        statement_start = true;
                    }
                    TokenKind::Op(op::SEMI) => {
                        return Err(error(
                            "Separate Basic statements with a colon or a new line.",
                            start,
                            end,
                        ));
                    }
                    _ => statement_start = false,
                }
            }
            if !continued_code {
                statement_start = true;
                case_header = false;
                seen_then = false;
            }
        }
        base += line.len();
    }
    Ok(source)
}

#[derive(Default)]
pub(super) struct Offsets(Vec<usize>);

impl Offsets {
    pub(super) fn original(&self, offset: usize) -> usize {
        offset - self.0.partition_point(|&inserted| inserted < offset)
    }
}

// The parser accepts one statement per branch of a single-line Basic If. Group
// any colon-separated branch statements, matching each Else with its nearest If.
fn group_inline_branches(line: &[Token], insert: &mut Vec<(usize, char)>) {
    if !line
        .iter()
        .any(|token| token.kind == TokenKind::Op(op::SEMI))
    {
        return;
    }
    let Some(last) = line
        .iter()
        .rev()
        .find(|token| token.kind != TokenKind::Comment)
    else {
        return;
    };
    let mut has_else = Vec::new();
    for token in line
        .iter()
        .filter(|token| token.kind == TokenKind::Ident && token.start < last.start)
    {
        if token.text.eq_ignore_ascii_case("then") {
            has_else.push(false);
            insert.push((token.end, '('));
        } else if token.text.eq_ignore_ascii_case("else") {
            while has_else.last() == Some(&true) {
                insert.push((token.start, ')'));
                has_else.pop();
            }
            if let Some(branch) = has_else.last_mut() {
                *branch = true;
                insert.push((token.start, ')'));
                insert.push((token.end, '('));
            }
        }
    }
    for _ in has_else {
        insert.push((last.end, ')'));
    }
}

// The index of the `)` closing the `(` at `open`, on the same logical line.
fn closing_paren(tokens: &[Token], open: usize) -> Option<usize> {
    let mut depth = 0usize;
    for (at, token) in tokens.iter().enumerate().skip(open) {
        match token.kind {
            TokenKind::Op(op::LPAREN) => depth += 1,
            TokenKind::Op(op::RPAREN) => {
                depth -= 1;
                if depth == 0 {
                    return Some(at);
                }
            }
            TokenKind::Op(op::SEMI) | TokenKind::Newline | TokenKind::Eof => return None,
            _ => {}
        }
    }
    None
}

// The shared parser treats "name =" and "name(index) =" at statement start as
// assignment. Inside parentheses Basic needs expression equality, so group just
// its left operand. All insertions are mapped back to the user's text for
// diagnostics and excerpts.
pub(super) fn group_expressions<'a>(
    source: Cow<'a, str>,
    dialect: Syntax,
) -> (Cow<'a, str>, Offsets) {
    if dialect != Syntax::Basic
        || !(source.contains(';') || source.contains('(') && source.contains('='))
    {
        return (source, Offsets::default());
    }
    let tokens = tokenize(&source, dialect);
    let mut insert = Vec::new();
    for group in tokens.windows(3) {
        let name = &group[1];
        if group[0].kind == TokenKind::Op(op::LPAREN)
            && name.kind == TokenKind::Ident
            && group[2].kind == TokenKind::Op(op::EQ)
        {
            insert.push((name.start, '('));
            insert.push((name.end, ')'));
        }
    }
    // "(a(i) = x)": group the element read. `Not(x) = y` is left alone, since
    // grouping would bind Not tighter than the comparison.
    for (at, group) in tokens.windows(3).enumerate() {
        let name = &group[1];
        if group[0].kind == TokenKind::Op(op::LPAREN)
            && name.kind == TokenKind::Ident
            && !name.text.eq_ignore_ascii_case("not")
            && group[2].kind == TokenKind::Op(op::LPAREN)
            && let Some(close) = closing_paren(&tokens, at + 2)
            && tokens
                .get(close + 1)
                .is_some_and(|token| token.kind == TokenKind::Op(op::EQ))
        {
            insert.push((name.start, '('));
            insert.push((tokens[close].end, ')'));
        }
    }
    for line in tokens.split(|token| matches!(token.kind, TokenKind::Newline | TokenKind::Eof)) {
        group_inline_branches(line, &mut insert);
    }
    if insert.is_empty() {
        return (source, Offsets::default());
    }
    insert.sort_by_key(|&(at, _)| at);
    let mut grouped = String::with_capacity(source.len() + insert.len());
    let mut offsets = Offsets::default();
    let mut copied = 0;
    for (at, ch) in insert {
        grouped.push_str(&source[copied..at]);
        offsets.0.push(grouped.len());
        grouped.push(ch);
        copied = at;
    }
    grouped.push_str(&source[copied..]);
    (Cow::Owned(grouped), offsets)
}
