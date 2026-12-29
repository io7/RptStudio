use rpt_data::{RowSource, SavedDataSource};
use rpt_formula::eval::{Date, Time, Value};
use rpt_reader::fields::{FieldValue, RecordFields};
use rpt_reader::model::{FieldValueType, SavedColumn};
use rpt_reader::raw::{RecordNode, RecordStream};
use rpt_reader::{Rpt, SavedDataStatus, StreamId};
use serde_json::{Map, Number, Value as Json, json};
use std::cell::RefCell;
use std::collections::HashSet;

const SAVED_RECORDS_STRUCTURE: u16 = 0x002d;
const SAVED_BATCH_ENTRY: u16 = 0x006d;
const SAVED_FIELD_CONTAINER: u16 = 0x0007;
const SAVED_FIELD_HEADER: u16 = 0x0041;
const SAVED_FIELD_DESCRIPTOR: u16 = 0x0040;
const VARIABLE_LENGTH_MARKER: u32 = 0xffff;
const MAX_ITEM_SIZE: u32 = 0x1_0000;
const COLUMN_TABLE_STRIDE: usize = 3;
const PACKED_LAYOUT_ERROR: &str =
    "The saved rows use a packed record layout this reader cannot decode safely.";

struct CatalogBatch {
    item_size: u32,
    stream_off: u32,
    stream_len: u32,
    columns: Vec<u32>,
}

struct CatalogField {
    name: String,
    rec_offset: usize,
    is_memo: bool,
}

#[derive(Default)]
struct SavedCatalogLayout {
    persistent: Option<u32>,
    batches: Vec<CatalogBatch>,
    fields: Vec<CatalogField>,
}

fn uint_field(fields: &RecordFields, name: &str) -> Option<u32> {
    fields.fields.iter().find_map(|f| match (f.name, &f.value) {
        (n, FieldValue::Uint(v)) if n == name && f.depth == 0 => Some(*v),
        _ => None,
    })
}

fn collect_catalog(
    dsm: &RecordStream,
    node: &RecordNode,
    parent: u16,
    out: &mut SavedCatalogLayout,
) {
    if node.rtype == SAVED_RECORDS_STRUCTURE {
        if let Some(fields) = dsm.fields(node) {
            out.persistent = uint_field(&fields, "item_size");
        }
        for child in &node.children {
            if child.rtype != SAVED_BATCH_ENTRY {
                continue;
            }
            if let Some(entry) = dsm.fields(child) {
                let columns = entry
                    .fields
                    .iter()
                    .filter_map(|f| match (f.name, &f.value) {
                        ("value", FieldValue::Uint(v)) if f.depth == 1 => Some(*v),
                        _ => None,
                    })
                    .collect();
                out.batches.push(CatalogBatch {
                    item_size: uint_field(&entry, "item_size").unwrap_or(0),
                    stream_off: uint_field(&entry, "stream_offset").unwrap_or(0),
                    stream_len: uint_field(&entry, "stream_length").unwrap_or(0),
                    columns,
                });
            }
        }
    }
    if node.rtype == SAVED_FIELD_HEADER && parent == SAVED_FIELD_CONTAINER {
        let offset = dsm
            .fields(node)
            .and_then(|f| uint_field(&f, "offset"))
            .unwrap_or(0) as usize;
        if let Some(desc) = node
            .children
            .iter()
            .find(|c| c.rtype == SAVED_FIELD_DESCRIPTOR)
            .and_then(|c| dsm.fields(c))
        {
            let is_memo = uint_field(&desc, "_u0") == Some(VARIABLE_LENGTH_MARKER);
            let name = desc
                .fields
                .iter()
                .find_map(|f| match (f.name, &f.value) {
                    ("field", FieldValue::FieldRef { name, .. }) if f.depth == 0 => {
                        Some(name.clone())
                    }
                    _ => None,
                })
                .unwrap_or_default();
            out.fields.push(CatalogField {
                name,
                rec_offset: offset,
                is_memo,
            });
        }
    }
    for child in &node.children {
        collect_catalog(dsm, child, node.rtype, out);
    }
}

