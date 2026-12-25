//! Tests for statement bodies and grammar corners: Basic-syntax loops / `If`-blocks /
//! `Dim` / `Select Case`, Crystal-syntax `Select`/loops, and `#..#` date-literal internals.
//!
//! Both parse structure (the AST the parser produces) and evaluation (the VM result) are checked.

use crate::ast::NodeKind;
use crate::eval::{eval, Date, EmptyContext, EvalError, Time, Value};
use crate::{parse, Syntax};

/// Parse under `syntax` (asserting no diagnostics) and evaluate against an empty context.
fn run(src: &str, syntax: Syntax) -> Result<Value, EvalError> {
    let (ast, diags) = parse(src, syntax);
    assert!(diags.is_empty(), "parse diagnostics for `{src}`: {diags:?}");
    eval(&ast, &EmptyContext)
}
fn basic_num(src: &str) -> f64 {
    match run(src, Syntax::Basic) {
        Ok(Value::Number(n)) => n,
        other => panic!("`{src}` → {other:?}"),
    }
}
fn basic_text(src: &str) -> String {
    match run(src, Syntax::Basic) {
        Ok(Value::Str(s)) => s,
        other => panic!("`{src}` → {other:?}"),
    }
}

// ---- Basic-syntax result variable ----

#[test]
fn basic_formula_result_variable() {
    // The Basic return value is whatever is assigned to `formula`, not the last statement.
    assert_eq!(basic_num("formula = 40 + 2\n99"), 42.0);
    assert_eq!(basic_text("Formula = \"hi\""), "hi");
}

// ---- For … Next ----

#[test]
fn basic_for_next_sums() {
    let src = "Dim total As Number\n\
               total = 0\n\
               For i = 1 To 5\n\
                 total = total + i\n\
               Next i\n\
               formula = total";
    assert_eq!(basic_num(src), 15.0);
}

#[test]
fn basic_for_with_step_and_countdown() {
    let up = "Dim t As Number\nt = 0\nFor i = 0 To 10 Step 2\nt = t + i\nNext\nformula = t";
    assert_eq!(basic_num(up), 30.0); // 0+2+4+6+8+10
    let down = "Dim t As Number\nt = 0\nFor i = 3 To 1 Step -1\nt = t + i\nNext\nformula = t";
    assert_eq!(basic_num(down), 6.0); // 3+2+1
                                      // A backwards range with a positive step runs zero times.
    let none = "Dim t As Number\nt = 7\nFor i = 5 To 1\nt = 0\nNext\nformula = t";
    assert_eq!(basic_num(none), 7.0);
}

#[test]
fn for_parses_to_for_node() {
    let (ast, diags) = parse("For i = 1 To 3\nx = i\nNext", Syntax::Basic);
    assert!(diags.is_empty(), "{diags:?}");
    assert!(matches!(ast.kind, NodeKind::For { .. }));
}

// ---- While … Wend / Do … Loop ----

#[test]
fn basic_while_wend() {
    let src = "Dim n As Number\nn = 0\nWhile n < 5\nn = n + 1\nWend\nformula = n";
    assert_eq!(basic_num(src), 5.0);
}

#[test]
fn basic_do_loop_until_is_post_test() {
    // Post-test: the body runs at least once even though the condition is already true.
    let src = "Dim n As Number\nn = 9\nDo\nn = n + 1\nLoop Until n >= 3\nformula = n";
    assert_eq!(basic_num(src), 10.0);
}

#[test]
fn basic_do_while_is_pre_test() {
    let src = "Dim n As Number\nn = 10\nDo While n > 0\nn = n - 3\nLoop\nformula = n";
    assert_eq!(basic_num(src), -2.0);
}

#[test]
fn basic_bare_do_loop_is_infinite_exited_by_exit_do() {
    // A bare `Do … Loop` (no While/Until) parses to an infinite pre-test loop that the
    // `Exit Do` breaks out of — it must not be rejected by the parser.
    let (ast, diags) = parse("Do\nn = n + 1\nLoop", Syntax::Basic);
    assert!(
        diags.is_empty(),
        "bare Do…Loop should parse cleanly: {diags:?}"
    );
    assert!(matches!(
        ast.kind,
        NodeKind::While {
            test_after: false,
            ..
        }
    ));
    let src = "Dim n As Number\nn = 0\nDo\nn = n + 1\nIf n >= 4 Then Exit Do\nLoop\nformula = n";
    assert_eq!(basic_num(src), 4.0);
}

