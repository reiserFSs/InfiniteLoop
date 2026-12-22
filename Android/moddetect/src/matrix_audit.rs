pub(super) fn audit_matrix(index: &Path, packaged: &Path, root: &Path, verify_present: bool, progress: Option<&Path>) -> Result<()> {
    let payload = decode_index(&read_bounded(index)?)?.payload;
    let rows = file_table(&payload)?.context("missing matrix table")?;
    let names: HashSet<_> = rows.iter().map(|row| row.file.as_str()).collect();
    if names.len() != rows.len() || rows.iter().any(|row| {
        row.file.is_empty() || row.file.split('.').any(str::is_empty)
            || !row.file.bytes().all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))
            || row.sha1.len() != 40 || !row.sha1.bytes().all(|b| b.is_ascii_hexdigit())
    }) {
        bail!("invalid file or checksum in matrix index");
    }
    let required = required_matrix_names(&payload, &names)?;
    let packaged: std::collections::HashMap<_, _> = index_table(&read_bounded(packaged)?)?
        .into_iter().map(|row| (row.file, row.sha1)).collect();

    let needs_file = |row: &Entry| {
        required.contains(row.file.as_str()) && (row.flag != 0
            || !packaged.get(&row.file).is_some_and(|sha| sha.eq_ignore_ascii_case(&row.sha1)))
    };
    let missing = |row: &Entry| {
        println!("{}\t{}\t{}\t{}\t{}", row.file, row.sha1, row.size, row.svn, row.flag);
    };
    let present = fs::read_dir(root)?.map(|entry| entry.map(|file| file.file_name()))
        .collect::<std::io::Result<HashSet<_>>>()?;
    if !verify_present {
        for row in &rows {
            if needs_file(row) && !present.contains(std::ffi::OsStr::new(&row.file)) {
                missing(row);
            }
        }
        println!("audit\t0\t0");
        return Ok(());
    }

    let total = rows.len();
    let (matched, changed, missing_rows) = inspect_matrix_files(root, &rows, &present, progress)?;
    for index in missing_rows {
        let row = &rows[index];
        if needs_file(row) {
            missing(row);
        }
    }
    if let Some(path) = progress {
        fs::write(path, format!("{total} {total}"))?;
    }
    println!("audit\t{matched}\t{changed}");
    Ok(())
}

fn inspect_matrix_files(root: &Path, rows: &[Entry], present: &HashSet<OsString>,
                        progress: Option<&Path>) -> Result<(usize, usize, Vec<usize>)> {
    use std::sync::mpsc;
    use std::time::Duration;

    const BATCH: usize = 16;
    const READ_BUFFER: usize = 256 * 1024;
    let workers = std::thread::available_parallelism().map_or(1, |count| count.get())
        .min(rows.len().div_ceil(BATCH).max(1));
    let cursor = AtomicUsize::new(0);
    let completed = AtomicUsize::new(0);

    let inspect = || -> Result<_> {
        let mut buffer = vec![0; READ_BUFFER];
        let mut matched = 0;
        let mut changed = 0;
        let mut absent = Vec::new();
        loop {
            let start = cursor.fetch_add(BATCH, Ordering::Relaxed);
            if start >= rows.len() { break; }
            let end = (start + BATCH).min(rows.len());
            for (offset, row) in rows[start..end].iter().enumerate() {
                if !present.contains(std::ffi::OsStr::new(&row.file)) {
                    absent.push(start + offset);
                    completed.fetch_add(1, Ordering::Relaxed);
                    continue;
                }
                let path = root.join(&row.file);
                match fs::symlink_metadata(&path) {
                    Ok(meta) if meta.is_file() && meta.len() == row.size => {
                        let mut file = fs::File::open(&path).with_context(|| format!("open {}", path.display()))?;
                        let mut digest = Sha1::new();
                        loop {
                            let count = file.read(&mut buffer).with_context(|| format!("read {}", path.display()))?;
                            if count == 0 { break; }
                            digest.update(&buffer[..count]);
                        }
                        if format!("{:x}", digest.finalize()).eq_ignore_ascii_case(&row.sha1) {
                            matched += 1;
                        } else {
                            changed += 1;
                        }
                    }
                    Ok(_) => changed += 1,
                    Err(error) if error.kind() == std::io::ErrorKind::NotFound => absent.push(start + offset),
                    Err(error) => return Err(error).with_context(|| format!("inspect {}", path.display())),
                }
                completed.fetch_add(1, Ordering::Relaxed);
            }
        }
        Ok((matched, changed, absent))
    };

    std::thread::scope(|scope| {
        let (send, receive) = mpsc::channel();
        let inspect = &inspect;
        for _ in 0..workers {
            let send = send.clone();
            scope.spawn(move || { let _ = send.send(inspect()); });
        }
        drop(send);

        let mut matched = 0;
        let mut changed = 0;
        let mut absent = Vec::new();
        let mut previous = 0;
        loop {
            match receive.recv_timeout(Duration::from_secs(3)) {
                Ok(result) => {
                    if result.is_err() { cursor.store(rows.len(), Ordering::Relaxed); }
                    let (worker_matched, worker_changed, mut worker_absent) = result?;
                    matched += worker_matched;
                    changed += worker_changed;
                    absent.append(&mut worker_absent);
                }
                Err(mpsc::RecvTimeoutError::Timeout) => {
                    let done = completed.load(Ordering::Relaxed);
                    if let Some(path) = progress.filter(|_| done != previous) {
                        fs::write(path, format!("{done} {}", rows.len()))?;
                    }
                    previous = done;
                }
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
            }
        }
        absent.sort_unstable();
        Ok((matched, changed, absent))
    })
}

