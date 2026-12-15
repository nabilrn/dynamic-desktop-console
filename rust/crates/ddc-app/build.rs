use std::env;
use std::fs;
use std::path::PathBuf;
use std::process::Command;

fn main() {
    let manifest_dir = PathBuf::from(env::var("CARGO_MANIFEST_DIR").unwrap());
    let icon = manifest_dir.join("../../../src/App/Assets/AppIcon.ico");
    println!("cargo:rerun-if-changed={}", icon.display());
    if !icon.exists() {
        return;
    }

    let out_dir = PathBuf::from(env::var("OUT_DIR").unwrap());
    let rc_path = out_dir.join("ddc.rc");
    let icon_escaped = icon.to_string_lossy().replace('\\', "/");
    let rc_content = format!(
        "1 ICON \"{}\"\n\
         1 VERSIONINFO\n\
         FILEVERSION 2,0,0,0\n\
         PRODUCTVERSION 2,0,0,0\n\
         BEGIN\n\
           BLOCK \"StringFileInfo\"\n\
           BEGIN\n\
             BLOCK \"040904b0\"\n\
             BEGIN\n\
               VALUE \"CompanyName\", \"Nabilrn\"\n\
               VALUE \"FileDescription\", \"Dynamic Desktop Console\"\n\
               VALUE \"FileVersion\", \"2.0.0.0\"\n\
               VALUE \"ProductName\", \"Dynamic Desktop Console\"\n\
               VALUE \"ProductVersion\", \"2.0.0\"\n\
             END\n\
           END\n\
           BLOCK \"VarFileInfo\"\n\
           BEGIN\n\
             VALUE \"Translation\", 0x0409, 1200\n\
           END\n\
         END\n",
        icon_escaped
    );
    fs::write(&rc_path, rc_content).expect("write ddc.rc");

    let target_env = env::var("CARGO_CFG_TARGET_ENV").unwrap_or_default();
    if target_env == "msvc" {
        let res_path = out_dir.join("ddc.res");
        let status = Command::new("rc.exe")
            .args(["/nologo", "/fo"])
            .arg(&res_path)
            .arg(&rc_path)
            .status();
        if let Ok(st) = status {
            if st.success() {
                println!("cargo:rustc-link-arg={}", res_path.display());
            }
        }
    } else {
        let obj_path = out_dir.join("ddc_res.o");
        for tool in ["llvm-windres", "windres"] {
            let status = Command::new(tool)
                .args(["-i"])
                .arg(&rc_path)
                .args(["-o"])
                .arg(&obj_path)
                .args(["-O", "coff"])
                .status();
            if let Ok(st) = status {
                if st.success() {
                    println!("cargo:rustc-link-arg={}", obj_path.display());
                    break;
                }
            }
        }
    }
}