#[test]
fn basic_equals_in_condition_is_comparison_not_assignment() {
    // In an `If` condition a Basic `=` is equality, not assignment.
    let taken = "Dim r As Number\nr = 0\nIf 1 = 1 Then\nr = 5\nEnd If\nformula = r";
    assert_eq!(basic_num(taken), 5.0);
    let skipped = "Dim r As Number\nr = 0\nIf 1 = 2 Then\nr = 5\nEnd If\nformula = r";
    assert_eq!(basic_num(skipped), 0.0);
    // Single-line form, with a `=` comparison against a loop variable.
    let loopcase = "Dim r As Number\nr = 0\nFor i = 1 To 5\nIf i = 3 Then r = i\nNext\nformula = r";
    assert_eq!(basic_num(loopcase), 3.0);
    // Statement-position `=` is still an assignment.
    assert_eq!(basic_num("Dim x As Number\nx = 7\nformula = x"), 7.0);
}

#[test]
fn while_parses_to_while_node() {
    let (ast, _) = parse("While n < 3\nn = n + 1\nWend", Syntax::Basic);
    assert!(matches!(
        ast.kind,
        NodeKind::While {
            test_after: false,
            ..
        }
    ));
    let (ast2, _) = parse("Do\nn = n + 1\nLoop While n < 3", Syntax::Basic);
    assert!(matches!(
        ast2.kind,
        NodeKind::While {
            test_after: true,
            ..
        }
    ));
}

// ---- If … Then … End If ----

#[test]
fn basic_if_block_with_elseif_else() {
    let src = "Dim r As String\n\
               If 1 > 2 Then\n\
                 r = \"a\"\n\
               ElseIf 3 > 2 Then\n\
                 r = \"b\"\n\
               Else\n\
                 r = \"c\"\n\
               End If\n\
               formula = r";
    assert_eq!(basic_text(src), "b");
}

#[test]
fn basic_if_single_line() {
    let src = "Dim r As Number\nIf 5 > 3 Then r = 1 Else r = 2\nformula = r";
    assert_eq!(basic_num(src), 1.0);
}

#[test]
fn basic_if_block_parses_to_if_node() {
    let (ast, diags) = parse(
        "If a Then\nx = 1\nElseIf b Then\nx = 2\nEnd If",
        Syntax::Basic,
    );
    assert!(diags.is_empty(), "{diags:?}");
    match ast.kind {
        NodeKind::If { elifs, .. } => assert_eq!(elifs.len(), 1),
        other => panic!("expected If, got {other:?}"),
    }
}

// ---- Select Case ----

#[test]
fn basic_select_case_values() {
    let src = "Dim r As String\n\
               Select Case 2\n\
                 Case 1\n\
                   r = \"one\"\n\
                 Case 2, 3\n\
                   r = \"two-or-three\"\n\
                 Case Else\n\
                   r = \"other\"\n\
               End Select\n\
               formula = r";
    assert_eq!(basic_text(src), "two-or-three");
}

#[test]
fn basic_select_case_is_and_range() {
    let mid = "Dim r As String\n\
               Select Case 15\n\
                 Case Is < 10\n\
                   r = \"low\"\n\
                 Case 10 To 20\n\
                   r = \"mid\"\n\
                 Case Else\n\
                   r = \"high\"\n\
               End Select\n\
               formula = r";
    assert_eq!(basic_text(mid), "mid");
    let low = mid.replace("Select Case 15", "Select Case 4");
    assert_eq!(basic_text(&low), "low");
    let high = mid.replace("Select Case 15", "Select Case 99");
    assert_eq!(basic_text(&high), "high");
}

#[test]
fn crystal_select_expression() {
    // Crystal `Select` is an expression yielding the matching case's value.
    let src = "Select 2 Case 1 : \"one\" Case 2 : \"two\" Default : \"other\"";
    assert_eq!(run(src, Syntax::Crystal), Ok(Value::Str("two".into())));
    let other = "Select 9 Case 1 : \"one\" Default : \"other\"";
    assert_eq!(run(other, Syntax::Crystal), Ok(Value::Str("other".into())));
}

#[test]
fn select_lowers_to_if_chain() {
    let (ast, _) = parse("Select 1 Case 1 : \"a\" Default : \"b\"", Syntax::Crystal);
    assert!(matches!(ast.kind, NodeKind::If { .. }));
}

// ---- Crystal-syntax loops ----

