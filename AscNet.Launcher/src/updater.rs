//! GitHub HTTPS/repository ownership is the release trust root, not a signing key.
#![cfg_attr(not(windows), allow(dead_code))]
#[cfg(not(target_os = "macos"))]
use anyhow::bail;
use anyhow::{ensure, Context, Result};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{collections::BTreeMap, fs::{self, File, OpenOptions}, io::{BufReader, BufWriter, Read, Write}, path::{Path, PathBuf}, process::Command, sync::{atomic::{AtomicUsize, Ordering}, LazyLock}, time::Duration};
#[cfg(windows)]
use std::time::Instant;
use crate::package::sha256_file;

// Launchers 1.0.8 through 1.0.24 reject an archive that is not exactly these seven names.
// The script is not started. Setup runs inside this executable.
const FILES: [&str; 7] = ["AscNetLauncher.exe", "background.bmp", "background.mp4", "background.wav", "launcher.json", "setup-local.ps1", "supported-client.json"];
/// Accepted but not required (the GPL text). Older launchers reject an eighth member, so the first release that
/// accepts it still ships the seven-file archive; LICENSE joins the archive one release later (Docs/development.md).
const LICENSE: &str = "LICENSE";
/// The release asset this platform updates from. Windows keeps its one `AscNetLauncher.zip`; the Mac build is a
/// separate asset so the Windows rule (exactly one `AscNetLauncher.zip`) and old Windows launchers are untouched.
#[cfg(not(target_os = "macos"))]
const ASSET: &str = "AscNetLauncher.zip";
#[cfg(target_os = "macos")]
const ASSET: &str = "AscNetLauncher-macOS.zip";
const MAX_ARCHIVE: u64 = 128 * 1024 * 1024;
const MAX_EXPANDED: u64 = 256 * 1024 * 1024;
const IO_BUF_BYTES: usize = 256 * 1024;
const MULTISTREAM_THRESHOLD: u64 = 16 * 1024 * 1024;
const DOWNLOAD_STREAMS: u64 = 4;
const TRANSACTION: &str = ".ascnet-launcher-update";
// Retained in the executable and checked without executing downloaded code.
static VERSION_MARKER: &str = concat!("ASCNET_LAUNCHER_VERSION=", env!("CARGO_PKG_VERSION"), "\0");

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Release {
    pub version: String,
    url: String,
    digest: String,
    size: u64,
}

#[derive(Debug)]
pub struct StagedUpdate { root: PathBuf }
impl Drop for StagedUpdate {
    fn drop(&mut self) { let _ = fs::remove_dir_all(&self.root); }
}

/// Why automatic updates are off for this launch, if they are.
pub fn updates_suppressed() -> Option<&'static str> {
    if std::env::var_os("ASCNET_DISABLE_AUTOMATIC_UPDATES").is_some_and(|value| value == "1") {
        Some("ASCNET_DISABLE_AUTOMATIC_UPDATES=1 is set in the environment")
    } else if std::env::args().any(|arg| arg == "--self-update-rolled-back") {
        Some("the previous launcher update was rolled back (started with --self-update-rolled-back); the next normal start checks again")
    } else {
        None
    }
}

pub fn acknowledge_startup() -> Result<()> {
    if std::env::args().any(|arg| arg == "--self-update-health") {
        synced_write(&install_dir()?.join(TRANSACTION).join("committed"), b"healthy")?;
    }
    Ok(())
}

#[derive(Serialize, Deserialize)]
struct Journal {
    release: Release,
    files: BTreeMap<String, String>,
    old: BTreeMap<String, Option<String>>,
}

fn repository_path(repository: &str) -> Result<String> {
    let path = repository.strip_prefix("https://github.com/").context("repository must use https://github.com/owner/repository")?.trim_end_matches('/');
    let path = path.strip_suffix(".git").unwrap_or(path);
    let parts: Vec<_> = path.split('/').collect();
    ensure!(parts.len() == 2 && parts.iter().all(|p| !p.is_empty() && *p != "." && *p != ".." && p.bytes().all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))), "invalid GitHub repository");
    Ok(path.to_owned())
}

fn stable_version(value: &str) -> Option<semver::Version> {
    let version = semver::Version::parse(value.strip_prefix('v').unwrap_or(value)).ok()?;
    (version.pre.is_empty() && version.build.is_empty()).then_some(version)
}

fn client() -> Result<&'static reqwest::blocking::Client> {
    static CLIENT: LazyLock<std::result::Result<reqwest::blocking::Client, String>> = LazyLock::new(|| {
        crate::download::wine_safe(
            reqwest::blocking::Client::builder()
                .https_only(true)
                .tcp_nodelay(true)
                .user_agent(concat!("AscNetLauncher/", env!("CARGO_PKG_VERSION")))
                .connect_timeout(Duration::from_secs(15))
                .timeout(Duration::from_secs(180))
                .redirect(reqwest::redirect::Policy::custom(|attempt| {
                    let url = attempt.url();
                    if attempt.previous().len() < 5
                        && url.scheme() == "https"
                        && url.port_or_known_default() == Some(443)
                        && matches!(url.host_str(), Some("github.com" | "api.github.com" | "release-assets.githubusercontent.com" | "objects.githubusercontent.com"))
                    {
                        attempt.follow()
                    } else {
                        attempt.error("untrusted release redirect")
                    }
                })),
        )
        .build()
        .map_err(|e| e.to_string())
    });
    CLIENT.as_ref().map_err(|e| anyhow::anyhow!("{e}"))
}

#[derive(Deserialize)]
struct ApiRelease { tag_name: String, draft: bool, prerelease: bool, assets: Vec<ApiAsset> }
#[derive(Deserialize)]
struct ApiAsset { name: String, browser_download_url: String, size: u64, digest: Option<String>, state: String }

pub fn check(repository: &str, current_version: &str) -> Result<Option<Release>> {
    let repository = repository_path(repository)?;
    let current = stable_version(current_version).context("compiled launcher version is not stable semver")?;
    let mut response = client()?.get(format!("https://api.github.com/repos/{repository}/releases?per_page=100"))
        .header("Accept", "application/vnd.github+json").header("X-GitHub-Api-Version", "2022-11-28").send()?.error_for_status()?;
    let length = response.content_length();
    let bytes = crate::download::read_body(&mut response, length, 2 * 1024 * 1024)?;
    ensure!(bytes.len() <= 2 * 1024 * 1024, "release metadata exceeds limit");
    if let Some(n) = length {
        ensure!(bytes.len() as u64 == n, "release metadata ended after {} bytes, expected {n}", bytes.len());
    }
    let releases: Vec<ApiRelease> = serde_json::from_slice(&bytes)?;
    let Some((version, release)) = releases.into_iter().filter(|r| !r.draft && !r.prerelease)
        // A release published without a macOS build is no update for a Mac.
        .filter(|r| cfg!(not(target_os = "macos")) || r.assets.iter().any(|a| a.name == ASSET))
        .filter_map(|r| stable_version(&r.tag_name).map(|v| (v, r))).filter(|(v, _)| v > &current).max_by(|a,b| a.0.cmp(&b.0)) else { return Ok(None) };
    let assets: Vec<_> = release.assets.into_iter().filter(|a| a.name == ASSET).collect();
    ensure!(assets.len() == 1, "release must contain exactly one {ASSET}");
    let asset = &assets[0];
    ensure!(asset.state == "uploaded" && asset.size > 0 && asset.size <= MAX_ARCHIVE, "invalid release asset size/state");
    let digest = asset.digest.as_deref().and_then(|d| d.strip_prefix("sha256:")).context("GitHub asset SHA-256 digest is required")?;
    ensure!(digest.len() == 64 && digest.bytes().all(|b| b.is_ascii_hexdigit()), "invalid GitHub SHA-256 digest");
    let expected = format!("https://github.com/{repository}/releases/download/{}/{ASSET}", release.tag_name);
    ensure!(asset.browser_download_url == expected, "release asset URL does not match repository/tag");
    Ok(Some(Release { version: version.to_string(), url: expected, digest: digest.to_ascii_lowercase(), size: asset.size }))
}

