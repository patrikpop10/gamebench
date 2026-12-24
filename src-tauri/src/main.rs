// Prevents an additional console window on Windows release builds.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    if let Some(arg) = std::env::args().nth(1) {
        match arg.as_str() {
            "--version" | "-V" => {
                println!("gamebench {}", env!("CARGO_PKG_VERSION"));
                return;
            }
            "--help" | "-h" => {
                print_help();
                return;
            }
            other => {
                eprintln!("gamebench: unknown option '{other}' (try --help)");
                std::process::exit(2);
            }
        }
    }

    // WebKitGTK workarounds used by the sibling docu-atlas app (Hyprland/Wayland + NVIDIA).
    #[cfg(target_os = "linux")]
    unsafe {
        std::env::set_var("WEBKIT_DISABLE_DMABUF_RENDERER", "1");
        std::env::set_var("WEBKIT_DISABLE_COMPOSITING_MODE", "1");
        std::env::set_var("__NV_DISABLE_EXPLICIT_SYNC", "1");
    }

    gamebench_lib::run()
}

fn print_help() {
    println!(
        "GameBench {}\n\n\
         Usage:\n  \
           gamebench              launch the desktop app\n  \
           gamebench --version    print version\n  \
           gamebench --help       show this help\n\n\
         Environment:\n  \
           GAMEBENCH_DOTNET_DIR      override the C# backend dotnet/ folder\n  \
           TAURI_CSHARP_BRIDGE_DEBUG set to 1/true for stack traces in bridge errors\n\n\
         Requirements:\n  \
           Linux x86-64, WebKitGTK 4.1 (webkit2gtk-4.1 / libwebkit2gtk-4.1-0),\n  \
           .NET 11 runtime (Microsoft.NETCore.App 11.x).",
        env!("CARGO_PKG_VERSION")
    );
}