#[test]
fn crystal_while_do_statement() {
    let src = "Local NumberVar n := 0;\nWhile n < 3 Do n := n + 1;\nn";
    assert_eq!(run(src, Syntax::Crystal), Ok(Value::Number(3.0)));
}

#[test]
fn crystal_for_do_statement() {
    let src = "Local NumberVar t := 0;\nFor i := 1 To 4 Do t := t + i;\nt";
    assert_eq!(run(src, Syntax::Crystal), Ok(Value::Number(10.0)));
}

// ---- Dim ----

#[test]
fn crystal_do_while_runs_its_body_first() {
    for (src, value) in [
        ("Local NumberVar i := 0; Do i := i + 3 While i < 7; i", 9.0),
        ("Local NumberVar i := 9; Do (i := i + 3) While i < 7; i", 12.0),
        (
            "Local NumberVar i := 0; Do (i := i + 1; If i = 2 Then Exit While) While True; i",
            2.0,
        ),
    ] {
        assert_eq!(run(src, Syntax::Crystal), Ok(Value::Number(value)), "{src}");
    }
    let (_, diagnostics) = parse("Do 1", Syntax::Crystal);
    assert_eq!(diagnostics[0].message, "expected `While`");
}

#[test]
fn crystal_exit_leaves_a_loop_from_a_branch() {
    let src = "Local NumberVar i; Local NumberVar s := 0; \
               For i := 1 To 10 Do (If i = 4 Then Exit For Else s := s + i); s";
    assert_eq!(run(src, Syntax::Crystal), Ok(Value::Number(6.0)));
    // Alone, the word is a name.
    let (ast, _) = parse("exit", Syntax::Crystal);
    assert_eq!(ast.kind, NodeKind::Ident("exit".into()));
}

#[test]
fn crystal_redim_has_square_brackets() {
    for (src, value) in [
        ("Local NumberVar Array a; Redim a[2]; a[2] := 5; a[1] + a[2]", 5.0),
        ("Local NumberVar Array a := [7, 8]; Redim a[2]; a[1]", 0.0),
        ("Local NumberVar Array a := [7, 8]; Redim Preserve a[3]; a[2]", 8.0),
        ("Local NumberVar Array a; If True Then Redim a[2]; UBound(a)", 2.0),
    ] {
        assert_eq!(run(src, Syntax::Crystal), Ok(Value::Number(value)), "{src}");
    }
    for (src, message) in [
        ("Local NumberVar Array a; Redim a(2)", "expected `[`: ReDim a[size]"),
        ("Local NumberVar Array a; Redim a[2, 3]", "Use one dimension for array 'a'."),
        ("Local NumberVar Array a; Redim a[2", "expected `]`"),
    ] {
        let (_, diagnostics) = parse(src, Syntax::Crystal);
        assert_eq!(diagnostics[0].message, message, "{src}");
    }
}

#[test]
fn basic_dim_declares_typed_default() {
    // An uninitialised typed Dim gets its type's default (String → "").
    let src = "Dim s As String\nformula = s & \"!\"";
    assert_eq!(basic_text(src), "!");
    let src2 = "Dim n As Number\nformula = n + 1";
    assert_eq!(basic_num(src2), 1.0);
}

// ---- Basic arrays: Dim (…), ReDim [Preserve], element assignment ----
//
// SAP Crystal Reports for Visual Studio SP40 printed these expected values.

const SUBSCRIPT_ERROR: &str = "A subscript must be between 1 and the size of the array.";
const DIMENSION_ERROR: &str = "An array's dimension must be an integer between 1 and 1000.";

#[test]
fn basic_dim_array_has_size_and_typed_defaults() {
    // SP40 "Bounds" → 3 and "EmptyString" → "[]".
    assert_eq!(basic_num("Dim a(3) As Number\nFormula = UBound(a)"), 3.0);
    assert_eq!(
        basic_text("Dim words(2) As String\nFormula = \"[\" & words(1) & \"]\""),
        "[]"
    );
    assert_eq!(
        run("Dim c(2) As Currency\nFormula = c(2)", Syntax::Basic),
        Ok(Value::Currency(0.0))
    );
    assert_eq!(
        run("Dim f(1) As Boolean\nFormula = f(1)", Syntax::Basic),
        Ok(Value::Bool(false))
    );
    // A dynamic array starts empty.
    assert_eq!(basic_num("Dim a() As Number\nFormula = UBound(a)"), 0.0);
}