fn required_matrix_names(payload: &[u8], known: &HashSet<&str>) -> Result<HashSet<String>> {
    for (start, markers) in payload.windows(2).enumerate() {
        if markers[0] != 0x96 || !matches!(markers[1], 0x80..=0x8f | 0xde | 0xdf) {
            continue;
        }
        let parse = || -> Result<HashSet<String>> {
            let mut offset = start + 1;
            for _ in 0..3 {
                offset = mp_skip(payload, offset, 0)?;
            }
            let mut required = HashSet::new();
            for _ in 0..2 {
                let (value, next) = msgpack(payload, offset, 0)?;
                let Value::Array(items) = value else { bail!("invalid mandatory matrix group"); };
                for item in items {
                    let Value::String(name) = item else { bail!("invalid mandatory matrix entry"); };
                    if !known.contains(name.as_str()) { bail!("mandatory resource missing from table"); }
                    required.insert(name);
                }
                offset = next;
            }
            mp_skip(payload, offset, 0)?;
            if required.is_empty() { bail!("empty mandatory matrix groups"); }
            Ok(required)
        };
        if let Ok(required) = parse() {
            return Ok(required);
        }
    }
    bail!("unrecognized matrix download groups");
}


#[cfg(test)]
mod matrix_scan_tests {
    use super::*;

    #[test]
    fn detailed_scan_counts_changed_files_and_keeps_missing_order() -> Result<()> {
        let root = std::env::temp_dir().join(format!("cradle-audit-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&root)?;
        let result = (|| -> Result<()> {
            let mut entries = Vec::new();
            let mut present = HashSet::new();
            let original = b"original bytes";
            let sha = format!("{:x}", Sha1::digest(original));
            for index in 0..80 {
                let file = format!("{index}.uab");
                if index != 9 && index != 57 {
                    let data: &[u8] = if index == 33 { b"modified bytes" } else { original };
                    fs::write(root.join(&file), data)?;
                    present.insert(OsString::from(&file));
                }
                entries.push(Entry { file, sha1: sha.clone(), size: original.len() as u64, svn: 1, flag: 0 });
            }

            let (matched, changed, missing) = inspect_matrix_files(&root, &entries, &present, None)?;
            assert_eq!((matched, changed, missing), (77, 1, vec![9, 57]));
            assert_eq!(fs::read(root.join("33.uab"))?, b"modified bytes");
            Ok(())
        })();
        fs::remove_dir_all(&root)?;
        result
    }
}
