use anyhow::{bail, Context, Result};
use sha1::{Digest, Sha1};
use std::{env, fs, io::ErrorKind, path::{Path, PathBuf}};

#[allow(dead_code)]
mod local {
    pub fn root() -> anyhow::Result<std::path::PathBuf> {
        Ok(std::env::temp_dir().join("ascnet-moddetect"))
    }
}

#[path = "../../../../AscNet.Launcher/src/bundle.rs"]
#[allow(dead_code)]
mod bundle;

const LOGICAL: &str = "assets/temp/lua/matrix.ab";

fn verify(path: &Path) -> Result<()> {
    let name = bundle::bundle_name(path).with_context(|| format!("read bundle {}", path.display()))?;
    if name.as_deref() != Some(LOGICAL) {
        bail!("unexpected bundle logical name in {}: {:?}", path.display(), name);
    }
    Ok(())
}

fn fingerprint(data: &[u8]) -> String { format!("{:x}", Sha1::digest(data)) }

fn load_index(root: &Path) -> Result<(Vec<bundle::Entry>, String)> {
    let mut errors = Vec::new();
    for name in ["index", "InPkgIndex"] {
        let path = root.join(name);
        if !path.exists() { continue; }
        match bundle::read_bounded(&path).and_then(|data| {
            let entries = bundle::index_table(&data)?;
            Ok((entries, fingerprint(&data)))
        }) {
            Ok(index) => return Ok(index),
            Err(error) => errors.push(format!("{}: {error:#}", path.display())),
        }
    }
    bail!("no readable matrix index: {}", if errors.is_empty() { "index and InPkgIndex missing".into() } else { errors.join("; ") })
}

fn safe_name(name: &str) -> bool {
    let bytes = name.as_bytes();
    bytes.len() == 20 && &bytes[16..] == b".uab" && bytes[..16].iter().all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(c))
}

fn backup_paths(path: &Path) -> (PathBuf, PathBuf) {
    (PathBuf::from(format!("{}.ascnet-backup", path.display())),
     PathBuf::from(format!("{}.ascnet-backup.meta", path.display())))
}

fn backup_metadata(index_hash: &str, entry: &bundle::Entry) -> String {
    format!("{index_hash}\n{}\n{}\n{}\n{}\n", entry.file, entry.sha1, entry.size, entry.svn)
}

fn check_backup(path: &Path, entry: &bundle::Entry, index_hash: &str) -> Result<()> {
    let (backup, metadata) = backup_paths(path);
    if !bundle::matches_entry(&backup, entry)? {
        bail!("backup does not match current index: {}", path.display());
    }
    let expected = backup_metadata(index_hash, entry);
    match fs::read_to_string(&metadata) {
        Ok(saved) if saved == expected => {}
        Ok(_) => bail!("backup does not match current index: {}", path.display()),
        Err(error) if error.kind() == ErrorKind::NotFound => {
            // Older releases saved only the original bundle. Its index hash and size were checked above.
            let temporary = metadata.with_extension(format!("meta.{}.tmp", uuid::Uuid::new_v4()));
            fs::write(&temporary, expected)?;
            let result = fs::rename(&temporary, &metadata);
            if result.is_err() { let _ = fs::remove_file(&temporary); }
            result?;
        }
        Err(error) => return Err(error.into()),
    }
    Ok(())
}

fn prepare_backup(path: &Path, entry: &bundle::Entry, index_hash: &str) -> Result<()> {
    if !bundle::matches_entry(path, entry)? {
        return check_backup(path, entry, index_hash);
    }
    let (backup, metadata) = backup_paths(path);
    let tmp_backup = backup.with_extension("ascnet-backup.tmp");
    let tmp_metadata = metadata.with_extension("meta.tmp");
    fs::copy(path, &tmp_backup)?;
    fs::write(&tmp_metadata, backup_metadata(index_hash, entry))?;
    fs::rename(tmp_backup, backup)?;
    fs::rename(tmp_metadata, metadata)?;
    check_backup(path, entry, index_hash)
}

fn backup_action(root: &Path, name: &str, action: &str, destination: Option<&Path>) -> Result<()> {
    if !safe_name(name) { bail!("invalid bundle name"); }
    let (entries, index_hash) = load_index(root)?;
    let entry = entries.iter().find(|entry| entry.file == name).context("bundle absent from index")?;
    let path = root.join(name);
    let (backup, metadata) = backup_paths(&path);
    match action {
        "--prepare-backup" => prepare_backup(&path, entry, &index_hash),
        "--stage-original" => {
            let source = if bundle::matches_entry(&path, entry)? { &path } else {
                check_backup(&path, entry, &index_hash)?;
                &backup
            };
            fs::copy(source, destination.context("missing destination")?)?;
            Ok(())
        }
        "--restore-backup" => {
            if bundle::matches_entry(&path, entry)? { bail!("bundle already matches current index"); }
            check_backup(&path, entry, &index_hash)?;
            fs::rename(backup, path)?;
            fs::remove_file(metadata)?;
            Ok(())
        }
        _ => bail!("invalid backup action"),
    }
}