fn packed_non_compacted_width(vt: FieldValueType, pw: usize) -> usize {
    match vt {
        FieldValueType::String | FieldValueType::Blob | FieldValueType::PersistentMemo => pw,
        FieldValueType::Int8s => 1,
        FieldValueType::Int16s => 2,
        FieldValueType::Int32s
        | FieldValueType::Int32u
        | FieldValueType::Date
        | FieldValueType::Time => 4,
        FieldValueType::DateTime | FieldValueType::Number | FieldValueType::Currency => 8,
        _ => pw,
    }
}

/// Pinned `rpt-reader` `3f5beb5` (`codec/saved/packed.rs`) advances its packed-record cursor by a
/// scalar's payload size rather than its persistent inter-field stride. When a packed report has
/// inter-field padding after a non-compacted scalar (for example 1-byte bitmap + 4-byte `Int32` +
/// 1-byte alignment pad before a UTF-16LE `String`), the next column starts at the wrong byte
/// offset and decodes corrupted text with `SavedDataStatus::Decoded`.
///
/// Verify from the plain decoded `DataSourceManager` record layout and `0x6d` compaction triples
/// that every packed field starts at its exact on-disk offset; refuse otherwise. Remove this guard
/// once `rpt-reader` is updated to an upstream revision that fixes `packed_ondisk_layout`.
fn validate_packed_batch(
    fields: &[(usize, FieldValueType)],
    persistent: usize,
    item_size: usize,
    columns: &[u32],
) -> Result<(), &'static str> {
    if fields.is_empty() || columns.len() % COLUMN_TABLE_STRIDE != 0 {
        return Err(PACKED_LAYOUT_ERROR);
    }

    // Apply each `0x6d` compaction triple `(src, len, dst)` to the persistent field offsets to
    // obtain every field's exact on-disk byte offset in this batch.
    let mut active_len = persistent;
    let mut true_offsets: Vec<_> = fields.iter().map(|f| f.0).collect();
    let mut next_offsets = Vec::with_capacity(columns.len() / COLUMN_TABLE_STRIDE);
    for triple in columns.chunks_exact(COLUMN_TABLE_STRIDE) {
        let (src, len, dst) = (triple[0] as usize, triple[1] as usize, triple[2] as usize);
        if dst > src || src.checked_add(len) != Some(active_len) {
            return Err(PACKED_LAYOUT_ERROR);
        }
        let shift = src - dst;
        let moved = true_offsets.partition_point(|&off| off < src);
        if moved > 0 && true_offsets[moved - 1] > dst {
            return Err(PACKED_LAYOUT_ERROR);
        }
        for off in &mut true_offsets[moved..] {
            *off -= shift;
        }
        active_len = dst.checked_add(len).ok_or(PACKED_LAYOUT_ERROR)?;
        next_offsets.push(dst);
    }
    if active_len != item_size {
        return Err(PACKED_LAYOUT_ERROR);
    }

    let mut reader_cur = fields[0].0;
    let mut si = 0usize;
    for (idx, &(offset, field_type)) in fields.iter().enumerate() {
        let next = fields.get(idx + 1).map_or(persistent, |f| f.0);
        if reader_cur != true_offsets[idx] || next <= offset || next > persistent {
            return Err(PACKED_LAYOUT_ERROR);
        }
        let pw = next - offset;
        let last = idx + 1 == fields.len();
        let boundary = next_offsets.get(si).copied();
        let compacted =
            si < next_offsets.len() && (last || boundary.unwrap_or(usize::MAX) <= reader_cur + pw);
        if compacted {
            si += 1;
            let end = if last {
                item_size
            } else {
                boundary.unwrap_or(item_size)
            };
            if end < reader_cur || end > item_size {
                return Err(PACKED_LAYOUT_ERROR);
            }
            reader_cur = end;
        } else {
            let w = packed_non_compacted_width(field_type, pw);
            if (!last && w != pw) || w > item_size.saturating_sub(reader_cur) {
                return Err(PACKED_LAYOUT_ERROR);
            }
            reader_cur = reader_cur.checked_add(w).ok_or(PACKED_LAYOUT_ERROR)?;
        }
    }
    Ok(())
}

