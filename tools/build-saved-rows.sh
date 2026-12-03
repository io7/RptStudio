#!/usr/bin/env bash
set -eu
cd "$(dirname "$0")/../src/RptStudio.SavedRows"
export CARGO_ENCODED_RUSTFLAGS="--remap-path-prefix=${CARGO_HOME:-$HOME/.cargo}=/cargo"$'\x1f'"--remap-path-prefix=$PWD=/rptstudio-saved-rows"
cargo +1.94.1 build --locked --release --target wasm32-wasip1
install -m 644 "${CARGO_TARGET_DIR:-target}/wasm32-wasip1/release/rptstudio_saved_rows.wasm" reader.wasm
