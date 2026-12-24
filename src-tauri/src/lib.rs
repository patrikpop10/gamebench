use std::path::PathBuf;

use tauri::{Emitter, Manager};
use tauri_csharp_bridge::{initialize, invoke, BridgeOptions};

const ASSEMBLY_NAME: &str = "GameBench.Backend";
const ENTRY_TYPE: &str = "GameBench.Backend.BridgeEntry, GameBench.Backend";

/// Frontend entry point: runs a C# backend method and returns its JSON `data` value.
#[tauri::command]
async fn dotnet_invoke(
    method: String,
    params: Option<serde_json::Value>,
) -> Result<serde_json::Value, String> {
    // hostfxr calls are blocking; keep the webview/UI thread free.
    tauri::async_runtime::spawn_blocking(move || invoke(&method, params))
        .await
        .map_err(|e| format!("bridge task failed: {e}"))?
}

fn has_backend(dir: &std::path::Path) -> bool {
    dir.join(format!("{ASSEMBLY_NAME}.dll")).is_file()
        && dir
            .join(format!("{ASSEMBLY_NAME}.runtimeconfig.json"))
            .is_file()
}

/// Dev builds have `dotnet/` beside the executable; bundles expose it as a resource.
fn resolve_dotnet_dir(app: &tauri::App) -> Result<PathBuf, String> {
    let mut tried = Vec::new();

    if let Ok(overridden) = std::env::var("GAMEBENCH_DOTNET_DIR") {
        let path = PathBuf::from(overridden);
        if has_backend(&path) {
            return Ok(path);
        }
        tried.push(format!("GAMEBENCH_DOTNET_DIR={}", path.display()));
    }

    if let Ok(exe) = std::env::current_exe() {
        if let Some(exe_dir) = exe.parent() {
            let sibling = exe_dir.join("dotnet");
            if has_backend(&sibling) {
                return Ok(sibling);
            }
            tried.push(sibling.display().to_string());
        }
    }

    if let Ok(resource_dir) = app.path().resource_dir() {
        let bundled = resource_dir.join("dotnet");
        if has_backend(&bundled) {
            return Ok(bundled);
        }
        tried.push(bundled.display().to_string());
    }

    Err(format!(
        "could not find {ASSEMBLY_NAME}.dll; looked in: {}",
        tried.join(", ")
    ))
}

fn boxed_error(message: String) -> Box<dyn std::error::Error> {
    Box::new(std::io::Error::other(message))
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .invoke_handler(tauri::generate_handler![dotnet_invoke])
        .setup(|app| {
            let dotnet_dir = resolve_dotnet_dir(app).map_err(boxed_error)?;
            let handle = app.handle().clone();

            initialize(
                BridgeOptions::new(dotnet_dir, ASSEMBLY_NAME, ENTRY_TYPE),
                move |event_name, payload_json| {
                    let payload = serde_json::from_str::<serde_json::Value>(payload_json)
                        .unwrap_or_else(|_| serde_json::Value::String(payload_json.to_string()));
                    let _ = handle.emit(event_name, payload);
                },
            )
            .map_err(boxed_error)?;

            Ok(())
        })
        .run(tauri::generate_context!())
        .expect("error while running GameBench");
}
