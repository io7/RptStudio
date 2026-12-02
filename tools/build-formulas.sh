#!/usr/bin/env bash
set -eu
cd "$(dirname "$0")/../src/RptStudio.Formulas"
# Panic locations in third-party crates otherwise carry absolute build-machine paths.
export CARGO_ENCODED_RUSTFLAGS="--remap-path-prefix=${CARGO_HOME:-$HOME/.cargo}=/cargo"$'\x1f'"--remap-path-prefix=$PWD=/rptstudio-formulas"
cargo +1.94.1 build --locked --release --target wasm32-unknown-unknown
cp target/wasm32-unknown-unknown/release/rptstudio_formulas.wasm engine.wasm