fn state(path: &Path, entry: &bundle::Entry) -> Result<&'static str> {
    if bundle::matches_entry(path, entry).with_context(|| format!("hash {}", path.display()))? {
        return Ok("original");
    }
    let backup = PathBuf::from(format!("{}.ascnet-backup", path.display()));
    if !bundle::matches_entry(&backup, entry).with_context(|| format!("verify original backup {}", backup.display()))? {
        bail!("bundle and backup do not match index: {}", path.display());
    }
    Ok("modified")
}

fn scan_state_is_eligible(state: &str) -> bool {
    matches!(state, "original" | "modified")
}

fn detect(root: &Path, cache: Option<&Path>) -> Result<PathBuf> {
    let root = fs::canonicalize(root).with_context(|| format!("matrix directory {}", root.display()))?;
    let (entries, index_hash) = load_index(&root)?;
    if let Some(cache) = cache {
        if let Ok(data) = fs::read_to_string(cache) {
            let fields: Vec<_> = data.lines().collect();
            if fields.len() == 4 && safe_name(fields[0]) && fields[1] == index_hash {
                if let Some(entry) = entries.iter().find(|entry| entry.file == fields[0]) {
                    let path = root.join(fields[0]);
                    let result = (|| -> Result<bool> {
                        verify(&path)?;
                        let current = state(&path, entry)?;
                        let digest = fingerprint(&bundle::read_bounded(&path)?);
                        Ok(fields[2] == current && fields[3] == digest)
                    })();
                    match result {
                        Ok(true) => { write_cache(cache, &path, &index_hash, state(&path, entry)?)?; return Ok(path); }
                        Ok(false) => eprintln!("cached bundle state changed; scanning"),
                        Err(error) => eprintln!("cached bundle rejected: {error:#}"),
                    }
                }
            }
        }
    }
    let mut candidates = Vec::new();
    for entry in &entries {
        if !safe_name(&entry.file) { continue; }
        let path = root.join(&entry.file);
        if let Ok(meta) = fs::metadata(&path) { candidates.push((meta.len(), path, entry)); }
    }
    candidates.sort_by_key(|(size, ..)| std::cmp::Reverse(*size));
    eprintln!("Scanning {} bundle candidates", candidates.len());
    let mut hits = Vec::new();
    let mut errors = Vec::new();
    let total = candidates.len();
    for (number, (_, path, entry)) in candidates.into_iter().enumerate() {
        if number % 1000 == 0 { eprintln!("Scanning {}/{}", number + 1, total); }
        match bundle::bundle_name(&path) {
            Ok(Some(name)) if name == LOGICAL => match state(&path, entry) {
                Ok(status) if scan_state_is_eligible(status) => hits.push((path, status)),
                Ok(status) => errors.push(format!("unsupported bundle state {status}: {}", path.display())),
                Err(error) => errors.push(format!("{error:#}")),
            },
            Ok(_) => {},
            Err(error) => { if errors.len() < 5 { errors.push(format!("{}: {error:#}", path.display())); } },
        }
    }
    if hits.len() != 1 { bail!("expected one valid Lua Matrix bundle, found {}; errors: {}", hits.len(), errors.join("; ")); }
    let (path, state) = hits.remove(0);
    if let Some(cache) = cache { write_cache(cache, &path, &index_hash, state)?; }
    Ok(path)
}

fn write_cache(cache: &Path, path: &Path, index_hash: &str, state: &str) -> Result<()> {
    let name = path.file_name().context("bundle name missing")?.to_string_lossy();
    let hash = fingerprint(&bundle::read_bounded(path).with_context(|| format!("hash {}", path.display()))?);
    if let Some(parent) = cache.parent() { fs::create_dir_all(parent)?; }
    fs::write(cache, format!("{name}\n{index_hash}\n{state}\n{hash}\n")).with_context(|| format!("write cache {}", cache.display()))
}

