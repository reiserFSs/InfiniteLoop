#![cfg_attr(not(windows), allow(dead_code))]
use anyhow::{Context, Result};
use std::{
    collections::BTreeMap,
    env, fs,
    path::{Path, PathBuf},
};

const PGR_APP_MANIFEST: &str = "appmanifest_4125930.acf";

pub fn discover_game() -> Result<Option<PathBuf>> {
    for root in steam_roots() {
        for library in libraries(&root) {
            let apps = library.join("steamapps");
            let known = apps.join(PGR_APP_MANIFEST);
            if let Some(candidate) = game_from_manifest(&apps, &known) {
                return Ok(Some(candidate));
            }
            let Ok(entries) = fs::read_dir(&apps) else {
                continue;
            };
            for entry in entries.flatten() {
                let name = entry.file_name();
                let name = name.to_string_lossy();
                if name == PGR_APP_MANIFEST
                    || !name.starts_with("appmanifest_")
                    || !name.ends_with(".acf")
                {
                    continue;
                }
                if let Some(candidate) = game_from_manifest(&apps, &entry.path()) {
                    return Ok(Some(candidate));
                }
            }
        }
    }
    Ok(None)
}

fn game_from_manifest(apps: &Path, manifest: &Path) -> Option<PathBuf> {
    let text = fs::read_to_string(manifest).ok()?;
    let fields = object_fields(&text, "AppState").ok()?;
    let dir = fields.get("installdir")?;
    let candidate = apps.join("common").join(dir);
    valid_game_directory(&candidate).then_some(candidate)
}

pub fn valid_game_directory(path: &Path) -> bool {
    path.is_dir() && path.join("PGR.exe").is_file()
}

fn steam_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    if let Some(path) = env::var_os("STEAM_PATH") {
        roots.push(path.into());
    }
    if let Some(path) = env::var_os("PROGRAMFILES(X86)") {
        roots.push(PathBuf::from(path).join("Steam"));
    }
    if let Some(path) = env::var_os("PROGRAMFILES") {
        roots.push(PathBuf::from(path).join("Steam"));
    }
    roots.sort();
    roots.dedup();
    roots
}

fn libraries(root: &Path) -> Vec<PathBuf> {
    let mut result = vec![root.to_path_buf()];
    let file = root.join("steamapps/libraryfolders.vdf");
    let Ok(text) = fs::read_to_string(file) else {
        return result;
    };
    let Ok(t) = tokens(&text) else {
        return result;
    };
    if let Ok(fields) = object_fields_from_tokens(&t, "libraryfolders") {
        for value in fields.values() {
            let path = PathBuf::from(value);
            if path.join("steamapps").is_dir() {
                result.push(path);
            }
        }
    }
    // Modern VDF nests each library's path in a numbered object.
    for pair in t.windows(2) {
        if pair[0].eq_ignore_ascii_case("path") {
            let path = PathBuf::from(&pair[1]);
            if path.join("steamapps").is_dir() {
                result.push(path);
            }
        }
    }
    result.sort();
    result.dedup();
    result
}

fn object_fields(text: &str, object: &str) -> Result<BTreeMap<String, String>> {
    let t = tokens(text)?;
    object_fields_from_tokens(&t, object)
}

fn object_fields_from_tokens(t: &[String], object: &str) -> Result<BTreeMap<String, String>> {
    let start = t
        .iter()
        .position(|v| v.eq_ignore_ascii_case(object))
        .with_context(|| format!("missing VDF object {object}"))?;
    let mut fields = BTreeMap::new();
    let mut i = start + 1;
    if t.get(i).map(String::as_str) != Some("{") {
        anyhow::bail!("invalid VDF object {object}")
    }
    i += 1;
    let mut depth = 1;
    while i < t.len() && depth > 0 {
        match t[i].as_str() {
            "{" => {
                depth += 1;
                i += 1;
            }
            "}" => {
                depth -= 1;
                i += 1;
            }
            key if depth == 1 && t.get(i + 1).is_some_and(|v| v != "{" && v != "}") => {
                fields.insert(key.to_ascii_lowercase(), t[i + 1].clone());
                i += 2;
            }
            _ => i += 1,
        }
    }
    if depth != 0 {
        anyhow::bail!("unterminated VDF object {object}")
    }
    Ok(fields)
}

fn tokens(text: &str) -> Result<Vec<String>> {
    let bytes = text.as_bytes();
    let mut out = Vec::new();
    let mut i = 0;
    while i < bytes.len() {
        while i < bytes.len() && bytes[i].is_ascii_whitespace() {
            i += 1;
        }
        if i >= bytes.len() {
            break;
        }
        if bytes[i] == b'/' && bytes.get(i + 1) == Some(&b'/') {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
            continue;
        }
        if matches!(bytes[i], b'{' | b'}') {
            out.push((bytes[i] as char).to_string());
            i += 1;
            continue;
        }
        if bytes[i] != b'"' {
            anyhow::bail!("invalid VDF token at byte {i}")
        }
        i += 1;
        let mut value = String::new();
        while i < bytes.len() && bytes[i] != b'"' {
            if bytes[i] == b'\\' && i + 1 < bytes.len() && matches!(bytes[i + 1], b'\\' | b'"') {
                i += 1;
            }
            value.push(bytes[i] as char);
            i += 1;
        }
        if i == bytes.len() {
            anyhow::bail!("unterminated VDF string")
        }
        i += 1;
        out.push(value);
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parses_nested_modern_vdf_and_escapes() {
        let text =
            r#""libraryfolders" { "0" { "path" "C:\\Program Files\\Steam" "apps" { "1" "2" } } }"#;
        let t = tokens(text).unwrap();
        assert!(t
            .windows(2)
            .any(|p| p == ["path", "C:\\Program Files\\Steam"]));
    }

    #[test]
    fn probes_known_manifest_and_shares_library_tokens() {
        let dir = std::env::temp_dir().join(format!("ascnet-steam-{}", uuid::Uuid::new_v4()));
        let apps = dir.join("steamapps");
        let game = apps.join("common/Punishing Gray Raven");
        fs::create_dir_all(&game).unwrap();
        fs::write(game.join("PGR.exe"), b"exe").unwrap();
        fs::write(
            apps.join(PGR_APP_MANIFEST),
            r#""AppState" { "installdir" "Punishing Gray Raven" }"#,
        )
        .unwrap();
        assert_eq!(
            game_from_manifest(&apps, &apps.join(PGR_APP_MANIFEST)),
            Some(game.clone())
        );
        let libs = libraries(&dir);
        assert_eq!(libs, vec![dir.clone()]);
        let _ = fs::remove_dir_all(&dir);
    }
}