/// Provenance is judged against this repository only, never the configurable `repositoryUrl`: a fork that points its
/// launcher at its own releases must not be able to call itself official.
const OFFICIAL_REPOSITORY: &str = "reiserFSs/InfiniteLoop";
/// Extra release asset: `<sha256>  <name>` lines, one per launcher executable the workflow built. The updater ignores
/// every asset but `ASSET`, so launchers that predate it are unaffected.
const MANIFEST: &str = "AscNetLauncher.sha256";
const MAX_MANIFEST: u64 = 4096;
/// This platform's line in the manifest (the Windows exe, or the macOS app's binary).
#[cfg(windows)]
const MANIFEST_ENTRY: &str = "AscNetLauncher.exe";
#[cfg(not(windows))]
const MANIFEST_ENTRY: &str = "AscNetLauncher-macOS";

/// `Some(true)` when the manifest lists this executable's hash, `Some(false)` when it lists a different one for this
/// platform, `None` when there is nothing to compare (no manifest, or no line for this platform).
fn judge_build(manifest: Option<&str>, entry: &str, own_sha256: &str) -> Option<bool> {
    let listed = manifest?.lines().find_map(|line| {
        let (hash, name) = line.split_once(char::is_whitespace)?;
        (name.trim().trim_start_matches('*') == entry).then_some(hash)
    })?;
    Some(listed.eq_ignore_ascii_case(own_sha256))
}

fn official_manifest(version: &str) -> Result<Option<String>> {
    let http = client()?;
    let response = http.get(format!("https://api.github.com/repos/{OFFICIAL_REPOSITORY}/releases/tags/{version}"))
        .header("Accept", "application/vnd.github+json").header("X-GitHub-Api-Version", "2022-11-28").send()?;
    if response.status() == reqwest::StatusCode::NOT_FOUND { return Ok(None); }
    let mut response = response.error_for_status()?;
    let length = response.content_length();
    let release: ApiRelease = serde_json::from_slice(&crate::download::read_body(&mut response, length, 2 * 1024 * 1024)?)?;
    ensure!(release.tag_name == version && !release.draft && !release.prerelease, "not a published release of {version}");
    let Some(asset) = release.assets.iter().find(|a| a.name == MANIFEST) else { return Ok(None) };
    let url = format!("https://github.com/{OFFICIAL_REPOSITORY}/releases/download/{version}/{MANIFEST}");
    ensure!(asset.state == "uploaded" && asset.size > 0 && asset.size <= MAX_MANIFEST && asset.browser_download_url == url, "invalid manifest asset");
    let mut response = http.get(url).send()?.error_for_status()?;
    let length = response.content_length();
    Ok(Some(String::from_utf8(crate::download::read_body(&mut response, length, MAX_MANIFEST as usize)?)?))
}

/// Whether this executable is the one the official release of `version` published. Best effort: offline, an API
/// failure, a missing release or manifest all give `None` (nothing is shown, nothing is blocked).
pub fn official_build(version: &str) -> Option<bool> {
    let judged = std::thread::scope(|s| -> Result<Option<bool>> {
        let own_hash = s.spawn(|| -> Result<String> { sha256_file(&std::env::current_exe()?) });
        let Some(manifest) = official_manifest(version)? else { return Ok(None) };
        let own = own_hash.join().map_err(|_| anyhow::anyhow!("hash worker panicked"))??;
        Ok(judge_build(Some(&manifest), MANIFEST_ENTRY, &own))
    });
    match judged {
        Ok(verdict) => verdict,
        Err(error) => {
            let _ = crate::local::launcher_log(&format!("Build provenance not checked: {error:#}"));
            None
        }
    }
}

