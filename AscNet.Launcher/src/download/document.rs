//! In-game document patch: restores `PGR_Data/StreamingAssets/document/{matrix,launch}` from Kuro's patch CDN.
//!
//! Port of `Scripts/restore_document_patch.py`. The 4.9 client loads `document/<tree>/index` when its sha1 equals
//! the served `IndexSha1`/`LaunchIndexSha1` and then maps every file the package index (`resource/matrix/InPkgIndex`,
//! `resource/launch/index`) does not already hold with the same sha1 to `document/<tree>/<file>`. The newest
//! audio/video/InjectFix patch is therefore a hash-exact document tree plus the CDN's own index; nothing is
//! downloaded in game.
//!
//! URL scheme (xmoduleupdateinfo.lua `GetUrlByVersion`):
//! `<cdn>client/patch/<key>/<KuroGameIdentifier>/<version>/standalone/Release/<svn>/<tree>/<file>`, with key/version
//! from `document/ver` and the identifier from `document/client2cdn` when present, else from the pinned source.
//! The index itself is authenticated by the sha1 pinned in supported-client.json (`documentPatch.builds`); every file
//! by the sha1 in that index. Index files are written last per tree, so an interrupted run never leaves an index
//! pointing at missing files. Files that are not in the index are left alone.

use super::*;
use crate::bundle::{index_table, Entry as Row};

const STREAMING: &str = "PGR_Data/StreamingAssets";
/// Tree and its package-side index (`XModuleUpdateInfo.ApplicationIndex`); launch first: it is small.
const TREES: [(&str, &str); 2] = [("launch", "index"), ("matrix", "InPkgIndex")];

#[derive(Deserialize, Clone, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct RawDocument {
    /// Patch CDN roots, https, ending in '/' (the `PrimaryCdns`/`SecondaryCdns` of the region's config.tab).
    cdns: Vec<String>,
    key: String,
    identifier: String,
    default_version: String,
    /// svn build -> version path segment, for builds that differ from `defaultVersion`.
    #[serde(default)]
    versions: BTreeMap<String, String>,
    /// Build restored: the newest, whatever `document/ver` says.
    default_build: String,
    /// svn build -> sha1 of the CDN's matrix/launch index (= `IndexSha1`/`LaunchIndexSha1` the server serves).
    builds: BTreeMap<String, RawBuild>,
}

#[derive(Deserialize, Clone, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RawBuild {
    matrix_sha1: String,
    launch_sha1: String,
}

#[derive(Debug, Clone)]
pub(super) struct Document {
    pub(super) cdns: Vec<String>,
    key: String,
    identifier: String,
    default_version: String,
    versions: BTreeMap<String, String>,
    pub(super) default_build: String,
    builds: BTreeMap<String, RawBuild>,
}

fn is_segment(s: &str) -> bool {
    !s.is_empty() && s.len() <= 64 && s != "." && s != ".." && s.bytes().all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))
}

