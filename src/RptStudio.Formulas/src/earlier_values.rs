//! The variables that a formula can read before it sets them. One that is not here never has the value of an earlier record
//! or of another formula, so it works as a local variable whatever its scope is.

use rpt_formula::ast::{Node, NodeKind, Resize};
use rpt_formula::{VarScope, op};
use std::collections::HashSet;

pub fn read(ast: &Node) -> HashSet<String> {
    let mut walk = Walk::default();
    walk.visit(ast);
    walk.earlier
}

#[derive(Default)]
struct Walk {
    set: HashSet<String>,
    earlier: HashSet<String>,
}

impl Walk {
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
                if init.is_some() || *scope == VarScope::Local {
                    names.iter().for_each(|name| self.sets(name));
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
                self.sets(name);
            }
            NodeKind::If {
                cond,
                then,
                elifs,
                els,
            } => {
                self.visit(cond);
                let mut all = self.branch(then);
                for (cond, body) in elifs {
                    self.visit(cond);
                    let set = self.branch(body);
                    all.retain(|name| set.contains(name));
                }
                let set = match els {
                    Some(body) => self.branch(body),
                    None => self.set.clone(),
                };
                all.retain(|name| set.contains(name));
                self.set.extend(all);
            }
            NodeKind::While {
                cond,
                body,
                test_after,
            } => {
                if *test_after {
                    self.visit(body);
                    self.visit(cond);
                } else {
                    self.visit(cond);
                    self.branch(body);
                }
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
