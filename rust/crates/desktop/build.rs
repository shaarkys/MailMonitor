//! Compiles the Slint user interface and turns the resource files (the single source of the texts) into a sorted table.

use std::{collections::BTreeMap, env, fmt::Write as _, fs, path::Path};

/// `Strings.resx` (English) and `Strings.<code>.resx`, in the order of `Language` in `src/strings.rs`.
const TRANSLATIONS: [&str; 8] = ["cs", "de", "es", "fr", "it", "nl", "pl", "ru"];

fn read(path: &Path) -> BTreeMap<String, String> {
    println!("cargo::rerun-if-changed={}", path.display());
    let xml = fs::read_to_string(path).unwrap_or_else(|e| panic!("{}: {e}", path.display()));
    let document = roxmltree::Document::parse(&xml).expect("the resource file is valid XML");
    document
        .root_element()
        .children()
        .filter(|n| n.has_tag_name("data"))
        .map(|n| {
            let value = n.children().find(|c| c.has_tag_name("value")).and_then(|v| v.text()).unwrap_or("");
            (n.attribute("name").expect("a resource has a name").to_owned(), value.replace("\r\n", "\n"))
        })
        .collect()
}

/// Icon, version information and manifest of the program file.
fn embed_windows_resources() {
    const ICON: &str = "resources/MailMonitor.ico";
    println!("cargo::rerun-if-changed={ICON}");
    println!("cargo::rerun-if-changed=app.manifest");
    println!("cargo::rerun-if-env-changed=MAILMONITOR_VERSION");
    let version =
        env::var("MAILMONITOR_VERSION").ok().filter(|v| !v.is_empty()).unwrap_or(env::var("CARGO_PKG_VERSION").unwrap());
    let mut numbers = version.split(['-', '+']).next().unwrap().split('.').map(|n| n.parse::<u64>().expect("a version number"));
    let mut next = || numbers.next().unwrap_or(0);
    let number = next() << 48 | next() << 32 | next() << 16;
    let mut resource = winresource::WindowsResource::new();
    resource
        .set_icon(ICON)
        .set_manifest_file("app.manifest")
        .set("ProductName", "MailMonitor")
        .set("FileDescription", "MailMonitor")
        .set("OriginalFilename", "MailMonitor.exe")
        .set("LegalCopyright", "MIT License")
        .set("ProductVersion", &version)
        .set("FileVersion", &version)
        .set_version_info(winresource::VersionInfo::PRODUCTVERSION, number)
        .set_version_info(winresource::VersionInfo::FILEVERSION, number);
    resource.compile().expect("the Windows resources compile");
}

fn main() {
    let resources = Path::new(&env::var("CARGO_MANIFEST_DIR").unwrap()).join("resources");
    let english = read(&resources.join("Strings.resx"));
    let translations = TRANSLATIONS.map(|code| {
        let texts = read(&resources.join(format!("Strings.{code}.resx")));
        let different: Vec<_> = english
            .keys()
            .filter(|k| !texts.contains_key(*k))
            .chain(texts.keys().filter(|k| !english.contains_key(*k)))
            .collect();
        assert!(different.is_empty(), "Strings.{code}.resx and Strings.resx have different keys: {different:?}");
        texts
    });
    let mut code = format!("pub static STRINGS: [(&str, [&str; {}]); {}] = [\n", TRANSLATIONS.len() + 1, english.len());
    for (key, value) in &english {
        write!(code, "    ({key:?}, [{value:?}").unwrap();
        for texts in &translations {
            write!(code, ", {:?}", texts[key]).unwrap();
        }
        code.push_str("]),\n");
    }
    code.push_str("];\n");
    fs::write(Path::new(&env::var("OUT_DIR").unwrap()).join("strings.rs"), code).unwrap();

    let config = slint_build::CompilerConfiguration::new()
        .with_edition((1, 19))
        .with_style("fluent".into())
        .embed_resources(slint_build::EmbedResourcesKind::EmbedFiles);
    slint_build::compile_with_config("ui/app.slint", config).expect("the user interface compiles");
    if env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        embed_windows_resources();
    }
}
