//! A new Wasm instance runs each batch. The host only passes these snapshots
//! between successful calls. Display text would lose currency, dates, arrays
//! and the exact bits of a running total.
use super::{Date, Time, Value};
use serde::{Deserialize, Serialize};
use std::cell::RefCell;
use std::collections::HashMap;

type Variables = HashMap<String, Stored>;
type Globals = HashMap<(usize, usize), RefCell<HashMap<String, Value>>>;

#[derive(Default, Deserialize, Serialize)]
pub(super) struct State {
    shared: Variables,
    globals: Vec<Instance>,
    values: HashMap<usize, Stored>,
}

#[derive(Deserialize, Serialize)]
struct Instance {
    scope: usize,
    instance: usize,
    variables: Variables,
}

#[derive(Default)]
pub(super) struct Live {
    pub shared: RefCell<HashMap<String, Value>>,
    pub globals: Globals,
    pub values: HashMap<usize, Value>,
}

impl State {
    pub fn restore(self) -> Live {
        Live {
            shared: RefCell::new(convert(self.shared)),
            globals: self
                .globals
                .into_iter()
                .map(|g| ((g.scope, g.instance), RefCell::new(convert(g.variables))))
                .collect(),
            values: convert(self.values),
        }
    }
}

impl Live {
    pub fn save(mut self, keep: &[usize]) -> State {
        State {
            shared: convert(self.shared.into_inner()),
            globals: self
                .globals
                .into_iter()
                .filter_map(|((scope, instance), vars)| {
                    let vars = vars.into_inner();
                    (!vars.is_empty()).then(|| Instance {
                        scope,
                        instance,
                        variables: convert(vars),
                    })
                })
                .collect(),
            values: keep
                .iter()
                .filter_map(|&id| self.values.remove(&id).map(|v| (id, v.into())))
                .collect(),
        }
    }
}

fn convert<K: Eq + std::hash::Hash, V, W: From<V>>(map: HashMap<K, V>) -> HashMap<K, W> {
    map.into_iter().map(|(k, v)| (k, v.into())).collect()
}

type Day = (i32, u8, u8);
type Clock = (u8, u8, u8);

#[derive(Deserialize, Serialize)]
enum Stored {
    Null,
    Number(u64),
    Currency(u64),
    Bool(bool),
    Text(String),
    Date(Day),
    Time(Clock),
    DateTime(Day, Clock),
    Bytes(Vec<u8>),
    Array(Vec<Stored>),
    Range(Box<Stored>, Box<Stored>, bool, bool),
}

impl From<Value> for Stored {
    fn from(value: Value) -> Self {
        let day = |d: Date| (d.year, d.month, d.day);
        let clock = |t: Time| (t.hour, t.minute, t.second);
        match value {
            Value::Null => Self::Null,
            Value::Number(n) => Self::Number(n.to_bits()),
            Value::Currency(n) => Self::Currency(n.to_bits()),
            Value::Bool(b) => Self::Bool(b),
            Value::Str(s) => Self::Text(s),
            Value::Date(d) => Self::Date(day(d)),
            Value::Time(t) => Self::Time(clock(t)),
            Value::DateTime(d, t) => Self::DateTime(day(d), clock(t)),
            Value::Bytes(b) => Self::Bytes(b),
            Value::Array(a) => Self::Array(a.into_iter().map(Into::into).collect()),
            Value::Range {
                lo,
                hi,
                lo_incl,
                hi_incl,
            } => Self::Range(
                Box::new((*lo).into()),
                Box::new((*hi).into()),
                lo_incl,
                hi_incl,
            ),
        }
    }
}

impl From<Stored> for Value {
    fn from(value: Stored) -> Self {
        let day = |(y, m, d)| Date::new(y, m, d);
        let clock = |(h, m, s)| Time::new(h, m, s);
        match value {
            Stored::Null => Self::Null,
            Stored::Number(n) => Self::Number(f64::from_bits(n)),
            Stored::Currency(n) => Self::Currency(f64::from_bits(n)),
            Stored::Bool(b) => Self::Bool(b),
            Stored::Text(s) => Self::Str(s),
            Stored::Date(d) => Self::Date(day(d)),
            Stored::Time(t) => Self::Time(clock(t)),
            Stored::DateTime(d, t) => Self::DateTime(day(d), clock(t)),
            Stored::Bytes(b) => Self::Bytes(b),
            Stored::Array(a) => Self::Array(a.into_iter().map(Into::into).collect()),
            Stored::Range(lo, hi, lo_incl, hi_incl) => Self::Range {
                lo: Box::new((*lo).into()),
                hi: Box::new((*hi).into()),
                lo_incl,
                hi_incl,
            },
        }
    }
}