fn run() -> Result<()> {
    let mut args = env::args_os().skip(1);
    let first = args.next().context("usage: ascnet-moddetect <matrix-dir> [cache-file] | --verify <bundle>")?;
    if first == "--prepare-backup" || first == "--stage-original" || first == "--restore-backup" {
        let root = args.next().map(PathBuf::from).context("missing matrix directory")?;
        let name = args.next().context("missing bundle name")?.into_string().map_err(|_| anyhow::anyhow!("invalid bundle name"))?;
        let destination = args.next().map(PathBuf::from);
        if args.next().is_some() || (first == "--stage-original") != destination.is_some() { bail!("invalid backup arguments"); }
        return backup_action(&root, &name, first.to_str().context("invalid action")?, destination.as_deref());
    }
    if first == "--verify" {
        let path = args.next().map(PathBuf::from).context("missing bundle path")?;
        if args.next().is_some() { bail!("too many arguments"); }
        return verify(&path);
    }
    if first == "--record" {
        let root = args.next().map(PathBuf::from).context("missing matrix directory")?;
        let cache = args.next().map(PathBuf::from).context("missing cache path")?;
        let name = args.next().context("missing bundle name")?.into_string().map_err(|_| anyhow::anyhow!("invalid bundle name"))?;
        if args.next().is_some() || !safe_name(&name) { bail!("invalid record arguments"); }
        let (entries, index_hash) = load_index(&root)?;
        let entry = entries.iter().find(|entry| entry.file == name).context("bundle absent from index")?;
        let path = root.join(name);
        verify(&path)?;
        return write_cache(&cache, &path, &index_hash, state(&path, entry)?);
    }
    let root = PathBuf::from(first);
    let cache = args.next().map(PathBuf::from);
    if args.next().is_some() { bail!("too many arguments"); }
    let path = detect(&root, cache.as_deref())?;
    println!("{}", path.file_name().context("bundle name missing")?.to_string_lossy());
    Ok(())
}

fn main() {
    if let Err(error) = run() { eprintln!("moddetect: {error:#}"); std::process::exit(1); }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rejects_stale_or_corrupted_backups() -> Result<()> {
        let dir = std::env::temp_dir().join(format!("ascnet-backup-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&dir)?;
        let path = dir.join("0123456789abcdef.uab");
        let old = b"old original";
        let new = b"new original";
        let old_entry = bundle::Entry { file: "0123456789abcdef.uab".into(), sha1: fingerprint(old), size: old.len() as u64, svn: 1, flag: 0 };
        let new_entry = bundle::Entry { file: old_entry.file.clone(), sha1: fingerprint(new), size: new.len() as u64, svn: 2, flag: 0 };
        fs::write(&path, old)?;
        prepare_backup(&path, &old_entry, "old-index")?;
        fs::write(&path, new)?;
        assert!(check_backup(&path, &new_entry, "new-index").is_err());
        prepare_backup(&path, &new_entry, "new-index")?;
        fs::write(&path, b"modified")?;
        assert!(check_backup(&path, &new_entry, "new-index").is_ok());
        assert!(check_backup(&path, &new_entry, "other-index").is_err());
        fs::write(backup_paths(&path).0, b"corrupt")?;
        assert!(check_backup(&path, &new_entry, "new-index").is_err());
        fs::remove_dir_all(dir)?;
        Ok(())
    }

    #[test]
    fn migrates_only_a_legacy_backup_that_matches_the_index() -> Result<()> {
        let dir = std::env::temp_dir().join(format!("ascnet-legacy-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&dir)?;
        let path = dir.join("0123456789abcdef.uab");
        let original = b"original";
        let entry = bundle::Entry {
            file: "0123456789abcdef.uab".into(), sha1: fingerprint(original),
            size: original.len() as u64, svn: 0, flag: 0,
        };
        let (backup, metadata) = backup_paths(&path);
        fs::write(&path, b"modified")?;
        fs::write(&backup, b"bad")?;
        assert!(prepare_backup(&path, &entry, "index").is_err());
        assert!(!metadata.exists());
        fs::write(&backup, original)?;
        prepare_backup(&path, &entry, "index")?;
        assert_eq!(fs::read_to_string(&metadata)?, backup_metadata("index", &entry));
        assert!(check_backup(&path, &entry, "different").is_err());
        fs::remove_dir_all(dir)?;
        Ok(())
    }

    #[test]
    fn validates_original_and_modified_against_index() -> Result<()> {
        let dir = std::env::temp_dir().join(format!("ascnet-detect-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&dir)?;
        let path = dir.join("0123456789abcdef.uab");
        let original = b"original";
        let entry = bundle::Entry { file: "0123456789abcdef.uab".into(), sha1: fingerprint(original), size: original.len() as u64, svn: 0, flag: 0 };
        fs::write(&path, original)?;
        assert_eq!(state(&path, &entry)?, "original");
        fs::write(&path, b"modified")?;
        assert!(state(&path, &entry).is_err());
        fs::write(format!("{}.ascnet-backup", path.display()), original)?;
        assert_eq!(state(&path, &entry)?, "modified");
        fs::write(format!("{}.ascnet-backup", path.display()), b"wrong")?;
        assert!(state(&path, &entry).is_err());
        fs::remove_dir_all(dir)?;
        Ok(())
    }

    #[test]
    fn rejects_invalid_names_without_panicking() {
        assert!(safe_name("0123456789abcdef.uab"));
        assert!(!safe_name("../../invalid.uab"));
        assert!(!safe_name("ああああああ.uab"));
    }

    #[test]
    fn accepts_verified_modified_bundle_during_cache_recovery() {
        assert!(scan_state_is_eligible("original"));
        assert!(scan_state_is_eligible("modified"));
    }
}
