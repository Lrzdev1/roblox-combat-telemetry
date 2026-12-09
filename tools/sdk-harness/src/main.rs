//! Runs the Luau SDK outside Roblox Studio.
//!
//! Usage: sdk-harness <prelude.luau> <CombatTelemetry.lua> <scenario.luau> [out.json]
//!
//! The prelude mocks the handful of engine APIs the SDK touches (DataStoreService, HttpService, RunService,
//! Players, ServerStorage, task, DateTime, Vector3). Each scenario runs in a fresh VM, drives fake time,
//! asserts on what the SDK wrote, and returns a report table that is printed (or saved) as JSON so the
//! batches can also be fed to the .NET decoder.

use mlua::serde::DeserializeOptions;
use mlua::{Function, Lua, LuaSerdeExt, Value};
use std::{env, fs, process::ExitCode};

/// Roblox's JSONEncode writes integral numbers without a fraction ("5", not "5.0").
fn normalize_numbers(v: serde_json::Value) -> serde_json::Value {
    use serde_json::Value as J;
    match v {
        J::Number(n) => match n.as_f64() {
            Some(f) if f.fract() == 0.0 && f.abs() < 9.0e15 => J::from(f as i64),
            _ => J::Number(n),
        },
        J::Array(a) => J::Array(a.into_iter().map(normalize_numbers).collect()),
        J::Object(o) => J::Object(o.into_iter().map(|(k, v)| (k, normalize_numbers(v))).collect()),
        other => other,
    }
}

fn to_json(lua: &Lua, v: Value) -> mlua::Result<serde_json::Value> {
    let opts = DeserializeOptions::new()
        .deny_unsupported_types(false)
        .encode_empty_tables_as_array(true);
    let json: serde_json::Value = lua.from_value_with(v, opts)?;
    Ok(normalize_numbers(json))
}

fn run(prelude: &str, sdk_path: &str, scenario_path: &str) -> mlua::Result<String> {
    let lua = Lua::new();
    let globals = lua.globals();

    globals.set(
        "__json_encode",
        lua.create_function(|lua, v: Value| {
            let json = to_json(lua, v)?;
            serde_json::to_string(&json).map_err(mlua::Error::external)
        })?,
    )?;
    globals.set(
        "__json_decode",
        lua.create_function(|lua, s: String| {
            let json: serde_json::Value = serde_json::from_str(&s).map_err(mlua::Error::external)?;
            lua.to_value(&json)
        })?,
    )?;

    let sdk_source = fs::read_to_string(sdk_path).map_err(mlua::Error::external)?;
    let sdk_name = sdk_path.to_string();
    globals.set(
        "__load_sdk",
        lua.create_function(move |lua, ()| -> mlua::Result<Function> {
            lua.load(sdk_source.as_str()).set_name(format!("@{sdk_name}")).into_function()
        })?,
    )?;

    lua.load(prelude).set_name("@prelude.luau").exec()?;

    let scenario = fs::read_to_string(scenario_path).map_err(mlua::Error::external)?;
    let report: Value = lua.load(scenario.as_str()).set_name(format!("@{scenario_path}")).eval()?;
    let json = to_json(&lua, report)?;
    serde_json::to_string_pretty(&json).map_err(mlua::Error::external)
}

fn main() -> ExitCode {
    let args: Vec<String> = env::args().collect();
    if args.len() < 4 {
        eprintln!("usage: sdk-harness <prelude.luau> <CombatTelemetry.lua> <scenario.luau> [out.json]");
        return ExitCode::from(2);
    }

    let prelude = match fs::read_to_string(&args[1]) {
        Ok(p) => p,
        Err(e) => {
            eprintln!("cannot read prelude: {e}");
            return ExitCode::from(2);
        }
    };

    match run(&prelude, &args[2], &args[3]) {
        Ok(json) => {
            if let Some(out) = args.get(4) {
                if let Err(e) = fs::write(out, &json) {
                    eprintln!("cannot write {out}: {e}");
                    return ExitCode::from(2);
                }
            } else {
                println!("{json}");
            }
            ExitCode::SUCCESS
        }
        Err(e) => {
            eprintln!("SCENARIO FAILED: {e}");
            ExitCode::FAILURE
        }
    }
}