fn validate_packed_layout(file: &Rpt, columns: &[SavedColumn]) -> Result<(), &'static str> {
    // The reader builds saved columns from the first root catalog. Nested catalogs
    // have a different stream ID. A missing catalog cannot yield decoded rows.
    let Some(dsm) = file
        .streams()
        .find_map(|(id, stream)| matches!(id, StreamId::DataSourceManager(_)).then_some(stream))
        .filter(|stream| !stream.logical_bytes().is_empty())
    else {
        return Err(PACKED_LAYOUT_ERROR);
    };
    let mut catalog = SavedCatalogLayout::default();
    for root in &dsm.record_tree() {
        collect_catalog(dsm, root, 0, &mut catalog);
    }
    validate_catalog(&catalog, columns)
}

fn validate_catalog(
    catalog: &SavedCatalogLayout,
    columns: &[SavedColumn],
) -> Result<(), &'static str> {
    // Mirror the pinned reader's BatchShape::is_packed. Memo and fixed-width
    // layouts use a different cursor and do not need this check.
    let index_item = catalog.batches.first().map(|b| b.item_size).unwrap_or(0);
    let persistent = catalog.persistent.unwrap_or(index_item);
    if catalog.fields.iter().any(|f| f.is_memo) || persistent <= index_item {
        return Ok(());
    }
    if catalog.fields.len() != columns.len() {
        return Err(PACKED_LAYOUT_ERROR);
    }
    let mut fields = Vec::with_capacity(columns.len());
    for (field, column) in catalog.fields.iter().zip(columns) {
        if field.name != column.name {
            return Err(PACKED_LAYOUT_ERROR);
        }
        fields.push((field.rec_offset, column.value_type));
    }
    fields.sort_unstable_by_key(|f| f.0);
    // Only the contiguous prefix belongs to the saved-records stream. The
    // following entries describe other streams, even when their sizes match.
    let mut cursor = 0u32;
    let mut checked = false;
    for batch in catalog
        .batches
        .iter()
        .take_while(|b| {
            let chains = b.stream_off == cursor && b.stream_len > 0;
            cursor = cursor.saturating_add(b.stream_len);
            chains
        })
        .filter(|b| b.item_size > 0 && b.item_size < MAX_ITEM_SIZE)
    {
        validate_packed_batch(
            &fields,
            persistent as usize,
            batch.item_size as usize,
            &batch.columns,
        )?;
        checked = true;
    }
    if checked {
        Ok(())
    } else {
        Err(PACKED_LAYOUT_ERROR)
    }
}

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
        SavedDataStatus::MissingRowStream => {
            return Err("The report lists saved fields, but the row data is missing.");
        }
        SavedDataStatus::BatchUndecodable { .. } | SavedDataStatus::NoRows => {
            return Err(
                "The complete saved row set is unavailable. Some saved data could not be read.",
            );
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
    validate_packed_layout(&file, &saved.columns)?;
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
    use std::path::Path;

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

    #[test]
    fn packed_layout_guard_accepts_aligned_and_odd_unpadded_layouts() {
        // HeaderDetailSections shape: trailing 4-byte footer on last Number field is safe.
        assert!(
            validate_packed_batch(
                &[
                    (2, FieldValueType::String),
                    (514, FieldValueType::String),
                    (1026, FieldValueType::String),
                    (1538, FieldValueType::Number),
                ],
                1550,
                42,
                &[514, 1036, 16, 528, 524, 26, 538, 12, 30],
            )
            .is_ok()
        );
        // SavedChildLines shape: odd offsets (1, 83 -> 1, 17) with no inter-field padding are valid.
        assert!(
            validate_packed_batch(
                &[(1, FieldValueType::String), (83, FieldValueType::String)],
                169,
                27,
                &[83, 86, 17, 99, 4, 23],
            )
            .is_ok()
        );
    }

    #[test]
    fn packed_layout_guard_refuses_odd_prefix_padding_and_malformed_column_tables() {
        // EmbeddedPrintCounter shape: Int32 at 1 (size 4), 1-byte pad at 5, String at 6.
        assert_eq!(
            validate_packed_batch(
                &[
                    (1, FieldValueType::Int32s),
                    (6, FieldValueType::String),
                    (518, FieldValueType::String),
                ],
                1034,
                74,
                &[518, 516, 60, 572, 4, 70],
            ),
            Err(PACKED_LAYOUT_ERROR)
        );
        // Int8s at 1 with 3-byte pad before Int32s at 4 and String at 8.
        assert_eq!(
            validate_packed_batch(
                &[
                    (1, FieldValueType::Int8s),
                    (4, FieldValueType::Int32s),
                    (8, FieldValueType::String),
                ],
                520,
                30,
                &[516, 4, 26],
            ),
            Err(PACKED_LAYOUT_ERROR)
        );
        // Truncated or inconsistent 0x6d triple table.
        assert_eq!(
            validate_packed_batch(
                &[(2, FieldValueType::String), (514, FieldValueType::String)],
                1026,
                40,
                &[514, 512]
            ),
            Err(PACKED_LAYOUT_ERROR)
        );
    }

    #[test]
    fn packed_guard_checks_only_the_active_stream_and_matches_column_identity() {
        let columns = [
            SavedColumn {
                name: "b".into(),
                value_type: FieldValueType::String,
            },
            SavedColumn {
                name: "a".into(),
                value_type: FieldValueType::Int32s,
            },
        ];
        let mut catalog = SavedCatalogLayout {
            persistent: Some(21),
            fields: vec![
                CatalogField {
                    name: "b".into(),
                    rec_offset: 5,
                    is_memo: false,
                },
                CatalogField {
                    name: "a".into(),
                    rec_offset: 1,
                    is_memo: false,
                },
            ],
            batches: vec![CatalogBatch {
                item_size: 13,
                stream_off: 0,
                stream_len: 8,
                columns: vec![21, 0, 13],
            }],
        };
        assert!(validate_catalog(&catalog, &columns).is_ok());
        assert!(validate_catalog(&catalog, &columns[..1]).is_err());
        catalog.fields.swap(0, 1);
        assert!(validate_catalog(&catalog, &columns).is_err());
        catalog.fields.swap(0, 1);
        catalog.batches.push(CatalogBatch {
            item_size: 13,
            stream_off: 0,
            stream_len: 8,
            columns: vec![7],
        });
        assert!(validate_catalog(&catalog, &columns).is_ok());
        catalog.batches[1].stream_off = 8;
        assert!(validate_catalog(&catalog, &columns).is_err());
        catalog.fields[0].is_memo = true;
        assert!(validate_catalog(&catalog, &columns[..1]).is_ok());
        catalog.fields[0].is_memo = false;
        catalog.batches[0].item_size = 21;
        assert!(validate_catalog(&catalog, &columns[..1]).is_ok());
        catalog.batches[0].item_size = 0;
        catalog.batches[0].stream_len = 0;
        assert!(validate_catalog(&catalog, &columns).is_err());
    }

    #[test]
    fn malformed_compaction_is_refused_even_when_the_first_field_is_aligned() {
        let fields = [(1, FieldValueType::String), (83, FieldValueType::String)];
        let valid = [83, 86, 17, 99, 4, 23];
        assert!(validate_packed_batch(&fields, 169, 27, &valid).is_ok());
        for invalid in [[83, 85, 17], [83, 86, 84], [84, 85, 17], [83, 86, 17]] {
            assert!(validate_packed_batch(&fields, 169, 27, &invalid).is_err());
        }
    }

    #[test]
    fn fixture_reports_separate_known_good_names_from_misaligned_packed_strings() {
        let fixtures = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/fixtures");
        let good = std::fs::read(fixtures.join("HeaderDetailSections.rpt")).unwrap();
        let rows = read(&good).unwrap();
        let array = rows.as_array().unwrap();
        assert_eq!(array.len(), 121);
        assert_eq!(array[0]["customer.name"], "Row001");
        assert_eq!(array[120]["customer.name"], "Row121");

        let misaligned = std::fs::read(fixtures.join("EmbeddedPrintCounter.rpt")).unwrap();
        assert_eq!(read(&misaligned), Err(PACKED_LAYOUT_ERROR));
    }
}