fn is_sha1(s: &str) -> bool {
    s.len() == 40 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

impl RawDocument {
    pub(super) fn validate(&self, label: &str) -> Result<Document> {
        ensure!(!self.cdns.is_empty(), "{label}: documentPatch has no CDN hosts");
        for cdn in &self.cdns {
            check_host_url(cdn).with_context(|| format!("{label}: bad documentPatch CDN"))?;
            ensure!(cdn.ends_with('/'), "{label}: documentPatch CDN must end with '/': {cdn}");
        }
        for s in [&self.key, &self.identifier, &self.default_version].into_iter().chain(self.versions.values()) {
            ensure!(is_segment(s), "{label}: bad documentPatch path segment {s:?}");
        }
        for (build, sums) in &self.builds {
            ensure!(is_segment(build) && build.bytes().all(|b| b.is_ascii_digit()), "{label}: bad document build {build:?}");
            ensure!(is_sha1(&sums.matrix_sha1) && is_sha1(&sums.launch_sha1), "{label}: bad document index sha1 for build {build}");
        }
        for build in self.versions.keys().chain([&self.default_build]) {
            ensure!(build.bytes().all(|b| b.is_ascii_digit()) && !build.is_empty(), "{label}: bad document build {build:?}");
        }
        ensure!(self.builds.contains_key(&self.default_build), "{label}: documentPatch defaultBuild {} has no pinned index", self.default_build);
        let lower = |sums: &RawBuild| RawBuild { matrix_sha1: sums.matrix_sha1.to_ascii_lowercase(), launch_sha1: sums.launch_sha1.to_ascii_lowercase() };
        Ok(Document {
            cdns: self.cdns.clone(),
            key: self.key.clone(),
            identifier: self.identifier.clone(),
            default_version: self.default_version.clone(),
            versions: self.versions.clone(),
            default_build: self.default_build.clone(),
            builds: self.builds.iter().map(|(k, v)| (k.clone(), lower(v))).collect(),
        })
    }
}

/// Where the files of each svn build live: pinned defaults overridden by the install's own `document/ver` and
/// `document/client2cdn` (their values are untrusted and only used when they are plain path segments).
pub(super) struct Locator {
    key: String,
    identifier: String,
    version: String,
    /// svn -> (key, version) from `document/ver` `VersionPath`.
    paths: BTreeMap<String, (Option<String>, Option<String>)>,
    /// svn -> KuroGameIdentifier from `document/client2cdn`.
    identifiers: BTreeMap<String, String>,
    pinned_versions: BTreeMap<String, String>,
}

impl Locator {
    fn parts<'a>(&'a self, svn: &str) -> (&'a str, &'a str, &'a str) {
        let (key, version) = self
            .paths
            .get(svn)
            .map(|(k, v)| (k.as_deref(), v.as_deref()))
            .unwrap_or((None, None));
        let key = key.unwrap_or(self.key.as_str());
        let version = version
            .or_else(|| self.pinned_versions.get(svn).map(String::as_str))
            .unwrap_or(self.version.as_str());
        let identifier = self.identifiers.get(svn).map(String::as_str).unwrap_or(self.identifier.as_str());
        (key, identifier, version)
    }

    pub(super) fn url(&self, svn: &str, tree: &str, name: &str) -> String {
        let (key, identifier, version) = self.parts(svn);
        format!("client/patch/{key}/{identifier}/{version}/standalone/Release/{svn}/{tree}/{name}")
    }
}

fn read_json(dir: &Path, name: &str) -> Option<serde_json::Value> {
    let rel = format!("{STREAMING}/document/{name}");
    let path = safe_path(dir, &rel).ok()?;
    fs::metadata(&path).ok().filter(|m| m.is_file() && m.len() <= 1024 * 1024)?;
    let text = String::from_utf8(fs::read(path).ok()?).ok()?;
    serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()
}

/// (build, locator) for this install. The build is always the pinned default (the newest): the game (skip-update
/// mode) only loads the document index whose sha1 equals the one the server serves, so a player whose `document/ver`
/// `LeastVersionFile` names an older build gets the delta to the newest, never a restore of the old build.
fn locate(doc: &Document, dir: &Path, ignore_local: bool) -> (String, Locator) {
    let segment = |v: Option<&serde_json::Value>| v.and_then(|v| v.as_str()).filter(|s| is_segment(s)).map(str::to_owned);
    let build = doc.default_build.clone();
    let mut paths = BTreeMap::new();
    let mut identifiers = BTreeMap::new();
    if !ignore_local {
        let ver = read_json(dir, "ver");
        if let Some(map) = ver.as_ref().and_then(|v| v.get("VersionPath")).and_then(|v| v.as_object()) {
            for (svn, info) in map {
                if is_segment(svn) {
                    paths.insert(svn.clone(), (segment(info.get("key")), segment(info.get("version"))));
                }
            }
        }
        if let Some(map) = read_json(dir, "client2cdn").as_ref().and_then(|v| v.as_object()) {
            for (svn, info) in map {
                if let (true, Some(id)) = (is_segment(svn), segment(info.get("KuroGameIdentifier"))) {
                    identifiers.insert(svn.clone(), id);
                }
            }
        }
    }
    let locator = Locator {
        key: doc.key.clone(),
        identifier: doc.identifier.clone(),
        version: doc.default_version.clone(),
        paths,
        identifiers,
        pinned_versions: doc.versions.clone(),
    };
    (build, locator)
}