fn regular(path: &Path) -> Result<()> {
    let metadata = fs::symlink_metadata(path)?;
    ensure!(metadata.is_file() && !metadata.file_type().is_symlink(), "not a regular file: {}", path.display());
    #[cfg(windows)] {
        use std::os::windows::fs::MetadataExt;
        ensure!(metadata.file_attributes() & 0x400 == 0, "reparse file refused");
    }
    Ok(())
}
fn directory(path: &Path) -> Result<()> {
    for ancestor in path.ancestors() {
        let metadata = fs::symlink_metadata(ancestor)?;
        #[cfg(windows)] {
            use std::os::windows::fs::MetadataExt;
            let attributes = metadata.file_attributes();
            // Rust reports a Wine bind-mount junction as a symlink, so `is_dir()` is false.
            let allows = attributes & 0x10 != 0
                && (attributes & 0x400 == 0 || crate::install::wine_mount_keeps_its_path(ancestor));
            ensure!(allows, "reparse directory refused");
        }
        #[cfg(not(windows))]
        ensure!(metadata.is_dir() && !metadata.file_type().is_symlink(), "linked update directory refused");
    }
    Ok(())
}
#[cfg(not(target_os = "macos"))]
fn install_dir() -> Result<PathBuf> {
    let exe = std::env::current_exe()?;
    ensure!(exe.file_name().and_then(|s| s.to_str()) == Some("AscNetLauncher.exe"), "self-update requires AscNetLauncher.exe deployment");
    let root = exe.parent().context("launcher has no directory")?.to_path_buf();
    directory(&root)?;
    Ok(root)
}
/// macOS: the folder holding `AscNet Launcher.app`; staging, backups and the replacement all happen there, on one volume.
#[cfg(target_os = "macos")]
fn install_dir() -> Result<PathBuf> {
    let bundle = bundle_dir()?;
    Ok(bundle.parent().context("launcher app has no directory")?.to_path_buf())
}
fn synced_write(path: &Path, bytes: &[u8]) -> Result<()> {
    ensure!(!path.exists(), "durable update record already exists");
    let temporary = path.with_extension(format!("tmp-{}", uuid::Uuid::new_v4()));
    let mut file = OpenOptions::new().write(true).create_new(true).open(&temporary)?;
    file.write_all(bytes)?;
    file.sync_all()?;
    drop(file);
    replace(&temporary, path)?;
    Ok(())
}
fn extract(archive: &Path, target: &Path, version: &str) -> Result<BTreeMap<String, String>> {
    let mut zip = zip::ZipArchive::new(BufReader::with_capacity(IO_BUF_BYTES, File::open(archive)?))?;
    ensure!(zip.len() == FILES.len() || zip.len() == FILES.len() + 1, "launcher ZIP must contain exactly {} flat files, or those plus {LICENSE}", FILES.len());
    let mut seen = std::collections::BTreeSet::new();
    let mut expanded = 0u64;
    let mut plan = Vec::with_capacity(zip.len());
    for index in 0..zip.len() {
        let member = zip.by_index(index)?;
        let name = member.name().to_owned();
        ensure!((FILES.contains(&name.as_str()) || name == LICENSE) && seen.insert(name.clone()), "unexpected or duplicate ZIP member: {name}");
        ensure!(!member.is_dir() && member.unix_mode().map_or(true, |m| m & 0o170000 == 0 || m & 0o170000 == 0o100000), "nonregular ZIP member");
        ensure!(matches!(member.compression(), zip::CompressionMethod::Stored | zip::CompressionMethod::Deflated), "unsupported ZIP compression");
        expanded = expanded.checked_add(member.size()).context("expanded size overflow")?;
        ensure!(member.size() > 0 && member.size() <= MAX_ARCHIVE && expanded <= MAX_EXPANDED, "launcher ZIP exceeds expanded size limit");
        plan.push((index, name, member.size()));
    }
    drop(zip);
    let workers = std::thread::available_parallelism().map_or(4, |n| n.get()).clamp(1, 4).min(plan.len().max(1));
    let next = AtomicUsize::new(0);
    let results: Vec<Result<Vec<(String, String)>>> = std::thread::scope(|s| {
        let plan_ref = &plan;
        let next_ref = &next;
        let handles: Vec<_> = (0..workers)
            .map(|_| {
                s.spawn(move || -> Result<Vec<(String, String)>> {
                    let mut zip = zip::ZipArchive::new(BufReader::with_capacity(IO_BUF_BYTES, File::open(archive)?))?;
                    let mut buf = vec![0u8; IO_BUF_BYTES];
                    let mut local = Vec::new();
                    loop {
                        let i = next_ref.fetch_add(1, Ordering::Relaxed);
                        let Some(&(index, ref name, expected)) = plan_ref.get(i) else { break };
                        let mut member = zip.by_index(index)?;
                        let file = OpenOptions::new().write(true).create_new(true).open(target.join(name))?;
                        let mut writer = BufWriter::with_capacity(IO_BUF_BYTES, file);
                        let mut hasher = Sha256::new();
                        let is_exe = name == FILES[0];
                        let mut exe_bytes = if is_exe { Vec::with_capacity(expected as usize) } else { Vec::new() };
                        let mut copied = 0u64;
                        let mut limited = (&mut member).take(expected + 1);
                        loop {
                            let n = limited.read(&mut buf)?;
                            if n == 0 { break; }
                            copied += n as u64;
                            ensure!(copied <= expected, "ZIP member size mismatch");
                            hasher.update(&buf[..n]);
                            writer.write_all(&buf[..n])?;
                            if is_exe {
                                exe_bytes.extend_from_slice(&buf[..n]);
                            }
                        }
                        ensure!(copied == expected, "ZIP member size mismatch");
                        let file = writer.into_inner()?;
                        file.sync_all()?;
                        if is_exe {
                            verify_version_bytes(&exe_bytes, version)?;
                        }
                        local.push((name.clone(), format!("{:x}", hasher.finalize())));
                    }
                    Ok(local)
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap()).collect()
    });
    let mut hashes = BTreeMap::new();
    for batch in results {
        for (name, digest) in batch? {
            hashes.insert(name, digest);
        }
    }
    Ok(hashes)
}
fn verify_version_bytes(bytes: &[u8], version: &str) -> Result<()> {
    ensure!(bytes.starts_with(b"MZ"), "launcher asset is not a Windows executable");
    let marker = format!("ASCNET_LAUNCHER_VERSION={version}\0");
    ensure!(bytes.windows(marker.len()).any(|w| w == marker.as_bytes()), "release tag does not match embedded launcher version");
    Ok(())
}
fn verify_version(exe: &Path, version: &str) -> Result<()> {
    regular(exe)?;
    ensure!(fs::metadata(exe)?.len() <= MAX_ARCHIVE, "executable too large");
    verify_version_bytes(&fs::read(exe)?, version)
}

fn write_all_at(file: &File, mut buf: &[u8], mut offset: u64) -> std::io::Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::FileExt;
        file.write_all_at(buf, offset)?;
        let _ = (&mut buf, &mut offset);
        Ok(())
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::FileExt;
        while !buf.is_empty() {
            let n = file.seek_write(buf, offset)?;
            if n == 0 {
                return Err(std::io::Error::new(std::io::ErrorKind::WriteZero, "failed to write chunk"));
            }
            buf = &buf[n..];
            offset += n as u64;
        }
        Ok(())
    }
}

/// Downloads the release archive, refusing any size or SHA-256 that differs from GitHub's digest.
fn download(release: &Release, archive: &Path) -> Result<()> {
    let http = client()?;
    if release.size >= MULTISTREAM_THRESHOLD {
        let chunk = release.size.div_ceil(DOWNLOAD_STREAMS);
        let first_end = (chunk - 1).min(release.size - 1);
        let first = http
            .get(&release.url)
            .header(reqwest::header::RANGE, format!("bytes=0-{first_end}"))
            .timeout(Duration::from_secs(2 * 60 * 60))
            .send()?
            .error_for_status()?;
        if first.status() == reqwest::StatusCode::PARTIAL_CONTENT {
            let file = OpenOptions::new().read(true).write(true).create_new(true).open(archive)?;
            file.set_len(release.size)?;
            let mut ranges = Vec::new();
            let mut start = first_end + 1;
            while start < release.size {
                let end = (start + chunk - 1).min(release.size - 1);
                ranges.push((start, end));
                start = end + 1;
            }
            let file_ref = &file;
            let url = release.url.as_str();
            let stream_results: Vec<Result<()>> = std::thread::scope(|s| {
                let handles: Vec<_> = ranges
                    .into_iter()
                    .map(|(s_start, s_end)| {
                        s.spawn(move || -> Result<()> {
                            let mut resp = http
                                .get(url)
                                .header(reqwest::header::RANGE, format!("bytes={s_start}-{s_end}"))
                                .timeout(Duration::from_secs(2 * 60 * 60))
                                .send()?
                                .error_for_status()?;
                            ensure!(resp.status() == reqwest::StatusCode::PARTIAL_CONTENT, "range request was not honored");
                            let expected = s_end - s_start + 1;
                            let mut buf = vec![0u8; IO_BUF_BYTES];
                            let mut written = 0u64;
                            while written < expected {
                                let want = buf.len().min((expected - written) as usize);
                                let n = resp.read(&mut buf[..want])?;
                                if n == 0 { break; }
                                write_all_at(file_ref, &buf[..n], s_start + written)?;
                                written += n as u64;
                            }
                            ensure!(written == expected, "release range ended early");
                            Ok(())
                        })
                    })
                    .collect();
                let mut first = first;
                let first_res = (|| -> Result<()> {
                    let expected = first_end + 1;
                    let mut buf = vec![0u8; IO_BUF_BYTES];
                    let mut written = 0u64;
                    while written < expected {
                        let want = buf.len().min((expected - written) as usize);
                        let n = first.read(&mut buf[..want])?;
                        if n == 0 { break; }
                        write_all_at(file_ref, &buf[..n], written)?;
                        written += n as u64;
                    }
                    ensure!(written == expected, "release range ended early");
                    Ok(())
                })();
                let mut out = vec![first_res];
                for h in handles {
                    out.push(h.join().unwrap());
                }
                out
            });
            for r in stream_results {
                r?;
            }
            file.sync_all()?;
            drop(file);
            ensure!(sha256_file(archive)? == release.digest, "release SHA-256/size verification failed");
            return Ok(());
        }
        return finish_single_stream(first, release, archive);
    }
    // Metadata keeps the client's 180 s total; the ~93 MB asset needs slow-link headroom.
    let response = http.get(&release.url).timeout(Duration::from_secs(2 * 60 * 60)).send()?.error_for_status()?;
    finish_single_stream(response, release, archive)
}

fn finish_single_stream(mut response: reqwest::blocking::Response, release: &Release, archive: &Path) -> Result<()> {
    if let Some(length) = response.content_length() { ensure!(length == release.size, "release Content-Length mismatch"); }
    let file = OpenOptions::new().write(true).create_new(true).open(archive)?;
    let mut output = BufWriter::with_capacity(IO_BUF_BYTES, file);
    let mut hash = Sha256::new();
    let mut buffer = vec![0u8; IO_BUF_BYTES];
    let mut size = 0u64;
    while size < release.size {
        let want = buffer.len().min((release.size - size) as usize);
        let n = response.read(&mut buffer[..want])?;
        if n == 0 { break; }
        size += n as u64;
        hash.update(&buffer[..n]);
        output.write_all(&buffer[..n])?;
    }
    output.into_inner()?.sync_all()?;
    ensure!(size == release.size && format!("{:x}", hash.finalize()) == release.digest, "release SHA-256/size verification failed");
    Ok(())
}

pub fn stage(release: &Release) -> Result<StagedUpdate> {
    let install = install_dir()?;
    ensure!(!install.join(TRANSACTION).exists(), "a launcher update needs recovery first");
    let root = install.join(format!(".ascnet-stage-{}", uuid::Uuid::new_v4()));
    fs::create_dir(&root)?;
    let result = (|| -> Result<()> {
        let archive = root.join("release.zip");
        download(release, &archive)?;
        fs::create_dir(root.join("new"))?;
        #[cfg(target_os = "macos")]
        extract_bundle(&archive, &root.join("new"), &release.version)?;
        #[cfg(not(target_os = "macos"))]
        {
            let files = extract(&archive, &root.join("new"), &release.version)?;
            let journal = Journal { release: release.clone(), files, old: BTreeMap::new() };
            synced_write(&root.join("staged.json"), &serde_json::to_vec(&journal)?)?;
        }
        Ok(())
    })();
    if result.is_err() { let _ = fs::remove_dir_all(&root); }
    result?;
    Ok(StagedUpdate { root })
}

fn read_journal(root: &Path, name: &str) -> Result<Journal> {
    directory(root)?;
    let path = root.join(name);
    regular(&path)?;
    ensure!(fs::metadata(&path)?.len() < 16384, "update journal too large");
    let journal: Journal = serde_json::from_slice(&fs::read(path)?)?;
    ensure!(journal.files.len() <= FILES.len() + 1 && FILES.iter().all(|n| journal.files.contains_key(*n)) && journal.files.keys().all(|n| FILES.contains(&n.as_str()) || n == LICENSE), "invalid update file set");
    ensure!(journal.old.keys().all(|n| (FILES.contains(&n.as_str()) || n == LICENSE) && n != "launcher.json"), "invalid backup file set");
    ensure!(name != "journal.json" || journal.old.len() == journal.files.len() - 1, "incomplete backup journal");
    ensure!(stable_version(&journal.release.version).is_some(), "invalid journal version");
    Ok(journal)
}
fn verify_files(root: &Path, files: &BTreeMap<String, String>) -> Result<()> {
    directory(root)?;
    if files.len() <= 1 {
        for (name, hash) in files {
            regular(&root.join(name))?;
            ensure!(sha256_file(&root.join(name))? == *hash, "update file changed: {name}");
        }
        return Ok(());
    }
    let items: Vec<(&str, &str)> = files.iter().map(|(n, h)| (n.as_str(), h.as_str())).collect();
    let results: Vec<Result<()>> = std::thread::scope(|s| {
        let handles: Vec<_> = items
            .into_iter()
            .map(|(name, hash)| {
                s.spawn(move || {
                    let path = root.join(name);
                    regular(&path)?;
                    ensure!(sha256_file(&path)? == hash, "update file changed: {name}");
                    Ok(())
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap()).collect()
    });
    for r in results {
        r?;
    }
    Ok(())
}

pub fn launch_update(staged: StagedUpdate) -> Result<()> {
    #[cfg(not(any(windows, target_os = "macos")))] { let _ = staged; bail!("self-update is supported on Windows and macOS only") }
    #[cfg(target_os = "macos")] { swap_bundle(staged) }
    #[cfg(windows)] {
        let install = install_dir()?;
        ensure!(staged.root.parent() == Some(install.as_path()), "staging directory is not beside launcher");
        let journal = read_journal(&staged.root, "staged.json")?;
        verify_files(&staged.root.join("new"), &journal.files)?;
        let transaction = install.join(TRANSACTION);
        ensure!(!transaction.exists(), "update transaction already exists");
        fs::rename(&staged.root, &transaction)?;
        if let Err(error) = spawn_worker(&install, &transaction) {
            // No mutation is possible until this process exits; leave staging recoverable.
            return Err(error);
        }
        Ok(())
    }
}

#[cfg(windows)]
fn spawn_worker(install: &Path, transaction: &Path) -> Result<()> {
    use std::os::windows::process::CommandExt;
    let helper_root = install.join(format!(".ascnet-worker-{}", uuid::Uuid::new_v4()));
    fs::create_dir(&helper_root)?;
    synced_write(&helper_root.join("owner"), b"AscNet launcher update helper")?;
    let helper = helper_root.join("helper.exe");
    fs::copy(std::env::current_exe()?, &helper)?;
    ensure!(sha256_file(&helper)? == sha256_file(&std::env::current_exe()?)?, "helper copy verification failed");
    OpenOptions::new().write(true).open(&helper)?.sync_all()?;
    let ready = transaction.join("ready");
    if ready.exists() { regular(&ready)?; fs::remove_file(&ready)?; }
    let mut child = Command::new(helper).args(["--self-update-worker", &std::process::id().to_string()]).arg(install)
        .creation_flags(0x08000000).spawn().context("starting launcher replacement helper")?;
    let deadline = Instant::now() + Duration::from_secs(15);
    loop {
        if ready.is_file() { return Ok(()); }
        if let Some(status) = child.try_wait()? { bail!("update helper exited before readiness: {status}"); }
        if Instant::now() >= deadline { child.kill()?; child.wait()?; bail!("update helper readiness timed out"); }
        std::thread::sleep(Duration::from_millis(25));
    }
}

// Windows rename cannot replace an existing target; MoveFileEx is atomic on the same volume.
fn replace(source: &Path, target: &Path) -> Result<()> {
    #[cfg(windows)] {
        use std::os::windows::ffi::OsStrExt;
        use windows::{core::PCWSTR, Win32::Storage::FileSystem::{MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH}};
        let source: Vec<_> = source.as_os_str().encode_wide().chain(Some(0)).collect();
        let target: Vec<_> = target.as_os_str().encode_wide().chain(Some(0)).collect();
        unsafe { MoveFileExW(PCWSTR(source.as_ptr()), PCWSTR(target.as_ptr()), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)?; }
    }
    #[cfg(not(windows))] fs::rename(source, target)?;
    Ok(())
}
fn rollback(install: &Path, root: &Path, journal: &Journal) -> Result<()> {
    directory(install)?;
    directory(&root.join("old"))?;
    for (name, hash) in &journal.old {
        let target = install.join(name);
        if target.exists() { regular(&target)?; }
        if let Some(hash) = hash {
            let backup = root.join("old").join(name);
            regular(&backup)?;
            ensure!(sha256_file(&backup)? == *hash, "rollback backup corrupted: {name}");
            let temporary = root.join(format!("restore-{name}"));
            if temporary.exists() { regular(&temporary)?; fs::remove_file(&temporary)?; }
            fs::copy(&backup, &temporary)?;
            OpenOptions::new().write(true).open(&temporary)?.sync_all()?;
            replace(&temporary, &target)?;
        } else if target.exists() { fs::remove_file(target)?; }
    }
    Ok(())
}

#[cfg(windows)]
fn worker(pid: u32, install: &Path) -> Result<()> {
    use windows::{core::w, Win32::{Foundation::{CloseHandle, WAIT_OBJECT_0, WAIT_ABANDONED, WAIT_TIMEOUT}, System::Threading::{CreateMutexW, OpenProcess, WaitForSingleObject, PROCESS_SYNCHRONIZE}}};
    use std::os::windows::ffi::OsStringExt;
    use windows::{core::PWSTR, Win32::System::Threading::{QueryFullProcessImageNameW, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION}};
    struct Handle(windows::Win32::Foundation::HANDLE);
    impl Drop for Handle { fn drop(&mut self) { unsafe { let _ = CloseHandle(self.0); } } }
    directory(install)?;
    let root = install.join(TRANSACTION);
    directory(&root)?;
    let executable = std::env::current_exe()?;
    let helper_root = executable.parent().context("helper has no directory")?;
    directory(helper_root)?;
    ensure!(helper_root.parent() == Some(install) && helper_root.file_name().and_then(|n| n.to_str()).and_then(|n| n.strip_prefix(".ascnet-worker-")).is_some_and(|n| uuid::Uuid::parse_str(n).is_ok()), "worker must run from its owned helper directory");
    let mutex = Handle(unsafe { CreateMutexW(None, false, w!("Local\\AscNetLauncherSelfUpdate"))? });
    let locked = unsafe { WaitForSingleObject(mutex.0, 0) };
    ensure!(locked == WAIT_OBJECT_0 || locked == WAIT_ABANDONED, "another launcher update helper is active");
    use windows::Win32::System::Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS};
    let snapshot = Handle(unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)? });
    let mut entry = PROCESSENTRY32W { dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32, ..Default::default() };
    unsafe { Process32FirstW(snapshot.0, &mut entry)?; }
    loop {
        if entry.th32ProcessID == std::process::id() {
            ensure!(entry.th32ParentProcessID == pid, "update helper was not spawned by the named launcher");
            break;
        }
        unsafe { Process32NextW(snapshot.0, &mut entry).context("locating update helper parent")?; }
    }
    let parent = Handle(unsafe { OpenProcess(PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid)? });
    ensure!(unsafe { WaitForSingleObject(parent.0, 0) } == WAIT_TIMEOUT, "parent exited before helper acquired its handle");
    let mut image = vec![0u16; 32768];
    let mut length = image.len() as u32;
    unsafe { QueryFullProcessImageNameW(parent.0, PROCESS_NAME_WIN32, PWSTR(image.as_mut_ptr()), &mut length)?; }
    let image = PathBuf::from(std::ffi::OsString::from_wide(&image[..length as usize]));
    ensure!(fs::canonicalize(&image)? == fs::canonicalize(install.join(FILES[0]))?, "update parent is not the installed launcher");
    ensure!(sha256_file(&image)? == sha256_file(&executable)?, "update helper is not a copy of its parent");
    synced_write(&root.join("ready"), b"ready")?;
    ensure!(unsafe { WaitForSingleObject(parent.0, 120_000) } == WAIT_OBJECT_0, "launcher did not exit for update");
    let ui = Handle(unsafe { CreateMutexW(None, false, w!("Local\\AscNetLauncherUI"))? });
    let ui_wait = unsafe { WaitForSingleObject(ui.0, 0) };
    ensure!(ui_wait == WAIT_OBJECT_0 || ui_wait == WAIT_ABANDONED, "another launcher UI is still active");
    drop(ui);
    let outcome = (|| -> Result<()> {
    let recovering = root.join("journal.json").exists();
    let mut journal = read_journal(&root, if recovering { "journal.json" } else { "staged.json" })?;
    if recovering {
        let committed = root.join("committed").exists();
        if !committed {
            rollback(install, &root, &journal)?;
        } else {
            let managed = journal.files.iter().filter(|(n, _)| n.as_str() != "launcher.json").map(|(n,h)| (n.clone(),h.clone())).collect();
            verify_files(install, &managed)?;
            verify_version(&install.join(FILES[0]), &journal.release.version)?;
        }
        retire(&root)?;
        relaunch(install, Some("--self-update-rolled-back"))?;
        return Ok(());
    }
    verify_files(&root.join("new"), &journal.files)?;
    verify_version(&root.join("new").join(FILES[0]), &journal.release.version)?;
    if root.join("old").exists() {
        directory(&root.join("old"))?;
        fs::remove_dir_all(root.join("old"))?;
    }
    fs::create_dir(root.join("old"))?;
    let old_dir = root.join("old");
    let old_dir = old_dir.as_path();
    let names: Vec<String> = journal.files.keys().filter(|n| n.as_str() != "launcher.json").cloned().collect();
    let backups: Vec<Result<(String, Option<String>)>> = std::thread::scope(|s| {
        let handles: Vec<_> = names
            .into_iter()
            .map(|name| {
                s.spawn(move || -> Result<(String, Option<String>)> {
                    let target = install.join(&name);
                    let hash = if target.exists() {
                        regular(&target)?;
                        let backup = old_dir.join(&name);
                        let mut src = File::open(&target)?;
                        let dst = OpenOptions::new().write(true).create_new(true).open(&backup)?;
                        let mut writer = BufWriter::with_capacity(IO_BUF_BYTES, dst);
                        let mut hasher = Sha256::new();
                        let mut buf = vec![0u8; IO_BUF_BYTES];
                        loop {
                            let n = src.read(&mut buf)?;
                            if n == 0 { break; }
                            hasher.update(&buf[..n]);
                            writer.write_all(&buf[..n])?;
                        }
                        writer.into_inner()?.sync_all()?;
                        let hash = format!("{:x}", hasher.finalize());
                        ensure!(sha256_file(&backup)? == hash, "backup verification failed");
                        Some(hash)
                    } else {
                        None
                    };
                    Ok((name, hash))
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap()).collect()
    });
    for entry in backups {
        let (name, hash) = entry?;
        journal.old.insert(name, hash);
    }
    // The immutable journal and every backup are durable before the first replacement.
    synced_write(&root.join("journal.json"), &serde_json::to_vec(&journal)?)?;
    let result = (|| -> Result<()> {
        for name in journal.files.keys().map(String::as_str).filter(|n| *n != "launcher.json") {
            let target = install.join(name);
            if target.exists() { regular(&target)?; }
            replace(&root.join("new").join(name), &target)?;
        }
        let managed = journal.files.iter().filter(|(n, _)| n.as_str() != "launcher.json").map(|(n,h)| (n.clone(),h.clone())).collect();
        verify_files(install, &managed)?;
        let mut child = relaunch(install, Some("--self-update-health"))?;
        let deadline = Instant::now() + Duration::from_secs(30);
        loop {
            if root.join("committed").is_file() { return Ok(()); }
            if child.try_wait()?.is_some() { bail!("updated launcher exited before startup acknowledgment"); }
            if Instant::now() >= deadline { child.kill()?; child.wait()?; bail!("updated launcher startup acknowledgment timed out"); }
            std::thread::sleep(Duration::from_millis(50));
        }
    })();
    if let Err(error) = result {
        rollback(install, &root, &journal)?;
        let _ = crate::local::launcher_log(&format!("Launcher update rolled back: {error:#}"));
        retire(&root)?;
        relaunch(install, Some("--self-update-rolled-back"))?;
        return Ok(());
    }
    retire(&root)?;
    Ok(())
    })();
    if outcome.is_err() && root.exists() && !root.join("journal.json").exists() {
        // No managed file can have changed before the durable journal exists.
        retire(&root)?;
        relaunch(install, Some("--self-update-rolled-back"))?;
    }
    outcome
}

#[cfg(windows)]
fn relaunch(install: &Path, argument: Option<&str>) -> Result<std::process::Child> {
    let mut command = Command::new(install.join(FILES[0]));
    if let Some(argument) = argument { command.arg(argument); }
    Ok(command.current_dir(install).spawn()?)
}
#[cfg(windows)]
fn retire(root: &Path) -> Result<()> {
    // Move the completed transaction out of the recovery slot before any relaunch.
    // A later ordinary startup removes these verified, update-owned leftovers.
    fs::rename(root, root.with_file_name(format!(".ascnet-update-done-{}", uuid::Uuid::new_v4())))?;
    Ok(())
}

/// Must run before logging, UI initialization, or any game/server operation.
/// Returns true when this process is an internal worker or must exit for recovery.
pub fn startup() -> Result<bool> {
    std::hint::black_box(VERSION_MARKER);
    let args: Vec<_> = std::env::args().skip(1).collect();
    #[cfg(windows)] {
        if args.first().map(String::as_str) == Some("--self-update-worker") {
            ensure!(args.len() == 3, "invalid update worker arguments");
            worker(args[1].parse()?, Path::new(&args[2]))?;
            return Ok(true);
        }
        // A renamed or linked deployment only disables self-update; stage() refuses it again.
        let install = match install_dir() {
            Ok(install) => install,
            Err(error) if !args.iter().any(|a| a.starts_with("--self-update")) => {
                let _ = crate::local::launcher_log(&format!("Launcher self-update disabled: {error:#}"));
                return Ok(false);
            }
            Err(error) => return Err(error),
        };
        let root = install.join(TRANSACTION);
        if args.as_slice() == ["--self-update-health"] {
            let journal = read_journal(&root, "journal.json")?;
            ensure!(journal.release.version == env!("CARGO_PKG_VERSION"), "updated launcher compiled version mismatch");
            let managed = journal.files.into_iter().filter(|(n,_)| n != "launcher.json").collect();
            verify_files(&install, &managed)?;
            // The UI acknowledges only after its resources/window initialize successfully.
            return Ok(false);
        }
        if args.as_slice() == ["--self-update-rolled-back"] { return Ok(false); }
        if root.exists() {
            spawn_worker(&install, &root)?;
            return Ok(true);
        }
        for entry in fs::read_dir(&install)? {
            let entry = entry?;
            let name = entry.file_name();
            if name.to_str().and_then(|n| n.strip_prefix(".ascnet-worker-")).is_some_and(|n| uuid::Uuid::parse_str(n).is_ok()) && directory(&entry.path()).is_ok() {
                let helper = entry.path().join("helper.exe");
                let owner = entry.path().join("owner");
                if regular(&owner).is_ok() && fs::metadata(&owner)?.len() == b"AscNet launcher update helper".len() as u64 && fs::read(&owner)? == b"AscNet launcher update helper" && regular(&helper).is_ok() {
                    if fs::remove_file(helper).is_ok() { let _ = fs::remove_file(owner); let _ = fs::remove_dir(entry.path()); }
                }
            }
            if entry.file_name().to_string_lossy().starts_with(".ascnet-update-done-") && directory(&entry.path()).is_ok() {
                // Only transaction directories with our fixed journal are cleanup candidates.
                if read_journal(&entry.path(), "journal.json").is_ok() { let _ = fs::remove_dir_all(entry.path()); }
            }
        }
    }
    #[cfg(target_os = "macos")] {
        // The probe lets an update prove the new executable starts on this Mac before it replaces the app.
        if args.as_slice() == ["--self-update-probe"] {
            println!("{}", VERSION_MARKER.trim_end_matches('\0'));
            return Ok(true);
        }
        clean_update_leftovers();
    }
    #[cfg(not(any(windows, target_os = "macos")))] let _ = args;
    Ok(false)
}

