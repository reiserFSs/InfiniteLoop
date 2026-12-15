//! Official PGR client management (EN/TW/KR/JP/CN): fresh install, verify/repair, update through Kuro's whole-file
//! patches, and adopting an existing official/Steam folder by repairing it in place. See docs/client-download.md.
//!
//! Sources are pinned in `supported-client.json` ("downloads"); the live index is only used to discover CDN hosts
//! when every pinned host fails. Every written file is MD5-verified (per chunk for big files), replaced atomically
//! (part file + rename) and resumable through `.ascnet-download/` in the install folder.

use anyhow::{anyhow, bail, ensure, Context, Result};
use serde::{Deserialize, Serialize};
use std::{
    cell::RefCell,
    collections::{BTreeMap, HashMap, HashSet},
    fs::{self, File, OpenOptions},
    io::{BufReader, BufWriter, Read, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering::{Relaxed, SeqCst}},
        Arc, Condvar, LazyLock, Mutex, RwLock,
    },
    time::{Duration, Instant},
};

mod document;

const STATE_DIR: &str = ".ascnet-download";
const MARKER: &str = "job.json";
const KRSDK_BIN: &str = "PGR_Data/Plugins/KRSDKRes/KRSDK.bin";
const KRSDK_CONFIG: &str = "PGR_Data/Plugins/KRSDKRes/KRSDKConfig.json";
/// Largest single HTTP request; bounds how long a stalled connection can block cancel (timeout below).
const STEP: u64 = 32 * 1024 * 1024;
const REQUEST_TIMEOUT: Duration = Duration::from_secs(120);
const ROUNDS: usize = 3;
const SEGMENT_ATTEMPTS: usize = 4;
/// A CDN failing this many times in a row is tried last until it succeeds again.
const DEMOTE_AFTER: u32 = 3;
const WORKERS: usize = 8;
const NET_WORKERS: usize = 24;
const SMALL_FILE_IN_MEMORY_LIMIT: u64 = 4 * 1024 * 1024;
const MULTISTREAM_MIN_SIZE: u64 = 32 * 1024 * 1024;
const FILE_STREAMS: usize = 6;
const IO_BUF_BYTES: usize = 256 * 1024;
const RETRY_BASE_MS: u64 = if cfg!(test) { 1 } else { 500 };
/// Slack on top of the download + extraction estimate (temp files, filesystem overhead).
const SPACE_MARGIN: u64 = 512 * 1024 * 1024;
const MAX_LIST_BYTES: usize = 64 * 1024 * 1024;

// ───────────────────────────── public API ─────────────────────────────

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Region {
    En,
    Tw,
    Kr,
    Jp,
    Cn,
}

impl Region {
    pub const ALL: [Region; 5] = [Region::En, Region::Tw, Region::Kr, Region::Jp, Region::Cn];
    pub fn label(self) -> &'static str {
        match self {
            Region::En => "EN",
            Region::Tw => "TW",
            Region::Kr => "KR",
            Region::Jp => "JP",
            Region::Cn => "CN",
        }
    }
    fn from_project(id: &str) -> Option<Region> {
        Some(match id {
            "G143" => Region::En,
            "G279" => Region::Tw,
            "G286" => Region::Kr,
            "G282" => Region::Jp,
            "G148" => Region::Cn,
            _ => return None,
        })
    }
}

/// The pinned official release of one region.
#[derive(Clone, Debug)]
pub struct ClientSource {
    region: Region,
    version: String,
    full_size: u64,
    data: Arc<SourceData>,
}

impl ClientSource {
    pub fn region(&self) -> Region {
        self.region
    }
    pub fn version(&self) -> &str {
        &self.version
    }
    pub fn full_size(&self) -> u64 {
        self.full_size
    }
    /// Returns a copy of this source pointed at a resolved pack from a live Kuro manifest (`predownload` or `default`),
    /// merging any validated CDN hosts from the manifest ahead of the pinned fallback hosts.
    pub fn with_manifest_pack(&self, manifest: &LauncherManifest, pack: &ResolvedPack) -> Result<ClientSource> {
        ensure!(!pack.base_url.is_empty() && pack.base_url.ends_with('/'), "manifest baseUrl must end with '/'");
        check_url_path(&pack.base_url)?;
        check_url_path(&pack.index_file)?;
        ensure!(is_md5(&pack.index_file_md5), "manifest indexFileMd5 is invalid");
        let mut cdns = manifest.cdns.clone();
        for host in &self.data.cdns {
            if !cdns.iter().any(|h| h == host) {
                cdns.push(host.clone());
            }
        }
        ensure!(!cdns.is_empty(), "no valid CDN hosts available");
        let version_matches = crate::package::compare_versions(&pack.version, &self.version)
            .is_ok_and(|o| o == std::cmp::Ordering::Equal);
        Ok(ClientSource {
            region: self.region,
            version: pack.version.clone(),
            full_size: pack.size,
            data: Arc::new(SourceData {
                discovery: self.data.discovery.clone(),
                cdns,
                exclude: self.data.exclude.clone(),
                base_url: pack.base_url.clone(),
                index_file: pack.index_file.clone(),
                index_md5: pack.index_file_md5.to_ascii_lowercase(),
                patches: if version_matches { self.data.patches.clone() } else { Vec::new() },
                originals: self.data.originals.clone(),
                document: if version_matches { self.data.document.clone() } else { None },
            }),
        })
    }
}