#[test]
fn basic_element_assignment_writes_one_element() {
    // SP40 "Assign" → 42, "StringWrite" → "northstar", "ComputeIndex" → 35.
    assert_eq!(
        basic_num("Dim a(3) As Number\na(2) = 41\nFormula = a(2) + 1"),
        42.0
    );
    assert_eq!(
        basic_text(
            "Dim words(2) As String\nwords(1) = \"north\"\nwords(2) = \"star\"\nFormula = words(1) & words(2)"
        ),
        "northstar"
    );
    assert_eq!(
        basic_num("Dim a(3) As Number\nDim i As Number\ni = 1\na(i+1) = 35\nFormula = a(2)"),
        35.0
    );
    // SP40 "FromLiteral" → 43 (RptStudio turns `Array(5,6,7)` into this literal).
    assert_eq!(
        basic_num("Dim a() As Number\na = Array(5, 6, 7)\na(2) = 40\nFormula = a(2) + UBound(a)"),
        43.0
    );
    // SP40 "Fraction" → 30: the subscript 1.6 is rounded, so the write lands in a(2).
    assert_eq!(
        basic_num("Dim a(3) As Number\na(1.6) = 3\nFormula = a(1) + 10 * a(2)"),
        30.0
    );
    // A write inside a loop body and inside a single-line If.
    assert_eq!(
        basic_num(
            "Dim a(2) As Number\nFor i = 1 To 2\na(i) = i * 10\nNext\nIf True Then a(1) = 5\nFormula = a(1) + a(2)"
        ),
        25.0
    );
}

#[test]
fn basic_redim_clears_or_preserves() {
    // SP40 "Dynamic" → 44, "KeepGrow" → 41, "KeepShrink" → 42, "Reset" → 0.
    assert_eq!(
        basic_num("Dim a() As Number\nReDim a(3)\na(2) = 41\nFormula = a(2) + UBound(a)"),
        44.0
    );
    assert_eq!(
        basic_num("Dim a(2) As Number\na(2) = 41\nReDim Preserve a(4)\nFormula = a(2) + a(4)"),
        41.0
    );
    assert_eq!(
        basic_num(
            "Dim a(3) As Number\na(1) = 41\na(3) = 99\nReDim Preserve a(1)\nFormula = a(1) + UBound(a)"
        ),
        42.0
    );
    assert_eq!(
        basic_num("Dim a(2) As Number\na(2) = 41\nReDim a(3)\nFormula = a(2)"),
        0.0
    );
    // New string elements are "" after a grow.
    assert_eq!(
        basic_text(
            "Dim s(1) As String\ns(1) = \"x\"\nReDim Preserve s(2)\nFormula = s(1) & \"|\" & s(2)"
        ),
        "x|"
    );
}

#[test]
fn basic_element_comparison_in_if_stays_equality() {
    // SP40 "Relation" → 7.
    let src =
        "Dim a(1) As Number\na(1) = 4\nIf a(1) = 4 Then\n Formula = 7\nElse\n Formula = 8\nEnd If";
    assert_eq!(basic_num(src), 7.0);
    // The condition written the Basic way, `a(1) = 4`, parses as a comparison, not a write.
    let (ast, diags) = parse("If a(1) = 4 Then\n Formula = 7\nEnd If", Syntax::Basic);
    assert!(diags.is_empty(), "{diags:?}");
    let NodeKind::Seq(parts) = &ast.kind else {
        panic!("expected the formula wrapper, got {ast:?}");
    };
    let NodeKind::If { cond, .. } = &parts[0].kind else {
        panic!("expected an If, got {:?}", parts[0]);
    };
    assert!(
        matches!(
            cond.kind,
            NodeKind::Binary {
                op: crate::token::op::EQ,
                ..
            }
        ),
        "{cond:?}"
    );
}