pub(super) struct TreePlan {
    pub(super) tree: &'static str,
    /// The CDN's index bytes, sha1-authenticated against the pin.
    index: Vec<u8>,
    sha1: String,
    /// Files document/ must hold: in the CDN index but not in the package index.
    pub(super) need: Vec<Row>,
}

impl TreePlan {
    pub(super) fn rel(&self, name: &str) -> String {
        format!("{STREAMING}/document/{}/{name}", self.tree)
    }
}

pub(super) struct DocPlan {
    pub(super) net: Option<Net>,
    pub(super) locator: Option<Locator>,
    pub(super) trees: Vec<TreePlan>,
    /// Reasons something was not restored (no pin, index drift).
    pub(super) notes: Vec<String>,
}

fn sha1_hex(data: &[u8]) -> String {
    use sha1::{Digest, Sha1};
    hex_encode(&Sha1::digest(data))
}

fn package_rel(tree: &str, name: &str) -> String {
    format!("{STREAMING}/resource/{tree}/{name}")
}

/// The package index, MD5-checked against the official list: the local file, else the official download.
fn package_index(
    net: &Net,
    data: &SourceData,
    entry: &Entry,
    dir: &Path,
    rel: &str,
    already_verified: bool,
    cancel: &AtomicBool,
) -> Result<Vec<u8>> {
    if let Ok((path, Some(meta))) = safe_path_cached(dir, rel, None) {
        if meta.is_file() && meta.len() == entry.size {
            if let Ok(bytes) = fs::read(&path) {
                if bytes.len() as u64 == entry.size && (already_verified || md5_hex(&bytes) == entry.md5) {
                    return Ok(bytes);
                }
            }
        }
    }
    let bytes = net.get(&format!("{}{rel}", data.base_url), cancel)?;
    ensure!(bytes.len() as u64 == entry.size && md5_hex(&bytes) == entry.md5, "the downloaded {rel} does not match the official file list");
    Ok(bytes)
}

/// What `document/` still needs, from the CDN indexes and the package indexes. `net` is the launcher's main CDN
/// (package indexes); the patch CDN gets its own `Net`. Pin drift or a missing pin is a note, not an error.
pub(super) fn inspect(source: &ClientSource, net: &Net, dir: &Path, full: &FileList, cancel: &AtomicBool) -> Result<DocPlan> {
    inspect_with(source, net, dir, full, false, false, cancel)
}

/// Like [`inspect`], but ignores stale local `document/ver` and `document/client2cdn` (used during version
/// upgrades where the previous version's `document/` folder is wiped before the new version's patch is restored).
pub(super) fn inspect_fresh(source: &ClientSource, net: &Net, dir: &Path, full: &FileList, cancel: &AtomicBool) -> Result<DocPlan> {
    inspect_with(source, net, dir, full, false, true, cancel)
}

