//! The variables that a formula can read before it sets them. One that is not here never has the value of an earlier record
//! or of another formula, so it works as a local variable whatever its scope is.

use rpt_formula::ast::{Node, NodeKind, Resize};
use rpt_formula::{VarScope, op};
use std::collections::{HashMap, HashSet};

/// The scopes are those of the Basic declarations, by the start of each: the tree has them all as Local.
pub fn read(ast: &Node, scopes: &HashMap<usize, VarScope>) -> HashSet<String> {
    let mut walk = Walk {
        scopes,
        set: HashSet::new(),
        kept: HashSet::new(),
        earlier: HashSet::new(),
    };
    walk.visit(ast);
    walk.earlier
}

struct Walk<'a> {
    scopes: &'a HashMap<usize, VarScope>,
    set: HashSet<String>,
    // Declared here with a value from before.
    kept: HashSet<String>,
    earlier: HashSet<String>,
}

impl Walk<'_> {
    fn reads(&mut self, name: &str) {
        let name = name.to_lowercase();
        if !self.set.contains(&name) {
            self.earlier.insert(name);
        }
    }

    fn sets(&mut self, name: &str) {
        self.set.insert(name.to_lowercase());
    }

    /// Visits a part that the formula can skip. Gives the names that it sets.
    fn branch(&mut self, node: &Node) -> HashSet<String> {
        let before = self.set.clone();
        self.visit(node);
        std::mem::replace(&mut self.set, before)
    }

    fn visit(&mut self, node: &Node) {
        match &node.kind {
            NodeKind::Ident(name) => self.reads(name),
            NodeKind::Assign { name, value } => {
                self.visit(value);
                self.sets(name);
            }
            NodeKind::Declare {
                scope, names, init, ..
            } => {
                if let Some(init) = init {
                    self.visit(init);
                }
                let scope = self.scopes.get(&node.span.start).unwrap_or(scope);
                if init.is_some() || *scope == VarScope::Local {
                    names.iter().for_each(|name| self.sets(name));
                } else {
                    self.kept.extend(names.iter().map(|n| n.to_lowercase()));
                }
            }
            NodeKind::AssignIndex { name, index, value } => {
                // The other elements keep their values.
                self.reads(name);
                self.visit(index);
                self.visit(value);
            }
            NodeKind::ReDim {
                name, size, mode, ..
            } => {
                if let Some(size) = size {
                    self.visit(size);
                }
                if *mode == Resize::Preserve {
                    self.reads(name);
                }
                // The size in `Global a(2) As Number` counts only for the first record.
                if *mode != Resize::Initial || !self.kept.contains(&name.to_lowercase()) {
                    self.sets(name);
                }
            }
            NodeKind::If {
                cond,
                then,
                elifs,
                els,
            } => {
                self.visit(cond);
                let first = self.set.clone();
                let mut all = self.branch(then);
                for (cond, body) in elifs {
                    // This one is calculated only where the tests before it do not hold.
                    self.visit(cond);
                    let set = self.branch(body);
                    all.retain(|name| set.contains(name));
                }
                let set = match els {
                    Some(body) => self.branch(body),
                    None => self.set.clone(),
                };
                all.retain(|name| set.contains(name));
                self.set = first;
                self.set.extend(all);
            }
            // An Exit can skip the end of a body, also of one that always starts.
            NodeKind::While { cond, body, .. } => {
                self.visit(cond);
                self.branch(body);
            }
            NodeKind::For {
                var,
                from,
                to,
                step,
                body,
            } => {
                self.visit(from);
                self.visit(to);
                if let Some(step) = step {
                    self.visit(step);
                }
                self.sets(var);
                self.branch(body);
            }
            NodeKind::Binary { op, left, right } => {
                self.visit(left);
                if matches!(*op, op::AND | op::OR) {
                    self.branch(right);
                } else {
                    self.visit(right);
                }
            }
            NodeKind::Unary { expr, .. } => self.visit(expr),
            NodeKind::Index { base, index } => {
                self.visit(base);
                self.visit(index);
            }
            NodeKind::Call { name, args } => {
                // In Basic, an element of an array looks like a call.
                self.reads(name);
                args.iter().for_each(|arg| self.visit(arg));
            }
            NodeKind::Seq(nodes) | NodeKind::Array(nodes) | NodeKind::Unparsed(nodes) => {
                nodes.iter().for_each(|node| self.visit(node));
            }
            _ => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use rpt_formula::Syntax;

    fn earlier(text: &str, syntax: Syntax) -> Vec<String> {
        let (ast, diagnostics, scopes, _) = crate::parse_script(text, syntax);
        assert!(diagnostics.is_empty(), "{text}: {diagnostics:?}");
        let mut names: Vec<_> = super::read(&ast, &scopes).into_iter().collect();
        names.sort();
        names
    }

    #[test]
    fn a_variable_counts_only_where_every_path_sets_it_first() {
        for (text, names) in [
            ("NumberVar x := 1; x", ""),
            ("NumberVar x; x := {a.b}; x", ""),
            ("NumberVar x; x := x + 1; x", "x"),
            ("NumberVar x; x", "x"),
            ("Local NumberVar x; x", ""),
            ("NumberVar x; If {a.b} > 1 Then x := 1 Else x := 2; x", ""),
            ("NumberVar x; If {a.b} > 1 Then x := 1; x", "x"),
            (
                "NumberVar x; If {a.b} > 1 Then x := 1 Else If {a.b} > 0 Then 3; x",
                "x",
            ),
            (
                "NumberVar x; If {a.b} = 2 Then 0 Else If (x := 1) > 0 Then 1 Else 0; x",
                "x",
            ),
            (
                "NumberVar x; If (x := 1) > 0 Then 0 Else If {a.b} > 0 Then 1; x",
                "",
            ),
            ("NumberVar x; While {a.b} > 1 Do x := 1; x", "x"),
            ("NumberVar x; Do (x := 1) While {a.b} > 1; x", "x"),
            (
                "NumberVar i; NumberVar s := 0; For i := 1 To 3 Do s := s + i; s + i",
                "",
            ),
            ("NumberVar x; ({a.b} > 1) And ((x := 1) = 1); x", "x"),
            ("NumberVar Array a; a[1] := 2; a[1]", "a"),
            ("NumberVar Array a := [1, 2]; a[1] := 2; a[1]", ""),
            ("NumberVar Array a; Redim a[2]; a[1] := 2; a[1]", ""),
            ("NumberVar Array a; Redim Preserve a[2]; a[1]", "a"),
            ("NumberVar x; NumberVar y; y := X; x := 1; y", "x"),
        ] {
            assert_eq!(earlier(text, Syntax::Crystal).join(" "), names, "{text}");
        }
        for (text, names) in [
            ("Dim a(2)\na(1) = 3\nformula = a(1)", ""),
            ("Global a() As Number\nformula = a(1)", "a"),
            ("Global a(2) As Number\na(1) = 3\nformula = a(1)", "a"),
            ("Global x As Number\nx = 3\nformula = x", ""),
            ("Global x As Number\nIf {a.b} = 1 Then x = 3\nformula = x", "x"),
            ("Dim x As Number\nformula = x", ""),
        ] {
            let found = earlier(text, Syntax::Basic).join(" ");
            assert_eq!(found, names, "{text}");
        }
    }
}
