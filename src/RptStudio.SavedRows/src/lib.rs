use rpt_data::{RowSource, SavedDataSource};
use rpt_formula::eval::{Date, Time, Value};
use rpt_reader::{Rpt, SavedDataStatus};
use serde_json::{Map, Number, Value as Json, json};
use std::cell::RefCell;
use std::collections::HashSet;

fn date(d: &Date) -> String {
    format!("{:04}-{:02}-{:02}", d.year, d.month, d.day)
}

fn time(t: &Time) -> String {
    format!("{:02}:{:02}:{:02}", t.hour, t.minute, t.second)
}

fn scalar(value: &Value, stored: Option<&str>) -> Result<Json, &'static str> {
    let Some(text) = stored else {
        return Ok(Json::Null);
    };
    Ok(match value {
        Value::Null => Json::Null,
        Value::Bool(flag) => Json::Bool(*flag),
        Value::Str(text) => Json::String(text.clone()),
        Value::Number(_) | Value::Currency(_) => Json::Number(
            text.parse::<Number>()
                .map_err(|_| "A saved number cannot be represented in the preview.")?,
        ),
        Value::Date(d) => Json::String(date(d)),
        Value::Time(t) => Json::String(time(t)),
        Value::DateTime(d, t) => Json::String(format!("{}T{}", date(d), time(t))),
        _ => return Err("The saved rows include a value type this preview cannot display."),
    })
}

fn read(bytes: &[u8]) -> Result<Json, &'static str> {
    let file =
        Rpt::read(bytes).map_err(|_| "The saved rows could not be read from this report.")?;
    let report = file.report();
    let count = match file.saved_data_status() {
        SavedDataStatus::Decoded { rows, stored } if rows == stored as usize && rows > 0 => rows,
        status if status.is_complete() && file.saved_record_count().unwrap_or(0) == 0 => {
            return Err("This report has no saved rows.");
        }
        _ => return Err("The complete saved row set is unavailable for this report."),
    };
    let saved = report
        .saved_data
        .as_ref()
        .ok_or("The saved row set is missing.")?;
    if saved.record_count as usize != count
        || saved.rows.len() != count
        || saved.columns.is_empty()
        || saved
            .rows
            .iter()
            .any(|row| row.len() != saved.columns.len())
    {
        return Err("The saved rows are incomplete.");
    }
    if count.saturating_mul(saved.columns.len()) > 2_000_000 {
        return Err("The saved rows exceed the two-million-cell preview limit.");
    }
    let mut names = HashSet::new();
    if saved
        .columns
        .iter()
        .any(|c| c.name.is_empty() || !names.insert(c.name.to_lowercase()))
    {
        return Err("The saved rows contain a missing or duplicate column name.");
    }
    let source = SavedDataSource::from_report(saved, report);
    if !source.coercions().is_empty() {
        return Err("A saved value does not match its report field type.");
    }
    let mut rows = Vec::with_capacity(count);
    for (row, stored) in source.rows().into_iter().zip(&saved.rows) {
        let mut cells = Map::new();
        for (column, raw) in source.columns().iter().zip(stored) {
            let value = row
                .get(&column.name)
                .ok_or("A saved row is missing a column.")?;
            cells.insert(column.name.clone(), scalar(value, raw.as_deref())?);
        }
        rows.push(Json::Object(cells));
    }
    Ok(Json::Array(rows))
}

// Every invocation owns one Wasm instance. Only the selected report and the resulting rows cross the boundary.
thread_local! {
    static INPUT: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
    static OUTPUT: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
}

#[unsafe(no_mangle)]
pub extern "C" fn input(length: u32) -> u32 {
    INPUT.with_borrow_mut(|bytes| {
        bytes.resize(length as usize, 0);
        bytes.as_mut_ptr() as u32
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn saved_rows() -> u64 {
    let result =
        INPUT.with_borrow(|bytes| read(bytes).unwrap_or_else(|error| json!({"error":error})));
    OUTPUT.with_borrow_mut(|bytes| {
        *bytes = serde_json::to_vec(&result).expect("valid JSON values");
        if bytes.len() > 8 * 1024 * 1024 {
            *bytes = br#"{"error":"The saved rows exceed the 8 MiB preview limit."}"#.to_vec();
        }
        ((bytes.as_ptr() as u64) << 32) | bytes.len() as u64
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numeric_text_keeps_all_digits_and_an_absent_cell_stays_null() {
        let amount = "9007199254740993.1250";
        let value = Value::Currency(amount.parse().unwrap());
        assert_eq!(scalar(&value, Some(amount)).unwrap().to_string(), amount);
        assert_eq!(
            scalar(&Value::Str(String::new()), None).unwrap(),
            Json::Null
        );
        assert!(scalar(&value, Some("not a number")).is_err());
    }
}