/// Which channel of a Kuro launcher manifest a resolved release came from.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ManifestChannel {
    Live,
    Predownload,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ManifestPatch {
    pub version: String,
    pub base_url: String,
    pub index_file: String,
    pub index_file_md5: String,
    pub size: u64,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ResolvedPack {
    pub channel: ManifestChannel,
    pub version: String,
    pub base_url: String,
    pub index_file: String,
    pub index_file_md5: String,
    pub size: u64,
    pub patches: Vec<ManifestPatch>,
}

/// Parsed Kuro PC launcher `index.json`, supporting both the unified `50004`/`10003` schema
/// (top-level `cdnList` + `bundles`/`resourcePacks` + `predownload`) and the legacy `default.cdnList` schema.
#[derive(Clone, Debug)]
pub struct LauncherManifest {
    pub cdns: Vec<String>,
    pub live: Option<ResolvedPack>,
    pub predownload: Option<ResolvedPack>,
}

impl LauncherManifest {
    /// Selects the target release pack:
    /// - With `Some(want)`: uses `live` (`default`) once Kuro promotes `want` live, else `predownload` when staged there.
    /// - With `None`: picks `predownload` when its version is newer than `live`, otherwise `live`.
    pub fn resolve_pack(&self, target_version: Option<&str>) -> Option<&ResolvedPack> {
        if let Some(want) = target_version {
            if let Some(live) = self.live.as_ref().filter(|p| {
                crate::package::compare_versions(&p.version, want).is_ok_and(|o| o == std::cmp::Ordering::Equal)
            }) {
                return Some(live);
            }
            return self.predownload.as_ref().filter(|p| {
                crate::package::compare_versions(&p.version, want).is_ok_and(|o| o == std::cmp::Ordering::Equal)
            });
        }
        match (&self.live, &self.predownload) {
            (Some(live), Some(pre)) => {
                if crate::package::compare_versions(&pre.version, &live.version)
                    .is_ok_and(|o| o == std::cmp::Ordering::Greater)
                {
                    Some(pre)
                } else {
                    Some(live)
                }
            }
            (None, Some(pre)) => Some(pre),
            (Some(live), None) => Some(live),
            (None, None) => None,
        }
    }
}

/// Extracts validated, priority-sorted CDN hosts from a Kuro launcher `index.json` without failing on unrelated
/// `resourcePacks`/`predownload` schema changes (used by live CDN host failover in `Net::discover`).
fn extract_manifest_cdns(raw: &[u8]) -> Result<Vec<String>> {
    #[derive(Deserialize)]
    struct RawCdn {
        url: String,
        #[serde(rename = "P", default)]
        p: u64,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawDefaultCdns {
        #[serde(default)]
        cdn_list: Vec<RawCdn>,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawCdnIndex {
        #[serde(default)]
        cdn_list: Vec<RawCdn>,
        #[serde(default)]
        default: Option<RawDefaultCdns>,
    }
    let index: RawCdnIndex = serde_json::from_slice(raw).context("invalid Kuro launcher index.json")?;
    let mut raw_cdns = if !index.cdn_list.is_empty() {
        index.cdn_list
    } else {
        index.default.map(|d| d.cdn_list).unwrap_or_default()
    };
    raw_cdns.sort_by_key(|c| c.p);
    let mut cdns = Vec::new();
    for cdn in raw_cdns {
        if cdn.url.ends_with('/') && check_host_url(&cdn.url).is_ok() && !cdns.iter().any(|h| h == &cdn.url) {
            cdns.push(cdn.url);
        }
    }
    Ok(cdns)
}

/// Parses Kuro's unified `50004`/`10003` launcher `index.json` or legacy `default`/`predownload` `index.json`.
pub fn parse_launcher_manifest(raw: &[u8]) -> Result<LauncherManifest> {
    #[derive(Deserialize)]
    struct RawCdn {
        url: String,
        #[serde(rename = "P", default)]
        p: u64,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawBundle {
        #[serde(default)]
        resource_packs: Vec<String>,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawPatchEntry {
        version: String,
        base_url: String,
        index_file: String,
        index_file_md5: String,
        #[serde(default)]
        size: u64,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawPackEntry {
        #[serde(default)]
        version: Option<String>,
        base_url: String,
        index_file: String,
        index_file_md5: String,
        #[serde(default)]
        size: u64,
        #[serde(default)]
        patch_config: Vec<RawPatchEntry>,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawLegacyChannel {
        #[serde(default)]
        cdn_list: Vec<RawCdn>,
        #[serde(default)]
        version: Option<String>,
        #[serde(default)]
        config: Option<RawPackEntry>,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawPredownload {
        #[serde(default)]
        bundles: Option<BTreeMap<String, RawBundle>>,
        #[serde(default)]
        resource_packs: Option<BTreeMap<String, RawPackEntry>>,
        #[serde(default)]
        version: Option<String>,
        #[serde(default)]
        config: Option<RawPackEntry>,
        #[serde(default)]
        base_url: Option<String>,
        #[serde(default)]
        index_file: Option<String>,
        #[serde(default)]
        index_file_md5: Option<String>,
        #[serde(default)]
        size: u64,
        #[serde(default)]
        patch_config: Vec<RawPatchEntry>,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct RawIndex {
        #[serde(default)]
        cdn_list: Vec<RawCdn>,
        #[serde(default)]
        bundles: Option<BTreeMap<String, RawBundle>>,
        #[serde(default)]
        resource_packs: Option<BTreeMap<String, RawPackEntry>>,
        #[serde(default)]
        default: Option<RawLegacyChannel>,
        #[serde(default)]
        predownload: Option<RawPredownload>,
    }

    fn normalize_dir_url(path: &str) -> Result<String> {
        let normalized = if path.ends_with('/') { path.to_owned() } else { format!("{path}/") };
        check_url_path(&normalized)?;
        Ok(normalized)
    }

    fn build_pack(channel: ManifestChannel, entry: RawPackEntry, fallback_version: Option<String>) -> Result<ResolvedPack> {
        let version = entry.version.or(fallback_version).filter(|v| !v.is_empty()).context("manifest pack missing version")?;
        crate::package::compare_versions(&version, &version).with_context(|| format!("invalid manifest version {version:?}"))?;
        let base_url = normalize_dir_url(&entry.base_url)?;
        check_url_path(&entry.index_file)?;
        ensure!(is_md5(&entry.index_file_md5), "invalid manifest indexFileMd5");
        let mut patches = Vec::new();
        for p in entry.patch_config {
            if let Ok(p_base) = normalize_dir_url(&p.base_url) {
                if check_url_path(&p.index_file).is_ok()
                    && is_md5(&p.index_file_md5)
                    && crate::package::compare_versions(&p.version, &p.version).is_ok()
                {
                    patches.push(ManifestPatch {
                        version: p.version,
                        base_url: p_base,
                        index_file: p.index_file,
                        index_file_md5: p.index_file_md5.to_ascii_lowercase(),
                        size: p.size,
                    });
                }
            }
        }
        Ok(ResolvedPack {
            channel,
            version,
            base_url,
            index_file: entry.index_file,
            index_file_md5: entry.index_file_md5.to_ascii_lowercase(),
            size: entry.size,
            patches,
        })
    }

    fn select_unified_pack(
        channel: ManifestChannel,
        bundles: Option<BTreeMap<String, RawBundle>>,
        mut packs: BTreeMap<String, RawPackEntry>,
    ) -> Result<Option<ResolvedPack>> {
        let pack_key = bundles
            .as_ref()
            .and_then(|b| b.get("default"))
            .and_then(|b| b.resource_packs.first())
            .map(String::as_str)
            .unwrap_or("default");
        let Some(entry) = packs.remove(pack_key).or_else(|| packs.remove("default")) else {
            return Ok(None);
        };
        Ok(Some(build_pack(channel, entry, None)?))
    }

    let index: RawIndex = serde_json::from_slice(raw).context("invalid Kuro launcher index.json")?;
    let mut raw_cdns = if !index.cdn_list.is_empty() {
        index.cdn_list
    } else {
        index.default.as_ref().map(|d| d.cdn_list.iter().map(|c| RawCdn { url: c.url.clone(), p: c.p }).collect()).unwrap_or_default()
    };
    raw_cdns.sort_by_key(|c| c.p);
    let mut cdns = Vec::new();
    for cdn in raw_cdns {
        if cdn.url.ends_with('/') && check_host_url(&cdn.url).is_ok() && !cdns.iter().any(|h| h == &cdn.url) {
            cdns.push(cdn.url);
        }
    }

    let live = if let Some(packs) = index.resource_packs {
        select_unified_pack(ManifestChannel::Live, index.bundles, packs)?
    } else if let Some(default) = index.default {
        match default.config {
            Some(cfg) => Some(build_pack(ManifestChannel::Live, cfg, default.version)?),
            None => None,
        }
    } else {
        None
    };

    let predownload = if let Some(pre) = index.predownload {
        if let Some(packs) = pre.resource_packs {
            select_unified_pack(ManifestChannel::Predownload, pre.bundles, packs)?
        } else if let Some(cfg) = pre.config {
            Some(build_pack(ManifestChannel::Predownload, cfg, pre.version)?)
        } else if let (Some(base_url), Some(index_file), Some(index_file_md5)) = (pre.base_url, pre.index_file, pre.index_file_md5) {
            Some(build_pack(
                ManifestChannel::Predownload,
                RawPackEntry {
                    version: pre.version,
                    base_url,
                    index_file,
                    index_file_md5,
                    size: pre.size,
                    patch_config: pre.patch_config,
                },
                None,
            )?)
        } else {
            None
        }
    } else {
        None
    };

    ensure!(!cdns.is_empty() || live.is_some() || predownload.is_some(), "launcher index.json contains neither CDN hosts nor release packs");
    Ok(LauncherManifest { cdns, live, predownload })
}

#[derive(Clone, Debug)]
pub enum Job {
    Install { dir: PathBuf },
    Repair { dir: PathBuf },
    Update { dir: PathBuf },
    Adopt { dir: PathBuf },
}

impl Job {
    pub fn dir(&self) -> &Path {
        match self {
            Job::Install { dir } | Job::Repair { dir } | Job::Update { dir } | Job::Adopt { dir } => dir,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Detected {
    pub region: Option<Region>,
    pub version: Option<String>,
    pub steam: bool,
    pub launcher_patched: bool,
}

#[derive(Clone, Debug)]
pub struct Plan {
    /// The effective job: Update/Repair/Adopt may be rerouted (see `note`).
    pub job: Job,
    pub download_bytes: u64,
    pub required_free_bytes: u64,
    pub free_bytes: u64,
    pub files: usize,
    pub delete: usize,
    pub note: Option<String>,
    prep: Arc<Prep>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Phase {
    FetchingIndex,
    Verifying,
    Downloading,
    Extracting,
    Deleting,
    Finalizing,
}

#[derive(Clone, Debug)]
pub struct Progress {
    pub phase: Phase,
    pub files_done: usize,
    pub files_total: usize,
    pub bytes_done: u64,
    pub bytes_total: u64,
    pub current: Option<String>,
    pub bytes_per_second: u64,
}

#[derive(Clone, Debug, Default)]
pub struct Outcome {
    /// Files that existed with wrong content (or were missing) and were fetched again by a verify pass.
    /// Zero for a fresh Install and for files replaced by an Update patch.
    pub repaired: usize,
    /// Bytes actually transferred (resumed bytes excluded).
    pub downloaded_bytes: u64,
    pub deleted: usize,
    /// Files that differ from the official index but were kept: "path (reason)".
    pub skipped_variants: Vec<String>,
    /// In-game document patch files (`document/{matrix,launch}`) fetched because they were missing or wrong.
    pub document_files: usize,
    /// Why part of the document patch was not restored (no pinned data for the region/build, CDN index drift).
    pub document_notes: Vec<String>,
}

/// Root cause of the `Err` returned by [`run`] when `cancel` stopped it; the folder stays resumable.
#[derive(Debug)]
pub struct Cancelled;
impl std::fmt::Display for Cancelled {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("cancelled")
    }
}
impl std::error::Error for Cancelled {}

fn cancelled() -> anyhow::Error {
    Cancelled.into()
}
fn is_cancelled(e: &anyhow::Error) -> bool {
    e.downcast_ref::<Cancelled>().is_some()
}

/// Loads the pinned per-region sources ("downloads") from `supported-client.json`, in `Region::ALL` order.
pub fn sources(metadata_path: &Path) -> Result<Vec<ClientSource>> {
    let bytes = fs::read(metadata_path).with_context(|| format!("reading {}", metadata_path.display()))?;
    ensure!(bytes.len() <= 1024 * 1024, "supported-client.json is too large");
    let meta: Metadata = serde_json::from_slice(&bytes).context("invalid supported-client.json")?;
    let mut out = Vec::new();
    for region in Region::ALL {
        let raw = meta
            .downloads
            .get(&region)
            .ok_or_else(|| anyhow!("supported-client.json has no download source for {}", region.label()))?;
        out.push(raw.validate(region, &meta.application_version, &meta.originals)?);
    }
    Ok(out)
}

/// Identifies an install folder from its own files; never touches the network.
pub fn detect(dir: &Path) -> Result<Detected> {
    ensure!(dir.is_dir(), "not a folder: {}", dir.display());
    let read = |rel: &str| -> Option<String> {
        let path = safe_path(dir, rel).ok()?;
        fs::metadata(&path).ok().filter(|m| m.is_file() && m.len() <= 64 * 1024)?;
        Some(String::from_utf8_lossy(&fs::read(path).ok()?).into_owned())
    };
    // Global clients describe themselves in KRSDK.bin (`KEY=value`); the CN client has no KRSDK.bin but the
    // official SDK's plain-JSON KRSDKConfig.json with the same keys.
    let identity: BTreeMap<String, String> = match read(KRSDK_BIN) {
        Some(bin) => bin
            .lines()
            .filter_map(|l| l.trim().split_once('='))
            .map(|(k, v)| (k.trim().to_owned(), v.trim().to_owned()))
            .collect(),
        None => read(KRSDK_CONFIG)
            .and_then(|text| serde_json::from_str::<BTreeMap<String, serde_json::Value>>(text.trim_start_matches('\u{feff}')).ok())
            .map(|m| m.into_iter().filter_map(|(k, v)| Some((k, v.as_str()?.trim().to_owned()))).collect())
            .unwrap_or_default(),
    };
    let field = |key: &str| identity.get(key).cloned();
    let region = field("KR_ProjectId").and_then(|id| Region::from_project(&id)).or_else(|| {
        let package = field("KR_PackageName")?;
        Region::ALL.into_iter().find(|r| package.ends_with(&format!(".{}", r.label().to_ascii_lowercase())))
    });
    let version = read("version.json")
        .and_then(|text| {
            let rest = &text[text.find("package_version")? + "package_version".len()..];
            let rest = rest.trim_start_matches(|c: char| c == ':' || c == '"' || c.is_whitespace());
            let v: String = rest.chars().take_while(|c| c.is_ascii_digit() || *c == '.').collect();
            (!v.is_empty()).then_some(v)
        })
        .or_else(|| field("KR_GameVersion").filter(|v| !v.is_empty()));
    let steam = ["steam_appid.txt", "steam_api64.dll", "PGR_Data/Plugins/x86_64/steam_api64.dll"]
        .iter()
        .any(|f| dir.join(f).is_file())
        || dir.ancestors().any(|a| a.file_name().is_some_and(|n| n.eq_ignore_ascii_case("steamapps")));
    let launcher_patched = crate::install::managed_files(dir).map(|(files, _)| !files.is_empty()).unwrap_or(false);
    Ok(Detected { region, version, steam, launcher_patched })
}

/// Fetches the (cached) file lists and works out what `job` would do, from file existence and sizes only
/// (no hashing; `run` is MD5-authoritative). Errors are user-readable.
pub fn plan(source: &ClientSource, job: Job) -> Result<Plan> {
    let data = &source.data;
    let net = Arc::new(Net::new(data)?);
    let no_cancel = AtomicBool::new(false);
    let mut note = None;
    let (dir, route, detected) = match &job {
        Job::Install { dir } => {
            let dir = std::path::absolute(dir).with_context(|| format!("invalid folder {}", dir.display()))?;
            check_install_dir(&dir, source)?;
            (dir, Route::Install, None)
        }
        Job::Repair { dir } | Job::Update { dir } | Job::Adopt { dir } => {
            let dir = checked_root(dir)?;
            let detected = detect(&dir)?;
            if let Some(found) = detected.region {
                ensure!(
                    found == source.region,
                    "this folder is a {} client, not {}; pick the matching region",
                    found.label(),
                    source.region.label()
                );
            }
            let (_, pending) = crate::install::managed_files(&dir).unwrap_or_default();
            ensure!(!pending, "an interrupted AscNet patch transaction is pending in this folder; run Install patch or Restore first");
            if matches!(job, Job::Adopt { .. }) {
                ensure!(dir.join("PGR.exe").is_file(), "PGR.exe not found in {}; this is not a game folder", dir.display());
            } else if fs::read_dir(&dir)?.next().is_none() {
                bail!("the folder is empty; use Install instead");
            }
            (dir, Route::Repair, Some(detected))
        }
    };
    let full = get_list(&net, &data.index_file, &data.index_md5, &no_cancel).context("downloading the official file list")?;
    let mut route = route;
    if let Some(found) = detected.as_ref().and_then(|d| d.version.as_deref()) {
        match crate::package::compare_versions(found, &source.version) {
            Ok(std::cmp::Ordering::Greater) => bail!(
                "the installed client is {found}, newer than the supported {}; update AscNet Launcher instead",
                source.version
            ),
            Ok(std::cmp::Ordering::Less) => match data.patches.iter().find(|p| {
                crate::package::compare_versions(&p.version, found).is_ok_and(|o| o == std::cmp::Ordering::Equal)
            }) {
                Some(reference) => {
                    let list = get_list(&net, &reference.index_file, &reference.index_file_md5, &no_cancel)
                        .with_context(|| format!("downloading the {found} -> {} patch list", source.version))?;
                    validate_patch(&list)?;
                    route = Route::Patch(Arc::new(Patch { reference: reference.clone(), list }));
                    note = Some(format!("Updating {found} -> {} with Kuro's patch.", source.version));
                }
                None => {
                    route = Route::Upgrade;
                    note = Some(format!(
                        "Updating {found} -> {} by syncing changed files against {}.",
                        source.version, source.version
                    ));
                }
            },
            _ => {}
        }
    } else if !matches!(route, Route::Install) {
        note = Some("The installed version could not be read; verifying and repairing against the supported version.".into());
    }
    if matches!(route, Route::Repair) && has_pending_upgrade_marker(&dir, source) {
        route = Route::Upgrade;
        note = Some(format!(
            "Resuming interrupted upgrade to {} by syncing changed files and cleaning up obsolete files.",
            source.version
        ));
    }
    let effective = match (&job, &route) {
        (Job::Install { .. }, _) => job.clone(),
        (_, Route::Patch(_) | Route::Upgrade) => Job::Update { dir: dir.clone() },
        (Job::Update { .. }, _) => Job::Repair { dir: dir.clone() },
        _ => with_dir(&job, dir.clone()),
    };
    let managed = Managed::new(data);
    let guard = if matches!(route, Route::Upgrade) {
        Guard::for_upgrade(data, &dir)
    } else {
        Guard::new(data, &dir)
    };
    let dir_cache = DirCache::new();
    let have = |dest: &str, size: u64| -> bool {
        match safe_path_cached(&dir, dest, Some(&dir_cache)) {
            Ok((_, Some(m))) if m.is_file() => m.len() == size || guard.may_differ(dest),
            _ => false,
        }
    };
    let scope: Vec<&Entry> = full
        .resource
        .iter()
        .filter(|e| matches!(route, Route::Install | Route::Upgrade) || !managed.covers(&e.dest))
        .collect();
    let mut download = 0u64;
    let mut extracted = 0u64;
    let mut files = 0usize;
    let mut delete = 0usize;
    let mut covered: HashSet<&str> = HashSet::new();
    if let Route::Patch(patch) = &route {
        let archives = patch.list.archives();
        for entry in &patch.list.resource {
            covered.insert(&entry.dest);
            match archives.get(entry.dest.as_str()) {
                Some(members) => {
                    let missing: Vec<&Member> = members.iter().filter(|m| !have(&m.dest, m.size)).collect();
                    for m in members.iter() {
                        covered.insert(&m.dest);
                    }
                    if !missing.is_empty() {
                        download += entry.size;
                        extracted += missing.iter().map(|m| m.size).sum::<u64>();
                        files += missing.len();
                    }
                }
                None if !have(&entry.dest, entry.size) => {
                    download += entry.size;
                    files += 1;
                }
                None => {}
            }
        }
        for gone in &patch.list.delete_files {
            if !covered.contains(gone.as_str())
                && safe_path_cached(&dir, gone, Some(&dir_cache)).is_ok_and(|(_, m)| m.is_some_and(|m| m.is_file()))
            {
                delete += 1;
            }
        }
    }
    if scope.len() <= 256 {
        for entry in &scope {
            if !covered.contains(entry.dest.as_str()) && !have(&entry.dest, entry.size) {
                download += entry.size;
                files += 1;
            }
        }
    } else {
        let threads = std::thread::available_parallelism().map_or(4, |n| n.get()).clamp(2, WORKERS);
        let chunk_len = scope.len().div_ceil(threads);
        let (dl_sum, f_sum) = std::thread::scope(|s| {
            let dir_ref = &dir;
            let cache_ref = &dir_cache;
            let covered_ref = &covered;
            let guard_ref = &guard;
            let handles: Vec<_> = scope
                .chunks(chunk_len)
                .map(|chunk| {
                    s.spawn(move || {
                        let mut dl = 0u64;
                        let mut fl = 0usize;
                        for entry in chunk {
                            if covered_ref.contains(entry.dest.as_str()) {
                                continue;
                            }
                            let present_ok = match safe_path_cached(dir_ref, &entry.dest, Some(cache_ref)) {
                                Ok((_, Some(m))) if m.is_file() => m.len() == entry.size || guard_ref.may_differ(&entry.dest),
                                _ => false,
                            };
                            if !present_ok {
                                dl += entry.size;
                                fl += 1;
                            }
                        }
                        (dl, fl)
                    })
                })
                .collect();
            let mut dl = 0u64;
            let mut fl = 0usize;
            for h in handles {
                let (d, f) = h.join().unwrap();
                dl += d;
                fl += f;
            }
            (dl, fl)
        });
        download += dl_sum;
        files += f_sum;
    }
    if matches!(route, Route::Upgrade) {
        delete += obsolete_upgrade_files(&dir, &managed, &full)?.len();
    } else if !matches!(route, Route::Install) {
        for entry in managed.gaps_cached(&dir, &full.resource, &dir_cache).0 {
            if !covered.contains(entry.dest.as_str()) {
                download += entry.size;
                files += 1;
            }
        }
    }
    let document = if matches!(route, Route::Upgrade) {
        document::inspect_fresh(source, &net, &dir, &full, &no_cancel).context("checking the in-game document patch")?
    } else {
        document::inspect(source, &net, &dir, &full, &no_cancel).context("checking the in-game document patch")?
    };
    let (document_bytes, document_files) = if matches!(route, Route::Upgrade) {
        document::estimate_fresh(&document)
    } else {
        document::estimate(&document, &dir)
    };
    download += document_bytes;
    files += document_files;
    if !document.notes.is_empty() {
        note = Some(note.into_iter().chain(document.notes.iter().cloned()).collect::<Vec<_>>().join("\n"));
    }
    let required = if download + extracted == 0 { 0 } else { download + extracted + SPACE_MARGIN };
    let free = free_space(&dir)?;
    ensure_space(free, required, &dir)?;
    Ok(Plan {
        job: effective,
        download_bytes: download,
        required_free_bytes: required,
        free_bytes: free,
        files,
        delete,
        note,
        prep: Arc::new(Prep {
            source: source.clone(),
            dir,
            route,
            full,
            net,
            document: Some(Arc::new(document)),
        }),
    })
}

/// Blocking; verifies by MD5, resumable after `cancel` or a crash. `cancel` ends with `Err(Cancelled)`.
pub fn run(plan: Plan, cancel: &AtomicBool, progress: &mut dyn FnMut(Progress)) -> Result<Outcome> {
    let prep = &*plan.prep;
    ensure!(!crate::install::game_running()?, "PGR.exe is running; close the game first");
    let data = &prep.source.data;
    if matches!(prep.route, Route::Install) {
        check_install_dir(&prep.dir, &prep.source)?;
        fs::create_dir_all(&prep.dir).with_context(|| format!("creating {}", prep.dir.display()))?;
    }
    let dir = checked_root(&prep.dir)?;
    let state = dir.join(STATE_DIR);
    if state.exists() {
        ensure!(!is_link(&fs::symlink_metadata(&state)?), "refusing link: {}", state.display());
    }
    fs::create_dir_all(state.join("parts")).context("creating the resume folder")?;
    let marker = Marker {
        kind: match prep.route {
            Route::Install => MarkerKind::Install,
            Route::Upgrade => MarkerKind::Upgrade,
            Route::Repair | Route::Patch(_) => MarkerKind::Repair,
        },
        region: prep.source.region,
        version: prep.source.version.clone(),
    };
    fs::write(state.join(MARKER), serde_json::to_vec(&marker)?)?;

    let guard = if matches!(prep.route, Route::Upgrade) {
        Guard::for_upgrade(data, &dir)
    } else {
        Guard::new(data, &dir)
    };
    let ctx = Ctx::new(cancel);
    let dir_cache = DirCache::new();
    let mut runner = Runner {
        ctx: &ctx,
        net: &prep.net,
        dir: &dir,
        state: &state,
        guard: &guard,
        dir_cache: &dir_cache,
        emit: progress,
        meter: Meter { t: Instant::now(), bytes: 0, ema: 0.0 },
        variants: Mutex::new(Vec::new()),
        outcome: Outcome::default(),
    };
    runner.ctx.begin(Phase::FetchingIndex, 0, 0);
    runner.tick();
    let managed = Managed::new(data);
    match &prep.route {
        Route::Install => {
            let all: Vec<&Entry> = prep.full.resource.iter().collect();
            runner.fix(&all, &data.base_url, false)?;
        }
        Route::Repair => {
            let scope: Vec<&Entry> = prep.full.resource.iter().filter(|e| !managed.covers(&e.dest)).collect();
            runner.fix(&scope, &data.base_url, true)?;
            runner.restore_managed(&managed, &prep.full.resource, &data.base_url)?;
        }
        Route::Upgrade => {
            // Defer version-identity files (version.json, KRSDK.bin, KRSDKConfig.json) until after all other files
            // are verified and obsolete resource/document overlays are cleared so an interrupted upgrade (including
            // Steam installs without version.json) still detects the old version and resumes as Upgrade.
            let mut deferred_version: Vec<&Entry> = Vec::new();
            let mut main: Vec<&Entry> = Vec::with_capacity(prep.full.resource.len());
            for entry in &prep.full.resource {
                if matches!(entry.dest.as_str(), "version.json" | KRSDK_BIN | KRSDK_CONFIG) {
                    deferred_version.push(entry);
                } else {
                    main.push(entry);
                }
            }
            runner.fix(&main, &data.base_url, false)?;
            let obsolete = obsolete_upgrade_files(&dir, &managed, &prep.full)?;
            runner.delete_paths(&obsolete)?;
            remove_empty_document_dir(&dir)?;
            if !deferred_version.is_empty() {
                runner.fix(&deferred_version, &data.base_url, false)?;
            }
        }
        Route::Patch(patch) => {
            runner.patch(patch)?;
            let scope: Vec<&Entry> = prep.full.resource.iter().filter(|e| !managed.covers(&e.dest)).collect();
            runner.fix(&scope, &data.base_url, true)?;
            runner.restore_managed(&managed, &prep.full.resource, &data.base_url)?;
        }
    }
    runner.document(&prep.source, &prep.full, prep.document.as_deref())?;
    runner.ctx.begin(Phase::Finalizing, 0, 0);
    runner.tick();
    runner.outcome.downloaded_bytes = ctx.net_bytes.load(SeqCst);
    let mut variants = runner.variants.into_inner().unwrap();
    variants.sort();
    variants.dedup();
    runner.outcome.skipped_variants = variants;
    let outcome = runner.outcome;
    fs::remove_dir_all(&state).context("removing the resume folder")?;
    Ok(outcome)
}

/// What the in-game patch files (`document/{matrix,launch}`) still need; see [`check_document`].
pub struct DocPending {
    /// Bytes and files missing by size (the planning convention), for the "(N GB)" wording.
    pub bytes: u64,
    pub files: usize,
    source: ClientSource,
    dir: PathBuf,
    plan: document::DocPlan,
}

/// Looks at the install's in-game patch files against the region's pinned build without writing anything: only the
/// launcher file list (cached) and the two patch CDN indexes cross the network. `None` when the region pins no
/// document patch or `document/` already holds that build (every needed file present, both indexes written).
/// Errors (offline, PGR.exe running, a pin that no longer matches the CDN) mean "could not tell".
pub fn check_document(source: &ClientSource, dir: &Path, cancel: &AtomicBool) -> Result<Option<DocPending>> {
    let data = &source.data;
    if data.document.is_none() {
        return Ok(None);
    }
    ensure!(!crate::install::game_running()?, "PGR.exe is running; the patch files were not checked");
    let dir = checked_root(dir)?;
    // Never overwrite `document/` on an install whose base client is on a different version (or mid-upgrade):
    // applying 7.0 document bundles onto a 4.9 base binary leaves the client stuck on a black screen.
    if has_pending_upgrade_marker(&dir, source) {
        return Ok(None);
    }
    if let Ok(detected) = detect(&dir) {
        if let Some(found) = detected.version.as_deref() {
            if crate::package::compare_versions(found, &source.version).is_ok_and(|o| o != std::cmp::Ordering::Equal) {
                return Ok(None);
            }
        }
    }
    let net = Net::new(data)?;
    let full = get_list(&net, &data.index_file, &data.index_md5, cancel).context("downloading the official file list")?;
    let plan = document::inspect(source, &net, &dir, &full, cancel).context("checking the in-game document patch")?;
    if plan.trees.is_empty() {
        bail!("{}", plan.notes.join("; "));
    }
    if plan.notes.is_empty() && document::is_current(&plan, &dir)? {
        return Ok(None);
    }
    let (bytes, files) = document::estimate(&plan, &dir);
    Ok(Some(DocPending { bytes, files, source: source.clone(), dir, plan }))
}

/// Brings `document/` up to the pinned build: hashes what is there, downloads the delta (same CDN failover, sha1
/// checks and atomic installs as Verify & Repair; each tree's index goes in last) and returns the files fetched.
/// Resumable; a raised `cancel` ends with `Err(Cancelled)`. Nothing outside `document/` is written but the engine's
/// resume folder, which is removed again unless the run stopped early.
pub fn update_document(pending: DocPending, cancel: &AtomicBool, progress: &mut dyn FnMut(Progress)) -> Result<usize> {
    ensure!(!crate::install::game_running()?, "PGR.exe is running; close the game first");
    let DocPending { source, dir, plan, .. } = pending;
    let data = &source.data;
    let dir = checked_root(&dir)?;
    let state = dir.join(STATE_DIR);
    let created = !state.exists();
    if !created {
        ensure!(!is_link(&fs::symlink_metadata(&state)?), "refusing link: {}", state.display());
    }
    fs::create_dir_all(state.join("parts")).context("creating the resume folder")?;
    let guard = Guard::new(data, &dir);
    let net = Net::new(data)?;
    let ctx = Ctx::new(cancel);
    let dir_cache = DirCache::new();
    let mut runner = Runner {
        ctx: &ctx,
        net: &net,
        dir: &dir,
        state: &state,
        guard: &guard,
        dir_cache: &dir_cache,
        emit: progress,
        meter: Meter { t: Instant::now(), bytes: 0, ema: 0.0 },
        variants: Mutex::new(Vec::new()),
        outcome: Outcome::default(),
    };
    runner.ctx.begin(Phase::FetchingIndex, 0, 0);
    runner.tick();
    runner.restore_plan(&plan)?;
    let files = runner.outcome.document_files;
    if created {
        let _ = fs::remove_dir_all(&state);
    }
    Ok(files)
}

// ───────────────────────────── manifest ─────────────────────────────

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Metadata {
    application_version: String,
    originals: BTreeMap<String, Vec<String>>,
    #[serde(default)]
    downloads: BTreeMap<Region, RawSource>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RawSource {
    project_id: String,
    version: String,
    discovery: Vec<String>,
    cdn_list: Vec<String>,
    resources_exclude_path: Vec<String>,
    base_url: String,
    index_file: String,
    index_file_md5: String,
    size: u64,
    patches: Vec<RawPatch>,
    #[serde(default)]
    document_patch: Option<document::RawDocument>,
}

#[derive(Deserialize, Clone, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RawPatch {
    version: String,
    base_url: String,
    index_file: String,
    index_file_md5: String,
    size: u64,
}

#[derive(Debug)]
struct SourceData {
    discovery: Vec<String>,
    cdns: Vec<String>,
    exclude: Vec<String>,
    base_url: String,
    index_file: String,
    index_md5: String,
    patches: Vec<RawPatch>,
    originals: BTreeMap<String, Vec<String>>,
    document: Option<document::Document>,
}

impl RawSource {
    fn validate(&self, region: Region, application_version: &str, originals: &BTreeMap<String, Vec<String>>) -> Result<ClientSource> {
        let label = region.label();
        ensure!(
            Region::from_project(&self.project_id) == Some(region),
            "{label}: project id {} does not belong to this region",
            self.project_id
        );
        ensure!(
            self.version == application_version,
            "{label}: pinned download version {} differs from applicationVersion {application_version}",
            self.version
        );
        ensure!(!self.cdn_list.is_empty(), "{label}: no CDN hosts");
        for url in self.cdn_list.iter().chain(&self.discovery) {
            check_host_url(url).with_context(|| format!("{label}: bad URL"))?;
        }
        for cdn in &self.cdn_list {
            ensure!(cdn.ends_with('/'), "{label}: CDN URL must end with '/': {cdn}");
        }
        for path in std::iter::once(&self.base_url).chain([&self.index_file]).chain(self.patches.iter().flat_map(|p| [&p.base_url, &p.index_file])) {
            check_url_path(path).with_context(|| format!("{label}: bad path"))?;
        }
        ensure!(self.base_url.ends_with('/'), "{label}: baseUrl must end with '/'");
        for md5 in std::iter::once(&self.index_file_md5).chain(self.patches.iter().map(|p| &p.index_file_md5)) {
            ensure!(is_md5(md5), "{label}: bad index MD5 {md5}");
        }
        for p in &self.patches {
            ensure!(p.base_url.ends_with('/'), "{label}: patch baseUrl must end with '/'");
            crate::package::compare_versions(&p.version, &p.version).with_context(|| format!("{label}: bad patch version {}", p.version))?;
            ensure!(p.size > 0, "{label}: empty patch {}", p.version);
        }
        for prefix in &self.resources_exclude_path {
            check_rel(prefix)?;
        }
        Ok(ClientSource {
            region,
            version: self.version.clone(),
            full_size: self.size,
            data: Arc::new(SourceData {
                discovery: self.discovery.clone(),
                cdns: self.cdn_list.clone(),
                exclude: self.resources_exclude_path.clone(),
                base_url: self.base_url.clone(),
                index_file: self.index_file.clone(),
                index_md5: self.index_file_md5.to_ascii_lowercase(),
                patches: self
                    .patches
                    .iter()
                    .map(|p| RawPatch { index_file_md5: p.index_file_md5.to_ascii_lowercase(), ..p.clone() })
                    .collect(),
                originals: originals.iter().map(|(k, v)| (k.clone(), v.iter().map(|h| h.to_ascii_lowercase()).collect())).collect(),
                document: self.document_patch.as_ref().map(|d| d.validate(label)).transpose()?,
            }),
        })
    }
}

/// https, or http only for numeric loopback (the test fixture server).
fn check_host_url(url: &str) -> Result<()> {
    let parsed = reqwest::Url::parse(url).with_context(|| format!("invalid URL {url}"))?;
    ensure!(parsed.username().is_empty() && parsed.password().is_none() && parsed.query().is_none() && parsed.fragment().is_none(), "unexpected URL parts in {url}");
    match parsed.scheme() {
        "https" if parsed.host_str().is_some() => Ok(()),
        "http" if parsed.host_str().and_then(|h| h.trim_matches(['[', ']']).parse::<std::net::IpAddr>().ok()).is_some_and(|ip| ip.is_loopback()) => Ok(()),
        _ => bail!("{url} must use HTTPS"),
    }
}

/// A URL path below a CDN root: relative, no dot segments, no query/fragment/backslash.
fn check_url_path(path: &str) -> Result<()> {
    ensure!(
        !path.is_empty()
            && !path.starts_with('/')
            && !path.contains(['\\', '?', '#', '\0'])
            && !path.split('/').any(|p| p == ".." || p == "."),
        "unsafe URL path {path:?}"
    );
    Ok(())
}

fn encode_path(path: &str) -> String {
    let mut out = String::with_capacity(path.len());
    for b in path.bytes() {
        if b.is_ascii_alphanumeric() || b"-._~/".contains(&b) {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{b:02X}"));
        }
    }
    out
}

fn is_md5(s: &str) -> bool {
    s.len() == 32 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

// ───────────────────────────── file lists ─────────────────────────────

#[derive(Deserialize, Clone, Debug)]
#[serde(deny_unknown_fields)]
struct Chunk {
    start: u64,
    end: u64,
    md5: String,
}

#[derive(Deserialize, Clone, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Entry {
    dest: String,
    md5: String,
    size: u64,
    #[serde(default)]
    chunk_infos: Option<Vec<Chunk>>,
    #[serde(default)]
    from_folder: Option<String>,
}

#[derive(Deserialize, Clone, Debug)]
#[serde(deny_unknown_fields)]
struct Member {
    dest: String,
    md5: String,
    size: u64,
}

#[derive(Deserialize, Clone, Debug)]
#[serde(deny_unknown_fields)]
struct ZipInfo {
    dest: String,
    entries: Vec<Member>,
}

/// Full file list or patch list (`deleteFiles`/`zipInfos` only appear in patches). Unknown fields are rejected so a
/// differential-patch format can never be mistaken for whole files.
#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct FileList {
    resource: Vec<Entry>,
    #[serde(default)]
    delete_files: Vec<String>,
    #[serde(default)]
    zip_infos: Vec<ZipInfo>,
}

impl FileList {
    fn archives(&self) -> HashMap<&str, &Vec<Member>> {
        self.zip_infos.iter().map(|z| (z.dest.as_str(), &z.entries)).collect()
    }
}

#[derive(Debug)]
struct Patch {
    reference: RawPatch,
    list: Arc<FileList>,
}

fn validate_list(list: &FileList) -> Result<()> {
    let mut seen = HashSet::new();
    for e in &list.resource {
        check_rel(&e.dest)?;
        ensure!(is_md5(&e.md5), "bad MD5 for {}", e.dest);
        ensure!(seen.insert(e.dest.as_str()), "duplicate file in list: {}", e.dest);
        if let Some(chunks) = &e.chunk_infos {
            let mut next = 0u64;
            for c in chunks {
                ensure!(c.start == next && c.end >= c.start && is_md5(&c.md5), "malformed chunk table for {}", e.dest);
                next = c.end + 1;
            }
            ensure!(next == e.size && !chunks.is_empty(), "chunk table does not cover {}", e.dest);
        }
        if let Some(from) = &e.from_folder {
            check_url_path(from)?;
        }
    }
    for gone in &list.delete_files {
        check_rel(gone)?;
    }
    Ok(())
}

fn validate_patch(list: &FileList) -> Result<()> {
    let by_dest: HashSet<&str> = list.resource.iter().map(|e| e.dest.as_str()).collect();
    for z in &list.zip_infos {
        ensure!(by_dest.contains(z.dest.as_str()), "patch archive {} is not listed as a resource", z.dest);
        for m in &z.entries {
            check_rel(&m.dest)?;
            ensure!(is_md5(&m.md5), "bad MD5 for {}", m.dest);
        }
    }
    let archives = list.archives();
    for e in &list.resource {
        if !archives.contains_key(e.dest.as_str()) {
            ensure!(e.from_folder.is_some(), "patch entry {} has no download location", e.dest);
        }
    }
    Ok(())
}

static LISTS: LazyLock<Mutex<HashMap<String, Arc<FileList>>>> = LazyLock::new(Default::default);

/// Downloads a file list, authenticates it against its pinned MD5, and caches it by that MD5 for the process.
fn get_list(net: &Net, path: &str, md5: &str, cancel: &AtomicBool) -> Result<Arc<FileList>> {
    if let Some(list) = LISTS.lock().unwrap().get(md5) {
        return Ok(list.clone());
    }
    let bytes = net.get(path, cancel)?;
    let actual = md5_hex(&bytes);
    ensure!(actual == md5, "the file list {path} does not match its pinned MD5 (expected {md5}, got {actual}); refusing to use it");
    let list: FileList = serde_json::from_slice(&bytes).context("unsupported file list format (only whole-file patches are supported)")?;
    validate_list(&list)?;
    let list = Arc::new(list);
    LISTS.lock().unwrap().insert(md5.to_owned(), list.clone());
    Ok(list)
}

// ───────────────────────────── plan internals ─────────────────────────────

#[derive(Debug)]
enum Route {
    Install,
    Repair,
    Upgrade,
    Patch(Arc<Patch>),
}

struct Prep {
    source: ClientSource,
    dir: PathBuf,
    route: Route,
    full: Arc<FileList>,
    net: Arc<Net>,
    document: Option<Arc<document::DocPlan>>,
}

impl std::fmt::Debug for Prep {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Prep")
            .field("source", &self.source)
            .field("dir", &self.dir)
            .field("route", &self.route)
            .field("full_len", &self.full.resource.len())
            .finish()
    }
}

fn with_dir(job: &Job, dir: PathBuf) -> Job {
    match job {
        Job::Install { .. } => Job::Install { dir },
        Job::Repair { .. } => Job::Repair { dir },
        Job::Update { .. } => Job::Update { dir },
        Job::Adopt { .. } => Job::Adopt { dir },
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum MarkerKind {
    Install,
    Repair,
    Upgrade,
}

#[derive(Serialize, Deserialize)]
struct Marker {
    kind: MarkerKind,
    region: Region,
    version: String,
}

fn has_pending_upgrade_marker(dir: &Path, source: &ClientSource) -> bool {
    let Ok(bytes) = fs::read(dir.join(STATE_DIR).join(MARKER)) else { return false };
    serde_json::from_slice::<Marker>(&bytes)
        .is_ok_and(|m| m.kind == MarkerKind::Upgrade && m.region == source.region && m.version == source.version)
}

/// Install needs an empty folder, or one this very install already started (resume).
fn check_install_dir(dir: &Path, source: &ClientSource) -> Result<()> {
    let Ok(meta) = fs::symlink_metadata(dir) else { return Ok(()) };
    ensure!(meta.is_dir() && !is_link(&meta), "{} is not a regular folder", dir.display());
    if fs::read_dir(dir)?.next().is_none() {
        return Ok(());
    }
    let marker: Option<Marker> = fs::read(dir.join(STATE_DIR).join(MARKER)).ok().and_then(|b| serde_json::from_slice(&b).ok());
    match marker {
        Some(m) if m.kind == MarkerKind::Install && m.region == source.region && m.version == source.version => Ok(()),
        _ => bail!("{} is not empty. Install needs an empty folder; use Repair or Adopt for an existing install.", dir.display()),
    }
}

fn checked_root(dir: &Path) -> Result<PathBuf> {
    let meta = fs::symlink_metadata(dir).with_context(|| format!("cannot open {}", dir.display()))?;
    ensure!(meta.is_dir() && !is_link(&meta), "{} is not a regular folder", dir.display());
    fs::canonicalize(dir).with_context(|| format!("cannot open {}", dir.display()))
}

/// Resource files the game manages itself (`resourcesExcludePath`): Repair only restores missing ones, never
/// replaces or deletes existing ones.
struct Managed(Vec<String>);
impl Managed {
    fn new(data: &SourceData) -> Self {
        Managed(data.exclude.iter().map(|p| format!("{}/", p.trim_end_matches('/'))).collect())
    }
    fn covers(&self, dest: &str) -> bool {
        self.0.iter().any(|p| dest.starts_with(p.as_str()))
    }
    /// Managed entries that are missing, and those present with a size other than the index's.
    fn gaps_cached<'a>(&self, dir: &Path, entries: &'a [Entry], cache: &DirCache) -> (Vec<&'a Entry>, Vec<&'a Entry>) {
        let (mut missing, mut resized) = (Vec::new(), Vec::new());
        for e in entries.iter().filter(|e| self.covers(&e.dest)) {
            match safe_path_cached(dir, &e.dest, Some(cache)) {
                Ok((_, None)) => missing.push(e),
                Ok((_, Some(m))) if m.is_file() && m.len() != e.size => resized.push(e),
                _ => {}
            }
        }
        (missing, resized)
    }
}

const DOCUMENT_REL: &str = "PGR_Data/StreamingAssets/document";

fn collect_rel_files(root: &Path, rel_prefix: &str, out: &mut Vec<String>) -> Result<()> {
    let (start_abs, meta) = safe_path_cached(root, rel_prefix, None)?;
    let Some(meta) = meta else { return Ok(()) };
    ensure!(!is_link(&meta), "refusing link: {}", start_abs.display());
    if !meta.is_dir() {
        return Ok(());
    }
    let mut stack = vec![(start_abs, rel_prefix.to_owned())];
    while let Some((dir_abs, dir_rel)) = stack.pop() {
        for entry in fs::read_dir(&dir_abs).with_context(|| format!("reading {}", dir_abs.display()))? {
            let entry = entry?;
            let path = entry.path();
            let m = fs::symlink_metadata(&path).with_context(|| format!("inspecting {}", path.display()))?;
            ensure!(!is_link(&m), "refusing link: {}", path.display());
            let name = entry.file_name().to_string_lossy().into_owned();
            let rel = format!("{dir_rel}/{name}");
            if m.is_dir() {
                stack.push((path, rel));
            } else if m.is_file() {
                out.push(rel);
            }
        }
    }
    Ok(())
}

/// Files to remove during a full-index version upgrade: obsolete files under Kuro-managed resource folders
/// (`resourcesExcludePath`) not present in the target file list, plus stale `StreamingAssets/document/` overlays
/// from the previous version that would break the upgraded client.
fn obsolete_upgrade_files(dir: &Path, managed: &Managed, full: &FileList) -> Result<Vec<String>> {
    let keep: HashSet<&str> = full.resource.iter().map(|e| e.dest.as_str()).collect();
    let mut obsolete = Vec::new();
    for prefix in &managed.0 {
        let trimmed = prefix.trim_end_matches('/');
        let mut found = Vec::new();
        collect_rel_files(dir, trimmed, &mut found)?;
        for rel in found {
            if !keep.contains(rel.as_str()) {
                obsolete.push(rel);
            }
        }
    }
    collect_rel_files(dir, DOCUMENT_REL, &mut obsolete)?;
    obsolete.sort();
    obsolete.dedup();
    Ok(obsolete)
}

fn remove_empty_document_dir(dir: &Path) -> Result<()> {
    let (path, meta) = safe_path_cached(dir, DOCUMENT_REL, None)?;
    let Some(meta) = meta else { return Ok(()) };
    if meta.is_dir() && !is_link(&meta) {
        let _ = fs::remove_dir(&path);
    }
    Ok(())
}

/// Thread-safe cache of verified (non-link) existing ancestor directories relative to a game root.
struct DirCache(RwLock<HashSet<String>>);

impl DirCache {
    fn new() -> Self {
        DirCache(RwLock::new(HashSet::new()))
    }
    fn contains(&self, rel_dir: &str) -> bool {
        self.0.read().unwrap().contains(rel_dir)
    }
    fn insert(&self, rel_dir: &str) {
        self.0.write().unwrap().insert(rel_dir.to_owned());
    }
    fn clear(&self) {
        self.0.write().unwrap().clear();
    }
}

fn ensure_space(free: u64, required: u64, dir: &Path) -> Result<()> {
    ensure!(
        free >= required,
        "not enough free disk space for {}: need {:.1} GB, {:.1} GB available",
        dir.display(),
        required as f64 / 1e9,
        free as f64 / 1e9
    );
    Ok(())
}

fn free_space(path: &Path) -> Result<u64> {
    let mut existing = path;
    while !existing.exists() {
        existing = existing.parent().context("the folder has no existing parent")?;
    }
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows::{core::PCWSTR, Win32::Storage::FileSystem::GetDiskFreeSpaceExW};
        let wide: Vec<u16> = existing.as_os_str().encode_wide().chain(Some(0)).collect();
        let mut free = 0u64;
        unsafe { GetDiskFreeSpaceExW(PCWSTR(wide.as_ptr()), Some(&mut free), None, None) }
            .with_context(|| format!("reading free space of {}", existing.display()))?;
        Ok(free)
    }
    // ponytail: the launcher is Windows-only; other hosts (tests) report unlimited space.
    #[cfg(not(windows))]
    {
        let _ = existing;
        Ok(u64::MAX)
    }
}

// ───────────────────────────── paths ─────────────────────────────

/// A relative path from a CDN list: forward slashes, normal components only, no streams/drives/reserved endings.
fn check_rel(rel: &str) -> Result<()> {
    let bad = rel.is_empty()
        || rel.len() > 400
        || rel.starts_with('/')
        || rel.contains(['\\', ':', '\0'])
        || rel.chars().any(char::is_control)
        || rel.split('/').any(|p| p.is_empty() || p == "." || p == ".." || p.ends_with('.') || p.ends_with(' '));
    ensure!(!bad, "unsafe path in file list: {rel:?}");
    Ok(())
}

fn is_link(meta: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if meta.file_attributes() & 0x400 != 0 {
            return true;
        }
    }
    meta.file_type().is_symlink()
}

/// `root/rel` after validating `rel` and refusing links/reparse points in every existing component.
/// Returns the resolved path and the leaf's `symlink_metadata` if it exists, using `cache` to skip
/// re-statting already-verified ancestor directories.
fn safe_path_cached(root: &Path, rel: &str, cache: Option<&DirCache>) -> Result<(PathBuf, Option<fs::Metadata>)> {
    check_rel(rel)?;
    let (parent_opt, leaf) = match rel.rsplit_once('/') {
        Some((p, l)) => (Some(p), l),
        None => (None, rel),
    };
    let mut path = root.to_path_buf();
    if let Some(parent) = parent_opt {
        if cache.is_some_and(|c| c.contains(parent)) {
            path.push(parent);
        } else {
            let mut all_dirs = true;
            for part in parent.split('/') {
                path.push(part);
                if let Ok(meta) = fs::symlink_metadata(&path) {
                    ensure!(!is_link(&meta), "refusing link or reparse point: {}", path.display());
                    if !meta.is_dir() {
                        all_dirs = false;
                    }
                } else {
                    all_dirs = false;
                }
            }
            if all_dirs {
                if let Some(c) = cache {
                    c.insert(parent);
                }
            }
        }
    }
    path.push(leaf);
    let leaf_meta = match fs::symlink_metadata(&path) {
        Ok(meta) => {
            ensure!(!is_link(&meta), "refusing link or reparse point: {}", path.display());
            Some(meta)
        }
        Err(_) => None,
    };
    Ok((path, leaf_meta))
}

fn safe_path(root: &Path, rel: &str) -> Result<PathBuf> {
    safe_path_cached(root, rel, None).map(|(p, _)| p)
}

fn hex_encode(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut out = vec![0u8; bytes.len() * 2];
    for (i, &b) in bytes.iter().enumerate() {
        out[i * 2] = HEX[(b >> 4) as usize];
        out[i * 2 + 1] = HEX[(b & 0xf) as usize];
    }
    // SAFETY: `HEX` contains only ASCII bytes.
    String::from_utf8(out).unwrap()
}

fn part_name(dest: &str) -> String {
    use sha2::{Digest, Sha256};
    let digest = Sha256::digest(dest.as_bytes());
    hex_encode(&digest[..8])
}

/// Atomically moves a verified `temp` file (same volume) to `dest`.
fn install_file(temp: &Path, dest: &Path) -> Result<()> {
    if let Some(parent) = dest.parent() {
        fs::create_dir_all(parent).with_context(|| format!("creating {}", parent.display()))?;
    }
    if let Ok(meta) = fs::symlink_metadata(dest) {
        ensure!(meta.is_file() && !is_link(&meta), "refusing to replace non-regular {}", dest.display());
        if meta.permissions().readonly() {
            let mut perms = meta.permissions();
            #[allow(clippy::permissions_set_readonly_false)]
            perms.set_readonly(false);
            fs::set_permissions(dest, perms)?;
        }
    }
    fs::rename(temp, dest).with_context(|| format!("replacing {} (is it in use?)", dest.display()))
}

// ───────────────────────────── MD5 ─────────────────────────────

/// Kuro publishes MD5 only (no crate for it in the tree), so the hash is implemented here (RFC 1321).
#[derive(Clone)]
struct Md5 {
    state: [u32; 4],
    buf: [u8; 64],
    fill: usize,
    len: u64,
}

const MD5_K: [u32; 64] = [
    0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
    0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
    0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
    0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
    0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
    0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
    0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
    0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391,
];

thread_local! {
    static HASH_BUF: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
}

impl Md5 {
    fn new() -> Self {
        Md5 { state: [0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476], buf: [0; 64], fill: 0, len: 0 }
    }

    #[inline(always)]
    fn block(state: &mut [u32; 4], block: &[u8]) {
        let m: [u32; 16] = std::array::from_fn(|i| u32::from_le_bytes(block[i * 4..i * 4 + 4].try_into().unwrap()));
        let [mut a, mut b, mut c, mut d] = *state;

        macro_rules! r1 {
            ($a:ident, $b:ident, $c:ident, $d:ident, $g:expr, $s:expr, $i:expr) => {
                let f = (($b & $c) | (!$b & $d)).wrapping_add($a).wrapping_add(MD5_K[$i]).wrapping_add(m[$g]);
                $a = $b.wrapping_add(f.rotate_left($s));
            };
        }
        macro_rules! r2 {
            ($a:ident, $b:ident, $c:ident, $d:ident, $g:expr, $s:expr, $i:expr) => {
                let f = (($d & $b) | (!$d & $c)).wrapping_add($a).wrapping_add(MD5_K[$i]).wrapping_add(m[$g]);
                $a = $b.wrapping_add(f.rotate_left($s));
            };
        }
        macro_rules! r3 {
            ($a:ident, $b:ident, $c:ident, $d:ident, $g:expr, $s:expr, $i:expr) => {
                let f = ($b ^ $c ^ $d).wrapping_add($a).wrapping_add(MD5_K[$i]).wrapping_add(m[$g]);
                $a = $b.wrapping_add(f.rotate_left($s));
            };
        }
        macro_rules! r4 {
            ($a:ident, $b:ident, $c:ident, $d:ident, $g:expr, $s:expr, $i:expr) => {
                let f = ($c ^ ($b | !$d)).wrapping_add($a).wrapping_add(MD5_K[$i]).wrapping_add(m[$g]);
                $a = $b.wrapping_add(f.rotate_left($s));
            };
        }

        r1!(a, b, c, d, 0, 7, 0);   r1!(d, a, b, c, 1, 12, 1);  r1!(c, d, a, b, 2, 17, 2);  r1!(b, c, d, a, 3, 22, 3);
        r1!(a, b, c, d, 4, 7, 4);   r1!(d, a, b, c, 5, 12, 5);  r1!(c, d, a, b, 6, 17, 6);  r1!(b, c, d, a, 7, 22, 7);
        r1!(a, b, c, d, 8, 7, 8);   r1!(d, a, b, c, 9, 12, 9);  r1!(c, d, a, b, 10, 17, 10); r1!(b, c, d, a, 11, 22, 11);
        r1!(a, b, c, d, 12, 7, 12); r1!(d, a, b, c, 13, 12, 13); r1!(c, d, a, b, 14, 17, 14); r1!(b, c, d, a, 15, 22, 15);

        r2!(a, b, c, d, 1, 5, 16);  r2!(d, a, b, c, 6, 9, 17);  r2!(c, d, a, b, 11, 14, 18); r2!(b, c, d, a, 0, 20, 19);
        r2!(a, b, c, d, 5, 5, 20);  r2!(d, a, b, c, 10, 9, 21); r2!(c, d, a, b, 15, 14, 22); r2!(b, c, d, a, 4, 20, 23);
        r2!(a, b, c, d, 9, 5, 24);  r2!(d, a, b, c, 14, 9, 25); r2!(c, d, a, b, 3, 14, 26);  r2!(b, c, d, a, 8, 20, 27);
        r2!(a, b, c, d, 13, 5, 28); r2!(d, a, b, c, 2, 9, 29);  r2!(c, d, a, b, 7, 14, 30);  r2!(b, c, d, a, 12, 20, 31);

        r3!(a, b, c, d, 5, 4, 32);  r3!(d, a, b, c, 8, 11, 33); r3!(c, d, a, b, 11, 16, 34); r3!(b, c, d, a, 14, 23, 35);
        r3!(a, b, c, d, 1, 4, 36);  r3!(d, a, b, c, 4, 11, 37); r3!(c, d, a, b, 7, 16, 38);  r3!(b, c, d, a, 10, 23, 39);
        r3!(a, b, c, d, 13, 4, 40); r3!(d, a, b, c, 0, 11, 41); r3!(c, d, a, b, 3, 16, 42);  r3!(b, c, d, a, 6, 23, 43);
        r3!(a, b, c, d, 9, 4, 44);  r3!(d, a, b, c, 12, 11, 45); r3!(c, d, a, b, 15, 16, 46); r3!(b, c, d, a, 2, 23, 47);

        r4!(a, b, c, d, 0, 6, 48);  r4!(d, a, b, c, 7, 10, 49); r4!(c, d, a, b, 14, 15, 50); r4!(b, c, d, a, 5, 21, 51);
        r4!(a, b, c, d, 12, 6, 52); r4!(d, a, b, c, 3, 10, 53); r4!(c, d, a, b, 10, 15, 54); r4!(b, c, d, a, 1, 21, 55);
        r4!(a, b, c, d, 8, 6, 56);  r4!(d, a, b, c, 15, 10, 57); r4!(c, d, a, b, 6, 15, 58);  r4!(b, c, d, a, 13, 21, 59);
        r4!(a, b, c, d, 4, 6, 60);  r4!(d, a, b, c, 11, 10, 61); r4!(c, d, a, b, 2, 15, 62);  r4!(b, c, d, a, 9, 21, 63);

        state[0] = state[0].wrapping_add(a);
        state[1] = state[1].wrapping_add(b);
        state[2] = state[2].wrapping_add(c);
        state[3] = state[3].wrapping_add(d);
    }

    fn update(&mut self, mut data: &[u8]) {
        self.len += data.len() as u64;
        if self.fill > 0 {
            let take = (64 - self.fill).min(data.len());
            self.buf[self.fill..self.fill + take].copy_from_slice(&data[..take]);
            self.fill += take;
            data = &data[take..];
            if self.fill < 64 {
                return;
            }
            let block = self.buf;
            Self::block(&mut self.state, &block);
            self.fill = 0;
        }
        let mut blocks = data.chunks_exact(64);
        for block in &mut blocks {
            Self::block(&mut self.state, block);
        }
        let rest = blocks.remainder();
        self.buf[..rest.len()].copy_from_slice(rest);
        self.fill = rest.len();
    }

    fn finish(mut self) -> String {
        const HEX: &[u8; 16] = b"0123456789abcdef";
        let bits = self.len.wrapping_mul(8);
        let pad_len = 1 + (119 - self.fill) % 64;
        let mut pad = [0u8; 72];
        pad[0] = 0x80;
        pad[pad_len..pad_len + 8].copy_from_slice(&bits.to_le_bytes());
        self.update(&pad[..pad_len + 8]);
        let mut out = [0u8; 32];
        for (i, w) in self.state.iter().enumerate() {
            for (j, b) in w.to_le_bytes().iter().enumerate() {
                let idx = (i * 4 + j) * 2;
                out[idx] = HEX[(b >> 4) as usize];
                out[idx + 1] = HEX[(b & 0xf) as usize];
            }
        }
        std::str::from_utf8(&out).unwrap().to_owned()
    }
}

fn md5_hex(data: &[u8]) -> String {
    let mut m = Md5::new();
    m.update(data);
    m.finish()
}

/// MD5 of `len` bytes of `file` starting at `start`; errors if the file is shorter.
fn md5_range(file: &mut File, start: u64, len: u64) -> Result<String> {
    Hash::Md5.range(file, start, len)
}

#[cfg(test)]
fn md5_file(path: &Path) -> Result<String> {
    let mut file = File::open(path)?;
    let len = file.metadata()?.len();
    md5_range(&mut file, 0, len)
}

/// Digest a list entry is pinned with: Kuro's launcher lists use MD5, the in-game document indexes SHA-1.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Hash {
    Md5,
    Sha1,
}

impl Hash {
    fn start(self) -> StreamingHash {
        match self {
            Hash::Md5 => StreamingHash::Md5(Md5::new()),
            Hash::Sha1 => {
                use sha1::Digest;
                StreamingHash::Sha1(sha1::Sha1::new())
            }
        }
    }

    /// Lowercase hex digest of `len` bytes of `file` starting at `start`; errors if the file is shorter.
    fn range(self, file: &mut File, start: u64, len: u64) -> Result<String> {
        file.seek(SeekFrom::Start(start))?;
        let mut hasher = self.start();
        if len == 0 {
            return Ok(hasher.finish());
        }
        let target_buf = (len as usize).min(IO_BUF_BYTES);
        HASH_BUF.with(|cell| -> Result<()> {
            let mut buf = cell.borrow_mut();
            if buf.len() < target_buf {
                buf.resize(target_buf, 0);
            }
            let mut left = len;
            while left > 0 {
                let want = buf.len().min(left as usize);
                file.read_exact(&mut buf[..want])?;
                hasher.update(&buf[..want]);
                left -= want as u64;
            }
            Ok(())
        })?;
        Ok(hasher.finish())
    }
}

enum StreamingHash {
    Md5(Md5),
    Sha1(sha1::Sha1),
}

impl StreamingHash {
    fn update(&mut self, data: &[u8]) {
        match self {
            StreamingHash::Md5(m) => m.update(data),
            StreamingHash::Sha1(s) => {
                use sha1::Digest;
                s.update(data);
            }
        }
    }

    fn finish(self) -> String {
        match self {
            StreamingHash::Md5(m) => m.finish(),
            StreamingHash::Sha1(s) => {
                use sha1::Digest;
                hex_encode(&s.finalize())
            }
        }
    }
}

// ───────────────────────────── network ─────────────────────────────

struct CdnEntry {
    url: Arc<str>,
    priority: usize,
    fails: u32,
    ewma_bps: f64,
    samples: u32,
}

/// Threshold below which a measured primary CDN yields to an unmeasured healthy peer so it gets sampled.
const SLOW_CDN_BPS: f64 = 4.0 * 1024.0 * 1024.0;

struct Net {
    client: reqwest::blocking::Client,
    discovery: Vec<String>,
    state: Mutex<NetState>,
    snapshot: RwLock<Arc<[Arc<str>]>>,
}

struct NetState {
    cdns: Vec<CdnEntry>,
    discovered: bool,
}

impl NetState {
    fn ranked_hosts(&self) -> Arc<[Arc<str>]> {
        let mut idx: Vec<usize> = (0..self.cdns.len()).collect();
        idx.sort_by(|&a, &b| {
            let (ca, cb) = (&self.cdns[a], &self.cdns[b]);
            let demoted_a = ca.fails >= DEMOTE_AFTER;
            let demoted_b = cb.fails >= DEMOTE_AFTER;
            demoted_a
                .cmp(&demoted_b)
                .then_with(|| {
                    if !demoted_a {
                        // A proven-slow host yields to unmeasured or faster healthy peers.
                        let slow_a = ca.samples >= 2 && ca.ewma_bps < SLOW_CDN_BPS;
                        let slow_b = cb.samples >= 2 && cb.ewma_bps < SLOW_CDN_BPS;
                        slow_a.cmp(&slow_b).then_with(|| {
                            if ca.samples > 0 && cb.samples > 0 {
                                cb.ewma_bps.total_cmp(&ca.ewma_bps)
                            } else {
                                std::cmp::Ordering::Equal
                            }
                        })
                    } else {
                        std::cmp::Ordering::Equal
                    }
                })
                .then_with(|| ca.priority.cmp(&cb.priority))
        });
        idx.into_iter().map(|i| Arc::clone(&self.cdns[i].url)).collect()
    }
}

impl Net {
    fn new(data: &SourceData) -> Result<Net> {
        Net::with_hosts(&data.discovery, &data.cdns)
    }

    fn with_hosts(discovery: &[String], cdns: &[String]) -> Result<Net> {
        let client = wine_safe(
            reqwest::blocking::Client::builder()
                .user_agent(concat!("AscNetLauncher/", env!("CARGO_PKG_VERSION")))
                .connect_timeout(Duration::from_secs(15))
                .timeout(REQUEST_TIMEOUT)
                .pool_max_idle_per_host(NET_WORKERS)
                .tcp_nodelay(true)
                .redirect(reqwest::redirect::Policy::limited(3)),
        )
        .build()
        .context("creating the HTTP client")?;
        let entries: Vec<CdnEntry> = cdns
            .iter()
            .enumerate()
            .map(|(i, c)| CdnEntry { url: Arc::from(c.as_str()), priority: i, fails: 0, ewma_bps: 0.0, samples: 0 })
            .collect();
        let initial: Arc<[Arc<str>]> = entries.iter().map(|e| Arc::clone(&e.url)).collect();
        Ok(Net {
            client,
            discovery: discovery.to_vec(),
            state: Mutex::new(NetState { cdns: entries, discovered: false }),
            snapshot: RwLock::new(initial),
        })
    }

    fn refresh_snapshot(&self, state: &NetState) {
        let ranked = state.ranked_hosts();
        let mut snap = self.snapshot.write().unwrap();
        if snap.len() != ranked.len() || snap.iter().zip(ranked.iter()).any(|(a, b)| !Arc::ptr_eq(a, b)) {
            *snap = ranked;
        }
    }

    /// Hosts in priority/speed order; hosts that failed repeatedly in a row go last.
    fn order(&self) -> Arc<[Arc<str>]> {
        Arc::clone(&self.snapshot.read().unwrap())
    }

    fn mark(&self, cdn: &str, ok: bool) {
        let mut state = self.state.lock().unwrap();
        if let Some(entry) = state.cdns.iter_mut().find(|e| &*e.url == cdn) {
            let before = entry.fails >= DEMOTE_AFTER;
            entry.fails = if ok { 0 } else { entry.fails + 1 };
            if (entry.fails >= DEMOTE_AFTER) != before {
                self.refresh_snapshot(&state);
            }
        }
    }

    fn record_speed(&self, cdn: &str, bytes: u64, elapsed: Duration) {
        let secs = elapsed.as_secs_f64();
        if bytes < 64 * 1024 || secs <= 0.001 {
            return;
        }
        let bps = bytes as f64 / secs;
        let mut state = self.state.lock().unwrap();
        if let Some(entry) = state.cdns.iter_mut().find(|e| &*e.url == cdn) {
            entry.ewma_bps = if entry.samples == 0 { bps } else { 0.7 * entry.ewma_bps + 0.3 * bps };
            entry.samples = entry.samples.saturating_add(1);
            if state.cdns.len() > 1 {
                self.refresh_snapshot(&state);
            }
        }
    }

    /// Adds the hosts of the live index (never its paths) once, after every pinned host failed.
    fn discover(&self) {
        {
            let mut state = self.state.lock().unwrap();
            if std::mem::replace(&mut state.discovered, true) {
                return;
            }
        }
        for url in &self.discovery {
            let Ok(response) = self.client.get(url).send().and_then(|r| r.error_for_status()) else { continue };
            let length = response.content_length();
            if length.is_some_and(|n| n > MAX_LIST_BYTES as u64) {
                continue;
            }
            let mut response = response;
            let Ok(body) = read_body(&mut response, length, MAX_LIST_BYTES) else { continue };
            if length.is_some_and(|n| body.len() as u64 != n) || body.len() > MAX_LIST_BYTES {
                continue;
            }
            let mut text = Vec::new();
            let raw = if body.starts_with(&[0x1f, 0x8b]) {
                if flate2::read::GzDecoder::new(&body[..]).take(MAX_LIST_BYTES as u64).read_to_end(&mut text).is_err() {
                    continue;
                }
                &text[..]
            } else {
                &body[..]
            };
            let Ok(cdns) = extract_manifest_cdns(raw) else { continue };
            if cdns.is_empty() {
                continue;
            }
            let mut state = self.state.lock().unwrap();
            let mut added = false;
            for url in cdns {
                if !state.cdns.iter().any(|e| &*e.url == url) {
                    let priority = state.cdns.len();
                    state.cdns.push(CdnEntry { url: Arc::from(url.as_str()), priority, fails: 0, ewma_bps: 0.0, samples: 0 });
                    added = true;
                }
            }
            if added {
                self.refresh_snapshot(&state);
            }
            return;
        }
    }

    /// Opens `path` (optionally `bytes=a-b`, inclusive) on the first CDN that answers correctly; rounds with backoff.
    #[cfg(test)]
    fn open(&self, path: &str, range: Option<(u64, u64)>, cancel: &AtomicBool) -> Result<reqwest::blocking::Response> {
        self.open_host(path, range, cancel).map(|(_, response)| response)
    }

    fn open_host(&self, path: &str, range: Option<(u64, u64)>, cancel: &AtomicBool) -> Result<(Arc<str>, reqwest::blocking::Response)> {
        let encoded = encode_path(path);
        let mut last = anyhow!("no CDN host configured");
        for round in 0..ROUNDS {
            let hosts = self.order();
            for cdn in hosts.iter() {
                if cancel.load(SeqCst) {
                    return Err(cancelled());
                }
                let url = format!("{cdn}{encoded}");
                let mut request = self.client.get(&url);
                if let Some((a, b)) = range {
                    request = request.header(reqwest::header::RANGE, format!("bytes={a}-{b}"));
                }
                match request.send() {
                    Ok(response) => {
                        let status = response.status();
                        if status.as_u16() == if range.is_some() { 206 } else { 200 } {
                            self.mark(cdn, true);
                            return Ok((Arc::clone(cdn), response));
                        }
                        // A missing file is not the host's fault; server errors are.
                        self.mark(cdn, status.as_u16() < 500 && status.as_u16() != 429);
                        last = anyhow!("{url}: HTTP {status}");
                    }
                    Err(e) => {
                        self.mark(cdn, false);
                        last = anyhow!("{url}: {e}");
                    }
                }
            }
            if round == 0 {
                self.discover();
            }
            if round + 1 < ROUNDS {
                sleep_cancellable(retry_backoff(round), cancel)?;
            }
        }
        Err(last.context(format!("all download servers failed for {path}")))
    }

    fn get(&self, path: &str, cancel: &AtomicBool) -> Result<Vec<u8>> {
        let mut last = anyhow!("download failed");
        for _ in 0..ROUNDS {
            if cancel.load(SeqCst) {
                return Err(cancelled());
            }
            let started = Instant::now();
            let (cdn, mut response) = self.open_host(path, None, cancel)?;
            let length = response.content_length();
            if length.is_some_and(|n| n > MAX_LIST_BYTES as u64) {
                bail!("{path} is unexpectedly large");
            }
            match read_body(&mut response, length, MAX_LIST_BYTES) {
                Ok(body) if body.len() <= MAX_LIST_BYTES && length.map(|n| body.len() as u64 == n).unwrap_or(true) => {
                    self.record_speed(&cdn, body.len() as u64, started.elapsed());
                    return Ok(body);
                }
                Ok(body) if body.len() > MAX_LIST_BYTES => bail!("{path} is unexpectedly large"),
                Ok(body) => {
                    self.demote(&cdn);
                    last = anyhow!("{path} ended after {} bytes, expected {}", body.len(), length.unwrap_or(0));
                }
                Err(error) => {
                    self.demote(&cdn);
                    last = anyhow!(error).context("connection lost");
                }
            }
        }
        Err(last)
    }

    /// One failed body is enough to stop preferring this host. `mark` only
    /// counts, and a host stays first until it has failed `DEMOTE_AFTER` times.
    fn demote(&self, cdn: &str) {
        let mut state = self.state.lock().unwrap();
        if let Some(entry) = state.cdns.iter_mut().find(|e| &*e.url == cdn) {
            entry.fails = entry.fails.max(DEMOTE_AFTER);
            self.refresh_snapshot(&state);
        }
    }
}

/// Under Wine, a socket read bigger than the bytes still coming does not
/// return until the client timeout. `Connection: close` makes the server end
/// the TCP stream after the body, which is what lets that read finish.
/// HTTP/1.1 is the version that honors the header. Windows keeps keep-alive.
pub fn wine_safe(builder: reqwest::blocking::ClientBuilder) -> reqwest::blocking::ClientBuilder {
    if !crate::install::running_under_wine() {
        return builder;
    }
    let mut headers = reqwest::header::HeaderMap::new();
    headers.insert(reqwest::header::CONNECTION, reqwest::header::HeaderValue::from_static("close"));
    builder.http1_only().default_headers(headers)
}

/// Reads a body in 64 KiB chunks and stops at a known Content-Length.
///
/// `Read::read_to_end` grows its buffer. Under Wine a read bigger than the
/// bytes still coming does not return until the client timeout, so a finished
/// file is reported as `error decoding response body`. Callers also use
/// [`wine_safe`] so the server closes after the body. Game downloads already
/// stop at a known range.
pub fn read_body(reader: &mut impl Read, content_length: Option<u64>, limit: usize) -> std::io::Result<Vec<u8>> {
    let stop = match content_length {
        Some(n) => {
            let n = usize::try_from(n).map_err(|_| std::io::Error::new(std::io::ErrorKind::InvalidData, "response exceeds limit"))?;
            if n > limit {
                return Err(std::io::Error::new(std::io::ErrorKind::InvalidData, "response exceeds limit"));
            }
            n
        }
        None => limit.saturating_add(1),
    };
    let mut body = Vec::with_capacity(if content_length.is_some() { stop } else { stop.min(64 * 1024) });
    let mut buf = [0u8; 64 * 1024];
    while body.len() < stop {
        let want = buf.len().min(stop - body.len());
        let n = reader.read(&mut buf[..want])?;
        if n == 0 {
            break;
        }
        body.extend_from_slice(&buf[..n]);
    }
    Ok(body)
}

pub(crate) fn retry_backoff(attempt: usize) -> Duration {
    Duration::from_millis((RETRY_BASE_MS << attempt.min(4)).min(8000))
}

fn sleep_cancellable(total: Duration, cancel: &AtomicBool) -> Result<()> {
    let end = Instant::now() + total;
    while Instant::now() < end {
        if cancel.load(SeqCst) {
            return Err(cancelled());
        }
        std::thread::sleep(Duration::from_millis(20).min(total));
    }
    Ok(())
}

// ───────────────────────────── shared progress ─────────────────────────────

struct Ctx<'a> {
    cancel: &'a AtomicBool,
    abort: AtomicBool,
    phase: Mutex<Phase>,
    files_done: AtomicUsize,
    files_total: AtomicUsize,
    bytes_done: AtomicU64,
    bytes_total: AtomicU64,
    /// Bytes actually transferred over the network (resumed bytes excluded).
    net_bytes: AtomicU64,
    extracting: AtomicUsize,
    current: Mutex<Option<String>>,
}

struct Meter {
    t: Instant,
    bytes: u64,
    ema: f64,
}

impl<'a> Ctx<'a> {
    fn new(cancel: &'a AtomicBool) -> Self {
        Ctx {
            cancel,
            abort: AtomicBool::new(false),
            phase: Mutex::new(Phase::FetchingIndex),
            files_done: AtomicUsize::new(0),
            files_total: AtomicUsize::new(0),
            bytes_done: AtomicU64::new(0),
            bytes_total: AtomicU64::new(0),
            net_bytes: AtomicU64::new(0),
            extracting: AtomicUsize::new(0),
            current: Mutex::new(None),
        }
    }

    fn stop(&self) -> bool {
        self.cancel.load(SeqCst) || self.abort.load(SeqCst)
    }

    fn begin(&self, phase: Phase, files: usize, bytes: u64) {
        *self.phase.lock().unwrap() = phase;
        self.files_done.store(0, SeqCst);
        self.files_total.store(files, SeqCst);
        self.bytes_done.store(0, SeqCst);
        self.bytes_total.store(bytes, SeqCst);
        *self.current.lock().unwrap() = None;
    }

    fn set_current(&self, name: &str) {
        *self.current.lock().unwrap() = Some(name.to_owned());
    }

    fn snapshot(&self, meter: &mut Meter) -> Progress {
        self.snapshot_with(meter, None)
    }

    fn snapshot_with(&self, meter: &mut Meter, current_override: Option<&str>) -> Progress {
        let net = self.net_bytes.load(SeqCst);
        let dt = meter.t.elapsed();
        if dt >= Duration::from_millis(250) {
            let instant = net.saturating_sub(meter.bytes) as f64 / dt.as_secs_f64();
            meter.ema = if meter.ema == 0.0 { instant } else { 0.7 * meter.ema + 0.3 * instant };
            meter.t = Instant::now();
            meter.bytes = net;
        }
        let mut phase = *self.phase.lock().unwrap();
        if phase == Phase::Downloading && self.extracting.load(SeqCst) > 0 {
            phase = Phase::Extracting;
        }
        Progress {
            phase,
            files_done: self.files_done.load(SeqCst),
            files_total: self.files_total.load(SeqCst),
            bytes_done: self.bytes_done.load(SeqCst),
            bytes_total: self.bytes_total.load(SeqCst),
            current: current_override.map(str::to_owned).or_else(|| self.current.lock().unwrap().clone()),
            bytes_per_second: meter.ema as u64,
        }
    }
}

/// Runs `work` over `items` on `workers` threads while the calling thread reports progress. The first error stops
/// everything; a raised cancel flag always surfaces as `Cancelled`.
fn pool_named<T: Sync, R: Send>(
    ctx: &Ctx,
    items: &[T],
    workers: usize,
    name_of: &(dyn Fn(&T) -> &str + Sync),
    work: &(dyn Fn(&T) -> Result<R> + Sync),
    tick: &mut dyn FnMut(Option<&str>),
) -> Result<Vec<R>> {
    if items.is_empty() {
        tick(None);
        if ctx.cancel.load(SeqCst) {
            return Err(cancelled());
        }
        return Ok(Vec::new());
    }
    let next = AtomicUsize::new(0);
    let current_idx = AtomicUsize::new(usize::MAX);
    let alive = (Mutex::new(workers), Condvar::new());
    let results = Mutex::new(Vec::with_capacity(items.len()));
    let failure: Mutex<Option<anyhow::Error>> = Mutex::new(None);
    std::thread::scope(|scope| {
        let alive_ref = &alive;
        let current_ref = &current_idx;
        let next_ref = &next;
        let results_ref = &results;
        let failure_ref = &failure;
        for _ in 0..workers {
            scope.spawn(move || {
                let mut local = Vec::new();
                while !ctx.stop() {
                    let i = next_ref.fetch_add(1, Relaxed);
                    let Some(item) = items.get(i) else { break };
                    current_ref.store(i, Relaxed);
                    match work(item) {
                        Ok(r) => local.push(r),
                        Err(e) => {
                            let mut slot = failure_ref.lock().unwrap();
                            if slot.is_none() {
                                *slot = Some(e);
                            }
                            ctx.abort.store(true, SeqCst);
                        }
                    }
                }
                if !local.is_empty() {
                    results_ref.lock().unwrap().extend(local);
                }
                let mut guard = alive_ref.0.lock().unwrap();
                *guard -= 1;
                if *guard == 0 {
                    alive_ref.1.notify_one();
                }
            });
        }
        let mut guard = alive.0.lock().unwrap();
        while *guard > 0 {
            let (g, _) = alive.1.wait_timeout_while(guard, Duration::from_millis(100), |a| *a > 0).unwrap();
            guard = g;
            let idx = current_idx.load(Relaxed);
            tick(items.get(idx).map(name_of));
        }
    });
    let idx = current_idx.load(Relaxed);
    tick(items.get(idx).map(name_of));
    if ctx.cancel.load(SeqCst) {
        return Err(cancelled());
    }
    if let Some(e) = failure.into_inner().unwrap() {
        return Err(e);
    }
    Ok(results.into_inner().unwrap())
}

// ───────────────────────────── variant policy ─────────────────────────────

/// Decides whether a file that differs from the official index is a deliberate variant to keep.
struct Guard {
    /// supported-client.json `originals`: path -> accepted retail SHA-256 values (lowercase).
    allow: BTreeMap<String, Vec<String>>,
    /// Files AscNet patched (path -> installed SHA-256), from the launcher state.
    managed: BTreeMap<String, String>,
    steam: bool,
}

impl Guard {
    fn new(data: &SourceData, dir: &Path) -> Guard {
        let managed = crate::install::managed_files(dir).map(|(files, _)| files).unwrap_or_default();
        let steam = detect(dir).is_ok_and(|d| d.steam);
        Guard { allow: data.originals.clone(), managed, steam }
    }

    /// Version upgrades must replace older retail binaries (`PGR.exe`, `GameAssembly.dll`, `PGRBase.dll`, etc.)
    /// even when `supported-client.json` still allowlists older hashes or `.ascnet-launcher/state.json` tracked
    /// an AscNet startup-patched `PGRBase.dll` from the previous client version (e.g. CN 4.9.1 -> 7.0.0); Setup
    /// re-applies the startup patch to the upgraded stock `PGRBase.dll` afterwards. Version-independent AscNet
    /// proxy files (`KRSDK.dll`) remain preserved.
    fn for_upgrade(_data: &SourceData, dir: &Path) -> Guard {
        let mut managed = crate::install::managed_files(dir).map(|(files, _)| files).unwrap_or_default();
        managed.remove("PGRBase.dll");
        let steam = detect(dir).is_ok_and(|d| d.steam);
        Guard { allow: BTreeMap::new(), managed, steam }
    }

    /// Could a file at `dest` legitimately differ from the index? (Used for size-only estimates.)
    fn may_differ(&self, dest: &str) -> bool {
        self.allow.contains_key(dest) || self.managed.contains_key(dest) || (self.steam && dest == KRSDK_BIN)
    }

    fn variant(&self, dest: &str, path: &Path) -> Result<Option<&'static str>> {
        if self.steam && dest == KRSDK_BIN {
            return Ok(Some("Steam build"));
        }
        let allowed = self.allow.get(dest);
        let patched = self.managed.get(dest);
        if allowed.is_none() && patched.is_none() {
            return Ok(None);
        }
        let sha = crate::package::sha256_file(path)?;
        if patched.is_some_and(|p| p.eq_ignore_ascii_case(&sha)) {
            return Ok(Some("AscNet patch"));
        }
        if allowed.is_some_and(|a| a.contains(&sha)) {
            return Ok(Some("accepted retail variant"));
        }
        Ok(None)
    }
}

enum Verdict {
    Ok,
    Variant(&'static str),
    Fetch,
}

fn verdict_cached(dir: &Path, guard: &Guard, dest: &str, size: u64, md5: &str, cache: &DirCache) -> Result<Verdict> {
    let (path, meta) = safe_path_cached(dir, dest, Some(cache))?;
    let Some(meta) = meta else { return Ok(Verdict::Fetch) };
    ensure!(meta.is_file() && !is_link(&meta), "refusing non-regular file {}", path.display());
    if meta.len() == size && md5_range(&mut File::open(&path)?, 0, size)? == md5 {
        return Ok(Verdict::Ok);
    }
    Ok(guard.variant(dest, &path)?.map_or(Verdict::Fetch, Verdict::Variant))
}

// ───────────────────────────── execution ─────────────────────────────

struct Item {
    dest: String,
    size: u64,
    /// Expected digest (hex) in `hash`'s algorithm.
    md5: String,
    hash: Hash,
    chunks: Option<Vec<Chunk>>,
    /// URL path below the CDN root.
    url: String,
    /// Some = a krzip archive; only these members still need extracting.
    members: Option<Vec<Member>>,
    repair: bool,
}

struct Runner<'a> {
    ctx: &'a Ctx<'a>,
    net: &'a Net,
    dir: &'a Path,
    state: &'a Path,
    guard: &'a Guard,
    dir_cache: &'a DirCache,
    emit: &'a mut dyn FnMut(Progress),
    meter: Meter,
    variants: Mutex<Vec<String>>,
    outcome: Outcome,
}

impl Runner<'_> {
    fn tick(&mut self) {
        let snapshot = self.ctx.snapshot(&mut self.meter);
        (self.emit)(snapshot);
    }

    fn pool_named<T: Sync, R: Send>(
        &mut self,
        items: &[T],
        workers: usize,
        name_of: &(dyn Fn(&T) -> &str + Sync),
        work: &(dyn Fn(&T) -> Result<R> + Sync),
    ) -> Result<Vec<R>> {
        let ctx = self.ctx;
        let (emit, meter) = (&mut *self.emit, &mut self.meter);
        pool_named(ctx, items, workers.max(1), name_of, work, &mut |cur| emit(ctx.snapshot_with(meter, cur)))
    }

    fn note_variant(&self, dest: &str, reason: &str) {
        self.variants.lock().unwrap().push(format!("{dest} ({reason})"));
    }

    /// Fetches (MD5-checked) only the managed files that are missing; wrong-size ones are reported, not replaced.
    fn restore_managed(&mut self, managed: &Managed, entries: &[Entry], base: &str) -> Result<()> {
        let (missing, resized) = managed.gaps_cached(self.dir, entries, self.dir_cache);
        for e in resized.iter().take(20) {
            self.note_variant(&e.dest, "size differs from Kuro's list; the game manages this folder");
        }
        if resized.len() > 20 {
            self.note_variant(&format!("{} more game-managed files", resized.len() - 20), "size differs");
        }
        if missing.is_empty() { Ok(()) } else { self.fix(&missing, base, true).map(|_| ()) }
    }

    /// Verify `entries` by MD5, then fetch what is missing or corrupt from `base`. Returns count of fetched files.
    fn fix(&mut self, entries: &[&Entry], base: &str, repair: bool) -> Result<usize> {
        let total: u64 = entries.iter().map(|e| e.size).sum();
        self.ctx.begin(Phase::Verifying, entries.len(), total);
        let threads = std::thread::available_parallelism().map_or(4, |n| n.get()).clamp(2, WORKERS);
        let (ctx, dir, guard, dir_cache) = (self.ctx, self.dir, self.guard, self.dir_cache);
        let verdicts = self.pool_named(
            entries,
            threads,
            &|e: &&Entry| e.dest.as_str(),
            &|e: &&Entry| {
                let v = verdict_cached(dir, guard, &e.dest, e.size, &e.md5, dir_cache)?;
                ctx.files_done.fetch_add(1, SeqCst);
                ctx.bytes_done.fetch_add(e.size, SeqCst);
                Ok((e.dest.as_str(), v))
            },
        )?;
        let mut fetch: HashSet<&str> = HashSet::new();
        for (dest, v) in verdicts {
            match v {
                Verdict::Ok => {}
                Verdict::Variant(reason) => self.note_variant(dest, reason),
                Verdict::Fetch => {
                    fetch.insert(dest);
                }
            }
        }
        let mut items: Vec<Item> = entries
            .iter()
            .filter(|e| fetch.contains(e.dest.as_str()))
            .map(|e| Item {
                dest: e.dest.clone(),
                size: e.size,
                md5: e.md5.clone(),
                chunks: e.chunk_infos.clone(),
                url: format!("{base}{}", e.dest),
                members: None,
                hash: Hash::Md5,
                repair,
            })
            .collect();
        let fetched = items.len();
        items.sort_by_key(|i| std::cmp::Reverse(i.size));
        self.download(items)?;
        Ok(fetched)
    }

    fn download(&mut self, items: Vec<Item>) -> Result<()> {
        self.download_via(self.net, items)
    }

    fn download_via(&mut self, net: &Net, items: Vec<Item>) -> Result<()> {
        let total: u64 = items.iter().map(|i| i.size).sum();
        self.ctx.begin(Phase::Downloading, items.len(), total);
        let (ctx, dir, state, guard, dir_cache) = (self.ctx, self.dir, self.state, self.guard, self.dir_cache);
        let notes = Mutex::new(Vec::new());
        let repaired = AtomicUsize::new(0);
        self.pool_named(
            &items,
            NET_WORKERS.min(items.len()),
            &|item: &Item| item.dest.as_str(),
            &|item: &Item| {
                fetch_item(ctx, net, dir, state, guard, dir_cache, item, &notes)?;
                if item.repair {
                    repaired.fetch_add(1, SeqCst);
                }
                ctx.files_done.fetch_add(1, SeqCst);
                Ok(())
            },
        )?;
        self.outcome.repaired += repaired.load(SeqCst);
        for (dest, reason) in notes.into_inner().unwrap() {
            self.note_variant(&dest, reason);
        }
        Ok(())
    }

    /// Apply a whole-file patch: fetch/extract what the new version changed, then delete what it removed.
    fn patch(&mut self, patch: &Patch) -> Result<()> {
        let list = &patch.list;
        let archives = list.archives();
        enum PatchCheck<'a> {
            File(usize, &'a Entry),
            Member(usize, &'a Member),
        }
        let mut checks: Vec<PatchCheck<'_>> = Vec::new();
        for (idx, e) in list.resource.iter().enumerate() {
            match archives.get(e.dest.as_str()) {
                None => checks.push(PatchCheck::File(idx, e)),
                Some(members) => {
                    for m in members.iter() {
                        checks.push(PatchCheck::Member(idx, m));
                    }
                }
            }
        }
        let total: u64 = checks
            .iter()
            .map(|c| match c {
                PatchCheck::File(_, e) => e.size,
                PatchCheck::Member(_, m) => m.size,
            })
            .sum();
        self.ctx.begin(Phase::Verifying, checks.len(), total);
        let threads = std::thread::available_parallelism().map_or(4, |n| n.get()).clamp(2, WORKERS);
        let (ctx, dir, guard, dir_cache) = (self.ctx, self.dir, self.guard, self.dir_cache);
        let checked = self.pool_named(
            &checks,
            threads,
            &|c: &PatchCheck<'_>| match c {
                PatchCheck::File(_, e) => e.dest.as_str(),
                PatchCheck::Member(_, m) => m.dest.as_str(),
            },
            &|c: &PatchCheck<'_>| {
                let (res_idx, dest, size, md5, is_member) = match *c {
                    PatchCheck::File(idx, e) => (idx, e.dest.as_str(), e.size, e.md5.as_str(), false),
                    PatchCheck::Member(idx, m) => (idx, m.dest.as_str(), m.size, m.md5.as_str(), true),
                };
                let v = verdict_cached(dir, guard, dest, size, md5, dir_cache)?;
                ctx.files_done.fetch_add(1, SeqCst);
                ctx.bytes_done.fetch_add(size, SeqCst);
                Ok((res_idx, is_member, dest, v))
            },
        )?;
        let mut file_needed: HashSet<usize> = HashSet::new();
        let mut member_needed: HashMap<usize, HashSet<&str>> = HashMap::new();
        for (res_idx, is_member, dest, v) in checked {
            match v {
                Verdict::Ok => {}
                Verdict::Variant(reason) => self.note_variant(dest, reason),
                Verdict::Fetch => {
                    if is_member {
                        member_needed.entry(res_idx).or_default().insert(dest);
                    } else {
                        file_needed.insert(res_idx);
                    }
                }
            }
        }
        let mut items = Vec::new();
        for (idx, e) in list.resource.iter().enumerate() {
            let members = match archives.get(e.dest.as_str()) {
                None => {
                    if !file_needed.contains(&idx) {
                        continue;
                    }
                    None
                }
                Some(all_members) => {
                    let Some(needed_set) = member_needed.get(&idx) else { continue };
                    let needed: Vec<Member> = all_members
                        .iter()
                        .filter(|m| needed_set.contains(m.dest.as_str()))
                        .cloned()
                        .collect();
                    if needed.is_empty() {
                        continue;
                    }
                    Some(needed)
                }
            };
            let from = e.from_folder.clone().unwrap_or_else(|| patch.reference.base_url.clone());
            items.push(Item {
                dest: e.dest.clone(),
                size: e.size,
                md5: e.md5.clone(),
                chunks: e.chunk_infos.clone(),
                url: format!("{from}{}", e.dest),
                members,
                hash: Hash::Md5,
                repair: false,
            });
        }
        items.sort_by_key(|i| std::cmp::Reverse(i.size));
        self.download(items)?;

        // Never delete something this same patch just wrote or replaced.
        let mut keep: HashSet<&str> = list.resource.iter().map(|e| e.dest.as_str()).collect();
        keep.extend(list.zip_infos.iter().flat_map(|z| z.entries.iter().map(|m| m.dest.as_str())));
        let targets: Vec<String> = list
            .delete_files
            .iter()
            .filter(|gone| !keep.contains(gone.as_str()))
            .cloned()
            .collect();
        self.delete_paths(&targets)
    }

    fn delete_paths(&mut self, paths: &[String]) -> Result<()> {
        self.ctx.begin(Phase::Deleting, paths.len(), 0);
        let mut pruned_any = false;
        for gone in paths {
            if self.ctx.cancel.load(SeqCst) {
                return Err(cancelled());
            }
            self.ctx.files_done.fetch_add(1, SeqCst);
            if self.guard.managed.contains_key(gone) {
                continue;
            }
            let (path, meta) = safe_path_cached(self.dir, gone, Some(self.dir_cache))?;
            let Some(meta) = meta else { continue };
            ensure!(meta.is_file() && !is_link(&meta), "refusing to delete non-regular {}", path.display());
            self.ctx.set_current(gone);
            fs::remove_file(&path).with_context(|| format!("deleting {}", path.display()))?;
            self.outcome.deleted += 1;
            // Prune folders emptied by the deletion, never above the install folder.
            let mut parent = path.parent();
            while let Some(p) = parent.filter(|p| *p != self.dir && p.starts_with(self.dir)) {
                if fs::remove_dir(p).is_err() {
                    break;
                }
                pruned_any = true;
                parent = p.parent();
            }
            if self.outcome.deleted % 512 == 0 {
                self.tick();
            }
        }
        if pruned_any {
            self.dir_cache.clear();
        }
        self.tick();
        Ok(())
    }
}

type Notes = Mutex<Vec<(String, &'static str)>>;

/// Download (resumable, verified) one item and put it in place: a plain file is renamed into the install folder, a
/// krzip archive has its listed members extracted with per-entry MD5 and is then discarded.
#[allow(clippy::too_many_arguments)]
fn fetch_item(
    ctx: &Ctx,
    net: &Net,
    dir: &Path,
    state: &Path,
    guard: &Guard,
    dir_cache: &DirCache,
    item: &Item,
    notes: &Notes,
) -> Result<()> {
    let part = state.join("parts").join(format!("{}.part", part_name(&item.dest)));
    let part_resumed = part.exists();
    download_file(ctx, net, &item.url, item.size, item.hash, &item.md5, item.chunks.as_deref(), &part)?;
    match &item.members {
        None => install_file(&part, &safe_path_cached(dir, &item.dest, Some(dir_cache))?.0),
        Some(members) => {
            ctx.extracting.fetch_add(1, SeqCst);
            let result = extract(ctx, dir, state, guard, dir_cache, &part, members, part_resumed, notes);
            ctx.extracting.fetch_sub(1, SeqCst);
            result?;
            let _ = fs::remove_file(&part);
            Ok(())
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn extract(
    ctx: &Ctx,
    dir: &Path,
    state: &Path,
    guard: &Guard,
    dir_cache: &DirCache,
    archive: &Path,
    members: &[Member],
    part_resumed: bool,
    notes: &Notes,
) -> Result<()> {
    if members.is_empty() {
        return Ok(());
    }
    // Validate archive is a readable zip up front.
    let _ = zip::ZipArchive::new(BufReader::with_capacity(IO_BUF_BYTES, File::open(archive)?))
        .context("the downloaded archive is not a valid zip")?;
    let workers = std::thread::available_parallelism()
        .map_or(4, |n| n.get())
        .clamp(1, WORKERS)
        .min(members.len());
    let next = AtomicUsize::new(0);
    let results: Vec<Result<()>> = std::thread::scope(|s| {
        let next_ref = &next;
        let handles: Vec<_> = (0..workers)
            .map(|_| {
                s.spawn(move || -> Result<()> {
                    let mut zip = zip::ZipArchive::new(BufReader::with_capacity(IO_BUF_BYTES, File::open(archive)?))
                        .context("the downloaded archive is not a valid zip")?;
                    let mut buf = vec![0u8; IO_BUF_BYTES];
                    loop {
                        if ctx.stop() {
                            return Err(cancelled());
                        }
                        let i = next_ref.fetch_add(1, Relaxed);
                        let Some(m) = members.get(i) else { break };
                        let (target, _) = safe_path_cached(dir, &m.dest, Some(dir_cache))?;
                        // Resume after a crash mid-extraction: only re-check existing files if `.part` was resumed.
                        if part_resumed {
                            match verdict_cached(dir, guard, &m.dest, m.size, &m.md5, dir_cache)? {
                                Verdict::Ok => continue,
                                Verdict::Variant(reason) => {
                                    notes.lock().unwrap().push((m.dest.clone(), reason));
                                    continue;
                                }
                                Verdict::Fetch => {}
                            }
                        }
                        let mut entry = zip.by_name(&m.dest).with_context(|| format!("{} is missing from the archive", m.dest))?;
                        let temp = state.join("parts").join(format!("{}.x", part_name(&m.dest)));
                        let mut out = BufWriter::with_capacity(IO_BUF_BYTES, File::create(&temp)?);
                        let mut md5 = Md5::new();
                        let mut written = 0u64;
                        loop {
                            if ctx.stop() {
                                let _ = out.flush();
                                return Err(cancelled());
                            }
                            let n = (&mut entry).take(m.size + 1 - written).read(&mut buf)?;
                            if n == 0 {
                                break;
                            }
                            written += n as u64;
                            ensure!(written <= m.size, "{} is larger than its listed size", m.dest);
                            md5.update(&buf[..n]);
                            out.write_all(&buf[..n])?;
                        }
                        out.flush()?;
                        drop(out);
                        let actual = md5.finish();
                        if written != m.size || actual != m.md5 {
                            let _ = fs::remove_file(&temp);
                            bail!("{} extracted from the archive does not match its checksum", m.dest);
                        }
                        install_file(&temp, &target)?;
                    }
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

/// Leaves a complete, verified copy of the file in `part`. Chunked files resume at chunk granularity (verified
/// prefix is kept); plain files resume from the existing length and are discarded if the final MD5 disagrees.
#[allow(clippy::too_many_arguments)]
fn download_file(ctx: &Ctx, net: &Net, url: &str, size: u64, hash: Hash, md5: &str, chunks: Option<&[Chunk]>, part: &Path) -> Result<()> {
    // Fast path for small unchunked files without an existing partial file: fetch and hash in memory,
    // verify before touching disk, then write once (avoids fstat/set_len/seek/re-read per file across 85k+ files).
    if chunks.is_none() && size > 0 && size <= SMALL_FILE_IN_MEMORY_LIMIT && !part.exists() {
        let mut last = anyhow!("download failed");
        for attempt in 0..SEGMENT_ATTEMPTS {
            if ctx.stop() {
                return Err(cancelled());
            }
            match transfer_small_in_memory(ctx, net, url, size, hash) {
                Ok((data, actual)) if actual == md5 => {
                    fs::write(part, &data)?;
                    return Ok(());
                }
                Ok((data, _)) => {
                    ctx.bytes_done.fetch_sub((data.len() as u64).min(ctx.bytes_done.load(SeqCst)), SeqCst);
                    last = anyhow!("checksum mismatch for {url} bytes 0-{}", size - 1);
                }
                Err(e) if is_cancelled(&e) => return Err(e),
                Err(e) => last = e,
            }
            sleep_cancellable(retry_backoff(attempt), ctx.cancel)?;
        }
        return Err(last.context(format!("giving up on {url}")));
    }

    if size >= MULTISTREAM_MIN_SIZE {
        return download_multistream(ctx, net, url, size, hash, md5, chunks, part);
    }

    let mut file = OpenOptions::new().read(true).write(true).create(true).truncate(false).open(part)?;
    let have = file.metadata()?.len();
    let mut segments: Vec<(u64, u64, &str)> = match chunks {
        Some(chunks) => chunks.iter().map(|c| (c.start, c.end + 1, c.md5.as_str())).collect(),
        None => vec![(0, size, md5)],
    };
    let mut resume = 0u64;
    if chunks.is_some() {
        for &(start, end, sum) in &segments {
            if ctx.stop() {
                return Err(cancelled());
            }
            if have >= end && hash.range(&mut file, start, end - start)? == sum {
                resume = end;
                ctx.bytes_done.fetch_add(end - start, SeqCst);
            } else {
                break;
            }
        }
        segments.retain(|&(start, _, _)| start >= resume);
    } else {
        resume = have.min(size);
        ctx.bytes_done.fetch_add(resume, SeqCst);
        if have > size {
            file.set_len(size)?;
        }
    }
    for (start, end, sum) in segments {
        fetch_segment(ctx, net, url, &mut file, hash, start, end, sum, if chunks.is_some() { start } else { resume })?;
    }
    file.set_len(size)?;
    Ok(())
}

/// Multi-stream ranged download for files >= 32 MiB: runs up to `FILE_STREAMS` concurrent range streams
/// writing at offsets (`pwrite`/`seek_write`) into a pre-sized `.part` file.
#[allow(clippy::too_many_arguments)]
fn download_multistream(
    ctx: &Ctx,
    net: &Net,
    url: &str,
    size: u64,
    hash: Hash,
    md5: &str,
    chunks: Option<&[Chunk]>,
    part: &Path,
) -> Result<()> {
    let mut file = OpenOptions::new().read(true).write(true).create(true).truncate(false).open(part)?;
    let have = file.metadata()?.len();

    if let Some(chunks) = chunks {
        let mut remaining: Vec<(u64, u64, &str)> = Vec::with_capacity(chunks.len());
        for c in chunks {
            if ctx.stop() {
                return Err(cancelled());
            }
            let (start, end) = (c.start, c.end + 1);
            if have >= end && hash.range(&mut file, start, end - start)? == c.md5 {
                ctx.bytes_done.fetch_add(end - start, SeqCst);
            } else {
                remaining.push((start, end, c.md5.as_str()));
            }
        }
        file.set_len(size)?;
        if remaining.is_empty() {
            return Ok(());
        }
        let workers = FILE_STREAMS.min(remaining.len());
        let next = AtomicUsize::new(0);
        let file_ref = &file;
        let rem_ref = &remaining;
        let results: Vec<Result<()>> = std::thread::scope(|s| {
            let next_ref = &next;
            let handles: Vec<_> = (0..workers)
                .map(|_| {
                    s.spawn(move || -> Result<()> {
                        let mut buf = vec![0u8; IO_BUF_BYTES];
                        loop {
                            if ctx.stop() {
                                return Err(cancelled());
                            }
                            let i = next_ref.fetch_add(1, Relaxed);
                            let Some(&(start, end, sum)) = rem_ref.get(i) else { break };
                            fetch_range_at(ctx, net, url, file_ref, hash, start, end, Some(sum), &mut buf)?;
                        }
                        Ok(())
                    })
                })
                .collect();
            handles.into_iter().map(|h| h.join().unwrap()).collect()
        });
        for r in results {
            r?;
        }
        return Ok(());
    }

    // Unchunked large file >= 32 MiB: split into bounded ranges, write concurrently, verify whole-file hash.
    if have == size && hash.range(&mut file, 0, size)? == md5 {
        ctx.bytes_done.fetch_add(size, SeqCst);
        return Ok(());
    }
    file.set_len(size)?;
    let mut last = anyhow!("download failed");
    for attempt in 0..SEGMENT_ATTEMPTS {
        if ctx.stop() {
            return Err(cancelled());
        }
        let part_size = size.div_ceil(FILE_STREAMS as u64).min(STEP);
        let mut ranges = Vec::new();
        let mut start = 0u64;
        while start < size {
            let end = (start + part_size).min(size);
            ranges.push((start, end));
            start = end;
        }
        let workers = FILE_STREAMS.min(ranges.len());
        let next = AtomicUsize::new(0);
        let file_ref = &file;
        let ranges_ref = &ranges;
        let results: Vec<Result<()>> = std::thread::scope(|s| {
            let next_ref = &next;
            let handles: Vec<_> = (0..workers)
                .map(|_| {
                    s.spawn(move || -> Result<()> {
                        let mut buf = vec![0u8; IO_BUF_BYTES];
                        loop {
                            if ctx.stop() {
                                return Err(cancelled());
                            }
                            let i = next_ref.fetch_add(1, Relaxed);
                            let Some(&(r_start, r_end)) = ranges_ref.get(i) else { break };
                            fetch_range_at(ctx, net, url, file_ref, hash, r_start, r_end, None, &mut buf)?;
                        }
                        Ok(())
                    })
                })
                .collect();
            handles.into_iter().map(|h| h.join().unwrap()).collect()
        });
        let mut stream_err = None;
        for r in results {
            if let Err(e) = r {
                if is_cancelled(&e) {
                    return Err(e);
                }
                if stream_err.is_none() {
                    stream_err = Some(e);
                }
            }
        }
        if let Some(e) = stream_err {
            last = e;
        } else if hash.range(&mut file, 0, size)? == md5 {
            return Ok(());
        } else {
            ctx.bytes_done.fetch_sub(size.min(ctx.bytes_done.load(SeqCst)), SeqCst);
            last = anyhow!("checksum mismatch for {url} bytes 0-{}", size - 1);
        }
        sleep_cancellable(retry_backoff(attempt), ctx.cancel)?;
    }
    Err(last.context(format!("giving up on {url}")))
}

#[allow(clippy::too_many_arguments)]
fn fetch_range_at(
    ctx: &Ctx,
    net: &Net,
    url: &str,
    file: &File,
    hash: Hash,
    start: u64,
    end: u64,
    expected_md5: Option<&str>,
    buf: &mut [u8],
) -> Result<()> {
    let mut last = anyhow!("download failed");
    for attempt in 0..SEGMENT_ATTEMPTS {
        if ctx.stop() {
            return Err(cancelled());
        }
        let mut hasher = expected_md5.map(|_| hash.start());
        let mut pos = start;
        let mut got = 0u64;
        let res = (|| -> Result<()> {
            while pos < end {
                let stop = (pos + STEP).min(end);
                let started = Instant::now();
                let (cdn, mut response) = net.open_host(url, Some((pos, stop - 1)), ctx.cancel)?;
                let mut left = stop - pos;
                let mut req_got = 0u64;
                while left > 0 {
                    if ctx.stop() {
                        return Err(cancelled());
                    }
                    let want = buf.len().min(left as usize);
                    let n = response.read(&mut buf[..want]).context("connection lost")?;
                    ensure!(n > 0, "connection closed early");
                    if let Some(h) = hasher.as_mut() {
                        h.update(&buf[..n]);
                    }
                    write_all_at(file, &buf[..n], pos)?;
                    left -= n as u64;
                    pos += n as u64;
                    got += n as u64;
                    req_got += n as u64;
                    ctx.bytes_done.fetch_add(n as u64, Relaxed);
                    ctx.net_bytes.fetch_add(n as u64, Relaxed);
                }
                net.record_speed(&cdn, req_got, started.elapsed());
            }
            Ok(())
        })();
        match res {
            Ok(()) => {
                if let (Some(h), Some(expected)) = (hasher, expected_md5) {
                    if h.finish() != expected {
                        ctx.bytes_done.fetch_sub(got.min(ctx.bytes_done.load(SeqCst)), SeqCst);
                        last = anyhow!("checksum mismatch for {url} bytes {start}-{}", end - 1);
                        sleep_cancellable(retry_backoff(attempt), ctx.cancel)?;
                        continue;
                    }
                }
                return Ok(());
            }
            Err(e) if is_cancelled(&e) => return Err(e),
            Err(e) => {
                ctx.bytes_done.fetch_sub(got.min(ctx.bytes_done.load(SeqCst)), SeqCst);
                last = e;
            }
        }
        sleep_cancellable(retry_backoff(attempt), ctx.cancel)?;
    }
    Err(last.context(format!("giving up on {url}")))
}

fn transfer_small_in_memory(ctx: &Ctx, net: &Net, url: &str, size: u64, hash: Hash) -> Result<(Vec<u8>, String)> {
    let started = Instant::now();
    let (cdn, mut response) = net.open_host(url, Some((0, size - 1)), ctx.cancel)?;
    let total = size as usize;
    let mut data = vec![0u8; total];
    let mut hasher = hash.start();
    let mut got = 0usize;
    while got < total {
        if ctx.stop() {
            ctx.bytes_done.fetch_sub((got as u64).min(ctx.bytes_done.load(SeqCst)), SeqCst);
            return Err(cancelled());
        }
        let want = (64 * 1024).min(total - got);
        let n = match response.read(&mut data[got..got + want]).context("connection lost") {
            Ok(n) if n > 0 => n,
            Ok(_) => {
                ctx.bytes_done.fetch_sub((got as u64).min(ctx.bytes_done.load(SeqCst)), SeqCst);
                bail!("connection closed early");
            }
            Err(e) => {
                ctx.bytes_done.fetch_sub((got as u64).min(ctx.bytes_done.load(SeqCst)), SeqCst);
                return Err(e);
            }
        };
        hasher.update(&data[got..got + n]);
        got += n;
        ctx.bytes_done.fetch_add(n as u64, Relaxed);
        ctx.net_bytes.fetch_add(n as u64, Relaxed);
    }
    net.record_speed(&cdn, size, started.elapsed());
    Ok((data, hasher.finish()))
}

/// Fetches bytes `start..end` into `file`, retrying (failing over CDNs inside `Net::open`) until they hash to `md5`.
#[allow(clippy::too_many_arguments)]
fn fetch_segment(ctx: &Ctx, net: &Net, url: &str, file: &mut File, hash: Hash, start: u64, end: u64, md5: &str, resume_from: u64) -> Result<()> {
    let mut at = resume_from.clamp(start, end);
    let mut last = anyhow!("download failed");
    for attempt in 0..SEGMENT_ATTEMPTS {
        if ctx.stop() {
            return Err(cancelled());
        }
        file.set_len(at)?;
        let mut inline_hash = if at == start { Some(hash.start()) } else { None };
        match transfer(ctx, net, url, file, at, end, inline_hash.as_mut()) {
            Ok(()) => {
                let actual = match inline_hash {
                    Some(h) => h.finish(),
                    None => hash.range(file, start, end - start)?,
                };
                if actual == md5 {
                    return Ok(());
                }
                // Corrupt data: forget the segment (and its progress) and fetch it again.
                ctx.bytes_done.fetch_sub((end - start).min(ctx.bytes_done.load(SeqCst)), SeqCst);
                at = start;
                last = anyhow!("checksum mismatch for {url} bytes {start}-{}", end - 1);
            }
            Err(e) if is_cancelled(&e) => return Err(e),
            Err(e) => {
                at = file.stream_position().unwrap_or(start).clamp(start, end);
                last = e;
            }
        }
        sleep_cancellable(retry_backoff(attempt), ctx.cancel)?;
    }
    Err(last.context(format!("giving up on {url}")))
}

/// Streams `from..end` of `url` into `file` (positioned by this call) using bounded range requests.
fn transfer(ctx: &Ctx, net: &Net, url: &str, file: &mut File, from: u64, end: u64, mut hasher: Option<&mut StreamingHash>) -> Result<()> {
    file.seek(SeekFrom::Start(from))?;
    let mut writer = BufWriter::with_capacity(IO_BUF_BYTES, &mut *file);
    let mut pos = from;
    let mut buf = vec![0u8; IO_BUF_BYTES];
    while pos < end {
        let stop = (pos + STEP).min(end);
        let started = Instant::now();
        let (cdn, mut response) = net.open_host(url, Some((pos, stop - 1)), ctx.cancel)?;
        let mut left = stop - pos;
        let mut req_got = 0u64;
        while left > 0 {
            if ctx.stop() {
                let _ = writer.flush();
                return Err(cancelled());
            }
            let want = buf.len().min(left as usize);
            let n = match response.read(&mut buf[..want]).context("connection lost") {
                Ok(n) if n > 0 => n,
                Ok(_) => {
                    let _ = writer.flush();
                    bail!("connection closed early");
                }
                Err(e) => {
                    let _ = writer.flush();
                    return Err(e);
                }
            };
            if let Some(h) = hasher.as_deref_mut() {
                h.update(&buf[..n]);
            }
            writer.write_all(&buf[..n])?;
            left -= n as u64;
            pos += n as u64;
            req_got += n as u64;
            ctx.bytes_done.fetch_add(n as u64, Relaxed);
            ctx.net_bytes.fetch_add(n as u64, Relaxed);
        }
        net.record_speed(&cdn, req_got, started.elapsed());
    }
    writer.flush()?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn retry_backoff_doubles_then_stops_growing() {
        assert_eq!(retry_backoff(0), Duration::from_millis(RETRY_BASE_MS));
        assert_eq!(retry_backoff(1), Duration::from_millis(RETRY_BASE_MS * 2));
        assert_eq!(retry_backoff(2), Duration::from_millis(RETRY_BASE_MS * 4));
        assert_eq!(retry_backoff(3), Duration::from_millis(RETRY_BASE_MS * 8));
        assert_eq!(retry_backoff(4), Duration::from_millis(RETRY_BASE_MS * 16));
        assert_eq!(retry_backoff(20), retry_backoff(4));
    }

    use serde_json::{json, Value};
    use sha2::{Digest, Sha256};
    use std::io::{BufRead, BufWriter};
    use std::net::{TcpListener, TcpStream};

    struct Stop {
        data: &'static [u8],
        pos: usize,
        past: Arc<AtomicUsize>,
    }

    impl Read for Stop {
        fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
            if self.pos >= self.data.len() {
                self.past.fetch_add(1, SeqCst);
                return Ok(0);
            }
            let n = buf.len().min(self.data.len() - self.pos);
            buf[..n].copy_from_slice(&self.data[self.pos..self.pos + n]);
            self.pos += n;
            Ok(n)
        }
    }

    #[test]
    fn read_body_stops_at_content_length() {
        let past = Arc::new(AtomicUsize::new(0));
        let mut reader = Stop { data: b"abcdefghij", pos: 0, past: past.clone() };
        let body = read_body(&mut reader, Some(10), 1024).unwrap();
        assert_eq!(body, b"abcdefghij");
        assert_eq!(past.load(SeqCst), 0);
    }

    #[test]
    fn read_body_returns_before_a_keep_alive_server_closes() {
        let body = b"finished-download-body-0123456789";
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        std::thread::spawn(move || {
            let Ok((mut stream, _)) = listener.accept() else { return };
            let mut buf = [0u8; 4096];
            let _ = stream.read(&mut buf);
            let header = format!(
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: keep-alive\r\n\r\n",
                body.len()
            );
            let _ = stream.write_all(header.as_bytes());
            let _ = stream.write_all(body);
            let _ = stream.flush();
            std::thread::sleep(Duration::from_secs(15));
        });
        let client = reqwest::blocking::Client::builder().timeout(Duration::from_secs(8)).no_proxy().build().unwrap();
        let started = Instant::now();
        let mut response = client.get(format!("http://{addr}/file")).send().unwrap();
        let length = response.content_length();
        let got = read_body(&mut response, length, 1024 * 1024).unwrap();
        assert_eq!(got, body);
        assert!(started.elapsed() < Duration::from_secs(2), "still waiting after the body: {:?}", started.elapsed());
    }

    const PREFIX: &str = "PGR_Data/StreamingAssets/resource";
    const SDK_DLL: &str = "PGR_Data/Plugins/KRSDK.dll";

    // ── local HTTP fixture ──

    struct Req {
        path: String,
        range: Option<(u64, u64)>,
    }
    struct Resp {
        status: u16,
        body: Vec<u8>,
        content_range: Option<String>,
    }
    type Hook = Arc<dyn Fn(&Req, Resp) -> Resp + Send + Sync>;

    fn serve(handler: impl Fn(Req) -> Resp + Send + Sync + 'static) -> String {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        let handler = Arc::new(handler);
        std::thread::spawn(move || {
            for stream in listener.incoming().flatten() {
                let handler = handler.clone();
                std::thread::spawn(move || connection(stream, &*handler));
            }
        });
        format!("http://{addr}/")
    }

    fn connection(stream: TcpStream, handler: &dyn Fn(Req) -> Resp) {
        let mut reader = std::io::BufReader::new(stream.try_clone().unwrap());
        let mut first = String::new();
        if reader.read_line(&mut first).unwrap_or(0) == 0 {
            return;
        }
        let path = first.split_whitespace().nth(1).unwrap_or("/").trim_start_matches('/').to_owned();
        let mut range = None;
        loop {
            let mut line = String::new();
            if reader.read_line(&mut line).unwrap_or(0) == 0 || line.trim().is_empty() {
                break;
            }
            if let Some(v) = line.to_ascii_lowercase().strip_prefix("range: bytes=") {
                let (a, b) = v.trim().split_once('-').unwrap();
                range = Some((a.parse().unwrap(), b.parse().unwrap()));
            }
        }
        let resp = handler(Req { path, range });
        if resp.status == 0 {
            return; // drop the connection
        }
        let mut out = BufWriter::new(stream);
        let _ = write!(out, "HTTP/1.1 {} X\r\nContent-Length: {}\r\nConnection: close\r\n", resp.status, resp.body.len());
        if let Some(r) = resp.content_range {
            let _ = write!(out, "Content-Range: {r}\r\n");
        }
        let _ = write!(out, "\r\n");
        let _ = out.write_all(&resp.body);
        let _ = out.flush();
    }

    fn ok(status: u16, body: Vec<u8>) -> Resp {
        Resp { status, body, content_range: None }
    }

    struct World {
        store: Arc<Mutex<HashMap<String, Vec<u8>>>>,
        log: Arc<Mutex<Vec<(String, u64)>>>,
        hook: Arc<Mutex<Option<Hook>>>,
        base: String,
        full_md5: String,
        patches: Vec<RawPatch>,
    }

    fn blob(seed: u8, len: usize) -> Vec<u8> {
        let mut x = seed as u32 + 1;
        (0..len)
            .map(|_| {
                x = x.wrapping_mul(1664525).wrapping_add(1013904223);
                (x >> 24) as u8
            })
            .collect()
    }

    fn entry(dest: &str, data: &[u8], chunk: Option<usize>) -> Value {
        let mut v = json!({"dest": dest, "md5": md5_hex(data), "size": data.len()});
        if let Some(c) = chunk {
            v["chunkInfos"] = data
                .chunks(c)
                .enumerate()
                .map(|(i, part)| json!({"start": i * c, "end": i * c + part.len() - 1, "md5": md5_hex(part)}))
                .collect();
        }
        v
    }

    fn sha(data: &[u8]) -> String {
        format!("{:x}", Sha256::digest(data))
    }

    impl World {
        /// `files`: (dest, data, chunk size). Publishes them under `r/zip/` plus the list at `r/indexFile.json`.
        fn new(files: &[(&str, Vec<u8>, Option<usize>)]) -> World {
            let store: Arc<Mutex<HashMap<String, Vec<u8>>>> = Default::default();
            let log: Arc<Mutex<Vec<(String, u64)>>> = Default::default();
            let hook: Arc<Mutex<Option<Hook>>> = Default::default();
            let list = json!({"resource": files.iter().map(|(d, b, c)| entry(d, b, *c)).collect::<Vec<_>>()});
            let list = serde_json::to_vec(&list).unwrap();
            {
                let mut s = store.lock().unwrap();
                for (d, b, _) in files {
                    s.insert(format!("r/zip/{d}"), b.clone());
                }
                s.insert("r/indexFile.json".into(), list.clone());
            }
            let base = Self::spawn(&store, &log, &hook);
            World { store, log, hook, base, full_md5: md5_hex(&list), patches: vec![] }
        }

        fn spawn(store: &Arc<Mutex<HashMap<String, Vec<u8>>>>, log: &Arc<Mutex<Vec<(String, u64)>>>, hook: &Arc<Mutex<Option<Hook>>>) -> String {
            let (store, log, hook) = (store.clone(), log.clone(), hook.clone());
            serve(move |req| {
                log.lock().unwrap().push((req.path.clone(), req.range.map_or(0, |r| r.0)));
                let data = store.lock().unwrap().get(&req.path).cloned();
                let resp = match (data, req.range) {
                    (None, _) => ok(404, vec![]),
                    (Some(d), None) => ok(200, d),
                    (Some(d), Some((a, b))) => Resp {
                        status: 206,
                        content_range: Some(format!("bytes {a}-{b}/{}", d.len())),
                        body: d[a as usize..=(b as usize).min(d.len() - 1)].to_vec(),
                    },
                };
                let hook = hook.lock().unwrap().clone();
                match hook {
                    Some(h) => h(&req, resp),
                    None => resp,
                }
            })
        }

        fn set_hook(&self, hook: impl Fn(&Req, Resp) -> Resp + Send + Sync + 'static) {
            *self.hook.lock().unwrap() = Some(Arc::new(hook));
        }

        fn requests_for(&self, path: &str) -> Vec<u64> {
            self.log.lock().unwrap().iter().filter(|(p, _)| p == &format!("r/zip/{path}")).map(|(_, s)| *s).collect()
        }

        /// Patch from `from` containing whole files (published under `r/zip/` like Kuro's `fromFolder`), krzip
        /// archives (`name`, zip bytes, members) and delete paths.
        fn add_patch(&mut self, from: &str, files: &[(&str, Vec<u8>)], krzips: &[(&str, Vec<u8>, Vec<(&str, Vec<u8>)>)], delete: &[&str]) {
            let mut resource: Vec<Value> = Vec::new();
            for (d, b) in files {
                let mut e = entry(d, b, None);
                e["fromFolder"] = json!("r/zip/");
                resource.push(e);
                self.store.lock().unwrap().insert(format!("r/zip/{d}"), b.clone());
            }
            let mut zip_infos = Vec::new();
            for (name, bytes, members) in krzips {
                resource.push(entry(name, bytes, Some(100)));
                self.store.lock().unwrap().insert(format!("p/{from}/resources/{name}"), bytes.clone());
                zip_infos.push(json!({"dest": name, "entries": members.iter().map(|(d, b)| entry(d, b, None)).collect::<Vec<_>>()}));
            }
            let list = serde_json::to_vec(&json!({"resource": resource, "deleteFiles": delete, "zipInfos": zip_infos})).unwrap();
            self.store.lock().unwrap().insert(format!("p/{from}/indexFile.json"), list.clone());
            self.patches.push(RawPatch {
                version: from.into(),
                base_url: format!("p/{from}/resources/"),
                index_file: format!("p/{from}/indexFile.json"),
                index_file_md5: md5_hex(&list),
                size: 1,
            });
        }

        fn source_with(&self, cdns: Vec<String>, discovery: Vec<String>, originals: &[(&str, &[Vec<u8>])]) -> ClientSource {
            ClientSource {
                region: Region::En,
                version: "4.8.0".into(),
                full_size: 0,
                data: Arc::new(SourceData {
                    discovery,
                    cdns,
                    exclude: vec![PREFIX.into()],
                    base_url: "r/zip/".into(),
                    index_file: "r/indexFile.json".into(),
                    index_md5: self.full_md5.clone(),
                    patches: self.patches.clone(),
                    originals: originals.iter().map(|(k, v)| (k.to_string(), v.iter().map(|b| sha(b)).collect())).collect(),
                    document: None,
                }),
            }
        }

        fn source(&self) -> ClientSource {
            self.source_with(vec![self.base.clone()], vec![], &[])
        }
    }

    struct Tmp(PathBuf);
    impl Tmp {
        fn new() -> Tmp {
            let p = std::env::temp_dir().join(format!("ascnet-dl-{}", uuid::Uuid::new_v4()));
            fs::create_dir_all(&p).unwrap();
            Tmp(p)
        }
        fn path(&self, rel: &str) -> PathBuf {
            self.0.join(rel)
        }
        fn write(&self, rel: &str, data: &[u8]) {
            let p = self.path(rel);
            fs::create_dir_all(p.parent().unwrap()).unwrap();
            fs::write(p, data).unwrap();
        }
        fn read(&self, rel: &str) -> Vec<u8> {
            fs::read(self.path(rel)).unwrap()
        }
    }
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn sdk_bin(project: &str, product: &str) -> Vec<u8> {
        format!("KR_GameName=x\r\nKR_GameVersion=4.8.0\r\nKR_ProductId={product}\r\nKR_ProjectId={project}\r\n").into_bytes()
    }

    /// The standard 4.8.0 test release.
    fn release() -> Vec<(&'static str, Vec<u8>, Option<usize>)> {
        vec![
            ("PGR.exe", blob(1, 3000), None),
            ("GameAssembly.dll", blob(2, 5000), None),
            (SDK_DLL, blob(3, 700), None),
            (KRSDK_BIN, sdk_bin("G143", "A1728"), None),
            ("version.json", b"{package_version:4.8.0}\n".to_vec(), None),
            ("PGR_Data/big.bin", blob(4, 5 * 4096 + 123), Some(4096)),
            (&"PGR_Data/StreamingAssets/resource/matrix/a.uab", blob(5, 900), None),
        ]
    }

    fn no_cancel() -> AtomicBool {
        AtomicBool::new(false)
    }

    fn install(world: &World, dir: &Path) -> Outcome {
        let plan = plan(&world.source(), Job::Install { dir: dir.into() }).unwrap();
        run(plan, &no_cancel(), &mut |_| {}).unwrap()
    }

    fn assert_release(tmp: &Tmp, files: &[(&str, Vec<u8>, Option<usize>)]) {
        for (d, b, _) in files {
            assert_eq!(&tmp.read(d), b, "{d}");
        }
    }

    // ── tests ──

    #[test]
    fn md5_matches_rfc1321_vectors() {
        assert_eq!(md5_hex(b""), "d41d8cd98f00b204e9800998ecf8427e");
        assert_eq!(md5_hex(b"abc"), "900150983cd24fb0d6963f7d28e17f72");
        assert_eq!(md5_hex(b"12345678901234567890123456789012345678901234567890123456789012345678901234567890"), "57edf4a22be3c955ac49da2e2107b67a");
        assert_eq!(md5_hex(&vec![b'a'; 1_000_000]), "7707d6ae4e027c70eea2a935c2296f21");
        // Streaming across block boundaries equals one shot.
        let data = blob(9, 1000);
        let mut m = Md5::new();
        for part in data.chunks(37) {
            m.update(part);
        }
        assert_eq!(m.finish(), md5_hex(&data));
    }

    #[test]
    fn hash_range_seeks_to_start_when_cursor_is_at_eof() {
        let dir = std::env::temp_dir().join(format!("ascnet-hash-range-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("cursor.part");
        let data = blob(17, 4096);
        let mut file = OpenOptions::new().read(true).write(true).create(true).truncate(true).open(&path).unwrap();
        file.write_all(&data).unwrap();
        // Cursor is now at EOF (as after transfer() resume or Windows seek_write); start=0 must still seek back.
        assert_eq!(Hash::Md5.range(&mut file, 0, data.len() as u64).unwrap(), md5_hex(&data));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn pinned_sources_cover_all_regions_and_match_the_supported_version() {
        let found = sources(&Path::new(env!("CARGO_MANIFEST_DIR")).join("supported-client.json")).unwrap();
        assert_eq!(found.iter().map(|s| s.region()).collect::<Vec<_>>(), Region::ALL);
        for s in &found {
            assert_eq!(s.version(), "7.0.0", "{:?}", s.region());
            assert!(s.full_size() > 70_000_000_000, "{:?}", s.region());
            assert!(s.data.cdns.len() >= 3 && s.data.discovery.len() >= 2, "{:?}", s.region());
            let expected_discovery = if s.region() == Region::Cn { "10003_" } else { "50004_" };
            assert!(
                s.data.discovery.iter().all(|u| u.contains(expected_discovery)),
                "{:?}: {:?}",
                s.region(),
                s.data.discovery
            );
            assert!(s.data.originals.contains_key("PGR.exe"));
            assert!(s.data.document.is_some(), "{:?}: missing documentPatch pin", s.region());
        }
        let cn = found.iter().find(|s| s.region() == Region::Cn).unwrap();
        assert!(cn.data.discovery.len() == 2 && cn.data.originals.contains_key("PGR_Data/Plugins/KRSDKEx.dll"));
    }

    #[test]
    fn unsafe_paths_are_rejected() {
        for bad in ["../x", "/abs", "a/../b", "C:/x", "a\\b", "", "a//b", "a/./b", "x:stream", "trail./x", "a/b ", "nul\0x"] {
            assert!(check_rel(bad).is_err(), "{bad:?}");
        }
        assert!(check_rel("PGR_Data/Plugins/x86_64/a.dll").is_ok());
        assert!(check_url_path("a/../b").is_err() && check_url_path("/a").is_err() && check_url_path("a?x").is_err());
        let tmp = Tmp::new();
        #[cfg(unix)]
        {
            fs::create_dir(tmp.path("real")).unwrap();
            std::os::unix::fs::symlink(tmp.path("real"), tmp.path("link")).unwrap();
            assert!(safe_path(&tmp.0, "link/file").is_err());
        }
        assert!(safe_path(&tmp.0, "ok/file").is_ok());
    }

    #[test]
    fn free_space_check_reports_both_numbers() {
        assert!(ensure_space(10, 10, Path::new("D:/x")).is_ok());
        let e = ensure_space(1_000_000_000, 80_000_000_000, Path::new("D:/x")).unwrap_err().to_string();
        assert!(e.contains("80.0 GB") && e.contains("1.0 GB"), "{e}");
    }

    #[test]
    fn detect_reads_region_version_steam_and_patch_state() {
        let tmp = Tmp::new();
        assert_eq!(detect(&tmp.0).unwrap(), Detected { region: None, version: None, steam: false, launcher_patched: false });
        tmp.write(KRSDK_BIN, &sdk_bin("G286", "A1794"));
        tmp.write("version.json", b"{package_version:4.7.0}\n");
        let d = detect(&tmp.0).unwrap();
        assert_eq!((d.region, d.version.as_deref(), d.steam, d.launcher_patched), (Some(Region::Kr), Some("4.7.0"), false, false));
        tmp.write("steam_appid.txt", b"1");
        tmp.write(".ascnet-launcher/state.json", br#"{"schemaVersion":1,"releaseVersion":"0.4.0","originals":{},"files":{"PGRBase.dll":{"original":null,"installed":"ab","backup":null}}}"#);
        let d = detect(&tmp.0).unwrap();
        assert!(d.steam && d.launcher_patched);
        // No version.json: the KRSDK.bin version is used.
        fs::remove_file(tmp.path("version.json")).unwrap();
        assert_eq!(detect(&tmp.0).unwrap().version.as_deref(), Some("4.8.0"));
    }

    #[test]
    fn fresh_install_downloads_verifies_and_cleans_up() {
        let files = release();
        let world = World::new(&files);
        let tmp = Tmp::new();
        let dir = tmp.path("game");
        let plan = plan(&world.source(), Job::Install { dir: dir.clone() }).unwrap();
        let total: u64 = files.iter().map(|f| f.1.len() as u64).sum();
        assert_eq!((plan.download_bytes, plan.files, plan.delete), (total, files.len(), 0));
        assert_eq!(plan.required_free_bytes, total + SPACE_MARGIN);
        let mut phases = Vec::new();
        let outcome = run(plan, &no_cancel(), &mut |p| phases.push(p.phase)).unwrap();
        assert_eq!((outcome.downloaded_bytes, outcome.repaired, outcome.deleted), (total, 0, 0));
        assert_release(&Tmp(dir.clone()), &files);
        assert!(!dir.join(STATE_DIR).exists());
        assert!(phases.contains(&Phase::Verifying) && phases.contains(&Phase::Downloading) && phases.last() == Some(&Phase::Finalizing));
        std::mem::forget(Tmp(dir)); // owned by `tmp`
    }

    #[test]
    fn install_refuses_a_non_empty_folder() {
        let world = World::new(&release());
        let tmp = Tmp::new();
        tmp.write("somefile.txt", b"x");
        let e = plan(&world.source(), Job::Install { dir: tmp.0.clone() }).unwrap_err().to_string();
        assert!(e.contains("not empty"), "{e}");
    }

    #[test]
    fn cancel_then_resume_continues_at_chunk_granularity() {
        let files = release();
        let world = World::new(&files);
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        // Cancel the moment chunk 3 of big.bin is requested.
        let fired = AtomicBool::new(false);
        world.set_hook(move |req, resp| {
            if req.path.ends_with("big.bin") && req.range.is_some_and(|r| r.0 == 3 * 4096) && !fired.swap(true, SeqCst) {
                flag.store(true, SeqCst);
            }
            resp
        });
        let tmp = Tmp::new();
        let p = plan(&world.source(), Job::Install { dir: tmp.0.clone() }).unwrap();
        let err = run(p.clone(), &cancel, &mut |_| {}).unwrap_err();
        assert!(is_cancelled(&err), "{err:#}");
        assert!(tmp.path(STATE_DIR).join(MARKER).exists());
        assert!(!tmp.path("PGR_Data/big.bin").exists());
        let before = world.requests_for("PGR_Data/big.bin").len();
        cancel.store(false, SeqCst);
        // The folder is not empty any more, but it is this install's own: planning again resumes it.
        let p = plan(&world.source(), Job::Install { dir: tmp.0.clone() }).unwrap();
        let outcome = run(p, &cancel, &mut |_| {}).unwrap();
        assert_release(&tmp, &files);
        let second: Vec<u64> = world.requests_for("PGR_Data/big.bin")[before..].to_vec();
        assert_eq!(second.first(), Some(&(3 * 4096)), "resumed from chunk 3, got {second:?}");
        assert!(second.iter().all(|s| *s >= 3 * 4096));
        assert!(outcome.downloaded_bytes < files.iter().map(|f| f.1.len() as u64).sum::<u64>());
    }

    #[test]
    fn a_corrupt_chunk_is_refetched_alone() {
        let files = release();
        let world = World::new(&files);
        let hits = Arc::new(AtomicUsize::new(0));
        let counter = hits.clone();
        world.set_hook(move |req, mut resp| {
            if req.path.ends_with("big.bin") && req.range.is_some_and(|r| r.0 == 2 * 4096) && counter.fetch_add(1, SeqCst) == 0 {
                resp.body[10] ^= 0xff;
            }
            resp
        });
        let tmp = Tmp::new();
        install(&world, &tmp.0);
        assert_release(&tmp, &files);
        assert_eq!(hits.load(SeqCst), 2);
        assert_eq!(world.requests_for("PGR_Data/big.bin").iter().filter(|s| **s == 0).count(), 1);
    }

    #[test]
    fn a_corrupt_plain_file_is_refetched() {
        let files = release();
        let world = World::new(&files);
        let hits = Arc::new(AtomicUsize::new(0));
        let counter = hits.clone();
        world.set_hook(move |req, mut resp| {
            if req.path.ends_with("GameAssembly.dll") && counter.fetch_add(1, SeqCst) == 0 {
                resp.body[0] ^= 1;
            }
            resp
        });
        let tmp = Tmp::new();
        install(&world, &tmp.0);
        assert_release(&tmp, &files);
    }

    #[test]
    fn a_persistently_corrupt_file_fails_without_installing_it() {
        let files = release();
        let world = World::new(&files);
        world.set_hook(|req, mut resp| {
            if req.path.ends_with("PGR.exe") {
                resp.body[0] ^= 1;
            }
            resp
        });
        let tmp = Tmp::new();
        let p = plan(&world.source(), Job::Install { dir: tmp.0.clone() }).unwrap();
        let e = run(p, &no_cancel(), &mut |_| {}).unwrap_err();
        assert!(format!("{e:#}").contains("checksum"), "{e:#}");
        assert!(!tmp.path("PGR.exe").exists());
    }

    #[test]
    fn failover_skips_dead_and_broken_cdns_in_priority_order() {
        let files = release();
        let world = World::new(&files);
        let broken = serve(|_| ok(503, vec![]));
        let dead = {
            let l = TcpListener::bind("127.0.0.1:0").unwrap();
            format!("http://{}/", l.local_addr().unwrap())
        };
        let drop_all = serve(|_| ok(0, vec![]));
        let tmp = Tmp::new();
        let source = world.source_with(vec![dead, broken, drop_all, world.base.clone()], vec![], &[]);
        let p = plan(&source, Job::Install { dir: tmp.0.clone() }).unwrap();
        run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_release(&tmp, &files);
    }

    #[test]
    fn live_index_is_only_used_to_discover_hosts_when_pinned_ones_fail() {
        let files = release();
        let world = World::new(&files);
        let dead = {
            let l = TcpListener::bind("127.0.0.1:0").unwrap();
            format!("http://{}/", l.local_addr().unwrap())
        };
        let index = json!({"default": {"cdnList": [{"url": world.base, "P": 0}, {"url": "http://evil.example/", "P": 1}]}}).to_string();
        let mut gz = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::fast());
        gz.write_all(index.as_bytes()).unwrap();
        let gz = gz.finish().unwrap();
        let discovery = serve(move |_| ok(200, gz.clone()));
        let tmp = Tmp::new();
        let source = world.source_with(vec![dead], vec![discovery], &[]);
        let p = plan(&source, Job::Install { dir: tmp.0.clone() }).unwrap();
        run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_release(&tmp, &files);
    }

    #[test]
    fn a_list_that_does_not_match_its_pinned_md5_is_refused() {
        let mut files = release();
        files[0].0 = "PGR2.exe"; // unique content so no other test caches this MD5
        let world = World::new(&files);
        let mut source = world.source();
        let mut data = (*source.data).clone_data();
        data.index_md5 = md5_hex(b"the list the maintainers pinned");
        source.data = Arc::new(data);
        let tmp = Tmp::new();
        let e = plan(&source, Job::Install { dir: tmp.0.clone() }).unwrap_err();
        assert!(format!("{e:#}").contains("pinned MD5"), "{e:#}");
    }

    #[test]
    fn lists_with_escaping_paths_or_unknown_patch_formats_are_rejected() {
        let tmp = Tmp::new();
        let game = tmp.path("game");
        for (label, entry_path, extra) in [
            ("dotdot", "../evil.txt", None),
            ("abs", "/evil.txt", None),
            ("backslash", "..\\evil.txt", None),
            ("drive", "C:evil.txt", None),
            ("diff", "ok.bin", Some(("hdiffPatch", json!("x.diff")))),
        ] {
            let mut item = json!({"dest": entry_path, "md5": md5_hex(b"x"), "size": 1});
            if let Some((k, v)) = extra {
                item[k] = v;
            }
            let list = serde_json::to_vec(&json!({"resource": [item]})).unwrap();
            let world = World::new(&[("filler.bin", label.as_bytes().to_vec(), None)]);
            world.store.lock().unwrap().insert("r/indexFile.json".into(), list.clone());
            let mut source = world.source();
            let mut data = (*source.data).clone_data();
            data.index_md5 = md5_hex(&list);
            source.data = Arc::new(data);
            let e = plan(&source, Job::Install { dir: game.clone() }).unwrap_err();
            let text = format!("{e:#}");
            assert!(text.contains("unsafe path") || text.contains("unsupported file list format"), "{label}: {text}");
        }
        assert!(!tmp.path("evil.txt").exists() && !tmp.0.join("../evil.txt").exists());
    }

    #[test]
    fn traversal_in_patch_delete_list_and_archive_members_is_rejected() {
        for bad in ["../outside.txt", "a/../../outside.txt"] {
            let files = release();
            let mut world = World::new(&files);
            world.add_patch("4.7.0", &[], &[], &[bad]);
            let tmp = Tmp::new();
            tmp.write(KRSDK_BIN, &sdk_bin("G143", "A1728"));
            tmp.write("version.json", b"{package_version:4.7.0}\n");
            let outside = tmp.0.parent().unwrap().join("outside.txt");
            fs::write(&outside, b"keep").unwrap();
            let e = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap_err();
            assert!(format!("{e:#}").contains("unsafe path"), "{e:#}");
            assert_eq!(fs::read(&outside).unwrap(), b"keep");
            fs::remove_file(outside).unwrap();
        }
        let files = release();
        let mut world = World::new(&files);
        world.add_patch("4.7.0", &[], &[("0.krzip", vec![1, 2, 3], vec![("../escape.bin", vec![1])])], &[]);
        let tmp = Tmp::new();
        tmp.write("version.json", b"{package_version:4.7.0}\n");
        tmp.write(KRSDK_BIN, &sdk_bin("G143", "A1728"));
        assert!(format!("{:#}", plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap_err()).contains("unsafe path"));
    }

    fn installed(world: &World) -> Tmp {
        let tmp = Tmp::new();
        let dir = tmp.path("g");
        install(world, &dir);
        // Move the finished install into the temp root so Tmp::drop cleans it.
        for entry in fs::read_dir(&dir).unwrap().flatten() {
            fs::rename(entry.path(), tmp.0.join(entry.file_name())).unwrap();
        }
        fs::remove_dir(&dir).unwrap();
        tmp
    }

    #[test]
    fn repair_fixes_broken_files_and_keeps_variants_extras_and_game_managed_files() {
        let files = release();
        let world = World::new(&files);
        let tmp = installed(&world);
        // Broken: one chunked file, one missing.
        let mut big = tmp.read("PGR_Data/big.bin");
        big[5000] ^= 0xff;
        tmp.write("PGR_Data/big.bin", &big);
        fs::remove_file(tmp.path("version.json")).unwrap();
        // Variants that must survive: accepted retail PGR.exe, AscNet-patched KRSDK.dll, Steam KRSDK.bin.
        let retail_variant = blob(77, 3100);
        tmp.write("PGR.exe", &retail_variant);
        let patched = blob(78, 800);
        tmp.write(SDK_DLL, &patched);
        tmp.write(".ascnet-launcher/state.json", format!(r#"{{"schemaVersion":1,"releaseVersion":"0.4.0","originals":{{}},"files":{{"{SDK_DLL}":{{"original":null,"installed":"{}","backup":null}}}}}}"#, sha(&patched)).as_bytes());
        let steam_bin = sdk_bin("G143", "A1855");
        tmp.write(KRSDK_BIN, &steam_bin);
        tmp.write("steam_appid.txt", b"1");
        // Extras and game-managed resources are left alone, even when they differ from the index.
        tmp.write("steam_api64.dll", b"steam");
        tmp.write(&format!("{PREFIX}/matrix/a.uab"), b"newer resource from the game");
        tmp.write(&format!("{PREFIX}/matrix/extra.uab"), b"x");

        let source = world.source_with(vec![world.base.clone()], vec![], &[("PGR.exe", &[retail_variant.clone()])]);
        let p = plan(&source, Job::Repair { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p.job, Job::Repair { .. }) && p.note.is_none());
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.repaired, 2);
        assert_eq!(tmp.read("PGR_Data/big.bin"), files[5].1);
        assert_eq!(tmp.read("version.json"), files[4].1);
        assert_eq!(tmp.read("PGR.exe"), retail_variant);
        assert_eq!(tmp.read(SDK_DLL), patched);
        assert_eq!(tmp.read(KRSDK_BIN), steam_bin);
        assert_eq!(tmp.read("steam_api64.dll"), b"steam");
        assert_eq!(tmp.read(&format!("{PREFIX}/matrix/a.uab")), b"newer resource from the game");
        assert_eq!(
            outcome.skipped_variants,
            [
                "PGR.exe (accepted retail variant)".to_owned(),
                format!("{SDK_DLL} (AscNet patch)"),
                format!("{KRSDK_BIN} (Steam build)"),
                format!("{PREFIX}/matrix/a.uab (size differs from Kuro's list; the game manages this folder)"),
            ]
        );
        assert!(!tmp.path(STATE_DIR).exists());
        // Everything downloaded was only the two broken files (plus the chunked file's bytes).
        assert!(outcome.downloaded_bytes <= (files[5].1.len() + files[4].1.len()) as u64);
    }

    /// Player report: a missing `resource/launch` bundle black-screened the game and Repair never restored it.
    #[test]
    fn repair_restores_a_missing_game_managed_file() {
        let files = release();
        let world = World::new(&files);
        let tmp = installed(&world);
        let managed = format!("{PREFIX}/matrix/a.uab");
        fs::remove_file(tmp.path(&managed)).unwrap();

        let p = plan(&world.source(), Job::Repair { dir: tmp.0.clone() }).unwrap();
        assert_eq!((p.files, p.download_bytes), (1, files[6].1.len() as u64));
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.repaired, 1);
        assert_eq!(tmp.read(&managed), files[6].1);
        assert!(outcome.skipped_variants.is_empty());
    }

    /// The CN client has no KRSDK.bin/KRSDK.dll: identity comes from KRSDKConfig.json, and the official SDK files are
    /// ordinary index files, while the launcher-patched PGRBase.dll and its extra files survive a repair.
    #[test]
    fn cn_client_is_detected_from_krsdk_config_and_repaired_beside_the_launcher_patch() {
        const CONFIG: &str = "PGR_Data/Plugins/KRSDKRes/KRSDKConfig.json";
        const EX: &str = "PGR_Data/Plugins/KRSDKEx.dll";
        let config = "\u{feff}{\r\n   \"KR_GameVersion\" : \"4.8.0\",\r\n   \"KR_PackageName\" : \"com.kurogame.haru.hero\",\r\n   \"KR_ProjectId\" : \"G148\",\r\n   \"KR_ChannelId\" : \"19\"\r\n}\r\n";
        let files: Vec<(&str, Vec<u8>, Option<usize>)> = vec![
            ("PGR.exe", blob(1, 3000), None),
            ("PGRBase.dll", blob(2, 900), None),
            (EX, blob(3, 700), None),
            (CONFIG, config.as_bytes().to_vec(), None),
        ];
        let world = World::new(&files);
        let mut source = world.source();
        source.region = Region::Cn;
        let tmp = Tmp::new();
        let outcome = run(plan(&source, Job::Install { dir: tmp.path("game") }).unwrap(), &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.deleted, 0);
        let game = Tmp(tmp.path("game"));
        assert_release(&game, &files);
        let d = detect(&game.0).unwrap();
        assert_eq!((d.region, d.version.as_deref()), (Some(Region::Cn), Some("4.8.0")));

        let patched = blob(9, 910);
        game.write("PGRBase.dll", &patched);
        game.write("version.dll", b"proxy");
        game.write("lucia.dll", b"lucia");
        game.write(EX, b"broken");
        game.write(".ascnet-launcher/state.json", format!(r#"{{"schemaVersion":1,"releaseVersion":"0.4.0","originals":{{}},"files":{{"PGRBase.dll":{{"original":null,"installed":"{}","backup":null}}}}}}"#, sha(&patched)).as_bytes());
        let outcome = run(plan(&source, Job::Repair { dir: game.0.clone() }).unwrap(), &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.repaired, 1);
        assert_eq!(game.read(EX), files[2].1);
        assert_eq!(game.read("PGRBase.dll"), patched);
        assert_eq!((game.read("version.dll"), game.read("lucia.dll")), (b"proxy".to_vec(), b"lucia".to_vec()));
        let e = plan(&world.source(), Job::Repair { dir: game.0.clone() }).unwrap_err().to_string();
        assert!(e.contains("CN client, not EN"), "{e}");
        std::mem::forget(game); // owned by `tmp`
    }

    #[test]
    fn cn_detection_ignores_unparseable_config_and_reads_a_minimal_one() {
        let tmp = Tmp::new();
        tmp.write("PGR_Data/Plugins/KRSDKRes/KRSDKConfig.json", b"{not json");
        assert_eq!(detect(&tmp.0).unwrap().region, None);
        tmp.write("PGR_Data/Plugins/KRSDKRes/KRSDKConfig.json", br#"{"KR_ProjectId":"G148"}"#);
        let d = detect(&tmp.0).unwrap();
        assert_eq!((d.region, d.version), (Some(Region::Cn), None));
    }

    #[test]
    fn repair_refuses_a_folder_of_another_region() {
        let world = World::new(&release());
        let tmp = Tmp::new();
        tmp.write(KRSDK_BIN, &sdk_bin("G279", "A1760"));
        tmp.write("PGR.exe", b"x");
        let e = plan(&world.source(), Job::Adopt { dir: tmp.0.clone() }).unwrap_err().to_string();
        assert!(e.contains("TW client, not EN"), "{e}");
    }

    #[test]
    fn adopting_a_steam_like_install_changes_nothing() {
        let files = release();
        let world = World::new(&files);
        let tmp = Tmp::new();
        for (d, b, _) in &files {
            tmp.write(d, b);
        }
        // Steam differences: its own KRSDK.dll / KRSDK.bin, plus steam files absent from the index.
        let steam_dll = blob(90, 710);
        tmp.write(SDK_DLL, &steam_dll);
        tmp.write(KRSDK_BIN, &sdk_bin("G143", "A1855"));
        tmp.write("steam_appid.txt", b"1");
        tmp.write("PGR_Data/Plugins/x86_64/steam_api64.dll", b"steam");
        let source = world.source_with(vec![world.base.clone()], vec![], &[(SDK_DLL, &[steam_dll.clone()])]);
        let d = detect(&tmp.0).unwrap();
        assert!(d.steam && d.region == Some(Region::En) && d.version.as_deref() == Some("4.8.0"));
        let p = plan(&source, Job::Adopt { dir: tmp.0.clone() }).unwrap();
        assert_eq!((p.download_bytes, p.files, p.delete), (0, 0, 0));
        assert_eq!(p.required_free_bytes, 0);
        let before = world.log.lock().unwrap().len();
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!((outcome.downloaded_bytes, outcome.repaired), (0, 0));
        assert_eq!(outcome.skipped_variants, [format!("{SDK_DLL} (accepted retail variant)"), format!("{KRSDK_BIN} (Steam build)")]);
        assert_eq!(world.log.lock().unwrap().len(), before, "adopt of an intact install must not hit the CDN");
        assert_eq!(tmp.read(SDK_DLL), steam_dll);
        assert_eq!(tmp.read("PGR_Data/Plugins/x86_64/steam_api64.dll"), b"steam");
    }

    fn krzip(members: &[(&str, &[u8])]) -> Vec<u8> {
        let mut zip = zip::ZipWriter::new(std::io::Cursor::new(Vec::new()));
        let options = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        for (name, data) in members {
            zip.start_file(*name, options).unwrap();
            zip.write_all(data).unwrap();
        }
        zip.finish().unwrap().into_inner()
    }

    /// An install of 4.7.0 and a 4.7.0 -> 4.8.0 patch (whole file, krzip, deletes) towards the standard release.
    fn old_install_and_world() -> (World, Tmp, Vec<(&'static str, Vec<u8>, Option<usize>)>) {
        let files = release();
        let mut world = World::new(&files);
        let members: Vec<(&str, Vec<u8>)> = vec![
            ("PGR.exe", files[0].1.clone()),
            ("version.json", files[4].1.clone()),
            (KRSDK_BIN, files[3].1.clone()),
            (SDK_DLL, files[2].1.clone()),
        ];
        let archive = krzip(&members.iter().map(|(n, b)| (*n, b.as_slice())).collect::<Vec<_>>());
        let uab = format!("{PREFIX}/matrix/a.uab");
        world.add_patch(
            "4.7.0",
            &[("GameAssembly.dll", files[1].1.clone()), (uab.as_str(), files[6].1.clone())],
            &[("0.krzip", archive, members)],
            &[&format!("{PREFIX}/matrix/old.uab"), "gone.txt", "GameAssembly.dll", "never-existed.txt"],
        );
        let tmp = Tmp::new();
        tmp.write("PGR.exe", b"old exe");
        tmp.write("GameAssembly.dll", b"old assembly");
        tmp.write("version.json", b"{package_version:4.7.0}\n");
        tmp.write(KRSDK_BIN, &sdk_bin("G143", "A1728").iter().map(|b| *b).chain(*b"old").collect::<Vec<_>>());
        tmp.write(SDK_DLL, &files[2].1); // already current
        tmp.write("gone.txt", b"obsolete");
        tmp.write("keep.txt", b"user file");
        tmp.write(&format!("{PREFIX}/matrix/old.uab"), b"obsolete resource");
        tmp.write("PGR_Data/big.bin", &files[5].1); // unchanged by the patch
        (world, tmp, files)
    }

    #[test]
    fn update_applies_whole_files_krzip_entries_and_deletes() {
        let (world, tmp, files) = old_install_and_world();
        let p = plan(&world.source(), Job::Repair { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p.job, Job::Update { .. }), "older version with a patch is rerouted: {:?}", p.job);
        assert!(p.note.as_deref().unwrap().contains("4.7.0"));
        assert_eq!(p.delete, 2);
        assert!(p.download_bytes > 0 && p.files >= 4);
        let mut phases = Vec::new();
        let outcome = run(p, &no_cancel(), &mut |pr| phases.push(pr.phase)).unwrap();
        assert!(phases.contains(&Phase::Extracting) || phases.contains(&Phase::Downloading));
        assert_release(&tmp, &files);
        assert!(!tmp.path("gone.txt").exists() && !tmp.path(&format!("{PREFIX}/matrix/old.uab")).exists());
        assert_eq!(tmp.read("keep.txt"), b"user file");
        assert_eq!(outcome.deleted, 2);
        assert_eq!(outcome.repaired, 0);
        assert!(!tmp.path(STATE_DIR).exists());
    }

    #[test]
    fn update_keeps_launcher_patched_files_even_when_the_archive_contains_them() {
        let (world, tmp, files) = old_install_and_world();
        let patched = blob(55, 801);
        tmp.write(SDK_DLL, &patched);
        tmp.write(".ascnet-launcher/state.json", format!(r#"{{"schemaVersion":1,"releaseVersion":"0.4.0","originals":{{}},"files":{{"{SDK_DLL}":{{"original":"{}","installed":"{}","backup":null}}}}}}"#, sha(&files[2].1), sha(&patched)).as_bytes());
        let p = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(tmp.read(SDK_DLL), patched);
        assert_eq!(outcome.skipped_variants, [format!("{SDK_DLL} (AscNet patch)")]);
        assert_eq!(tmp.read("PGR.exe"), files[0].1);
    }

    #[test]
    fn update_resumes_after_a_cancel_inside_the_archive() {
        let (world, tmp, files) = old_install_and_world();
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        let fired = AtomicBool::new(false);
        world.set_hook(move |req, resp| {
            if req.path.ends_with("0.krzip") && req.range.is_some_and(|r| r.0 == 200) && !fired.swap(true, SeqCst) {
                flag.store(true, SeqCst);
            }
            resp
        });
        let p = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        assert!(is_cancelled(&run(p, &cancel, &mut |_| {}).unwrap_err()));
        assert_eq!(tmp.read("PGR.exe"), b"old exe", "nothing is installed from an unverified archive");
        cancel.store(false, SeqCst);
        let p = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        run(p, &cancel, &mut |_| {}).unwrap();
        assert_release(&tmp, &files);
    }

    #[test]
    fn update_without_a_patch_for_the_installed_version_syncs_full_index_instead() {
        let (world, tmp, files) = old_install_and_world();
        tmp.write("version.json", b"{package_version:4.5.0}\n");
        let p = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p.job, Job::Update { .. }), "expected Job::Update, got {:?}", p.job);
        assert!(p.note.as_deref().unwrap().contains("syncing changed files"), "{:?}", p.note);
        assert_eq!(p.delete, 1); // old.uab under PGR_Data/StreamingAssets/resource/
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_release(&tmp, &files);
        assert!(!tmp.path(&format!("{PREFIX}/matrix/old.uab")).exists());
        assert_eq!(tmp.read("keep.txt"), b"user file");
        assert_eq!(outcome.deleted, 1);
    }

    #[test]
    fn unified_50004_manifest_resolves_predownload_and_post_launch_default() {
        // Real 50004 pre-launch shape: default is 4.9.0, predownload holds 7.0.0.
        let pre_json = serde_json::to_vec(&json!({
            "cdnList": [
                {"P": 13416, "K1": 1, "K2": 1, "url": "https://zspms-txcdn-gamestarter.kurogame.net/"},
                {"P": 0, "K1": 1, "K2": 1, "url": "https://zspms-volcdn-gamestarter.kurogame.net/"},
                {"P": 2177, "K1": 1, "K2": 1, "url": "https://zspms-akcdn-gamestarter.pgr-game.com/"},
                {"P": 1, "url": "http://evil.example/"}
            ],
            "bundles": {"default": {"resourcePacks": ["default"]}},
            "resourcePacks": {
                "default": {
                    "version": "4.9.0",
                    "indexFile": "launcher/game/G143/50015/4.9.0/AAA/resource/50015/4.9.0/indexFile.json",
                    "indexFileMd5": "b823c24ef71fc4825416f3b103c02956",
                    "baseUrl": "launcher/game/G143/50015/4.9.1/AAA/zip/",
                    "size": 68417752404u64
                }
            },
            "predownload": {
                "bundles": {"default": {"resourcePacks": ["default"]}},
                "resourcePacks": {
                    "default": {
                        "version": "7.0.0",
                        "indexFile": "launcher/game/G143/50004/7.0.0/aedb1c69a793448297f4d547719412a9/default/indexFile.json",
                        "indexFileMd5": "00f188748b5f4aa641e236fbe5bd1158",
                        "baseUrl": "launcher/game/G143/50004/7.0.0/fe16131268ac4c91a419eaeba50c536f/zip/",
                        "size": 73039152231u64,
                        "patchConfig": [{
                            "version": "4.9.0",
                            "indexFile": "launcher/game/G143/50004/7.0.0/aedb1c69a793448297f4d547719412a9/default/4.9.0/indexFile.json",
                            "indexFileMd5": "755171efea98b3853f8f796fca110ac9",
                            "baseUrl": "launcher/game/G143/50004/7.0.0/aedb1c69a793448297f4d547719412a9/default/4.9.0/resources",
                            "size": 7167165025u64
                        }]
                    }
                }
            }
        }))
        .unwrap();
        let manifest = parse_launcher_manifest(&pre_json).unwrap();
        assert_eq!(
            manifest.cdns,
            [
                "https://zspms-volcdn-gamestarter.kurogame.net/",
                "https://zspms-akcdn-gamestarter.pgr-game.com/",
                "https://zspms-txcdn-gamestarter.kurogame.net/",
            ]
        );
        // Target 7.0.0 resolves from predownload while live is still 4.9.0.
        let pack = manifest.resolve_pack(Some("7.0.0")).unwrap();
        assert_eq!(pack.channel, ManifestChannel::Predownload);
        assert_eq!(pack.version, "7.0.0");
        assert_eq!(pack.index_file_md5, "00f188748b5f4aa641e236fbe5bd1158");
        assert_eq!(pack.patches.len(), 1);
        assert!(pack.patches[0].base_url.ends_with('/'), "normalized trailing slash: {}", pack.patches[0].base_url);
        // Auto-resolving newest version (None) also picks 7.0.0 predownload over 4.9.0 live.
        assert_eq!(manifest.resolve_pack(None).unwrap().channel, ManifestChannel::Predownload);
        // Target 4.9.0 still resolves from live.
        assert_eq!(manifest.resolve_pack(Some("4.9.0")).unwrap().channel, ManifestChannel::Live);

        // Post-launch shape: Kuro promotes 7.0.0 to resourcePacks.default and clears predownload.
        let live_json = serde_json::to_vec(&json!({
            "cdnList": [
                {"P": 1677, "url": "https://zspms-volcdn-gamestarter.kurogame.com/"},
                {"P": 8714, "url": "https://zspms-alicdn-gamestarter.kurogame.com/"}
            ],
            "bundles": {"default": {"resourcePacks": ["default"]}},
            "resourcePacks": {
                "default": {
                    "version": "7.0.0",
                    "indexFile": "launcher/game/G148/10003/7.0.0/33bc2e1e277e4bba919cc94f1dd4d2c7/default/indexFile.json",
                    "indexFileMd5": "3269597034a754b82a90e1d758d6032c",
                    "baseUrl": "launcher/game/G148/10003/7.0.0/d691df15a16c443eb3d870db007a0f50/zip/",
                    "size": 73014448112u64
                }
            },
            "predownload": null
        }))
        .unwrap();
        let live_manifest = parse_launcher_manifest(&live_json).unwrap();
        let live_pack = live_manifest.resolve_pack(Some("7.0.0")).unwrap();
        assert_eq!(live_pack.channel, ManifestChannel::Live);
        assert_eq!(live_pack.index_file_md5, "3269597034a754b82a90e1d758d6032c");
        assert_eq!(live_manifest.resolve_pack(None).unwrap().channel, ManifestChannel::Live);

        // Legacy 50015/10012 schema remains supported (default + predownload).
        let legacy_json = serde_json::to_vec(&json!({
            "default": {
                "version": "4.9.0",
                "cdnList": [{"P": 0, "url": "https://zspms-alicdn-gamestarter.kurogame.com/"}],
                "config": {
                    "baseUrl": "launcher/game/G148/10012/4.9.1/AAA/zip/",
                    "indexFile": "launcher/game/G148/10012/4.9.0/AAA/indexFile.json",
                    "indexFileMd5": "06b9f70449183a73bd87a4c06cf7d434",
                    "size": 68754938042u64
                }
            },
            "predownload": {
                "version": "7.0.0",
                "config": {
                    "baseUrl": "launcher/game/G148/10012/7.0.0/BBB/zip/",
                    "indexFile": "launcher/game/G148/10012/7.0.0/BBB/indexFile.json",
                    "indexFileMd5": "3269597034a754b82a90e1d758d6032c",
                    "size": 73014448112u64
                }
            }
        }))
        .unwrap();
        let legacy = parse_launcher_manifest(&legacy_json).unwrap();
        assert_eq!(legacy.cdns, ["https://zspms-alicdn-gamestarter.kurogame.com/"]);
        assert_eq!(legacy.resolve_pack(Some("7.0.0")).unwrap().channel, ManifestChannel::Predownload);
        assert_eq!(legacy.resolve_pack(Some("4.9.0")).unwrap().channel, ManifestChannel::Live);
    }

    #[test]
    fn unified_50004_top_level_cdn_list_discovery_works_on_pinned_cdn_failure() {
        let files = release();
        let world = World::new(&files);
        let dead = {
            let l = TcpListener::bind("127.0.0.1:0").unwrap();
            format!("http://{}/", l.local_addr().unwrap())
        };
        let index = json!({
            "cdnList": [
                {"url": "http://evil.example/", "P": 0},
                {"url": world.base, "P": 10}
            ],
            "bundles": {"default": {"resourcePacks": ["default"]}},
            "resourcePacks": {}
        })
        .to_string();
        let discovery = serve(move |_| ok(200, index.as_bytes().to_vec()));
        let tmp = Tmp::new();
        let source = world.source_with(vec![dead], vec![discovery], &[]);
        let p = plan(&source, Job::Install { dir: tmp.0.clone() }).unwrap();
        run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_release(&tmp, &files);
    }

    #[test]
    fn discover_extracts_cdn_list_even_when_resource_packs_schema_is_invalid() {
        let files = release();
        let world = World::new(&files);
        let dead = {
            let l = TcpListener::bind("127.0.0.1:0").unwrap();
            format!("http://{}/", l.local_addr().unwrap())
        };
        let index = json!({
            "cdnList": [
                {"url": "http://evil.example/", "P": 0},
                {"url": world.base, "P": 10}
            ],
            "resourcePacks": "unexpected-schema",
            "predownload": 42
        })
        .to_string();
        assert!(parse_launcher_manifest(index.as_bytes()).is_err());
        let discovery = serve(move |_| ok(200, index.as_bytes().to_vec()));
        let tmp = Tmp::new();
        let source = world.source_with(vec![dead], vec![discovery], &[]);
        let p = plan(&source, Job::Install { dir: tmp.0.clone() }).unwrap();
        run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_release(&tmp, &files);
    }

    #[test]
    fn full_index_upgrade_4_9_to_7_0_replaces_old_allowlisted_bins_syncs_resources_and_cleans_obsolete_and_document() {
        // Target 7.0.0 release hosted under a 50004 predownload manifest pack.
        let unchanged_uab = blob(77, 1500);
        let new_uab = blob(78, 1700);
        let v70_exe = blob(81, 4096);
        let v70_ga = blob(82, 8192);
        let v70_sdk = blob(83, 1024);
        let unchanged_path = format!("{PREFIX}/matrix/unchanged.uab");
        let updated_path = format!("{PREFIX}/matrix/updated.uab");
        let inpkg_path = format!("{PREFIX}/matrix/InPkgIndex");
        let v70_refs: Vec<(&str, Vec<u8>, Option<usize>)> = vec![
            ("PGR.exe", v70_exe.clone(), None),
            ("GameAssembly.dll", v70_ga.clone(), None),
            (SDK_DLL, v70_sdk.clone(), None),
            (KRSDK_BIN, sdk_bin("G143", "A1728"), None),
            ("version.json", b"{package_version:7.0.0}".to_vec(), None),
            (unchanged_path.as_str(), unchanged_uab.clone(), None),
            (updated_path.as_str(), new_uab.clone(), None),
            (inpkg_path.as_str(), blob(84, 512), None),
        ];
        let world = World::new(&v70_refs);
        let v49_exe = blob(41, 4000);
        let v49_ga = blob(42, 8000);

        // Simulate a 50004 manifest where 7.0.0 is in predownload and default is 4.9.0.
        let idx_md5 = world.source().data.index_md5.clone();
        let idx_file = world.source().data.index_file.clone();
        let base_url = world.source().data.base_url.clone();
        let manifest_json = serde_json::to_vec(&json!({
            "cdnList": [{"P": 0, "url": world.base}],
            "bundles": {"default": {"resourcePacks": ["default"]}},
            "resourcePacks": {
                "default": {
                    "version": "4.9.0",
                    "indexFile": "old/indexFile.json",
                    "indexFileMd5": "00".repeat(16),
                    "baseUrl": "old/zip/",
                    "size": 1000
                }
            },
            "predownload": {
                "bundles": {"default": {"resourcePacks": ["default"]}},
                "resourcePacks": {
                    "default": {
                        "version": "7.0.0",
                        "indexFile": idx_file,
                        "indexFileMd5": idx_md5,
                        "baseUrl": base_url,
                        "size": 20000
                    }
                }
            }
        }))
        .unwrap();
        let manifest = parse_launcher_manifest(&manifest_json).unwrap();
        let pre_pack = manifest.resolve_pack(Some("7.0.0")).unwrap();
        assert_eq!(pre_pack.channel, ManifestChannel::Predownload);

        // Build source with BOTH 4.9.0 and 7.0.0 hashes in `originals` (just like real supported-client.json!).
        let v49_exe_list = [v49_exe.clone()];
        let v49_ga_list = [v49_ga.clone()];
        let base_source = world.source_with(
            vec![world.base.clone()],
            vec![],
            &[
                ("PGR.exe", &v49_exe_list[..]),
                ("GameAssembly.dll", &v49_ga_list[..]),
            ],
        );
        let v70_source = base_source.with_manifest_pack(&manifest, pre_pack).unwrap();

        // Populate an existing 4.9.0 install with AscNet's proxy KRSDK.dll, stale 4.9 document/, and obsolete 4.9 bundles.
        let tmp = Tmp::new();
        let ascnet_proxy_sdk = blob(99, 900);
        tmp.write("PGR.exe", &v49_exe);
        tmp.write("GameAssembly.dll", &v49_ga);
        tmp.write(SDK_DLL, &ascnet_proxy_sdk);
        tmp.write(
            ".ascnet-launcher/state.json",
            format!(
                r#"{{"schemaVersion":1,"releaseVersion":"0.6.0","originals":{{}},"files":{{"{SDK_DLL}":{{"original":"{}","installed":"{}","backup":null}}}}}}"#,
                sha(&v70_sdk),
                sha(&ascnet_proxy_sdk)
            )
            .as_bytes(),
        );
        tmp.write(KRSDK_BIN, &sdk_bin("G143", "A1728"));
        tmp.write("version.json", b"{package_version:4.9.0}");
        tmp.write(&unchanged_path, &unchanged_uab);
        tmp.write(&updated_path, b"old 4.9 bundle bytes");
        tmp.write(&format!("{PREFIX}/matrix/obsolete_4_9.uab"), b"remove me");
        tmp.write(&format!("{DOC}/matrix/index"), b"stale 4.9 doc index");
        tmp.write(&format!("{DOC}/matrix/old_patch.uab"), b"stale 4.9 doc bundle");
        tmp.write("version.dll", b"ascnet loader");
        tmp.write("keep.txt", b"player screenshot");

        let p = plan(&v70_source, Job::Update { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p.job, Job::Update { .. }));
        // 1 obsolete resource + 2 stale document files
        assert_eq!(p.delete, 3);
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();

        // Old 4.9.0 allowlisted binaries were upgraded to 7.0.0.
        assert_eq!(tmp.read("PGR.exe"), v70_exe);
        assert_eq!(tmp.read("GameAssembly.dll"), v70_ga);
        assert_eq!(tmp.read("version.json"), b"{package_version:7.0.0}");
        // Resource bundles synced: updated replaced, unchanged NOT re-downloaded, obsolete removed.
        assert_eq!(tmp.read(&updated_path), new_uab);
        assert_eq!(tmp.read(&unchanged_path), unchanged_uab);
        assert!(world.requests_for(&unchanged_path).is_empty(), "unchanged 7.0 bundle must not be re-downloaded");
        assert!(!tmp.path(&format!("{PREFIX}/matrix/obsolete_4_9.uab")).exists());
        // Stale 4.9 document/ directory completely cleared.
        assert!(!tmp.path(DOC).exists());
        assert_eq!(outcome.deleted, 3);
        // AscNet proxy DLL, loader, and user files preserved.
        assert_eq!(tmp.read(SDK_DLL), ascnet_proxy_sdk);
        assert_eq!(tmp.read("version.dll"), b"ascnet loader");
        assert_eq!(tmp.read("keep.txt"), b"player screenshot");
        assert_eq!(outcome.skipped_variants, [format!("{SDK_DLL} (AscNet patch)")]);
        // Detection now reports 7.0.0.
        assert_eq!(detect(&tmp.0).unwrap().version.as_deref(), Some("7.0.0"));

        // Post-launch fresh install from live `default` pack also works cleanly.
        let post_json = serde_json::to_vec(&json!({
            "cdnList": [{"P": 0, "url": world.base}],
            "bundles": {"default": {"resourcePacks": ["default"]}},
            "resourcePacks": {
                "default": {
                    "version": "7.0.0",
                    "indexFile": idx_file,
                    "indexFileMd5": idx_md5,
                    "baseUrl": base_url,
                    "size": 20000
                }
            }
        }))
        .unwrap();
        let post_manifest = parse_launcher_manifest(&post_json).unwrap();
        let live_pack = post_manifest.resolve_pack(Some("7.0.0")).unwrap();
        assert_eq!(live_pack.channel, ManifestChannel::Live);
        let fresh_source = base_source.with_manifest_pack(&post_manifest, live_pack).unwrap();
        let fresh = Tmp::new();
        let fp = plan(&fresh_source, Job::Install { dir: fresh.path("game") }).unwrap();
        run(fp, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(fresh.read("game/version.json"), b"{package_version:7.0.0}");
        assert_eq!(fresh.read("game/PGR.exe"), v70_exe);
    }

    #[test]
    fn full_index_upgrade_wipes_stale_4_9_document_and_restores_pinned_7_0_document_patch() {
        let d = docs(None);
        let tmp = Tmp::new();
        let dir = tmp.path("g");
        // Seed an older 4.9.0 install with stale 4.9 document/ files (including a stale ver/client2cdn
        // pointing at a bogus 4.9 CDN key that would 404 if not ignored during Upgrade).
        tmp.write("g/PGR.exe", b"old 4.9 exe");
        tmp.write("g/GameAssembly.dll", b"old 4.9 asm");
        tmp.write(&format!("g/{KRSDK_BIN}"), &sdk_bin("G143", "A1728"));
        tmp.write("g/version.json", b"{package_version:4.7.0}");
        tmp.write(&format!("g/{DOC}/ver"), br#"{"LeastVersionFile":"1807562","VersionPath":{"1739029":{"version":"4.9.0","key":"STALE49KEY"}}}"#);
        tmp.write(&format!("g/{DOC}/client2cdn"), br#"{"1739029":{"KuroGameIdentifier":"com.stale.49"}}"#);
        tmp.write(&format!("g/{DOC}/matrix/index"), b"stale 4.9 matrix index");
        tmp.write(&format!("g/{DOC}/matrix/stale_49_only.uab"), b"remove me");
        tmp.write(&format!("g/{PREFIX}/matrix/obsolete_49.uab"), b"remove old bundle");

        // Upgrade via Route::Upgrade (d.source has no whole-file patches).
        let p = plan(&d.source, Job::Update { dir: dir.clone() }).unwrap();
        assert!(matches!(p.job, Job::Update { .. }));
        // 4 stale document files + 1 obsolete resource bundle = 5 deleted.
        assert_eq!(p.delete, 5);
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert!(outcome.document_notes.is_empty(), "{:?}", outcome.document_notes);
        assert_eq!(outcome.deleted, 5);
        assert_eq!(outcome.document_files, 4);
        // Stale 4.9 document files and obsolete resource bundle are gone.
        assert!(!tmp.path(&format!("g/{DOC}/ver")).exists());
        assert!(!tmp.path(&format!("g/{DOC}/client2cdn")).exists());
        assert!(!tmp.path(&format!("g/{DOC}/matrix/stale_49_only.uab")).exists());
        assert!(!tmp.path(&format!("g/{PREFIX}/matrix/obsolete_49.uab")).exists());
        // Pinned document patch files and indexes are restored cleanly!
        for (rel, bytes) in &d.needed {
            assert_eq!(&tmp.read(&format!("g/{rel}")), bytes, "{rel}");
        }
        assert_eq!(tmp.read(&format!("g/{DOC}/matrix/index")), d.matrix_index);
        assert_eq!(tmp.read(&format!("g/{DOC}/launch/index")), d.launch_index);
        assert!(check_document(&d.source, &dir, &no_cancel()).unwrap().is_none());

        // Subsequent Verify & Repair also restores a missing document file cleanly.
        fs::remove_file(tmp.path(&format!("g/{DOC}/matrix/bbbbbbbbbbbbbbbb.uab"))).unwrap();
        let rp = plan(&d.source, Job::Repair { dir: dir.clone() }).unwrap();
        let r_outcome = run(rp, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(r_outcome.document_files, 1);
        assert!(check_document(&d.source, &dir, &no_cancel()).unwrap().is_none());
    }

    #[test]
    fn full_index_upgrade_defers_version_json_so_cancel_resumes_as_upgrade() {
        let big = blob(91, 16 * 1024);
        let v70_refs: Vec<(&str, Vec<u8>, Option<usize>)> = vec![
            ("PGR.exe", blob(92, 2048), None),
            ("GameAssembly.dll", blob(93, 4096), None),
            ("PGR_Data/big.bin", big.clone(), Some(4096)),
            (KRSDK_BIN, sdk_bin("G143", "A1728"), None),
            ("version.json", b"{package_version:7.0.0}".to_vec(), None),
        ];
        let world = World::new(&v70_refs);
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        let fired = AtomicBool::new(false);
        world.set_hook(move |req, resp| {
            if req.path.ends_with("big.bin") && req.range.is_some_and(|r| r.0 == 4096) && !fired.swap(true, SeqCst) {
                flag.store(true, SeqCst);
            }
            resp
        });
        let tmp = Tmp::new();
        tmp.write("PGR.exe", b"old");
        tmp.write(KRSDK_BIN, &sdk_bin("G143", "A1728"));
        tmp.write("version.json", b"{package_version:4.7.0}");
        let p = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        assert!(is_cancelled(&run(p, &cancel, &mut |_| {}).unwrap_err()));
        // Interrupted before big.bin completed -> version.json MUST still be 4.7.0.
        assert_eq!(tmp.read("version.json"), b"{package_version:4.7.0}");
        cancel.store(false, SeqCst);
        let p2 = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p2.job, Job::Update { .. }));
        run(p2, &cancel, &mut |_| {}).unwrap();
        assert_eq!(tmp.read("version.json"), b"{package_version:7.0.0}");
        assert_eq!(tmp.read("PGR_Data/big.bin"), big);
    }

    #[test]
    fn full_index_upgrade_replaces_managed_pgrbase_while_keeping_ascnet_krsdk() {
        let stock_pgrbase = blob(95, 2048);
        let stock_krsdk = blob(96, 1024);
        let refs: Vec<(&str, Vec<u8>, Option<usize>)> = vec![
            ("PGR.exe", blob(94, 2048), None),
            ("GameAssembly.dll", blob(97, 4096), None),
            ("PGRBase.dll", stock_pgrbase.clone(), None),
            (SDK_DLL, stock_krsdk.clone(), None),
            (KRSDK_BIN, sdk_bin("G143", "A1728"), None),
            ("version.json", b"{package_version:4.8.0}".to_vec(), None),
        ];
        let world = World::new(&refs);
        let old_patched_pgrbase = blob(45, 2048);
        let ascnet_krsdk = blob(46, 900);
        let tmp = Tmp::new();
        tmp.write("PGR.exe", b"old exe");
        tmp.write("GameAssembly.dll", b"old ga");
        tmp.write("PGRBase.dll", &old_patched_pgrbase);
        tmp.write(SDK_DLL, &ascnet_krsdk);
        tmp.write(
            ".ascnet-launcher/state.json",
            format!(
                r#"{{"schemaVersion":1,"releaseVersion":"0.6.0","originals":{{}},"files":{{"PGRBase.dll":{{"original":"{}","installed":"{}","backup":null}},"{SDK_DLL}":{{"original":"{}","installed":"{}","backup":null}}}}}}"#,
                sha(&blob(44, 2048)),
                sha(&old_patched_pgrbase),
                sha(&stock_krsdk),
                sha(&ascnet_krsdk)
            )
            .as_bytes(),
        );
        tmp.write(KRSDK_BIN, &sdk_bin("G143", "A1728"));
        tmp.write("version.json", b"{package_version:4.7.0}");

        let p = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p.job, Job::Update { .. }));
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(tmp.read("PGRBase.dll"), stock_pgrbase);
        assert_eq!(tmp.read(SDK_DLL), ascnet_krsdk);
        assert_eq!(outcome.skipped_variants, [format!("{SDK_DLL} (AscNet patch)")]);
        assert_eq!(tmp.read("version.json"), b"{package_version:4.8.0}");
    }

    #[test]
    fn full_index_upgrade_without_version_json_defers_krsdk_bin_and_resumes_via_upgrade_marker() {
        let big = blob(91, 16 * 1024);
        let target_krsdk_bin = sdk_bin("G143", "A1728");
        let old_krsdk_bin = b"KR_GameName=x\r\nKR_GameVersion=4.7.0\r\nKR_ProductId=A1728\r\nKR_ProjectId=G143\r\n".to_vec();
        let kept_uab = format!("{PREFIX}/matrix/kept.uab");
        let refs: Vec<(&str, Vec<u8>, Option<usize>)> = vec![
            ("PGR.exe", blob(92, 2048), None),
            ("GameAssembly.dll", blob(93, 4096), None),
            ("PGR_Data/big.bin", big.clone(), Some(4096)),
            (KRSDK_BIN, target_krsdk_bin.clone(), None),
            ("version.json", b"{package_version:4.8.0}".to_vec(), None),
            (kept_uab.as_str(), blob(98, 512), None),
        ];
        let world = World::new(&refs);
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        let fired = AtomicBool::new(false);
        world.set_hook(move |req, resp| {
            if req.path.ends_with("big.bin") && req.range.is_some_and(|r| r.0 == 4096) && !fired.swap(true, SeqCst) {
                flag.store(true, SeqCst);
            }
            resp
        });

        let tmp = Tmp::new();
        tmp.write("PGR.exe", b"old");
        tmp.write(KRSDK_BIN, &old_krsdk_bin);
        // No version.json (e.g. Steam layout); obsolete 4.7 resource + stale document files present.
        tmp.write(&format!("{PREFIX}/matrix/obsolete_4_7.uab"), b"remove me");
        tmp.write(&format!("{DOC}/matrix/stale_4_7.uab"), b"stale doc");

        let p = plan(&world.source(), Job::Update { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p.job, Job::Update { .. }));
        assert_eq!(p.delete, 2);
        assert!(is_cancelled(&run(p, &cancel, &mut |_| {}).unwrap_err()));

        // Interrupted mid-download: KRSDK.bin is still 4.7.0, version.json is still unwritten,
        // and .ascnet-download/job.json records an in-progress Upgrade marker.
        assert_eq!(tmp.read(KRSDK_BIN), old_krsdk_bin);
        assert!(!tmp.path("version.json").exists());
        let marker: Marker = serde_json::from_slice(&tmp.read(".ascnet-download/job.json")).unwrap();
        assert_eq!(marker.kind, MarkerKind::Upgrade);

        // Even if the installed version already reads 4.8.0 (e.g. Steam KRSDK.bin unchanged or version.json written),
        // the pending Upgrade marker forces resume via Route::Upgrade so cleanup still completes.
        tmp.write("version.json", b"{package_version:4.8.0}");
        cancel.store(false, SeqCst);
        let p2 = plan(&world.source(), Job::Repair { dir: tmp.0.clone() }).unwrap();
        assert!(matches!(p2.job, Job::Update { .. }));
        assert_eq!(p2.delete, 2);
        let outcome = run(p2, &cancel, &mut |_| {}).unwrap();
        assert_eq!(outcome.deleted, 2);
        assert_eq!(tmp.read(KRSDK_BIN), target_krsdk_bin);
        assert_eq!(tmp.read("PGR_Data/big.bin"), big);
        assert!(!tmp.path(&format!("{PREFIX}/matrix/obsolete_4_7.uab")).exists());
        assert!(!tmp.path(DOC).exists());
        assert!(!tmp.path(STATE_DIR).exists());
    }

    #[test]
    fn a_newer_installed_client_is_refused() {
        let (world, tmp, _) = old_install_and_world();
        tmp.write("version.json", b"{package_version:4.9.0}\n");
        let e = plan(&world.source(), Job::Repair { dir: tmp.0.clone() }).unwrap_err().to_string();
        assert!(e.contains("newer than the supported 4.8.0"), "{e}");
    }

    impl SourceData {
        fn clone_data(&self) -> SourceData {
            SourceData {
                discovery: self.discovery.clone(),
                cdns: self.cdns.clone(),
                exclude: self.exclude.clone(),
                base_url: self.base_url.clone(),
                index_file: self.index_file.clone(),
                index_md5: self.index_md5.clone(),
                patches: self.patches.clone(),
                originals: self.originals.clone(),
                document: self.document.clone(),
            }
        }
    }

    // ── in-game document patch ──

    const DOC: &str = "PGR_Data/StreamingAssets/document";
    const DOC_BASE: &str = "client/patch/k3y/com.test.en/4.9.0/standalone/Release";

    fn sha1h(data: &[u8]) -> String {
        format!("{:x}", sha1::Sha1::digest(data))
    }

    /// A launcher release plus a patch CDN. matrix: `a` is held by the package (same sha1), `b` is flagged
    /// package-never-holds, `c` differs from the package copy, `d` is absent from the package and belongs to build
    /// 1709830 (version path 4.9.1). launch: `l1` held, `l2` needed.
    struct Docs {
        world: World,
        source: ClientSource,
        files: Vec<(&'static str, Vec<u8>, Option<usize>)>,
        /// document files that must end up on disk: (path below the install, bytes)
        needed: Vec<(String, Vec<u8>)>,
        matrix_index: Vec<u8>,
        launch_index: Vec<u8>,
        store: Arc<Mutex<HashMap<String, Vec<u8>>>>,
        log: Arc<Mutex<Vec<(String, u64)>>>,
    }

    fn docs(extra_matrix_row: Option<&str>) -> Docs {
        let (a, b, c, c_pkg, d) = (blob(11, 3000), blob(12, 5000), blob(13, 700), blob(14, 700), blob(15, 9000));
        let (l1, l2) = (blob(16, 400), blob(17, 600));
        let (fa, fb, fc, fd) = ("aaaaaaaaaaaaaaaa.uab", "bbbbbbbbbbbbbbbb.uab", "cccccccccccccccc.uab", "dddddddddddddddd.uab");
        let (f1, f2) = ("1111111111111111.uab", "2222222222222222.uab");
        let row = |f: &'static str, data: &[u8], svn: u64, flag: u64| (f, sha1h(data), data.len() as u64, svn, flag);
        let mut cdn_matrix = vec![row(fa, &a, 1739029, 0), row(fb, &b, 1739029, 0), row(fc, &c, 1739029, 0), row(fd, &d, 1709830, 0)];
        if let Some(name) = extra_matrix_row {
            cdn_matrix.push((name, sha1h(b"evil"), 4, 1739029, 0));
        }
        let pkg_matrix = [row(fa, &a, 1739029, 0), row(fb, &b, 1739029, 1), row(fc, &c_pkg, 1739029, 0)];
        let cdn_launch = [row(f1, &l1, 1739029, 0), row(f2, &l2, 1739029, 0)];
        let pkg_launch = [row(f1, &l1, 1739029, 0)];
        let matrix_index = crate::bundle::tests::synthetic_index(&cdn_matrix);
        let launch_index = crate::bundle::tests::synthetic_index(&cdn_launch);

        let mut files = release();
        files.push(("PGR_Data/StreamingAssets/resource/matrix/InPkgIndex", crate::bundle::tests::synthetic_index(&pkg_matrix), None));
        files.push(("PGR_Data/StreamingAssets/resource/launch/index", crate::bundle::tests::synthetic_index(&pkg_launch), None));
        let world = World::new(&files);

        let store: Arc<Mutex<HashMap<String, Vec<u8>>>> = Default::default();
        let log: Arc<Mutex<Vec<(String, u64)>>> = Default::default();
        {
            let mut s = store.lock().unwrap();
            s.insert(format!("{DOC_BASE}/1739029/matrix/index"), matrix_index.clone());
            s.insert(format!("{DOC_BASE}/1739029/launch/index"), launch_index.clone());
            for (f, data) in [(fb, &b), (fc, &c), (fa, &a)] {
                s.insert(format!("{DOC_BASE}/1739029/matrix/{f}"), data.clone());
            }
            s.insert("client/patch/k3y/com.test.en/4.9.1/standalone/Release/1709830/matrix/dddddddddddddddd.uab".into(), d.clone());
            s.insert(format!("{DOC_BASE}/1739029/launch/{f2}"), l2.clone());
        }
        let cdn = World::spawn(&store, &log, &Default::default());
        let raw: document::RawDocument = serde_json::from_value(json!({
            "cdns": [cdn],
            "key": "k3y",
            "identifier": "com.test.en",
            "defaultVersion": "4.9.0",
            "versions": {"1709830": "4.9.1"},
            "defaultBuild": "1739029",
            "builds": {"1739029": {"matrixSha1": sha1h(&matrix_index), "launchSha1": sha1h(&launch_index)}, "1000": {"matrixSha1": "1".repeat(40), "launchSha1": "2".repeat(40)}}
        }))
        .unwrap();
        let base = world.source();
        let mut data = base.data.clone_data();
        data.document = Some(raw.validate("EN").unwrap());
        let source = ClientSource { data: Arc::new(data), ..base };
        let needed = vec![
            (format!("{DOC}/matrix/{fb}"), b),
            (format!("{DOC}/matrix/{fc}"), c),
            (format!("{DOC}/matrix/{fd}"), d),
            (format!("{DOC}/launch/{f2}"), l2),
        ];
        Docs { world, source, files, needed, matrix_index, launch_index, store, log }
    }

    fn install_docs(d: &Docs) -> Tmp {
        let tmp = Tmp::new();
        let p = plan(&d.source, Job::Install { dir: tmp.path("g") }).unwrap();
        run(p, &no_cancel(), &mut |_| {}).unwrap();
        tmp
    }

    #[test]
    fn install_restores_exactly_the_files_the_package_does_not_hold_and_writes_the_indexes() {
        let d = docs(None);
        let tmp = Tmp::new();
        let dir = tmp.path("g");
        let p = plan(&d.source, Job::Install { dir: dir.clone() }).unwrap();
        let listed: u64 = d.files.iter().map(|f| f.1.len() as u64).sum();
        let patch: u64 = d.needed.iter().map(|(_, b)| b.len() as u64).sum();
        assert_eq!((p.download_bytes, p.files), (listed + patch, d.files.len() + 4));
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!((outcome.document_files, outcome.downloaded_bytes), (4, listed + patch));
        assert!(outcome.document_notes.is_empty(), "{:?}", outcome.document_notes);
        for (rel, bytes) in &d.needed {
            assert_eq!(&tmp.read(&format!("g/{rel}")), bytes, "{rel}");
        }
        assert_eq!(tmp.read(&format!("g/{DOC}/matrix/index")), d.matrix_index);
        assert_eq!(tmp.read(&format!("g/{DOC}/launch/index")), d.launch_index);
        // Held by the package: not copied into document/.
        assert!(!tmp.path(&format!("g/{DOC}/matrix/aaaaaaaaaaaaaaaa.uab")).exists());
        assert!(!tmp.path(&format!("g/{DOC}/launch/1111111111111111.uab")).exists());
        assert!(!dir.join(STATE_DIR).exists());
    }

    #[test]
    fn repair_refetches_only_missing_or_wrong_document_files_and_keeps_extras() {
        let d = docs(None);
        let tmp = install_docs(&d);
        let dir = tmp.path("g");
        let b = format!("g/{DOC}/matrix/bbbbbbbbbbbbbbbb.uab");
        let mut bad = tmp.read(&b);
        bad[100] ^= 0xff; // same size, wrong sha1
        tmp.write(&b, &bad);
        fs::remove_file(tmp.path(&format!("g/{DOC}/matrix/dddddddddddddddd.uab"))).unwrap();
        fs::remove_file(tmp.path(&format!("g/{DOC}/launch/index"))).unwrap();
        tmp.write(&format!("g/{DOC}/matrix/extra.uab"), b"not in the index");
        d.log.lock().unwrap().clear();

        let p = plan(&d.source, Job::Repair { dir: dir.clone() }).unwrap();
        assert!(p.note.is_none());
        assert_eq!((p.files, p.download_bytes), (1, 9000));
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.document_files, 2);
        for (rel, bytes) in &d.needed {
            assert_eq!(&tmp.read(&format!("g/{rel}")), bytes, "{rel}");
        }
        assert_eq!(tmp.read(&format!("g/{DOC}/launch/index")), d.launch_index);
        assert_eq!(tmp.read(&format!("g/{DOC}/matrix/extra.uab")), b"not in the index");
        let asked: Vec<String> = d.log.lock().unwrap().iter().map(|(p, _)| p.clone()).collect();
        for good in ["cccccccccccccccc.uab", "2222222222222222.uab"] {
            assert!(!asked.iter().any(|p| p.ends_with(good)), "{good} was valid and must not be fetched again: {asked:?}");
        }
        assert!(asked.iter().any(|p| p.ends_with("bbbbbbbbbbbbbbbb.uab")) && asked.iter().any(|p| p.ends_with("/1709830/matrix/dddddddddddddddd.uab")));
    }

    #[test]
    fn a_broken_package_index_is_repaired_before_the_document_diff() {
        let d = docs(None);
        let tmp = install_docs(&d);
        let pkg = format!("g/{PREFIX}/matrix/InPkgIndex");
        tmp.write(&pkg, b"damaged");
        fs::remove_file(tmp.path(&format!("g/{DOC}/matrix/bbbbbbbbbbbbbbbb.uab"))).unwrap();
        let p = plan(&d.source, Job::Repair { dir: tmp.path("g") }).unwrap();
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.document_files, 1);
        assert_eq!(tmp.read(&pkg), d.files.iter().find(|f| f.0.ends_with("InPkgIndex")).unwrap().1);
    }

    #[test]
    fn ver_and_client2cdn_decide_where_the_files_come_from() {
        let d = docs(None);
        let tmp = Tmp::new();
        let dir = tmp.path("g");
        run(plan(&d.world.source(), Job::Install { dir: dir.clone() }).unwrap(), &no_cancel(), &mut |_| {}).unwrap();
        // Move every patch file to another key/identifier/version path, as a differently built client would use.
        {
            let mut s = d.store.lock().unwrap();
            let moved: Vec<(String, Vec<u8>)> = s.drain().collect();
            for (path, bytes) in moved {
                let parts: Vec<&str> = path.split('/').collect();
                let version = if parts[7] == "1739029" { "9.9.9" } else { "8.8.8" };
                s.insert(format!("client/patch/ALT/com.alt/{version}/standalone/Release/{}", parts[7..].join("/")), bytes);
            }
        }
        tmp.write(&format!("g/{DOC}/ver"), br#"{"LeastVersionFile":"1739029","VersionPath":{"1739029":{"version":"9.9.9","key":"ALT"},"1709830":{"version":"8.8.8","key":"ALT"}}}"#);
        tmp.write(&format!("g/{DOC}/client2cdn"), br#"{"1739029":{"KuroGameIdentifier":"com.alt"},"1709830":{"KuroGameIdentifier":"com.alt"}}"#);
        let outcome = run(plan(&d.source, Job::Repair { dir }).unwrap(), &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.document_files, 4);
        for (rel, bytes) in &d.needed {
            assert_eq!(&tmp.read(&format!("g/{rel}")), bytes, "{rel}");
        }
    }

    #[test]
    fn an_older_ver_build_gets_the_default_build_and_a_drifted_index_is_reported_not_restored() {
        let d = docs(None);
        let tmp = Tmp::new();
        let dir = tmp.path("g");
        run(plan(&d.world.source(), Job::Install { dir: dir.clone() }).unwrap(), &no_cancel(), &mut |_| {}).unwrap();
        // An install on an older build (`document/ver`): pinned or not, it gets the default build's delta.
        tmp.write(&format!("g/{DOC}/ver"), br#"{"LeastVersionFile":"1000"}"#);
        let p = plan(&d.source, Job::Repair { dir: dir.clone() }).unwrap();
        assert!(p.note.is_none(), "{:?}", p.note);
        let outcome = run(p, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.document_files, 4);
        assert!(outcome.document_notes.is_empty(), "{:?}", outcome.document_notes);
        for (rel, bytes) in &d.needed {
            assert_eq!(&tmp.read(&format!("g/{rel}")), bytes, "{rel}");
        }
        fs::remove_dir_all(tmp.path(&format!("g/{DOC}/matrix"))).unwrap();
        fs::remove_dir_all(tmp.path(&format!("g/{DOC}/launch"))).unwrap();

        fs::remove_file(tmp.path(&format!("g/{DOC}/ver"))).unwrap();
        d.store.lock().unwrap().insert(format!("{DOC_BASE}/1739029/matrix/index"), b"a different index".to_vec());
        let outcome = run(plan(&d.source, Job::Repair { dir }).unwrap(), &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(outcome.document_files, 1); // launch still restored
        assert!(outcome.document_notes[0].contains("matrix document index") && outcome.document_notes[0].contains("changed"), "{:?}", outcome.document_notes);
        assert!(!tmp.path(&format!("g/{DOC}/matrix")).exists());
    }

    #[test]
    fn a_region_without_a_pin_says_so() {
        let world = World::new(&release());
        let tmp = Tmp::new();
        let outcome = install(&world, &tmp.path("g"));
        assert_eq!(outcome.document_files, 0);
        assert!(outcome.document_notes[0].contains("no in-game document patch is pinned"), "{:?}", outcome.document_notes);
        assert!(!tmp.path(&format!("g/{DOC}")).exists());
    }

    // ── bringing document/ up to the pinned build outside a Verify & Repair (Setup / Play) ──

    fn asked(d: &Docs) -> Vec<String> {
        d.log.lock().unwrap().iter().map(|(p, _)| p.clone()).collect()
    }

    #[test]
    fn an_up_to_date_install_needs_only_the_index_check() {
        let d = docs(None);
        let tmp = install_docs(&d);
        d.log.lock().unwrap().clear();
        assert!(check_document(&d.source, &tmp.path("g"), &no_cancel()).unwrap().is_none());
        let asked = asked(&d);
        assert!(!asked.is_empty() && asked.iter().all(|p| p.ends_with("/index")), "only the two indexes may be fetched: {asked:?}");
        assert!(!tmp.path("g").join(STATE_DIR).exists());
    }

    /// A Steam library a wrapper prefix maps as `X:` (`dosdevices/x: -> <Mac folder>`): the patch-file update works through
    /// the mapping and writes exactly the missing file into the real folder.
    #[cfg(unix)]
    #[test]
    fn a_game_folder_behind_a_wrapper_drive_mapping_gets_exactly_the_missing_file() {
        let d = docs(None);
        let tmp = install_docs(&d);
        let dosdevices = tmp.path("prefix/dosdevices");
        fs::create_dir_all(&dosdevices).unwrap();
        std::os::unix::fs::symlink(&tmp.0, dosdevices.join("x:")).unwrap();
        let through = dosdevices.join("x:/g");
        let gone = format!("g/{DOC}/matrix/dddddddddddddddd.uab");
        fs::remove_file(tmp.path(&gone)).unwrap();
        d.log.lock().unwrap().clear();
        let pending = check_document(&d.source, &through, &no_cancel()).unwrap().expect("outdated");
        assert_eq!(pending.files, 1);
        update_document(pending, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(tmp.read(&gone), d.needed.iter().find(|(rel, _)| gone.ends_with(rel.rsplit('/').next().unwrap())).unwrap().1);
        let asked = asked(&d);
        assert!(asked.iter().any(|p| p.ends_with("dddddddddddddddd.uab")), "{asked:?}");
        for good in ["bbbbbbbbbbbbbbbb.uab", "cccccccccccccccc.uab", "2222222222222222.uab"] {
            assert!(!asked.iter().any(|p| p.ends_with(good)), "{good} was present: {asked:?}");
        }
        assert!(check_document(&d.source, &tmp.path("g"), &no_cancel()).unwrap().is_none());
    }

    #[test]
    fn an_outdated_install_gets_only_the_delta_and_then_counts_as_current() {
        let d = docs(None);
        let tmp = install_docs(&d);
        let dir = tmp.path("g");
        let b = format!("g/{DOC}/matrix/bbbbbbbbbbbbbbbb.uab");
        let mut bad = tmp.read(&b);
        bad[100] ^= 0xff; // same size, wrong sha1: found by hashing once the run starts
        tmp.write(&b, &bad);
        fs::remove_file(tmp.path(&format!("g/{DOC}/matrix/dddddddddddddddd.uab"))).unwrap();
        fs::remove_file(tmp.path(&format!("g/{DOC}/launch/index"))).unwrap();
        d.log.lock().unwrap().clear();

        let pending = check_document(&d.source, &dir, &no_cancel()).unwrap().expect("outdated");
        assert_eq!((pending.files, pending.bytes), (1, 9000));
        let mut phases = Vec::new();
        let fetched = update_document(pending, &no_cancel(), &mut |p| phases.push(p.phase)).unwrap();
        assert_eq!(fetched, 2);
        assert!(phases.contains(&Phase::Verifying) && phases.contains(&Phase::Downloading), "{phases:?}");
        for (rel, bytes) in &d.needed {
            assert_eq!(&tmp.read(&format!("g/{rel}")), bytes, "{rel}");
        }
        assert_eq!(tmp.read(&format!("g/{DOC}/launch/index")), d.launch_index);
        let asked = asked(&d);
        for good in ["cccccccccccccccc.uab", "2222222222222222.uab"] {
            assert!(!asked.iter().any(|p| p.ends_with(good)), "{good} was valid: {asked:?}");
        }
        assert!(!dir.join(STATE_DIR).exists(), "the resume folder is removed after a finished run");
        assert!(check_document(&d.source, &dir, &no_cancel()).unwrap().is_none());
    }

    #[test]
    fn an_install_on_an_older_index_is_outdated_even_when_every_file_is_there() {
        let d = docs(None);
        let tmp = install_docs(&d);
        tmp.write(&format!("g/{DOC}/matrix/index"), b"the previous build's index");
        let pending = check_document(&d.source, &tmp.path("g"), &no_cancel()).unwrap().expect("outdated");
        assert_eq!(pending.files, 0);
        update_document(pending, &no_cancel(), &mut |_| {}).unwrap();
        assert_eq!(tmp.read(&format!("g/{DOC}/matrix/index")), d.matrix_index);
    }

    #[test]
    fn a_cancelled_update_stops_resumably_and_leaves_the_index_unwritten() {
        let d = docs(None);
        let tmp = install_docs(&d);
        let dir = tmp.path("g");
        fs::remove_file(tmp.path(&format!("g/{DOC}/matrix/dddddddddddddddd.uab"))).unwrap();
        tmp.write(&format!("g/{DOC}/matrix/index"), b"previous");
        let pending = check_document(&d.source, &dir, &no_cancel()).unwrap().expect("outdated");
        let cancel = AtomicBool::new(true);
        let err = update_document(pending, &cancel, &mut |_| {}).unwrap_err();
        assert!(is_cancelled(&err), "{err:#}");
        assert_eq!(tmp.read(&format!("g/{DOC}/matrix/index")), b"previous");
        assert!(!tmp.path(&format!("g/{DOC}/matrix/dddddddddddddddd.uab")).exists());
        // Running again resumes and finishes.
        let pending = check_document(&d.source, &dir, &no_cancel()).unwrap().expect("still outdated");
        update_document(pending, &no_cancel(), &mut |_| {}).unwrap();
        assert!(check_document(&d.source, &dir, &no_cancel()).unwrap().is_none());
    }

    #[test]
    fn an_unreachable_patch_cdn_is_an_error_not_a_hang() {
        let d = docs(None);
        let tmp = install_docs(&d);
        d.store.lock().unwrap().clear();
        let err = check_document(&d.source, &tmp.path("g"), &no_cancel()).err().expect("offline");
        assert!(format!("{err:#}").contains("document index"), "{err:#}");
    }

    #[test]
    fn a_region_without_a_pin_has_nothing_to_sync() {
        let world = World::new(&release());
        let tmp = Tmp::new();
        install(&world, &tmp.path("g"));
        assert!(check_document(&world.source(), &tmp.path("g"), &no_cancel()).unwrap().is_none());
    }

    #[test]
    fn a_mismatched_base_client_version_never_syncs_document_patch() {
        let d = docs(None);
        let tmp = install_docs(&d);
        let dir = tmp.path("g");
        // Make document/ stale so check_document would otherwise want to restore it.
        fs::remove_file(tmp.path(&format!("g/{DOC}/matrix/dddddddddddddddd.uab"))).unwrap();
        // Base install is an older version than the pinned source.
        tmp.write("g/version.json", br#"{"package_version":"4.7.0"}"#);
        d.log.lock().unwrap().clear();
        assert!(check_document(&d.source, &dir, &no_cancel()).unwrap().is_none());
        assert!(asked(&d).is_empty(), "must not hit CDN for a mismatched base client");

        // Same when version comes only from KRSDK.bin (Steam/no version.json).
        fs::remove_file(tmp.path("g/version.json")).unwrap();
        tmp.write(&format!("g/{KRSDK_BIN}"), b"KR_ProjectId=G143\nKR_GameVersion=4.7.0\n");
        assert!(check_document(&d.source, &dir, &no_cancel()).unwrap().is_none());
        assert!(asked(&d).is_empty(), "must not hit CDN when KR_GameVersion differs");

        // Once the base version matches, check_document finds the missing file as usual.
        tmp.write(&format!("g/{KRSDK_BIN}"), format!("KR_ProjectId=G143\nKR_GameVersion={}\n", d.source.version).as_bytes());
        let pending = check_document(&d.source, &dir, &no_cancel()).unwrap().expect("matching base detects stale doc");
        assert_eq!(pending.files, 1);
    }

    #[test]
    fn a_file_that_fails_its_sha1_is_never_installed_and_the_index_stays_unwritten() {
        let d = docs(None);
        let mut wrong = d.needed[2].1.clone(); // dddd…
        wrong[0] ^= 0xff;
        d.store.lock().unwrap().insert("client/patch/k3y/com.test.en/4.9.1/standalone/Release/1709830/matrix/dddddddddddddddd.uab".into(), wrong);
        let tmp = Tmp::new();
        let dir = tmp.path("g");
        let error = run(plan(&d.source, Job::Install { dir }).unwrap(), &no_cancel(), &mut |_| {}).unwrap_err();
        assert!(format!("{error:#}").contains("giving up"), "{error:#}");
        assert!(!tmp.path(&format!("g/{DOC}/matrix/index")).exists());
        assert!(!tmp.path(&format!("g/{DOC}/matrix/dddddddddddddddd.uab")).exists());
        // launch is a separate tree and already complete.
        assert_eq!(tmp.read(&format!("g/{DOC}/launch/index")), d.launch_index);
    }

    #[test]
    fn index_names_that_escape_document_are_rejected() {
        for name in ["../evil", "sub/evil", "..", "a\\b"] {
            let d = docs(Some(name));
            let tmp = Tmp::new();
            let error = format!("{:#}", plan(&d.source, Job::Install { dir: tmp.path("g") }).err().expect(name));
            assert!(error.contains("unsafe file name"), "{name}: {error}");
            assert!(!tmp.path("evil").exists());
        }
    }

    #[test]
    fn pins_are_validated() {
        let ok = json!({"cdns": ["https://cdn.example/prod/"], "key": "k", "identifier": "id", "defaultVersion": "4.9.0", "defaultBuild": "1",
            "builds": {"1": {"matrixSha1": "a".repeat(40), "launchSha1": "b".repeat(40)}}});
        let check = |patch: &dyn Fn(&mut Value)| {
            let mut v = ok.clone();
            patch(&mut v);
            serde_json::from_value::<document::RawDocument>(v).map_err(anyhow::Error::from).and_then(|r| r.validate("EN").map(|_| ()))
        };
        assert!(check(&|_| {}).is_ok());
        assert!(check(&|v| v["cdns"] = json!(["http://cdn.example/prod/"])).is_err());
        assert!(check(&|v| v["cdns"] = json!(["https://cdn.example/prod"])).is_err());
        assert!(check(&|v| v["key"] = json!("a/b")).is_err());
        assert!(check(&|v| v["defaultBuild"] = json!("2")).is_err());
        assert!(check(&|v| v["builds"]["1"]["matrixSha1"] = json!("abc")).is_err());
        assert!(check(&|v| v["extra"] = json!(1)).is_err());
    }

    /// Manual: Kuro's real patch CDN for every pinned region's build. `cargo test -- --ignored live_document`.
    /// Checks both indexes against the pins on every CDN host, then downloads and sha1-verifies the smallest file
    /// each tree still needs on an empty install.
    #[test]
    #[ignore]
    fn live_document_patch_matches_the_pins() {
        for region in Region::ALL {
            live_document_patch_matches_the_pins_for(region);
        }
    }

    fn live_document_patch_matches_the_pins_for(region: Region) {
        eprintln!("{}: checking the pinned document patch", region.label());
        let found = sources(&Path::new(env!("CARGO_MANIFEST_DIR")).join("supported-client.json")).unwrap();
        let source = found.iter().find(|s| s.region == region).unwrap();
        let doc = source.data.document.as_ref().expect("every region pins the document patch");
        let net = Net::new(&source.data).unwrap();
        let cancel = no_cancel();
        let full = get_list(&net, &source.data.index_file, &source.data.index_md5, &cancel).unwrap();
        let empty = Tmp::new();
        let plan = document::inspect(source, &net, &empty.path("g"), &full, &cancel).unwrap();
        assert!(plan.notes.is_empty(), "{:?}", plan.notes);
        assert_eq!(plan.trees.len(), 2);
        let locator = plan.locator.as_ref().unwrap();
        // inspect() already matched the first answering host's indexes to the pins; every host must serve the same bytes.
        let mut seen: HashMap<&str, String> = HashMap::new();
        for host in &doc.cdns {
            let one = Net::with_hosts(&[], std::slice::from_ref(host)).unwrap();
            for t in &plan.trees {
                let bytes = one.get(&locator.url(&doc.default_build, t.tree, "index"), &cancel).unwrap();
                assert_eq!(seen.entry(t.tree).or_insert_with(|| sha1h(&bytes)), &sha1h(&bytes), "{host} {}", t.tree);
                assert!(!t.need.is_empty(), "{}: the package holds everything?", t.tree);
            }
        }
        let patch_net = plan.net.as_ref().unwrap();
        for t in &plan.trees {
            let row = t.need.iter().min_by_key(|r| r.size).unwrap();
            eprintln!("{}: {} files need restoring, smallest {} ({} bytes)", t.tree, t.need.len(), row.file, row.size);
            let ctx = Ctx::new(&cancel);
            let part = empty.path("part");
            let url = locator.url(&row.svn.to_string(), t.tree, &row.file);
            download_file(&ctx, patch_net, &url, row.size, Hash::Sha1, &row.sha1, None, &part).unwrap();
            assert_eq!(Hash::Sha1.range(&mut File::open(&part).unwrap(), 0, row.size).unwrap(), row.sha1);
            fs::remove_file(&part).unwrap();
        }
        // The plan on an empty folder asks for the same files on top of the launcher list.
        let (bytes, files) = document::estimate(&plan, &empty.path("g"));
        eprintln!("document patch for an empty install: {files} files, {bytes} bytes");
        assert!(files > 0 && bytes > 0);
    }

    /// Manual: hits Kuro's real CDN (indexes and a few small files only). `cargo test -- --ignored live`.
    #[test]
    #[ignore]
    fn live_cdn_index_and_small_files() {
        let found = sources(&Path::new(env!("CARGO_MANIFEST_DIR")).join("supported-client.json")).unwrap();
        for source in found {
            let net = Net::new(&source.data).unwrap();
            let cancel = no_cancel();
            let full = get_list(&net, &source.data.index_file, &source.data.index_md5, &cancel).unwrap();
            assert!(full.resource.iter().any(|e| e.dest == "PGR.exe"));
            let fresh = std::env::temp_dir().join(format!("ascnet-live-{}", uuid::Uuid::new_v4()));
            let p = plan(&source, Job::Install { dir: fresh }).unwrap();
            eprintln!("{} install plan: {} bytes (pinned size {}), {} files, needs {}", source.region.label(), p.download_bytes, source.full_size, p.files, p.required_free_bytes);
            let listed = full.resource.iter().map(|e| e.size).sum::<u64>();
            // A pinned document patch adds the CDN files the package does not hold on top of the launcher list.
            assert!(if source.data.document.is_some() { p.download_bytes > listed } else { p.download_bytes == listed }, "{} {listed}", p.download_bytes);
            for p in &source.data.patches {
                let list = get_list(&net, &p.index_file, &p.index_file_md5, &cancel).unwrap();
                validate_patch(&list).unwrap();
            }
            let tmp = Tmp::new();
            let identity = if source.region == Region::Cn { KRSDK_CONFIG } else { KRSDK_BIN };
            for dest in ["version.json", identity, "PGR_Data/app.info"] {
                let e = full.resource.iter().find(|e| e.dest == dest).unwrap();
                let ctx = Ctx::new(&cancel);
                let part = tmp.path("part");
                download_file(&ctx, &net, &format!("{}{}", source.data.base_url, e.dest), e.size, Hash::Md5, &e.md5, e.chunk_infos.as_deref(), &part).unwrap();
                assert_eq!(md5_file(&part).unwrap(), e.md5);
            }
            // Every pinned CDN host must answer a ranged request for a real file.
            let probe = format!("{}{}", source.data.base_url, "version.json");
            for cdn in &source.data.cdns {
                let host: Arc<str> = Arc::from(cdn.as_str());
                let one = Net {
                    client: net.client.clone(),
                    discovery: vec![],
                    state: Mutex::new(NetState {
                        cdns: vec![CdnEntry { url: Arc::clone(&host), priority: 0, fails: 0, ewma_bps: 0.0, samples: 0 }],
                        discovered: true,
                    }),
                    snapshot: RwLock::new(Arc::from([host])),
                };
                let mut response = one.open(&probe, Some((0, 7)), &cancel).unwrap();
                let length = response.content_length();
                let body = read_body(&mut response, length, 8).unwrap();
                assert_eq!(body.len(), 8, "{cdn}");
            }
            eprintln!("{} ok: {} files, {} patches", source.region.label(), full.resource.len(), source.data.patches.len());
        }
    }

    #[test]
    fn marker_kind_preserves_lowercase_json() {
        let install = Marker { kind: MarkerKind::Install, region: Region::En, version: "4.9.1".into() };
        let repair = Marker { kind: MarkerKind::Repair, region: Region::Cn, version: "4.9.1".into() };
        let upgrade = Marker { kind: MarkerKind::Upgrade, region: Region::Jp, version: "7.0.0".into() };
        let install_json = serde_json::to_string(&install).unwrap();
        let repair_json = serde_json::to_string(&repair).unwrap();
        let upgrade_json = serde_json::to_string(&upgrade).unwrap();
        assert!(install_json.contains("\"kind\":\"install\""), "{install_json}");
        assert!(repair_json.contains("\"kind\":\"repair\""), "{repair_json}");
        assert!(upgrade_json.contains("\"kind\":\"upgrade\""), "{upgrade_json}");
        let parsed: Marker = serde_json::from_str(&install_json).unwrap();
        assert_eq!(parsed.kind, MarkerKind::Install);
        let parsed: Marker = serde_json::from_str(&repair_json).unwrap();
        assert_eq!(parsed.kind, MarkerKind::Repair);
        let parsed: Marker = serde_json::from_str(&upgrade_json).unwrap();
        assert_eq!(parsed.kind, MarkerKind::Upgrade);
        assert!(serde_json::from_str::<Marker>(r#"{"kind":"unknown","region":"en","version":"4.9.1"}"#).is_err());
    }
}