// ----- macOS: the whole `.app` is replaced ---------------------------------------------------------------------------

/// A macOS release asset is a zip of exactly this bundle, ad-hoc signed by `packaging/macos/package.sh`.
#[cfg(target_os = "macos")]
const BUNDLE: &str = "AscNet Launcher.app";
#[cfg(target_os = "macos")]
const BUNDLE_FILES: [&str; 10] = [
    "Contents/Info.plist", "Contents/MacOS/AscNetLauncher", "Contents/_CodeSignature/CodeResources",
    "Contents/Resources/AscNet.icns", "Contents/Resources/LICENSE", "Contents/Resources/background.bmp",
    "Contents/Resources/background.mp4", "Contents/Resources/background.wav", "Contents/Resources/launcher.json",
    "Contents/Resources/supported-client.json",
];
#[cfg(target_os = "macos")]
const BACKUP_PREFIX: &str = ".ascnet-update-old-";
#[cfg(target_os = "macos")]
const STAGE_PREFIX: &str = ".ascnet-stage-";

/// `…/AscNet Launcher.app` when this process runs from one; self-update is refused anywhere else (a `cargo run`).
#[cfg(target_os = "macos")]
fn bundle_dir() -> Result<PathBuf> {
    let exe = std::env::current_exe()?;
    let macos = exe.parent().context("launcher has no directory")?;
    ensure!(exe.file_name().and_then(|s| s.to_str()) == Some("AscNetLauncher") && macos.ends_with("Contents/MacOS"), "self-update requires the {BUNDLE} deployment");
    let bundle = macos.parent().and_then(Path::parent).context("launcher app has no directory")?.to_path_buf();
    ensure!(bundle.file_name().and_then(|s| s.to_str()) == Some(BUNDLE), "self-update requires the app to be named {BUNDLE}");
    directory(&bundle)?;
    Ok(bundle)
}

