//! External debug-loader mods. No shipped game file is modified.
use anyhow::{bail, ensure, Context, Result};
use serde::Deserialize;
use std::{
    collections::{BTreeMap, BTreeSet, HashSet},
    fs,
    path::{Path, PathBuf},
    sync::Mutex,
    time::SystemTime,
};

const MANIFEST: &str = "Lua/Matrix/.ascnet-mods.json";
#[derive(Debug, Clone)]
pub struct ModInfo { pub id: String, pub name: String, pub description: String, pub core: bool }
#[derive(Debug, Clone, Default)]
pub struct ApplyReport { pub applied: Vec<String>, pub skipped: Vec<String> }
#[derive(Deserialize)]
struct Metadata { #[serde(default)] name: String, #[serde(default)] description: String, #[serde(default)] core: bool }
const CATALOG_MODULE: &str = "XAscNet/XAscNetModCatalog";

type FileStamp = (u64, SystemTime);

struct ApplyCache {
    game_dir: PathBuf,
    persistent_dir: PathBuf,
    mods_root: PathBuf,
    config_path: PathBuf,
    selected: Vec<String>,
    mod_meta_stamps: Vec<(String, Option<FileStamp>)>,
    active_file_stamps: Vec<(String, Vec<(String, Option<FileStamp>)>)>,
    config_stamp: Option<FileStamp>,
    doc_index_stamp: Option<FileStamp>,
    matrix_bundle: Option<(PathBuf, FileStamp)>,
    installed_targets: Vec<(PathBuf, FileStamp)>,
    report: ApplyReport,
}

static LAST_APPLY: Mutex<Option<ApplyCache>> = Mutex::new(None);

fn file_stamp(path: &Path) -> Option<FileStamp> {
    let meta = fs::metadata(path).ok()?;
    Some((meta.len(), meta.modified().ok()?))
}

fn doc_index_stamp(game_dir: &Path) -> Option<FileStamp> {
    file_stamp(&game_dir.join("PGR_Data/StreamingAssets/document/matrix/index"))
}

fn safe_relative(value: &str) -> Result<()> {
    ensure!(!value.is_empty() && !value.chars().any(|c| c.is_control() || matches!(c, '\\'|':'|'<'|'>'|'\"'|'|'|'?'|'*')), "unsafe path: {value}");
    for part in value.split('/') {
        ensure!(!part.is_empty() && part != "." && part != ".." && !part.ends_with(['.', ' ']), "unsafe path: {value}");
        let stem = part.split('.').next().unwrap_or("").to_ascii_uppercase();
        ensure!(!matches!(stem.as_str(), "CON"|"PRN"|"AUX"|"NUL") && !(stem.len() == 4 && (stem.starts_with("COM") || stem.starts_with("LPT")) && matches!(stem.as_bytes()[3], b'1'..=b'9')), "reserved path: {value}");
    }
    Ok(())
}
fn no_link_single(path: &Path) -> Result<()> {
    match fs::symlink_metadata(path) {
        Ok(meta) => {
            ensure!(!meta.file_type().is_symlink(), "symlink forbidden: {}", path.display());
            #[cfg(windows)] {
                use std::os::windows::fs::MetadataExt;
                ensure!(meta.file_attributes() & 0x400 == 0, "reparse point forbidden: {}", path.display());
            }
            Ok(())
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(e).with_context(|| format!("inspect {}", path.display())),
    }
}
fn no_links(path: &Path) -> Result<()> {
    for ancestor in path.ancestors() {
        no_link_single(ancestor)?;
    }
    Ok(())
}
struct DirCache {
    verified: HashSet<PathBuf>,
}
impl DirCache {
    fn new(root: &Path) -> Result<Self> {
        no_links(root)?;
        let mut verified = HashSet::new();
        for ancestor in root.ancestors() {
            verified.insert(ancestor.to_path_buf());
        }
        Ok(Self { verified })
    }
    fn target(&mut self, root: &Path, relative: &str) -> Result<PathBuf> {
        safe_relative(relative)?;
        let mut cur = root.to_path_buf();
        for part in relative.split('/') {
            cur.push(part);
            if !self.verified.contains(&cur) {
                no_link_single(&cur)?;
                if cur.is_dir() {
                    self.verified.insert(cur.clone());
                }
            }
        }
        Ok(cur)
    }
}
fn target(root: &Path, relative: &str) -> Result<PathBuf> {
    safe_relative(relative)?;
    let path = root.join(relative);
    no_links(&path)?;
    Ok(path)
}
/// Every mod directory, core ones included.
fn scan_with_cache(root: &Path, cache: &mut DirCache) -> Result<(Vec<ModInfo>, Vec<(String, Option<FileStamp>)>)> {
    if !root.exists() { return Ok((Vec::new(), Vec::new())); }
    let mut mods = Vec::new();
    let mut stamps = Vec::new();
    for entry in fs::read_dir(root)? {
        let entry = entry?;
        let id = entry.file_name().into_string().map_err(|_| anyhow::anyhow!("non-UTF-8 mod directory"))?;
        if id.starts_with('_') || !entry.file_type()?.is_dir() { continue; }
        safe_relative(&id)?;
        let path = cache.target(root, &format!("{id}/mod.json"))?;
        if !path.is_file() { continue; }
        let stamp = file_stamp(&path);
        let meta: Metadata = serde_json::from_slice(&fs::read(&path)?).with_context(|| format!("read {}", path.display()))?;
        mods.push(ModInfo { name: if meta.name.is_empty() { id.clone() } else { meta.name }, id: id.clone(), description: meta.description, core: meta.core });
        stamps.push((id, stamp));
    }
    mods.sort_by(|a, b| a.id.cmp(&b.id));
    stamps.sort_by(|a, b| a.0.cmp(&b.0));
    Ok((mods, stamps))
}
fn scan(root: &Path) -> Result<Vec<ModInfo>> {
    let mut cache = DirCache::new(root)?;
    Ok(scan_with_cache(root, &mut cache)?.0)
}
/// Mods the user can toggle; core mods are always installed and never offered.
pub fn discover(root: &Path) -> Result<Vec<ModInfo>> {
    // classic-lobby is an Android JP-only compatibility mod. It is staged by the Android runtime and must not be
    // offered by the desktop launcher, whose persistent-data layout does not provide its isolated lobby state.
    Ok(scan(root)?.into_iter().filter(|m| !m.core && m.id != "classic-lobby").collect())
}
fn lua_string(value: &str) -> String {
    let mut out = String::from("\"");
    for c in value.chars() {
        match c {
            '\\' => out.push_str("\\\\"),
            '"' => out.push_str("\\\""),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if c < ' ' || c == '\x7f' => out.push_str(&format!("\\{:03}", c as u32)),
            c => out.push(c),
        }
    }
    out.push('"');
    out
}
fn lua_list(items: &[String]) -> String {
    if items.is_empty() { "{ }".to_owned() } else { format!("{{ {} }}", items.iter().map(|i| lua_string(i)).collect::<Vec<_>>().join(", ")) }
}
/// Lua source for the in-game Mod List; `mods` pairs each installed mod with its staged output keys.
fn catalog_lua<S: AsRef<str>>(mods: &[(&ModInfo, &[S])]) -> String {
    let mut sorted: Vec<_> = mods.iter().collect();
    sorted.sort_by(|a, b| (!a.0.core, &a.0.id).cmp(&(!b.0.core, &b.0.id)));
    let mut out = String::from("-- Generated by the AscNet mod builder; do not edit.\nreturn {\n");
    for (info, keys) in sorted {
        let modules: Vec<String> = keys
            .iter()
            .filter_map(|p| p.as_ref().strip_prefix("Lua/Matrix/")?.strip_suffix(".lua"))
            .map(str::to_owned)
            .collect();
        let tables: Vec<String> = keys
            .iter()
            .filter_map(|p| p.as_ref().strip_prefix("Table/"))
            .map(str::to_owned)
            .collect();
        out.push_str(&format!("  {{ id = {}, name = {}, description = {}, core = {}, modules = {}, tables = {} }},\n",
            lua_string(&info.id), lua_string(&info.name), lua_string(&info.description), info.core, lua_list(&modules), lua_list(&tables)));
    }
    out.push_str("}\n");
    out
}
fn collect_stamped(root: &Path, dir: &Path, files: &mut Vec<(String, PathBuf, Option<FileStamp>)>) -> Result<()> {
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let path = entry.path();
        no_link_single(&path)?;
        let file_type = entry.file_type()?;
        if file_type.is_dir() {
            collect_stamped(root, &path, files)?;
        } else {
            ensure!(file_type.is_file(), "not a regular file: {}", path.display());
            let rel = path.strip_prefix(root)?.to_str().context("non-UTF-8 mod path")?.replace('\\', "/");
            safe_relative(&rel)?;
            let stamp = entry.metadata().ok().and_then(|m| Some((m.len(), m.modified().ok()?)));
            files.push((rel, path, stamp));
        }
    }
    Ok(())
}
fn check_table(data: &[u8]) -> Result<()> {
    ensure!(data.is_ascii(), "table must be ASCII (EN uses GBK)");
    let mut header_tabs: Option<usize> = None;
    let mut line_start = 0usize;
    let mut tabs = 0usize;
    let mut crlfs = 0usize;
    let mut i = 0usize;
    while i < data.len() {
        match data[i] {
            b'\r' => {
                ensure!(data.get(i + 1) == Some(&b'\n'), "table needs CRLF header and rows");
                let line_len = i - line_start;
                if let Some(expected) = header_tabs {
                    ensure!(line_len == 0 || tabs == expected, "table row width differs from header");
                } else {
                    ensure!(line_len > 0, "table header is empty");
                    header_tabs = Some(tabs);
                }
                crlfs += 1;
                i += 2;
                line_start = i;
                tabs = 0;
            }
            b'\n' => bail!("table needs CRLF header and rows"),
            b'\t' => {
                tabs += 1;
                i += 1;
            }
            _ => i += 1,
        }
    }
    ensure!(crlfs >= 1, "table needs CRLF header and rows");
    if data.len() > line_start {
        ensure!(tabs == header_tabs.unwrap(), "table row width differs from header");
    }
    Ok(())
}
fn range(value: &str) -> Result<(usize, usize)> {
    let mut parts = value.split(',');
    let start = parts.next().context("missing hunk position")?.parse()?;
    let count = match parts.next() { Some(s) => s.parse()?, None => 1 };
    ensure!(parts.next().is_none(), "invalid hunk range");
    Ok((start, count))
}
/// Exact-context unified diff: tries the hunk's stated line first, then falls back to a unique exact
/// byte-for-byte context search in the remaining lines (so diffs stay valid across minor line shifts
/// between client versions without fuzz, implicit newline conversion, or ambiguous matches).
fn apply_diff(original: &[u8], patch: &[u8]) -> Result<Vec<u8>> {
    let source: Vec<&[u8]> = original.split_inclusive(|b| *b == b'\n').collect();
    let mut lines: Vec<&[u8]> = Vec::new();
    for line in patch.split_inclusive(|b| *b == b'\n') {
        if line.starts_with(b"\\ No newline at end of file") {
            let prev = lines.last_mut().context("misplaced newline marker")?;
            ensure!(matches!(prev.first(), Some(b' ' | b'+' | b'-')), "misplaced newline marker");
            if let Some(stripped) = prev.strip_suffix(b"\n") {
                *prev = stripped;
            }
        } else {
            lines.push(line);
        }
    }
    ensure!(lines.len() >= 3 && lines[0].starts_with(b"--- ") && lines[1].starts_with(b"+++ "), "expected unified diff headers");
    let mut output = Vec::with_capacity(original.len());
    let (mut cursor, mut pos, mut hunks) = (0usize, 2usize, 0usize);
    let mut expected_delta = 0isize;
    while pos < lines.len() {
        let header = std::str::from_utf8(lines[pos])?;
        let fields: Vec<_> = header.split_whitespace().collect();
        ensure!(fields.len() >= 4 && fields[0] == "@@" && fields[3] == "@@", "invalid hunk header");
        let (old, old_count) = range(fields[1].strip_prefix('-').context("missing old range")?)?;
        let (new, new_count) = range(fields[2].strip_prefix('+').context("missing new range")?)?;
        let header_at = if old_count == 0 { old } else { old.checked_sub(1).context("invalid old line zero")? };
        let new_at = if new_count == 0 { new } else { new.checked_sub(1).context("invalid new line zero")? };
        ensure!(
            (header_at as isize).checked_add(expected_delta) == Some(new_at as isize),
            "new hunk position mismatch"
        );
        pos += 1;
        let mut old_lines: Vec<&[u8]> = Vec::with_capacity(old_count);
        let mut new_lines: Vec<&[u8]> = Vec::with_capacity(new_count);
        while pos < lines.len() && !lines[pos].starts_with(b"@@") {
            let line = lines[pos];
            let kind = *line.first().context("empty patch line")?;
            let body = &line[1..];
            ensure!(matches!(kind, b' '|b'-'|b'+'), "invalid patch line or multiple-file diff");
            if kind != b'+' {
                old_lines.push(body);
            }
            if kind != b'-' {
                new_lines.push(body);
            }
            pos += 1;
        }
        ensure!(old_lines.len() == old_count && new_lines.len() == new_count, "hunk line counts differ");
        let at = if header_at >= cursor
            && header_at + old_count <= source.len()
            && source[header_at..header_at + old_count] == old_lines[..]
        {
            header_at
        } else if old_count > 0 {
            let mut found = None;
            if let Some(limit) = source.len().checked_sub(old_count) {
                for cand in cursor..=limit {
                    if source[cand..cand + old_count] == old_lines[..] {
                        ensure!(found.is_none(), "ambiguous shifted diff hunk (matches multiple sites)");
                        found = Some(cand);
                    }
                }
            }
            found.with_context(|| format!("diff does not match shipped module at line {}", header_at + 1))?
        } else {
            bail!("overlapping or out-of-range hunk");
        };
        for line in &source[cursor..at] {
            output.extend_from_slice(line);
        }
        for line in &new_lines {
            output.extend_from_slice(line);
        }
        cursor = at + old_count;
        expected_delta += new_count as isize - old_count as isize;
        hunks += 1;
    }
    ensure!(hunks > 0, "diff has no hunks");
    for line in &source[cursor..] { output.extend_from_slice(line); }
    Ok(output)
}
fn installed_with_cache(root: &Path, cache: &mut DirCache) -> Result<Vec<(String, PathBuf)>> {
    let path = cache.target(root, MANIFEST)?;
    if !path.exists() { return Ok(Vec::new()); }
    let entries: Vec<String> = serde_json::from_slice(&fs::read(path)?)?;
    let mut paths = Vec::with_capacity(entries.len());
    for entry in entries {
        safe_relative(&entry)?;
        let rel = if entry.starts_with("Lua/") || entry.starts_with("Table/") { entry } else { format!("Lua/Matrix/{entry}.lua") };
        ensure!((rel.starts_with("Lua/Matrix/") && rel.ends_with(".lua")) || (rel.starts_with("Table/") && rel.ends_with(".tab")), "manifest entry outside loader roots: {rel}");
        let resolved = cache.target(root, &rel)?;
        paths.push((rel, resolved));
    }
    Ok(paths)
}
#[cfg(test)]
fn installed(root: &Path) -> Result<Vec<String>> {
    let mut cache = DirCache::new(root)?;
    Ok(installed_with_cache(root, &mut cache)?.into_iter().map(|(rel, _)| rel).collect())
}
fn stopped() -> Result<()> {
    ensure!(!crate::install::game_running()?, "close PGR.exe before changing mods or debug mode");
    Ok(())
}
pub fn read_debug(config_path: &Path) -> Result<bool> {
    no_links(config_path)?;
    if !config_path.try_exists()? { return Ok(false); }
    let value: serde_json::Value = serde_json::from_slice(&fs::read(config_path)?)?;
    Ok(value.get("Client").and_then(|c| c.get("Debug")).and_then(|v| v.as_bool()).unwrap_or(false))
}
/// Returns `Ok(None)` when `Client.Debug` is already `enabled`, otherwise `Ok(Some((previous, updated)))`.
fn debug_update(config_path: &Path, enabled: bool) -> Result<Option<(Vec<u8>, Vec<u8>)>> {
    no_links(config_path)?;
    let previous = fs::read(config_path)?;
    let mut value: serde_json::Value = serde_json::from_slice(&previous)?;
    let object = value.as_object_mut().context("server config must be an object")?;
    let current = object
        .get("Client")
        .and_then(|c| c.get("Debug"))
        .and_then(|v| v.as_bool());
    if current == Some(enabled) {
        return Ok(None);
    }
    let client = object.entry("Client").or_insert_with(|| serde_json::json!({}));
    client.as_object_mut().context("Client config must be an object")?.insert("Debug".into(), enabled.into());
    Ok(Some((previous, serde_json::to_vec_pretty(&value)?)))
}
#[cfg(test)]
fn debug_bytes(config_path: &Path, enabled: bool) -> Result<Vec<u8>> {
    no_links(config_path)?;
    let mut value: serde_json::Value = serde_json::from_slice(&fs::read(config_path)?)?;
    let object = value.as_object_mut().context("server config must be an object")?;
    let client = object.entry("Client").or_insert_with(|| serde_json::json!({}));
    client.as_object_mut().context("Client config must be an object")?.insert("Debug".into(), enabled.into());
    Ok(serde_json::to_vec_pretty(&value)?)
}
fn client_identity(game: &Path) -> Result<(String, String)> {
    let path = target(game, "PGR_Data/app.info")?;
    let info = fs::read_to_string(path).context("read client company/product from PGR_Data/app.info")?;
    let mut lines = info.trim_start_matches('\u{feff}').lines();
    let company = lines.next().context("app.info missing company")?;
    let product = lines.next().context("app.info missing product")?;
    for component in [company, product] {
        safe_relative(component)?;
        ensure!(!component.contains('/'), "app.info identity must be a single path component");
    }
    Ok((company.to_owned(), product.to_owned()))
}
#[cfg(target_os = "macos")]
fn persistent_in(bottle: &crate::mac::bottle::Bottle, company: &str, product: &str) -> Result<PathBuf> {
    Ok(bottle.local_low()?.join(company).join(product))
}
pub fn persistent_directory(game: &Path) -> Result<PathBuf> {
    let (company, product) = client_identity(game)?;
    #[cfg(windows)] {
        use windows::Win32::{UI::Shell::{SHGetKnownFolderPath, FOLDERID_LocalAppDataLow, KF_FLAG_DEFAULT}, System::Com::CoTaskMemFree};
        let folder = unsafe { SHGetKnownFolderPath(&FOLDERID_LocalAppDataLow, KF_FLAG_DEFAULT, None) }.context("resolve LocalLow known folder")?;
        let text = unsafe { folder.to_string() };
        unsafe { CoTaskMemFree(Some(folder.0.cast())) };
        let root = PathBuf::from(text.context("decode LocalLow folder")?);
        ensure!(root.is_absolute(), "LocalLow known folder must be absolute");
        Ok(root.join(company).join(product))
    }
    #[cfg(target_os = "macos")] {
        persistent_in(&crate::mac::bottle::Bottle::active()?, &company, &product)
    }
    #[cfg(not(any(windows, target_os = "macos")))] {
        let _ = (company, product);
        bail!("persistent data directory resolution requires Windows or macOS")
    }
}
fn write_config(path: &Path, bytes: &[u8]) -> Result<()> {
    no_links(path)?;
    let parent = path.parent().context("config has no parent")?;
    let temporary = parent.join(format!(".ascnet-debug-{}.tmp", uuid::Uuid::new_v4()));
    let result = (|| -> Result<()> {
        use std::io::Write;
        let mut file = fs::OpenOptions::new().write(true).create_new(true).open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        #[cfg(windows)]
        crate::local::atomic_replace(&temporary, path)?;
        #[cfg(not(windows))]
        fs::rename(&temporary, path)?;
        Ok(())
    })();
    if result.is_err() && temporary.exists() {
        fs::remove_file(&temporary).context("remove failed config staging file")?;
    }
    result
}
pub fn set_debug(config_path: &Path, enabled: bool) -> Result<()> {
    stopped()?;
    no_links(config_path)?;
    if !config_path.try_exists()? { return Ok(()); }
    if let Some((_, bytes)) = debug_update(config_path, enabled)? {
        write_config(config_path, &bytes).context("save persistent Client.Debug")?;
    }
    Ok(())
}
// Snapshot every touched file before mutation, and restore on I/O failure.
fn replace_with_cache(root: &Path, outputs: &BTreeMap<String, Vec<u8>>, cache: &mut DirCache) -> Result<Vec<PathBuf>> {
    let old = installed_with_cache(root, cache)?;
    let old_set: BTreeSet<&str> = old.iter().map(|(rel, _)| rel.as_str()).collect();
    let mut out_paths: Vec<(&str, PathBuf)> = Vec::with_capacity(outputs.len());
    for rel in outputs.keys() {
        let path = cache.target(root, rel)?;
        ensure!(!path.exists() || old_set.contains(rel.as_str()), "refusing to overwrite unmanaged override: {rel}");
        out_paths.push((rel.as_str(), path));
    }
    let manifest_path = cache.target(root, MANIFEST)?;
    let mut changes: BTreeMap<PathBuf, Option<Vec<u8>>> = BTreeMap::new();
    for path in old.iter().map(|(_, p)| p)
        .chain(out_paths.iter().map(|(_, p)| p))
        .chain(std::iter::once(&manifest_path))
    {
        if changes.contains_key(path) { continue; }
        let previous = match fs::read(path) {
            Ok(b) => Some(b),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
            Err(e) => return Err(e.into()),
        };
        changes.insert(path.clone(), previous);
    }
    let mut created_dirs = HashSet::new();
    let result = (|| -> Result<()> {
        for (rel, path) in &old {
            if !outputs.contains_key(rel) && path.exists() {
                fs::remove_file(path)?;
            }
        }
        for (rel, path) in &out_paths {
            let data = &outputs[*rel];
            if changes.get(path).and_then(|prev| prev.as_deref()) == Some(data.as_slice()) {
                continue;
            }
            let parent = path.parent().context("missing parent")?;
            if created_dirs.insert(parent.to_path_buf()) {
                fs::create_dir_all(parent)?;
            }
            fs::write(path, data)?;
        }
        if outputs.is_empty() {
            if manifest_path.exists() {
                fs::remove_file(&manifest_path)?;
            }
        } else {
            let manifest_bytes = serde_json::to_vec_pretty(&outputs.keys().collect::<Vec<_>>())?;
            if changes.get(&manifest_path).and_then(|prev| prev.as_deref()) != Some(manifest_bytes.as_slice()) {
                let parent = manifest_path.parent().context("missing manifest parent")?;
                if created_dirs.insert(parent.to_path_buf()) {
                    fs::create_dir_all(parent)?;
                }
                fs::write(&manifest_path, &manifest_bytes)?;
            }
        }
        Ok(())
    })();
    if let Err(error) = result {
        let mut failures = Vec::new();
        for (path, bytes) in changes {
            let restore = match bytes { Some(b) => fs::write(&path, b), None => if path.exists() { fs::remove_file(&path) } else { Ok(()) } };
            if let Err(e) = restore { failures.push(format!("{}: {e}", path.display())); }
        }
        bail!("install failed: {error:#}; rollback errors: {}", failures.join("; "));
    }
    let mut targets: Vec<PathBuf> = out_paths.into_iter().map(|(_, p)| p).collect();
    if !outputs.is_empty() {
        targets.push(manifest_path);
    }
    Ok(targets)
}
fn replace(root: &Path, outputs: &BTreeMap<String, Vec<u8>>) -> Result<()> {
    let mut cache = DirCache::new(root)?;
    replace_with_cache(root, outputs, &mut cache)?;
    Ok(())
}
pub fn clean(_game_dir: &Path, persistent_dir: &Path) -> Result<()> {
    stopped()?;
    if let Ok(mut guard) = LAST_APPLY.lock() {
        *guard = None;
    }
    replace(persistent_dir, &BTreeMap::new())
}
pub fn apply(game_dir: &Path, persistent_dir: &Path, mods_root: &Path, config_path: &Path, selected: &[String]) -> Result<ApplyReport> {
    stopped()?;
    apply_stopped(game_dir, persistent_dir, mods_root, config_path, selected)
}
fn apply_stopped(game_dir: &Path, persistent_dir: &Path, mods_root: &Path, config_path: &Path, selected: &[String]) -> Result<ApplyReport> {
    let mut mods_cache = DirCache::new(mods_root)?;
    let mut persistent_cache = DirCache::new(persistent_dir)?;
    let (all, mod_meta_stamps) = scan_with_cache(mods_root, &mut mods_cache)?;
    // Core mods are mandatory: other mods depend on them, so a failed core aborts instead of skipping.
    let mut seen = BTreeSet::new();
    let ids: Vec<&String> = all.iter().filter(|m| m.core).map(|m| &m.id)
        .chain(selected.iter().filter(|id| *id != "classic-lobby" && !all.iter().any(|m| &m.id == *id && m.core)))
        .filter(|id| seen.insert(*id)).collect();

    // Collect mod file lists & stamps once; used both for fingerprint short-circuit and staging.
    let mut collected_mods: Vec<(&String, Result<Vec<(String, PathBuf, Option<FileStamp>)>>)> = Vec::with_capacity(ids.len());
    let mut active_file_stamps: Vec<(String, Vec<(String, Option<FileStamp>)>)> = Vec::with_capacity(ids.len());
    for &id in &ids {
        let collected = (|| -> Result<Vec<(String, PathBuf, Option<FileStamp>)>> {
            ensure!(all.iter().any(|m| &m.id == id), "mod not found in catalog");
            let root = mods_cache.target(mods_root, id)?;
            let mut files = Vec::new();
            collect_stamped(&root, &root, &mut files)?;
            files.sort_by(|a, b| a.0.cmp(&b.0));
            Ok(files)
        })();
        if let Ok(files) = &collected {
            active_file_stamps.push((id.clone(), files.iter().map(|(rel, _, stamp)| (rel.clone(), *stamp)).collect()));
        } else {
            active_file_stamps.push((id.clone(), Vec::new()));
        }
        collected_mods.push((id, collected));
    }

    let doc_idx_stamp = doc_index_stamp(game_dir);
    let current_config_stamp = file_stamp(config_path);
    if let Ok(guard) = LAST_APPLY.lock() {
        if let Some(cached) = guard.as_ref() {
            let matrix_ok = match &cached.matrix_bundle {
                None => true,
                Some((path, stamp)) => file_stamp(path) == Some(*stamp),
            };
            if cached.game_dir == game_dir
                && cached.persistent_dir == persistent_dir
                && cached.mods_root == mods_root
                && cached.config_path == config_path
                && cached.selected.as_slice() == selected
                && cached.mod_meta_stamps == mod_meta_stamps
                && cached.active_file_stamps == active_file_stamps
                && cached.config_stamp == current_config_stamp
                && cached.doc_index_stamp == doc_idx_stamp
                && matrix_ok
                && cached.installed_targets.iter().all(|(p, s)| file_stamp(p) == Some(*s))
            {
                return Ok(cached.report.clone());
            }
        }
    }

    let mut outputs = BTreeMap::new();
    let mut destinations = BTreeSet::new();
    let mut report = ApplyReport::default();
    let mut payload: Option<Vec<u8>> = None;
    let mut matrix_bundle: Option<(PathBuf, FileStamp)> = None;
    let mut installed_mods: Vec<(ModInfo, Vec<String>)> = Vec::new();
    let catalog_reserved = format!("lua/matrix/{}.lua", CATALOG_MODULE.to_ascii_lowercase());
    for (id, collected) in collected_mods {
        let result = (|| -> Result<(BTreeMap<String, Vec<u8>>, BTreeSet<String>)> {
            let files = collected?;
            let mut staged = BTreeMap::new();
            let mut staged_folded = BTreeSet::new();
            for (rel, src_path, _) in files {
                let (out, data) = if rel.starts_with("Table/") && rel.ends_with(".tab") {
                    let bytes = fs::read(&src_path)?; check_table(&bytes)?; (rel, bytes)
                } else if rel.ends_with(".lua") && !rel.starts_with("Table/") {
                    (format!("Lua/Matrix/{rel}"), fs::read(&src_path)?)
                } else if let Some(module) = rel.strip_suffix(".diff") {
                    if payload.is_none() {
                        payload = Some(crate::bundle::load_matrix_payload(game_dir)?);
                        if let Ok(active) = crate::bundle::resolve(game_dir) {
                            if let Some(stamp) = file_stamp(&active.path) {
                                matrix_bundle = Some((active.path, stamp));
                            }
                        }
                    }
                    let name = format!("{}.lua", module.rsplit('/').next().context("missing module name")?);
                    let original = crate::bundle::extract_text_asset(payload.as_deref().context("missing bundle payload")?, &name)?;
                    (format!("Lua/Matrix/{module}.lua"), apply_diff(original, &fs::read(&src_path)?)?)
                } else { continue; };
                persistent_cache.target(persistent_dir, &out)?;
                let folded = out.to_ascii_lowercase();
                ensure!(folded != catalog_reserved, "output reserved for the generated mod catalog: {out}");
                ensure!(!destinations.contains(&folded) && staged_folded.insert(folded), "conflicting output: {out}");
                staged.insert(out, data);
            }
            ensure!(!staged.is_empty(), "mod has no supported files");
            Ok((staged, staged_folded))
        })();
        let info = all.iter().find(|m| &m.id == id);
        match result {
            Ok((staged, staged_folded)) => {
                let keys: Vec<String> = staged.keys().cloned().collect();
                destinations.extend(staged_folded);
                outputs.extend(staged);
                report.applied.push(id.clone());
                installed_mods.extend(info.map(|i| (i.clone(), keys)));
            }
            Err(error) if info.is_some_and(|m| m.core) => bail!("core mod {id} failed, nothing installed: {error:#}"),
            Err(error) => report.skipped.push(format!("{id}: {error:#}")),
        }
    }
    if !installed_mods.is_empty() {
        let refs: Vec<_> = installed_mods.iter().map(|(i, keys)| (i, keys.as_slice())).collect();
        let out = format!("Lua/Matrix/{CATALOG_MODULE}.lua");
        persistent_cache.target(persistent_dir, &out)?;
        outputs.insert(out, catalog_lua(&refs).into_bytes());
    }
    let debug_change = if outputs.is_empty() || !config_path.try_exists()? {
        None
    } else {
        debug_update(config_path, true)?
    };
    if let Some((_, ref bytes)) = debug_change {
        write_config(config_path, bytes).context("save persistent Client.Debug")?;
    }
    let written_targets = match replace_with_cache(persistent_dir, &outputs, &mut persistent_cache) {
        Ok(targets) => targets,
        Err(error) => {
            if let Some((previous, _)) = debug_change {
                write_config(config_path, &previous).with_context(|| format!("restore config after failed mod install: {error:#}"))?;
            }
            return Err(error);
        }
    };
    let installed_targets: Option<Vec<(PathBuf, FileStamp)>> = written_targets
        .into_iter()
        .map(|p| file_stamp(&p).map(|s| (p, s)))
        .collect();
    if let (Some(installed_targets), Ok(mut guard)) = (installed_targets, LAST_APPLY.lock()) {
        *guard = Some(ApplyCache {
            game_dir: game_dir.to_path_buf(),
            persistent_dir: persistent_dir.to_path_buf(),
            mods_root: mods_root.to_path_buf(),
            config_path: config_path.to_path_buf(),
            selected: selected.to_vec(),
            mod_meta_stamps,
            active_file_stamps,
            config_stamp: file_stamp(config_path),
            doc_index_stamp: doc_idx_stamp,
            matrix_bundle,
            installed_targets,
            report: report.clone(),
        });
    }
    Ok(report)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn strict_diff_and_paths() -> Result<()> {
        assert_eq!(apply_diff(b"one\ntwo\n", b"--- a\n+++ b\n@@ -1,2 +1,2 @@\n one\n-two\n+three\n")?, b"one\nthree\n");
        // Unique shifted context applies cleanly (supports minor line-number shifts across client versions).
        assert_eq!(apply_diff(b"extra\none\ntwo\n", b"--- a\n+++ b\n@@ -1,2 +1,2 @@\n one\n-two\n+three\n")?, b"extra\none\nthree\n");
        // Ambiguous shifted context is rejected.
        assert!(apply_diff(b"extra\none\ntwo\none\ntwo\n", b"--- a\n+++ b\n@@ -1,2 +1,2 @@\n one\n-two\n+three\n").is_err());
        // Source shorter than old_count returns Err instead of panicking.
        assert!(apply_diff(b"one\n", b"--- a\n+++ b\n@@ -1,2 +1,2 @@\n one\n-two\n+three\n").is_err());
        assert!(apply_diff(b"", b"--- a\n+++ b\n@@ -1,2 +1,2 @@\n one\n-two\n+three\n").is_err());
        assert_eq!(apply_diff(b"a", b"--- a\n+++ b\n@@ -1 +1 @@\n-a\n\\ No newline at end of file\n+b\n\\ No newline at end of file\n")?, b"b");
        assert!(apply_diff(b"a\n", b"--- a\n+++ b\n@@ -1,2 +1 @@\n-a\n+b\n").is_err());
        assert_eq!(apply_diff(b"a\nkeep\nc\n", b"--- a\n+++ b\n@@ -1 +1 @@\n-a\n+A\n@@ -3 +3 @@\n-c\n+C\n")?, b"A\nkeep\nC\n");
        assert_eq!(apply_diff(b"a\r\nkeep\r\n", b"--- a\n+++ b\n@@ -1 +1 @@\n-a\r\n+A\r\n")?, b"A\r\nkeep\r\n");
        assert!(apply_diff(b"a\r\n", b"--- a\n+++ b\n@@ -1 +1 @@\n-a\n+A\n").is_err());
        for path in ["../x", "/tmp/x", "a\\b", "C:/a", "a/../b", "a//b", "con.lua", "x. /a"] { assert!(safe_relative(path).is_err(), "{path}"); }
        check_table(b"Id\tName\r\n1\tTest\r\n")?;
        assert!(check_table(b"Id\tName\n1\tTest\n").is_err());
        assert!(check_table(b"Id\tName\r\n1\r\n").is_err());
        Ok(())
    }
    #[test]
    fn manifest_replace_clean_and_config() -> Result<()> {
        let root = fs::canonicalize(std::env::temp_dir())?.join(format!("ascnet-mods-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(root.join("Lua/Matrix"))?;
        let result = (|| -> Result<()> {
            let config = root.join("config.json");
            assert!(!read_debug(&config)?);
            assert!(!config.exists());
            fs::create_dir_all(root.join("PGR_Data"))?;
            fs::write(root.join("PGR_Data/app.info"), b"\xef\xbb\xbfOtherCompany\r\nOtherGame\r\n")?;
            assert_eq!(client_identity(&root)?, ("OtherCompany".into(), "OtherGame".into()));
            fs::write(root.join("PGR_Data/app.info"), b"../escape\nGame\n")?;
            assert!(client_identity(&root).is_err());
            fs::write(&config, br#"{"Client":{"Debug":false,"ShowInspector":false},"Other":[1,2]}"#)?;
            write_config(&config, &debug_bytes(&config,true)?)?;
            let value: serde_json::Value = serde_json::from_slice(&fs::read(&config)?)?;
            assert_eq!(value["Other"], serde_json::json!([1,2]));
            assert_eq!(value["Client"]["ShowInspector"], false);
            assert!(read_debug(&config)?);
            let outputs = BTreeMap::from([("Lua/Matrix/New.lua".into(), b"return 1\n".to_vec()),("Table/Client/Test.tab".into(),b"Id\r\n1\r\n".to_vec())]);
            replace(&root,&outputs)?;
            assert_eq!(installed(&root)?.len(),2);
            fs::write(root.join("Lua/Matrix/unmanaged.lua"),b"keep")?;
            replace(&root,&BTreeMap::new())?;
            assert!(!root.join("Table/Client/Test.tab").exists());
            assert_eq!(fs::read(root.join("Lua/Matrix/unmanaged.lua"))?, b"keep");
            fs::write(root.join(MANIFEST), br#"["../../config.json"]"#)?;
            assert!(replace(&root,&BTreeMap::new()).is_err());
            assert!(config.exists());
            Ok(())
        })();
        fs::remove_dir_all(root)?;
        result
    }
    #[test]
    fn discovery_mod_atomicity_and_conflicts() -> Result<()> {
        let root = fs::canonicalize(std::env::temp_dir())?.join(format!("ascnet-mod-plan-{}", uuid::Uuid::new_v4()));
        let mods = root.join("Mods");
        let data = root.join("data");
        fs::create_dir_all(&root)?;
        let result = (|| -> Result<()> {
            let config = root.join("config.json");
            fs::write(&config, b"{\"Client\":{\"Debug\":false}}")?;
            for id in ["a-good", "b-conflict", "c-invalid"] {
                fs::create_dir_all(mods.join(id))?;
                fs::write(mods.join(id).join("mod.json"), b"{\"name\":\"Test\"}")?;
                fs::write(mods.join(id).join("Shared.lua"), b"return 1\n")?;
            }
            fs::remove_file(mods.join("c-invalid/Shared.lua"))?;
            fs::create_dir_all(mods.join("c-invalid/Table"))?;
            fs::write(mods.join("c-invalid/Table/Bad.tab"), b"Id\n1\n")?;
            fs::write(mods.join("c-invalid/Unique.lua"), b"return 2\n")?;
            let catalog = discover(&mods)?;
            assert_eq!(catalog.len(), 3);
            let selected = catalog.into_iter().map(|m| m.id).collect::<Vec<_>>();
            let report = apply_stopped(&root, &data, &mods, &config, &selected)?;
            assert_eq!(report.applied, ["a-good"]);
            assert_eq!(report.skipped.len(), 2);
            assert!(!data.join("Lua/Matrix/Unique.lua").exists());
            assert_eq!(installed(&data)?, ["Lua/Matrix/Shared.lua", "Lua/Matrix/XAscNet/XAscNetModCatalog.lua"]);
            assert!(read_debug(&config)?);
            // Second apply with identical inputs hits the fingerprint short-circuit.
            let report2 = apply_stopped(&root, &data, &mods, &config, &selected)?;
            assert_eq!(report2.applied, report.applied);
            assert_eq!(report2.skipped, report.skipped);
            // Removing an installed target invalidates the fingerprint and restores it.
            fs::remove_file(data.join("Lua/Matrix/Shared.lua"))?;
            let report3 = apply_stopped(&root, &data, &mods, &config, &selected)?;
            assert_eq!(report3.applied, ["a-good"]);
            assert!(data.join("Lua/Matrix/Shared.lua").is_file());
            Ok(())
        })();
        fs::remove_dir_all(root)?;
        result
    }
    fn write_mod(mods: &Path, id: &str, meta: &[u8], files: &[(&str, &[u8])]) -> Result<()> {
        fs::create_dir_all(mods.join(id))?;
        fs::write(mods.join(id).join("mod.json"), meta)?;
        for (rel, data) in files {
            fs::create_dir_all(mods.join(id).join(rel).parent().context("parent")?)?;
            fs::write(mods.join(id).join(rel), data)?;
        }
        Ok(())
    }
    #[test]
    fn catalog_lua_escapes_and_orders() {
        let info = |id: &str, name: &str, description: &str, core| ModInfo { id: id.into(), name: name.into(), description: description.into(), core };
        let (core, zed, alpha) = (info("core", "AscNet core", "base", true), info("zed", "Q\"uote\\ \u{e9}\u{4e2d}", "a\nb\t\r\u{1}\u{7f}", false), info("alpha", "Alpha", "", false));
        let core_out = ["Lua/Matrix/XAscNet/XAscNetModList.lua", "Lua/Matrix/XAscNet/XAscNetSubMenu.lua"];
        let zed_out = ["Lua/Matrix/XManager/XGm.lua", "Table/Client/Ui/Foo.tab"];
        let alpha_out: [&str; 0] = [];
        let text = catalog_lua(&[(&zed, &zed_out[..]), (&alpha, &alpha_out[..]), (&core, &core_out[..])]);
        assert_eq!(text, concat!(
            "-- Generated by the AscNet mod builder; do not edit.\nreturn {\n",
            "  { id = \"core\", name = \"AscNet core\", description = \"base\", core = true, modules = { \"XAscNet/XAscNetModList\", \"XAscNet/XAscNetSubMenu\" }, tables = { } },\n",
            "  { id = \"alpha\", name = \"Alpha\", description = \"\", core = false, modules = { }, tables = { } },\n",
            "  { id = \"zed\", name = \"Q\\\"uote\\\\ \u{e9}\u{4e2d}\", description = \"a\\nb\\t\\r\\001\\127\", core = false, modules = { \"XManager/XGm\" }, tables = { \"Client/Ui/Foo.tab\" } },\n",
            "}\n"));
    }
    #[test]
    fn core_always_installed_hidden_and_mandatory() -> Result<()> {
        let root = fs::canonicalize(std::env::temp_dir())?.join(format!("ascnet-mod-core-{}", uuid::Uuid::new_v4()));
        let (mods, data, config) = (root.join("Mods"), root.join("data"), root.join("config.json"));
        fs::create_dir_all(&root)?;
        let result = (|| -> Result<()> {
            fs::write(&config, b"{\"Client\":{\"Debug\":false}}")?;
            write_mod(&mods, "core", br#"{"name":"AscNet core","description":"base","core":true}"#, &[("XAscNet/XAscNetSubMenu.lua", b"return 1\n")])?;
            write_mod(&mods, "b-tab", br#"{"name":"Tab"}"#, &[("Table/Client/T.tab", b"Id\r\n1\r\n")])?;
            write_mod(&mods, "a-lua", br#"{"name":"Lua"}"#, &[("XA.lua", b"return 2\n")])?;
            assert_eq!(discover(&mods)?.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["a-lua", "b-tab"]);
            // No selection: core and its catalog are still installed; a selected "core" id is not duplicated.
            let report = apply_stopped(&root, &data, &mods, &config, &[])?;
            assert_eq!(report.applied, ["core"]);
            assert_eq!(installed(&data)?, ["Lua/Matrix/XAscNet/XAscNetModCatalog.lua", "Lua/Matrix/XAscNet/XAscNetSubMenu.lua"]);
            assert!(read_debug(&config)?);
            let report = apply_stopped(&root, &data, &mods, &config, &["core".into(), "b-tab".into()])?;
            assert_eq!(report.applied, ["core", "b-tab"]);
            let catalog = fs::read_to_string(data.join("Lua/Matrix/XAscNet/XAscNetModCatalog.lua"))?;
            assert!(catalog.contains("id = \"core\"") && catalog.contains("tables = { \"Client/T.tab\" }") && !catalog.contains("a-lua"));
            assert!(catalog.find("\"core\"") < catalog.find("\"b-tab\""));
            // A failing core aborts the whole apply and leaves the previous install alone.
            fs::create_dir_all(mods.join("core/Table"))?;
            fs::write(mods.join("core/Table/Bad.tab"), b"Id\n1\n")?;
            assert!(apply_stopped(&root, &data, &mods, &config, &["a-lua".into()]).is_err());
            assert!(data.join("Table/Client/T.tab").exists() && !data.join("Lua/Matrix/XA.lua").exists());
            // A mod may not claim the generated catalog path.
            fs::remove_dir_all(mods.join("core/Table"))?;
            write_mod(&mods, "c-claim", br#"{}"#, &[("XAscNet/XAscNetModCatalog.lua", b"return {}\n")])?;
            let report = apply_stopped(&root, &data, &mods, &config, &["c-claim".into()])?;
            assert_eq!(report.skipped.len(), 1);
            Ok(())
        })();
        fs::remove_dir_all(root)?;
        result
    }
    #[cfg(target_os = "macos")]
    #[test]
    fn macos_apply_and_clean_in_prefix_persistent_dir() -> Result<()> {
        use crate::mac::bottle::Bottle;
        let root = fs::canonicalize(std::env::temp_dir())?.join(format!("ascnet-mod-mac-{}", uuid::Uuid::new_v4()));
        let (game, prefix, mods, config) = (root.join("game"), root.join("prefix"), root.join("Mods"), root.join("config.json"));
        let result = (|| -> Result<()> {
            fs::create_dir_all(game.join("PGR_Data"))?;
            fs::write(game.join("PGR_Data/app.info"), b"kurogame\nPGR\n")?;
            fs::create_dir_all(prefix.join("drive_c/users/Public"))?;
            fs::create_dir_all(prefix.join("drive_c/users/player"))?;
            fs::write(&config, b"{\"Client\":{\"Debug\":false}}")?;
            write_mod(&mods, "a-lua", br#"{"name":"Lua"}"#, &[("XA.lua", b"return 2\n"), ("Table/Client/T.tab", b"Id\r\n1\r\n")])?;
            let (company, product) = client_identity(&game)?;
            let data = persistent_in(&Bottle::adopted(prefix.clone()), &company, &product)?;
            assert_eq!(data, prefix.join("drive_c/users/player/AppData/LocalLow/kurogame/PGR"));
            let report = apply_stopped(&game, &data, &mods, &config, &["a-lua".into()])?;
            assert_eq!(report.applied, ["a-lua"]);
            assert_eq!(fs::read(data.join("Lua/Matrix/XA.lua"))?, b"return 2\n");
            assert!(data.join("Table/Client/T.tab").is_file() && data.join(MANIFEST).is_file());
            assert!(read_debug(&config)?);
            replace(&data, &BTreeMap::new())?; // `clean` minus the running-game check
            assert!(!data.join("Lua/Matrix/XA.lua").exists() && !data.join("Table/Client/T.tab").exists() && !data.join(MANIFEST).exists());
            // A linked profile subfolder is refused.
            let outside = root.join("outside");
            fs::create_dir_all(&outside)?;
            fs::remove_dir_all(prefix.join("drive_c/users/player"))?;
            std::os::unix::fs::symlink(&outside, prefix.join("drive_c/users/player"))?;
            assert!(Bottle::adopted(prefix.clone()).local_low().is_err()); // the only profile is a link: none usable
            fs::remove_file(prefix.join("drive_c/users/player"))?;
            fs::create_dir_all(prefix.join("drive_c/users/player"))?;
            std::os::unix::fs::symlink(&outside, prefix.join("drive_c/users/player/AppData"))?;
            assert!(apply_stopped(&game, &data, &mods, &config, &["a-lua".into()]).is_err());
            assert!(fs::read_dir(&outside)?.next().is_none());
            Ok(())
        })();
        fs::remove_dir_all(root)?;
        result
    }
}