#[test]
fn basic_array_range_errors_use_the_engine_wording() {
    // SP40 "IndexZero" / "IndexLarge" / "ZeroLength": print-time errors with these texts.
    let subscript = Err(EvalError::Formula(SUBSCRIPT_ERROR.into()));
    let dimension = Err(EvalError::Formula(DIMENSION_ERROR.into()));
    assert_eq!(
        run(
            "Dim a() As Number\nReDim a(CCur(2))\nFormula=UBound(a)",
            Syntax::Basic
        ),
        Err(EvalError::Formula("A number is required here.".into()))
    );
    assert_eq!(
        run(
            "Dim a(2) As Number\na(0) = 41\nFormula = a(1)",
            Syntax::Basic
        ),
        subscript
    );
    assert_eq!(
        run(
            "Dim a(2) As Number\na(3) = 41\nFormula = a(1)",
            Syntax::Basic
        ),
        subscript
    );
    assert_eq!(
        run(
            "Dim a() As Number\nReDim a(0)\nFormula = UBound(a)",
            Syntax::Basic
        ),
        dimension
    );
    // The 1000-element limit is checked before anything is allocated.
    assert_eq!(
        basic_num("Dim a(1000) As Number\nFormula = UBound(a)"),
        1000.0
    );
    assert_eq!(
        run("Dim a(1001) As Number\nFormula = UBound(a)", Syntax::Basic),
        dimension
    );
    assert_eq!(
        run("Dim a() As Number\nReDim a(-1)\nFormula = 1", Syntax::Basic),
        dimension
    );
    // The engine wording is shown as is, with no prefix.
    assert_eq!(
        EvalError::Formula(SUBSCRIPT_ERROR.into()).to_string(),
        SUBSCRIPT_ERROR
    );
}

#[test]
fn basic_array_statements_parse_to_array_nodes() {
    use crate::ast::{Node, Resize, VarKind, VarScope};
    use crate::token::Span;
    let node = |kind| Node::new(kind, Span::default());

    let (ast, diags) = parse("Dim a(3) As Number", Syntax::Basic);
    assert!(diags.is_empty(), "{diags:?}");
    assert_eq!(
        ast.kind,
        NodeKind::Seq(vec![
            node(NodeKind::Declare {
                scope: VarScope::Local,
                kind: VarKind::Number,
                array: true,
                names: vec!["a".into()],
                init: None,
            }),
            node(NodeKind::ReDim {
                name: "a".into(),
                size: Some(Box::new(node(NodeKind::Number("3".into())))),
                mode: Resize::Initial,
                kind: Some(VarKind::Number),
            }),
        ])
    );
    // Every declaration of the statement starts where `Dim` does.
    let NodeKind::Seq(parts) = &ast.kind else {
        unreachable!()
    };
    assert_eq!(parts[0].span.start, 0);

    // `ReDim` takes the element type from the `Dim` in the same formula.
    let (ast, diags) = parse("Dim s() As String\nReDim Preserve s(2)", Syntax::Basic);
    assert!(diags.is_empty(), "{diags:?}");
    let NodeKind::Seq(parts) = &ast.kind else {
        panic!("{ast:?}")
    };
    assert_eq!(
        parts[1].kind,
        NodeKind::ReDim {
            name: "s".into(),
            size: Some(Box::new(node(NodeKind::Number("2".into())))),
            mode: Resize::Preserve,
            kind: Some(VarKind::String),
        }
    );

    let (ast, diags) = parse("a(i + 1) = 35", Syntax::Basic);
    assert!(diags.is_empty(), "{diags:?}");
    assert!(matches!(&ast.kind, NodeKind::AssignIndex { name, .. } if name == "a"));

    // A call with two arguments keeps its old reading as an expression.
    let (ast, _) = parse("f(1, 2) = 3", Syntax::Basic);
    assert!(matches!(ast.kind, NodeKind::Binary { .. }), "{ast:?}");

    // Mixed array and scalar names each keep their own shape.
    let (ast, diags) = parse("Dim a(2), n As Number", Syntax::Basic);
    assert!(diags.is_empty(), "{diags:?}");
    let NodeKind::Seq(parts) = &ast.kind else {
        panic!("{ast:?}")
    };
    assert!(
        matches!(&parts[0].kind, NodeKind::Declare { array: true, names, .. } if names == &["a"])
    );
    assert!(
        matches!(&parts[1].kind, NodeKind::Declare { array: false, names, .. } if names == &["n"])
    );
    assert!(matches!(&parts[2].kind, NodeKind::ReDim { name, .. } if name == "a"));
}

#[test]
fn basic_array_shape_errors_are_diagnosed_at_the_text() {
    // One dimension only; reported at the comma.
    let src = "Dim a(2, 3) As Number";
    let (_, diags) = parse(src, Syntax::Basic);
    assert_eq!(diags.len(), 1, "{diags:?}");
    assert_eq!(diags[0].message, "Use one dimension for array 'a'.");
    assert_eq!(&src[diags[0].start..diags[0].end], ",");
    // `ReDim` needs a size.
    let (_, diags) = parse("Dim a() As Number\nReDim a()", Syntax::Basic);
    assert_eq!(diags.len(), 1, "{diags:?}");
}