pub(super) fn inspect_with(
    source: &ClientSource,
    net: &Net,
    dir: &Path,
    full: &FileList,
    pkg_verified: bool,
    ignore_local: bool,
    cancel: &AtomicBool,
) -> Result<DocPlan> {
    let data = &source.data;
    let mut plan = DocPlan { net: None, locator: None, trees: Vec::new(), notes: Vec::new() };
    let Some(doc) = &data.document else { return Ok(plan) };
    let (build, locator) = locate(doc, dir, ignore_local);
    let pin = &doc.builds[&build];
    let patch_net = Net::with_hosts(&[], &doc.cdns)?;

    // Single pass over `full.resource` to find both package index entries.
    let pkg_rels: [String; 2] = [package_rel(TREES[0].0, TREES[0].1), package_rel(TREES[1].0, TREES[1].1)];
    let mut pkg_entries: [Option<&Entry>; 2] = [None, None];
    for e in &full.resource {
        if e.dest == pkg_rels[0] {
            pkg_entries[0] = Some(e);
        } else if e.dest == pkg_rels[1] {
            pkg_entries[1] = Some(e);
        }
        if pkg_entries[0].is_some() && pkg_entries[1].is_some() {
            break;
        }
    }

    // Fetch all 4 indexes (2 CDN + 2 package) concurrently.
    let cdn_urls: [String; 2] = [
        locator.url(&build, TREES[0].0, "index"),
        locator.url(&build, TREES[1].0, "index"),
    ];
    let (cdn_res, pkg_res) = std::thread::scope(|s| {
        let patch_ref = &patch_net;
        let cdn0 = s.spawn(|| {
            patch_ref
                .get(&cdn_urls[0], cancel)
                .with_context(|| format!("downloading the {} document index", TREES[0].0))
        });
        let cdn1 = s.spawn(|| {
            patch_ref
                .get(&cdn_urls[1], cancel)
                .with_context(|| format!("downloading the {} document index", TREES[1].0))
        });
        let pkg0 = s.spawn(|| {
            let entry = pkg_entries[0].with_context(|| format!("{} is not in the official file list", pkg_rels[0]))?;
            package_index(net, data, entry, dir, &pkg_rels[0], pkg_verified, cancel)
        });
        let pkg1 = s.spawn(|| {
            let entry = pkg_entries[1].with_context(|| format!("{} is not in the official file list", pkg_rels[1]))?;
            package_index(net, data, entry, dir, &pkg_rels[1], pkg_verified, cancel)
        });
        (
            [cdn0.join().unwrap(), cdn1.join().unwrap()],
            [pkg0.join().unwrap(), pkg1.join().unwrap()],
        )
    });

    // Validate CDN index pins in deterministic TREES order (`launch`, then `matrix`).
    let mut ready: Vec<(usize, &'static str, Vec<u8>, String, Vec<u8>)> = Vec::with_capacity(2);
    for (idx, (cdn, pkg)) in cdn_res.into_iter().zip(pkg_res).enumerate() {
        let (tree, _) = TREES[idx];
        let pinned = if tree == "matrix" { &pin.matrix_sha1 } else { &pin.launch_sha1 };
        let index = cdn?;
        let actual = sha1_hex(&index);
        if actual != *pinned {
            plan.notes.push(format!("{tree} document index of build {build} changed on the CDN (sha1 {actual}, pinned {pinned}); not restored"));
            continue;
        }
        ready.push((idx, tree, index, pinned.clone(), pkg?));
    }

    // Parse CDN and package indexes in parallel across ready trees.
    let parsed: Vec<Result<TreePlan>> = std::thread::scope(|s| {
        let handles: Vec<_> = ready
            .into_iter()
            .map(|(_, tree, index, pinned, pkg_bytes)| {
                s.spawn(move || -> Result<TreePlan> {
                    let (files, package) = std::thread::scope(|inner| {
                        let pkg_h = inner.spawn(|| {
                            index_table(&pkg_bytes).with_context(|| format!("reading the package {tree} index"))
                        });
                        let cdn_r = index_table(&index).with_context(|| format!("reading the {tree} document index"));
                        (cdn_r, pkg_h.join().unwrap())
                    });
                    let files = files?;
                    let package = package?;
                    let held: HashMap<&str, &Row> = package.iter().map(|r| (r.file.as_str(), r)).collect();
                    let mut seen = HashSet::with_capacity(files.len());
                    let mut need = Vec::new();
                    for mut row in files {
                        ensure!(!row.file.contains('/') && check_rel(&row.file).is_ok(), "unsafe file name in the {tree} document index: {:?}", row.file);
                        ensure!(is_sha1(&row.sha1), "bad sha1 for {} in the {tree} document index", row.file);
                        ensure!(seen.insert(row.file.clone()), "duplicate {} in the {tree} document index", row.file);
                        row.sha1.make_ascii_lowercase();
                        // XModuleUpdateManager:IsInnerResource: the package holds a file iff same name, flag != 1, same sha1.
                        if held.get(row.file.as_str()).is_some_and(|p| p.flag != 1 && p.sha1.eq_ignore_ascii_case(&row.sha1)) {
                            continue;
                        }
                        need.push(row);
                    }
                    Ok(TreePlan { tree, index, sha1: pinned, need })
                })
            })
            .collect();
        handles.into_iter().map(|h| h.join().unwrap()).collect()
    });
    for tree_plan in parsed {
        plan.trees.push(tree_plan?);
    }

    plan.net = Some(patch_net);
    plan.locator = Some(locator);
    Ok(plan)
}

/// Bytes and files needed when `document/` will be restored from scratch (e.g. version upgrade wipes old `document/`).
pub(super) fn estimate_fresh(plan: &DocPlan) -> (u64, usize) {
    let mut total = (0, 0);
    for t in &plan.trees {
        for row in &t.need {
            total.0 += row.size;
            total.1 += 1;
        }
    }
    total
}

/// Bytes and files still missing by size (the planning convention: no hashing).
pub(super) fn estimate(plan: &DocPlan, dir: &Path) -> (u64, usize) {
    let mut total = (0, 0);
    for t in &plan.trees {
        let Ok(tree_dir) = safe_path(dir, &format!("{STREAMING}/document/{}", t.tree)) else {
            for row in &t.need {
                total.0 += row.size;
                total.1 += 1;
            }
            continue;
        };
        for row in &t.need {
            let ok = fs::symlink_metadata(tree_dir.join(&row.file))
                .ok()
                .is_some_and(|m| m.is_file() && !is_link(&m) && m.len() == row.size);
            if !ok {
                total.0 += row.size;
                total.1 += 1;
            }
        }
    }
    total
}

/// True when every needed file is present by size and each tree's index is the pinned one (no hashing of the big
/// files; a same-size wrong file is Verify & Repair's job, like the planning convention).
pub(super) fn is_current(plan: &DocPlan, dir: &Path) -> Result<bool> {
    if estimate(plan, dir).1 > 0 {
        return Ok(false);
    }
    for t in &plan.trees {
        let tree_dir = safe_path(dir, &format!("{STREAMING}/document/{}", t.tree))?;
        if !sha1_matches_at(&tree_dir.join("index"), t.index.len() as u64, &t.sha1)? {
            return Ok(false);
        }
    }
    Ok(true)
}

fn sha1_matches_at(path: &Path, size: u64, sha1: &str) -> Result<bool> {
    let Ok(meta) = fs::symlink_metadata(path) else { return Ok(false) };
    ensure!(meta.is_file() && !is_link(&meta), "refusing non-regular file {}", path.display());
    if meta.len() != size {
        return Ok(false);
    }
    Ok(Hash::Sha1.range(&mut File::open(path)?, 0, size)? == sha1)
}

impl Runner<'_> {
    /// Restores both document trees for the install's build. Resumable; the index of a tree goes in last.
    pub(super) fn document(&mut self, source: &ClientSource, full: &FileList, cached: Option<&DocPlan>) -> Result<()> {
        if source.data.document.is_none() {
            self.outcome.document_notes.push(format!("{}: no in-game document patch is pinned for this region; it was not restored", source.region.label()));
            return Ok(());
        }
        // The diff needs the package indexes the official list ships; the game-managed resource folder is not
        // otherwise repaired, so make sure these two small files are intact.
        let pkg_rels: [String; 2] = [package_rel(TREES[0].0, TREES[0].1), package_rel(TREES[1].0, TREES[1].1)];
        let mut found: [Option<&Entry>; 2] = [None, None];
        for e in &full.resource {
            if e.dest == pkg_rels[0] {
                found[0] = Some(e);
            } else if e.dest == pkg_rels[1] {
                found[1] = Some(e);
            }
            if found[0].is_some() && found[1].is_some() {
                break;
            }
        }
        let entries = vec![
            found[0].with_context(|| format!("{} is not in the official file list", pkg_rels[0]))?,
            found[1].with_context(|| format!("{} is not in the official file list", pkg_rels[1]))?,
        ];
        let repaired_pkg = self.fix(&entries, &source.data.base_url, false)?;
        if repaired_pkg == 0 {
            if let Some(plan) = cached {
                self.outcome.document_notes.extend(plan.notes.iter().cloned());
                return self.restore_plan(plan);
            }
        }
        self.ctx.begin(Phase::FetchingIndex, 0, 0);
        self.tick();
        let plan = inspect_with(source, self.net, self.dir, full, true, false, self.ctx.cancel)?;
        self.outcome.document_notes.extend(plan.notes.iter().cloned());
        self.restore_plan(&plan)
    }

    /// Restores every tree of an inspected plan.
    pub(super) fn restore_plan(&mut self, plan: &DocPlan) -> Result<()> {
        let (Some(net), Some(locator)) = (&plan.net, &plan.locator) else { return Ok(()) };
        for t in &plan.trees {
            self.restore_tree(net, locator, t)?;
        }
        Ok(())
    }

    fn restore_tree(&mut self, net: &Net, locator: &Locator, t: &TreePlan) -> Result<()> {
        let total: u64 = t.need.iter().map(|r| r.size).sum();
        self.ctx.begin(Phase::Verifying, t.need.len(), total);
        let threads = std::thread::available_parallelism().map_or(4, |n| n.get()).clamp(2, WORKERS);
        let tree_dir = safe_path(self.dir, &format!("{STREAMING}/document/{}", t.tree))?;
        let ctx = self.ctx;
        let tree_dir_ref = &tree_dir;
        let verdicts = self.pool_named(
            &t.need,
            threads,
            &|r: &Row| r.file.as_str(),
            &|r: &Row| {
                let good = sha1_matches_at(&tree_dir_ref.join(&r.file), r.size, &r.sha1)?;
                ctx.files_done.fetch_add(1, SeqCst);
                ctx.bytes_done.fetch_add(r.size, SeqCst);
                Ok((r.file.clone(), good))
            },
        )?;
        let stale: HashSet<String> = verdicts.into_iter().filter(|(_, good)| !good).map(|(file, _)| file).collect();
        let mut items: Vec<Item> = t
            .need
            .iter()
            .filter(|r| stale.contains(&r.file))
            .map(|r| Item {
                dest: t.rel(&r.file),
                size: r.size,
                md5: r.sha1.clone(),
                hash: Hash::Sha1,
                chunks: None,
                url: locator.url(&r.svn.to_string(), t.tree, &r.file),
                members: None,
                repair: false,
            })
            .collect();
        items.sort_by_key(|i| std::cmp::Reverse(i.size));
        let fetched = items.len();
        self.download_via(net, items)?;
        self.outcome.document_files += fetched;

        let rel = t.rel("index");
        if !sha1_matches_at(&tree_dir.join("index"), t.index.len() as u64, &t.sha1)? {
            let temp = self.state.join("parts").join(format!("{}.idx", part_name(&rel)));
            fs::write(&temp, &t.index)?;
            install_file(&temp, &safe_path(self.dir, &rel)?)?;
        }
        Ok(())
    }
}