/// A 64-bit Mach-O for arm64, or a universal (fat) Mach-O that contains an arm64 slice.
#[cfg(any(target_os = "macos", test))]
fn runs_on_arm64(bytes: &[u8]) -> bool {
    const CPU_TYPE_ARM64: u32 = 0x0100_000c;
    let u32_at = |offset: usize, big: bool| {
        bytes.get(offset..offset + 4).map(|b| {
            let b: [u8; 4] = b.try_into().unwrap();
            if big { u32::from_be_bytes(b) } else { u32::from_le_bytes(b) }
        })
    };
    match bytes.get(..4) {
        Some([0xcf, 0xfa, 0xed, 0xfe]) => u32_at(4, false) == Some(CPU_TYPE_ARM64),
        Some([0xca, 0xfe, 0xba, magic @ (0xbe | 0xbf)]) => {
            let entry = if *magic == 0xbe { 20 } else { 32 };
            let count = u32_at(4, true).unwrap_or(0).min(16) as usize;
            (0..count).any(|i| u32_at(8 + i * entry, true) == Some(CPU_TYPE_ARM64))
        }
        _ => false,
    }
}

/// Unpacks the release bundle into `target`: only the known files, every name checked, modes set here (not trusted from the zip).
#[cfg(target_os = "macos")]
fn extract_bundle(archive: &Path, target: &Path, version: &str) -> Result<()> {
    let mut zip = zip::ZipArchive::new(BufReader::with_capacity(IO_BUF_BYTES, File::open(archive)?))?;
    ensure!(zip.len() <= 64, "launcher ZIP has too many entries");
    let mut seen = std::collections::BTreeSet::new();
    let mut expanded = 0u64;
    let mut plan = Vec::with_capacity(BUNDLE_FILES.len());
    for index in 0..zip.len() {
        let member = zip.by_index(index)?;
        let name = member.name().to_owned();
        let relative = name.strip_prefix(BUNDLE).and_then(|rest| rest.strip_prefix('/')).with_context(|| format!("unexpected ZIP member: {name}"))?;
        let relative = relative.trim_end_matches('/');
        ensure!(member.unix_mode().map_or(true, |m| m & 0o170000 == 0 || m & 0o170000 == 0o100000 || m & 0o170000 == 0o040000), "nonregular ZIP member: {name}");
        let destination = target.join(BUNDLE).join(relative);
        if member.is_dir() {
            ensure!(relative.is_empty() || BUNDLE_FILES.iter().any(|f| f.starts_with(&format!("{relative}/"))), "unexpected ZIP directory: {name}");
            fs::create_dir_all(&destination)?;
            continue;
        }
        ensure!(BUNDLE_FILES.contains(&relative) && seen.insert(relative.to_owned()), "unexpected or duplicate ZIP member: {name}");
        ensure!(matches!(member.compression(), zip::CompressionMethod::Stored | zip::CompressionMethod::Deflated), "unsupported ZIP compression");
        expanded = expanded.checked_add(member.size()).context("expanded size overflow")?;
        ensure!(member.size() > 0 && member.size() <= MAX_ARCHIVE && expanded <= MAX_EXPANDED, "launcher ZIP exceeds expanded size limit");
        fs::create_dir_all(destination.parent().context("bundle file has no directory")?)?;
        plan.push((index, relative.to_owned(), destination, member.size()));
    }
    drop(zip);
    ensure!(BUNDLE_FILES.iter().all(|f| seen.contains(*f)), "launcher ZIP is missing bundle files");
    let workers = std::thread::available_parallelism().map_or(4, |n| n.get()).clamp(1, 4).min(plan.len().max(1));
    let next = AtomicUsize::new(0);
    let results: Vec<Result<Option<Vec<u8>>>> = std::thread::scope(|s| {
        let plan_ref = &plan;
        let next_ref = &next;
        let handles: Vec<_> = (0..workers)
            .map(|_| {
                s.spawn(move || -> Result<Option<Vec<u8>>> {
                    let mut zip = zip::ZipArchive::new(BufReader::with_capacity(IO_BUF_BYTES, File::open(archive)?))?;
                    let mut buf = vec![0u8; IO_BUF_BYTES];
                    let mut exe_bytes = None;
                    loop {
                        let i = next_ref.fetch_add(1, Ordering::Relaxed);
                        let Some(&(index, ref relative, ref destination, expected)) = plan_ref.get(i) else { break };
                        let mut member = zip.by_index(index)?;
                        let file = OpenOptions::new().write(true).create_new(true).open(destination)?;
                        let mut writer = BufWriter::with_capacity(IO_BUF_BYTES, file);
                        let is_exe = relative == "Contents/MacOS/AscNetLauncher";
                        let mut captured = if is_exe { Vec::with_capacity(expected as usize) } else { Vec::new() };
                        let mut copied = 0u64;
                        let mut limited = (&mut member).take(expected + 1);
                        loop {
                            let n = limited.read(&mut buf)?;
                            if n == 0 { break; }
                            copied += n as u64;
                            ensure!(copied <= expected, "ZIP member size mismatch");
                            writer.write_all(&buf[..n])?;
                            if is_exe {
                                captured.extend_from_slice(&buf[..n]);
                            }
                        }
                        ensure!(copied == expected, "ZIP member size mismatch");
                        writer.into_inner()?.sync_all()?;
                        let mode = if is_exe { 0o755 } else { 0o644 };
                        fs::set_permissions(destination, std::os::unix::fs::PermissionsExt::from_mode(mode))?;
                        if is_exe {
                            exe_bytes = Some(captured);
                        }
                    }
                    Ok(exe_bytes)
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap()).collect()
    });
    let mut exe_bytes = None;
    for r in results {
        if let Some(bytes) = r? {
            exe_bytes = Some(bytes);
        }
    }
    let bytes = exe_bytes.context("missing launcher executable")?;
    ensure!(runs_on_arm64(&bytes), "launcher asset is not an arm64 Mach-O executable");
    let marker = format!("ASCNET_LAUNCHER_VERSION={version}\0");
    ensure!(bytes.windows(marker.len()).any(|w| w == marker.as_bytes()), "release tag does not match embedded launcher version");
    let bundle = target.join(BUNDLE);
    let verify = Command::new("/usr/bin/codesign").args(["--verify", "--deep", "--strict"]).arg(&bundle).output().context("running codesign")?;
    ensure!(verify.status.success(), "the new launcher's code signature is invalid: {}", String::from_utf8_lossy(&verify.stderr).trim());
    Ok(())
}

/// Replaces the running app by the staged one. macOS lets a running bundle be renamed, so no helper process is needed:
/// the old app is kept beside it (`.ascnet-update-old-<uuid>`) until the new one has started and removes it.
#[cfg(target_os = "macos")]
fn swap_bundle(staged: StagedUpdate) -> Result<()> {
    let bundle = bundle_dir()?;
    let install = bundle.parent().context("launcher app has no directory")?;
    ensure!(staged.root.parent() == Some(install), "staging directory is not beside the launcher app");
    let new = staged.root.join("new").join(BUNDLE);
    directory(&new)?;
    // The new executable must start on this Mac before anything is replaced.
    let probe = Command::new(new.join("Contents/MacOS/AscNetLauncher")).arg("--self-update-probe").output().context("starting the new launcher")?;
    ensure!(probe.status.success() && probe.stdout.starts_with(b"ASCNET_LAUNCHER_VERSION="), "the new launcher does not start on this Mac");
    let old = install.join(format!("{BACKUP_PREFIX}{}", uuid::Uuid::new_v4()));
    fs::rename(&bundle, &old).context("moving the current launcher aside")?;
    if let Err(error) = fs::rename(&new, &bundle) {
        fs::rename(&old, &bundle).context("restoring the current launcher")?;
        return Err(error).context("installing the new launcher");
    }
    Command::new("/usr/bin/open").arg("-n").arg(&bundle).spawn().context("starting the updated launcher")?;
    Ok(())
}

/// Best effort, on every start of a bundle: the previous app (its update succeeded, or this process would not run) and
/// stage folders of interrupted downloads.
#[cfg(target_os = "macos")]
fn clean_update_leftovers() {
    let Ok(install) = install_dir() else { return };
    let Ok(entries) = fs::read_dir(&install) else { return };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let owned = name.to_str().is_some_and(|n| [BACKUP_PREFIX, STAGE_PREFIX].iter().any(|p| n.strip_prefix(p).is_some_and(|id| uuid::Uuid::parse_str(id).is_ok())));
        if owned && directory(&entry.path()).is_ok() { let _ = fs::remove_dir_all(entry.path()); }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn macos_update_binary_architecture() {
        let thin = |cpu: u32| [&[0xcf, 0xfa, 0xed, 0xfe][..], &cpu.to_le_bytes()].concat();
        let fat = |cpus: &[u32]| {
            let mut b = vec![0xca, 0xfe, 0xba, 0xbe];
            b.extend((cpus.len() as u32).to_be_bytes());
            for cpu in cpus {
                b.extend(cpu.to_be_bytes());
                b.extend([0u8; 16]);
            }
            b
        };
        assert!(runs_on_arm64(&thin(0x0100_000c)));
        assert!(!runs_on_arm64(&thin(0x0100_0007)), "x86_64 only");
        assert!(runs_on_arm64(&fat(&[0x0100_0007, 0x0100_000c])), "universal");
        assert!(!runs_on_arm64(&fat(&[0x0100_0007])));
        assert!(!runs_on_arm64(b"MZ\x90\x00"));
    }
    #[test]
    fn stable_versions_and_repository_boundaries() {
        assert!(stable_version("v1.0.3").unwrap() > stable_version("1.0.2").unwrap());
        for version in ["release", "1.2", "1.0.3-rc.1", "1.0.3+build", "01.0.3"] { assert!(stable_version(version).is_none()); }
        for repository in ["http://github.com/a/b", "https://github.com.evil/a/b", "https://github.com/a/../b", "https://github.com/a/b?x", "https://github.com/a/b#x"] { assert!(repository_path(repository).is_err()); }
        assert_eq!(repository_path("https://github.com/a/b.git").unwrap(), "a/b");
    }
    #[test]
    fn archive_rejects_traversal_duplicates_and_corruption() {
        let root = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&root).unwrap();
        let root = fs::canonicalize(root).unwrap();
        for (case, bad) in ["../AscNetLauncher.exe", "C:AscNetLauncher.exe"].iter().enumerate() {
            let path = root.join(format!("{case}.zip"));
            let mut zip = zip::ZipWriter::new(File::create(&path).unwrap());
            for (index, name) in FILES.iter().enumerate() {
                zip.start_file(if index == 0 { *bad } else { *name }, zip::write::SimpleFileOptions::default()).unwrap();
                zip.write_all(b"payload").unwrap();
            }
            zip.finish().unwrap();
            let output = root.join(case.to_string()); fs::create_dir(&output).unwrap();
            assert!(extract(&path, &output, "1.0.3").is_err());
        }
        let corrupt = root.join("corrupt.zip"); fs::write(&corrupt, b"not zip").unwrap();
        assert!(extract(&corrupt, &root, "1.0.3").is_err());
        let duplicate = root.join("duplicate.zip");
        let mut zip = zip::ZipWriter::new(File::create(&duplicate).unwrap());
        for name in FILES {
            zip.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            zip.write_all(b"payload").unwrap();
        }
        zip.finish().unwrap();
        // ZipWriter correctly refuses duplicate names; corrupt both directory and
        // local headers to represent the hostile archive a downloader can receive.
        let mut bytes = fs::read(&duplicate).unwrap();
        for index in 0..=bytes.len() - b"background.wav".len() {
            if &bytes[index..index + 14] == b"background.wav" {
                bytes[index..index + 14].copy_from_slice(b"background.bmp");
            }
        }
        fs::write(&duplicate, bytes).unwrap();
        let output = root.join("duplicate"); fs::create_dir(&output).unwrap();
        assert!(extract(&duplicate, &output, "1.0.3").is_err());
        let executable = root.join("version.exe");
        fs::write(&executable, b"MZASCNET_LAUNCHER_VERSION=1.0.3\0").unwrap();
        assert!(verify_version(&executable, "1.0.3").is_ok());
        assert!(verify_version(&executable, "1.0.4").is_err());
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn build_is_judged_against_the_manifest() {
        let manifest = "aaaa  AscNetLauncher.exe\nBBBB  AscNetLauncher-macOS\n";
        assert_eq!(judge_build(Some(manifest), "AscNetLauncher.exe", "AAAA"), Some(true));
        assert_eq!(judge_build(Some(manifest), "AscNetLauncher-macOS", "bbbb"), Some(true));
        assert_eq!(judge_build(Some(manifest), "AscNetLauncher.exe", "cccc"), Some(false));
        // nothing to compare: no manifest (offline, API failure, old release) or no line for this platform
        assert_eq!(judge_build(None, "AscNetLauncher.exe", "aaaa"), None);
        assert_eq!(judge_build(Some("aaaa  AscNetLauncher.exe\n"), "AscNetLauncher-macOS", "aaaa"), None);
        assert_eq!(judge_build(Some(""), "AscNetLauncher.exe", "aaaa"), None);
    }
    #[test]
    fn rollback_is_repeatable_and_preserves_configuration() {
        let install = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&install).unwrap();
        let install = fs::canonicalize(install).unwrap();
        let root = install.join(TRANSACTION); fs::create_dir_all(root.join("old")).unwrap();
        fs::write(install.join("launcher.json"), b"user config").unwrap();
        fs::write(install.join("background.bmp"), b"new").unwrap();
        fs::write(root.join("old/background.bmp"), b"old").unwrap();
        let hash = sha256_file(&root.join("old/background.bmp")).unwrap();
        let journal = Journal { release: Release { version: "1.0.3".into(), url: String::new(), digest: String::new(), size: 0 }, files: BTreeMap::new(), old: BTreeMap::from([("background.bmp".into(), Some(hash))]) };
        rollback(&install, &root, &journal).unwrap(); rollback(&install, &root, &journal).unwrap();
        assert_eq!(fs::read(install.join("background.bmp")).unwrap(), b"old");
        assert_eq!(fs::read(install.join("launcher.json")).unwrap(), b"user config");
        fs::write(root.join("old/background.bmp"), b"corrupt").unwrap();
        assert!(rollback(&install, &root, &journal).is_err());
        fs::remove_dir_all(install).unwrap();
    }
    #[test]
    #[cfg(not(target_os = "macos"))]
    fn archive_accepts_an_optional_license_and_nothing_else() {
        let root = fs::canonicalize({ let p = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string()); fs::create_dir(&p).unwrap(); p }).unwrap();
        let archive = |extra: Option<&str>, name: &str| {
            let path = root.join(format!("{name}.zip"));
            let mut zip = zip::ZipWriter::new(File::create(&path).unwrap());
            for file in FILES.iter().copied().chain(extra) {
                zip.start_file(file, zip::write::SimpleFileOptions::default()).unwrap();
                zip.write_all(if file == FILES[0] { b"MZASCNET_LAUNCHER_VERSION=1.0.3\0" } else { b"payload" }).unwrap();
            }
            zip.finish().unwrap();
            let output = root.join(name); fs::create_dir(&output).unwrap();
            extract(&path, &output, "1.0.3")
        };
        assert_eq!(archive(None, "seven").unwrap().len(), 7);
        assert_eq!(archive(Some(LICENSE), "eight").unwrap().len(), 8);
        assert!(archive(Some("extra.txt"), "stranger").is_err());
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    #[cfg(target_os = "macos")]
    fn bundle_archive_takes_only_known_names_and_checks_the_signature() {
        let root = fs::canonicalize({ let p = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string()); fs::create_dir(&p).unwrap(); p }).unwrap();
        let archive = |names: &[&str], name: &str| {
            let path = root.join(format!("{name}.zip"));
            let mut zip = zip::ZipWriter::new(File::create(&path).unwrap());
            for file in names {
                zip.start_file(format!("{BUNDLE}/{file}"), zip::write::SimpleFileOptions::default()).unwrap();
                zip.write_all(b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01ASCNET_LAUNCHER_VERSION=1.0.3\0").unwrap();
            }
            zip.finish().unwrap();
            let output = root.join(name); fs::create_dir(&output).unwrap();
            extract_bundle(&path, &output, "1.0.3").unwrap_err().to_string()
        };
        assert!(archive(&BUNDLE_FILES, "complete").contains("code signature"), "a complete bundle reaches the signature check");
        assert!(archive(&["Contents/../../escape"], "traversal").contains("unexpected"));
        let missing = &BUNDLE_FILES[1..];
        assert!(archive(missing, "missing").contains("missing"));
        fs::remove_dir_all(root).unwrap();
    }
}