#[test]
fn crystal_arrays_use_the_same_subscript_rules() {
    // A declaration alone and a read from an assigned Crystal array take distinct paths.
    assert_eq!(
        run("Local NumberVar Array x;\nx", Syntax::Crystal),
        Ok(Value::Array(Vec::new()))
    );
    assert_eq!(
        run("Local NumberVar Array x := [1, 2];\nx[3]", Syntax::Crystal),
        Err(EvalError::Formula(SUBSCRIPT_ERROR.into()))
    );
    assert_eq!(
        run("Local NumberVar Array x := [1, 2];\nx[2]", Syntax::Crystal),
        Ok(Value::Number(2.0))
    );
}

#[test]
fn initially_empty_crystal_arrays_keep_their_contents_when_redeclared() {
    for (source, expected) in [
        ("Local NumberVar Array a; UBound(a)", Ok(Value::Number(0.0))),
        (
            "Shared StringVar Array a; a[1]",
            Err(EvalError::Formula(SUBSCRIPT_ERROR.into())),
        ),
        (
            r#"StringVar Array a; a := [Join(a, "") & "A"]; StringVar Array a; Join(a, "")"#,
            Ok(Value::Str("A".into())),
        ),
    ] {
        let (ast, diagnostics) = parse(source, Syntax::Crystal);
        assert!(diagnostics.is_empty(), "{source}: {diagnostics:?}");
        assert_eq!(eval(&ast, &EmptyContext), expected, "{source}");
        assert_eq!(
            crate::eval::Evaluator::new(&EmptyContext).eval(&ast),
            expected,
            "{source}"
        );
    }
}

#[test]
fn string_and_array_slices_chain_in_both_evaluators() {
    for (syntax, source, expected) in [
        (
            Syntax::Crystal,
            r#"["red", "AéΩZ", "blue"][1 to 2][-1][2 to -2]"#,
            "éΩ",
        ),
        (
            Syntax::Basic,
            r#"Formula=Array("red","AéΩZ","blue")(1 To 2)(-1)(2 To -2)"#,
            "éΩ",
        ),
        (Syntax::Crystal, r#""A😀Z"[2 to 3][1]"#, "😀"),
        (Syntax::Basic, r#"Formula="A😀Z"(2 To 3)(-1)"#, "Z"),
        (Syntax::Crystal, r#""Abcd"[-2 _to 1]"#, "Ab"),
        (Syntax::Crystal, r#""Abcd"[UpFrom_ 2]"#, "cd"),
        (Syntax::Crystal, r#""Abcd"[2 _to_ 3]"#, ""),
        (Syntax::Basic, r#"Formula=""(1 To 2)"#, ""),
        (Syntax::Crystal, r#""short"[65534]"#, ""),
    ] {
        let (ast, diagnostics) = parse(source, syntax);
        assert!(diagnostics.is_empty(), "{source}: {diagnostics:?}");
        let value = Ok(Value::Str(expected.into()));
        assert_eq!(eval(&ast, &EmptyContext), value, "{source}");
        assert_eq!(
            crate::eval::Evaluator::new(&EmptyContext).eval(&ast),
            value,
            "{source}"
        );
    }
}

#[test]
fn crystal_element_assignment_is_an_expression_and_equality_is_a_read() {
    let head = r#"Local StringVar Array a := ["A","B","C"]; "#;
    for (body, expected) in [
        (
            r#"a[2] := (a[1] := "Z"); Join(a,",")"#,
            Value::Str("Z,Z,C".into()),
        ),
        (r#"a[-1] := "Z"; Join(a,",")"#, Value::Str("A,B,Z".into())),
        (r#"a[2] := "Q""#, Value::Str("Q".into())),
        (r#"a[1] = "A""#, Value::Bool(true)),
    ] {
        assert_eq!(
            run(&format!("{head}{body}"), Syntax::Crystal),
            Ok(expected),
            "{body}"
        );
    }
}

#[test]
fn basic_arrays_vm_matches_tree_walker() {
    use crate::eval::vm;

    let cases = [
        "Dim a(3) As Number\nFormula = UBound(a)",
        "Dim a(3) As Number\na(2) = 41\nFormula = a(2) + 1",
        "Dim words(2) As String\nwords(1) = \"north\"\nwords(2) = \"star\"\nFormula = words(1) & words(2)",
        "Dim a() As Number\nReDim a(3)\na(2) = 41\nFormula = a(2) + UBound(a)",
        "Dim a(2) As Number\na(2) = 41\nReDim Preserve a(4)\nFormula = a(2) + a(4)",
        "Dim a(3) As Number\na(1) = 41\na(3) = 99\nReDim Preserve a(1)\nFormula = a(1) + UBound(a)",
        "Dim a(2) As Number\na(2) = 41\nReDim a(3)\nFormula = a(2)",
        "Dim a() As Number\na = Array(5, 6, 7)\na(2) = 40\nFormula = a(2) + UBound(a)",
        "Dim a(3) As Number\na(1.6) = 3\nFormula = a(1) + 10 * a(2)",
        "Dim a(2) As Number\na(0) = 41\nFormula = a(1)",
        "Dim a(2) As Number\na(3) = 41\nFormula = a(1)",
        "Dim a() As Number\nReDim a(0)\nFormula = UBound(a)",
        "Dim a(2) As Number\nFor i = 1 To 2\na(i) = i * 10\nNext\nFormula = a(1) + a(2)",
        // A write to a name that holds no array, and a ReDim with no element type in sight.
        "b(1) = 2",
        "ReDim c(2)",
    ];
    for src in cases {
        let (ast, _) = parse(src, Syntax::Basic);
        let tw = format!(
            "{:?}",
            crate::eval::Evaluator::new(&EmptyContext).eval(&ast)
        );
        let chunk = vm::compile(&ast);
        let vmr = format!("{:?}", vm::run(&chunk, &EmptyContext));
        assert_eq!(tw, vmr, "VM != tree-walker for {src:?}");
    }
}

#[test]
fn basic_shared_array_persists_through_the_context_store() {
    use crate::ast::VarScope;
    use crate::eval::{vm, EvalContext};
    use crate::token::RefKind;
    use std::cell::RefCell;
    use std::collections::HashMap;

    // A report-lifetime store, as a host's print pass keeps for `Shared` variables.
    struct Store(RefCell<HashMap<String, Value>>);
    impl EvalContext for Store {
        fn resolve(&self, _: RefKind, _: &str) -> Option<Value> {
            None
        }
        fn var_get(&self, _: VarScope, name: &str) -> Option<Value> {
            self.0.borrow().get(name).cloned()
        }
        fn var_set(&self, _: VarScope, name: &str, value: Value) -> bool {
            self.0.borrow_mut().insert(name.to_string(), value);
            true
        }
    }
    fn share(node: &mut crate::ast::Node) {
        match &mut node.kind {
            NodeKind::Declare { scope, .. } => *scope = VarScope::Shared,
            NodeKind::Seq(parts) => parts.iter_mut().for_each(share),
            _ => {}
        }
    }

    // RptStudio parses `Shared a() As Number` as this `Dim` and then restores the scope.
    let src = "Dim a() As Number\nReDim Preserve a(UBound(a) + 1)\na(UBound(a)) = UBound(a)\nFormula = UBound(a)";
    let (mut ast, diags) = parse(src, Syntax::Basic);
    assert!(diags.is_empty(), "{diags:?}");
    share(&mut ast);
    let chunk = vm::compile(&ast);
    let store = Store(RefCell::new(HashMap::new()));
    // Each record grows the same array by one element.
    for expected in [1.0, 2.0, 3.0] {
        assert_eq!(vm::run(&chunk, &store), Ok(Value::Number(expected)));
    }
    assert_eq!(
        store.0.borrow().get("a"),
        Some(&Value::Array(vec![
            Value::Number(1.0),
            Value::Number(2.0),
            Value::Number(3.0)
        ]))
    );
}

// ---- #..# date-literal internals ----

#[test]
fn date_literal_internals_parse_the_value() {
    assert_eq!(
        run("#2004-02-29#", Syntax::Crystal),
        Ok(Value::Date(Date::new(2004, 2, 29)))
    );
    assert_eq!(
        run("#2004-02-29 23:59:59#", Syntax::Crystal),
        Ok(Value::DateTime(
            Date::new(2004, 2, 29),
            Time::new(23, 59, 59)
        ))
    );
    assert_eq!(
        run("#10:30:00 pm#", Syntax::Crystal),
        Ok(Value::Time(Time::new(22, 30, 0)))
    );
    assert_eq!(
        run("Year(#12/31/1999#)", Syntax::Crystal),
        Ok(Value::Number(1999.0))
    );
}

#[test]
fn textual_month_name_date_literals_parse() {
    // Full month name with the optional day comma.
    assert_eq!(
        run("#March 1, 2024#", Syntax::Crystal),
        Ok(Value::Date(Date::new(2024, 3, 1)))
    );
    // Full month name + time tail with a spaced AM/PM designator.
    assert_eq!(
        run("#March 1, 2024 10:30 am#", Syntax::Crystal),
        Ok(Value::DateTime(Date::new(2024, 3, 1), Time::new(10, 30, 0)))
    );
    // Three-letter abbreviation, no day comma.
    assert_eq!(
        run("#Dec 25 2000#", Syntax::Crystal),
        Ok(Value::Date(Date::new(2000, 12, 25)))
    );
    // PM designator on a textual date.
    assert_eq!(
        run("#October 23, 1999 2:05:30 pm#", Syntax::Crystal),
        Ok(Value::DateTime(
            Date::new(1999, 10, 23),
            Time::new(14, 5, 30)
        ))
    );
    // A month name with a missing year is malformed (diagnostic, not a panic).
    let (node, diags) = parse("#March 1#", Syntax::Crystal);
    assert!(!diags.is_empty(), "expected a diagnostic for a bad literal");
    assert!(matches!(node.kind, NodeKind::DateLit(_)));
}

#[test]
fn malformed_date_literal_is_a_diagnostic_not_a_panic() {
    let (node, diags) = parse("#not-a-date#", Syntax::Crystal);
    assert!(
        !diags.is_empty(),
        "expected a diagnostic for a bad date literal"
    );
    // The tree stays total (the node is still a DateLit carrying the raw text).
    assert!(matches!(node.kind, NodeKind::DateLit(_)));
}

// ---- Exit (loop break) ----

#[test]
fn exit_for_breaks_the_loop() {
    // Sums 1+2+3 then breaks before 4; i reaches 3, so the running total is 6.
    let src = "Dim t As Number\nt = 0\nFor i = 1 To 10\nt = t + i\nIf i >= 3 Then Exit For\nNext\nformula = t";
    assert_eq!(basic_num(src), 6.0);
}

#[test]
fn exit_while_breaks_the_loop() {
    let src =
        "Dim n As Number\nn = 0\nWhile n < 100\nn = n + 1\nIf n >= 5 Then Exit While\nWend\nformula = n";
    assert_eq!(basic_num(src), 5.0);
}

#[test]
fn exit_do_breaks_the_loop() {
    let src = "Dim n As Number\nn = 0\nDo While n < 100\nn = n + 1\nIf n >= 7 Then Exit Do\nLoop\nformula = n";
    assert_eq!(basic_num(src), 7.0);
}

#[test]
fn exit_breaks_only_the_innermost_loop() {
    // The inner loop breaks at j=2 each pass; the outer loop still runs all 3 iterations.
    // count accumulates 2 inner iterations × 3 outer = 6.
    let src = "Dim c As Number\nc = 0\nFor i = 1 To 3\nFor j = 1 To 10\nIf j >= 3 Then Exit For\nc = c + 1\nNext j\nNext i\nformula = c";
    assert_eq!(basic_num(src), 6.0);
}

#[test]
fn exit_as_last_statement() {
    let src = "Dim n As Number\nn = 0\nFor i = 1 To 5\nn = n + 1\nExit For\nNext\nformula = n";
    assert_eq!(basic_num(src), 1.0);
}

#[test]
fn exit_outside_loop_is_a_clean_error() {
    // Not a panic: an `Exit` with no enclosing loop is an evaluation error.
    assert!(matches!(
        run("Exit For", Syntax::Basic),
        Err(EvalError::BadArg(_))
    ));
}

#[test]
fn exit_parses_to_an_exit_node() {
    let (ast, diags) = parse("Exit While", Syntax::Basic);
    assert!(diags.is_empty(), "unexpected diagnostics: {diags:?}");
    assert!(matches!(
        ast.kind,
        NodeKind::Exit(crate::ast::ExitKind::While)
    ));
}

// ---- robustness ----

#[test]
fn statement_bodies_never_panic_on_garbage() {
    for (src, syntax) in [
        ("For", Syntax::Basic),
        ("While", Syntax::Basic),
        ("Do\nLoop", Syntax::Basic),
        ("If x Then", Syntax::Basic),
        ("Select Case", Syntax::Basic),
        ("Dim", Syntax::Basic),
        ("Select 1 Case", Syntax::Crystal),
        ("For i := Do", Syntax::Crystal),
        ("End If End Select Wend Loop Next", Syntax::Basic),
    ] {
        let _ = parse(src, syntax);
    }
}
