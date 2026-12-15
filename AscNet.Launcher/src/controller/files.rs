//! "Game files": the client's language (edition), install folder, and the install / verify & repair /
//! update / adopt jobs of `download`, run on the controller's worker/event mechanism.
use super::*;
use ascnet_launcher::download::{Detected, Job, Outcome, Phase, Plan, Progress};
use std::{
    mem::{discriminant, Discriminant},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    time::Instant,
};

pub const REGIONS: [Region; 5] = [Region::En, Region::Tw, Region::Kr, Region::Jp, Region::Cn];
const STATE_DIR: &str = ".ascnet-download";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    Install,
    Repair,
    Update,
    Adopt,
}
impl Kind {
    fn job(self, dir: PathBuf) -> Job {
        match self {
            Kind::Install => Job::Install { dir },
            Kind::Repair => Job::Repair { dir },
            Kind::Update => Job::Update { dir },
            Kind::Adopt => Job::Adopt { dir },
        }
    }
    /// Plain English for launcher.log (the player-facing wording lives in the UI).
    fn log_name(self) -> &'static str {
        match self {
            Kind::Install => "Downloading the game",
            Kind::Repair => "Verifying and repairing the game",
            Kind::Update => "Updating the game",
            Kind::Adopt => "Adopting the existing install",
        }
    }
}

pub(super) enum FolderKind {
    Empty,
    /// Interrupted download: no PGR.exe yet, but the engine's state directory is there.
    Resumable,
    Game {
        detected: Option<Detected>,
        pinned: Option<String>,
    },
    NotEmpty,
    Unreadable(String),
}

enum SelectedFolder {
    Unselected,
    Selected {
        dir: PathBuf,
        kind: FolderKind,
    },
}

#[derive(Clone, Copy)]
enum Action {
    Start(Kind),
    Pause,
    Cancel,
    Busy,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SlotLabel {
    Download,
    Verify,
    Update,
    Adopt,
    Pause,
    Resume,
    Cancel,
    Working,
}
#[derive(Clone, Copy)]
pub struct Slot {
    pub label: SlotLabel,
    action: Action,
    pub enabled: bool,
    pub primary: bool,
}

#[derive(PartialEq)]
enum Stop {
    Pause,
    Cancel,
}

enum JobState {
    Idle,
    Inspecting,
    Running {
        kind: Kind,
        stop: Option<Stop>,
        cancel: Arc<AtomicBool>,
        fraction: (u64, u64),
        transfer: Option<Transfer>,
        last_phase: Option<Discriminant<Phase>>,
    },
    Paused {
        kind: Kind,
        fraction: (u64, u64),
        transfer: Option<Transfer>,
    },
}

pub(super) enum Done {
    Inspected {
        dir: PathBuf,
        detected: Option<Result<Detected>>,
        plan: Option<Result<Plan>>,
        pinned: Option<String>,
    },
    Finished(Outcome),
    Stopped,
}

/// A running job's latest progress, ready to render ("Downloading 32% · 2.1 of 71.5 GB · ~12 min").
#[derive(Clone, Debug, PartialEq)]
pub struct Transfer {
    pub phase: Phase,
    /// 0..=100 from bytes, else from files; `None` while neither total is known.
    pub percent: Option<u32>,
    pub bytes: Option<(String, String)>,
    pub eta_minutes: Option<u64>,
    pub files: Option<(usize, usize)>,
    pub current: Option<String>,
}

pub(super) struct Files {
    pub region: Region,
    folder: SelectedFolder,
    plan: Vec<Text>,
    job: JobState,
}
impl Files {
    pub fn new(region: Region) -> Self {
        Self {
            region,
            folder: SelectedFolder::Unselected,
            plan: Vec::new(),
            job: JobState::Idle,
        }
    }
    fn dir(&self) -> Option<&Path> {
        match &self.folder {
            SelectedFolder::Selected { dir, .. } => Some(dir),
            SelectedFolder::Unselected => None,
        }
    }
    /// A detected edition wins over the picker: verifying a TW install against EN files would "repair" it into EN.
    fn effective_region(&self) -> Region {
        match &self.folder {
            SelectedFolder::Selected { kind: FolderKind::Game { detected: Some(d), .. }, .. } => {
                d.region.unwrap_or(self.region)
            }
            _ => self.region,
        }
    }
    fn locked_region(&self) -> bool {
        matches!(
            &self.folder,
            SelectedFolder::Selected { kind: FolderKind::Game { detected: Some(d), .. }, .. }
                if d.region.is_some()
        )
    }
    pub fn working(&self) -> bool {
        matches!(self.job, JobState::Inspecting | JobState::Running { .. })
    }
    /// Determinate fill for a running or paused job; `None` = busy marquee.
    pub fn fraction_value(&self) -> Option<f32> {
        match self.job {
            JobState::Running { fraction: (done, total), .. }
            | JobState::Paused { fraction: (done, total), .. }
                if total > 0 =>
            {
                Some((done as f64 / total as f64).min(1.0) as f32)
            }
            _ => None,
        }
    }
}

fn classify(dir: &Path) -> FolderKind {
    if crate::steam::valid_game_directory(dir) {
        return FolderKind::Game { detected: None, pinned: None };
    }
    if dir.join(STATE_DIR).is_dir() {
        return FolderKind::Resumable;
    }
    match fs::read_dir(dir).map(|mut entries| entries.next().is_none()) {
        Ok(true) => FolderKind::Empty,
        Ok(false) => FolderKind::NotEmpty,
        Err(e) => FolderKind::Unreadable(e.to_string()),
    }
}

/// Bytes held by the launcher's partial-download state (links are counted, never followed).
fn partial_size(dir: &Path) -> u64 {
    fn walk(path: &Path) -> u64 {
        let Ok(entries) = fs::read_dir(path) else { return 0 };
        entries
            .flatten()
            .map(|e| match e.metadata() {
                Ok(m) if m.is_dir() => walk(&e.path()),
                Ok(m) => m.len(),
                Err(_) => 0,
            })
            .sum()
    }
    walk(&dir.join(STATE_DIR))
}

/// Deletes the launcher's own `.ascnet-download` folder (job marker and parts). Finished files are installed
/// straight to their final path by the download, so nothing else in `dir` belongs to a partial download.
fn discard_partial(dir: &Path) -> Result<()> {
    let state = dir.join(STATE_DIR);
    match fs::symlink_metadata(&state) {
        Ok(m) => anyhow::ensure!(m.is_dir(), "refusing to delete {}: not a folder", state.display()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(e.into()),
    }
    fs::remove_dir_all(&state).with_context(|| format!("deleting {} (is a file in use?)", state.display()))
}

const GIB: f64 = 1024.0 * 1024.0 * 1024.0;
const MIB: f64 = 1024.0 * 1024.0;

pub(super) fn fmt_bytes(bytes: u64) -> String {
    let b = bytes as f64;
    if b >= GIB {
        format!("{:.1} GB", b / GIB)
    } else {
        format!("{:.0} MB", b / MIB)
    }
}

/// "2.1" and "71.5 GB": both in the total's unit, so "2.1 of 71.5 GB" reads naturally.
fn fmt_pair(done: u64, total: u64) -> (String, String) {
    if total as f64 >= GIB {
        (format!("{:.1}", done as f64 / GIB), format!("{:.1} GB", total as f64 / GIB))
    } else {
        (format!("{:.0}", done as f64 / MIB), format!("{:.0} MB", total as f64 / MIB))
    }
}

fn eta_minutes(done: u64, total: u64, bytes_per_second: u64) -> Option<u64> {
    (bytes_per_second > 0 && total > done).then(|| (total - done).div_ceil(bytes_per_second).div_ceil(60).max(1))
}

fn plan_text(plan: &Plan) -> Vec<Text> {
    let mut lines = vec![Text::FilesPlan {
        download: fmt_bytes(plan.download_bytes),
        files: plan.files,
        needs: fmt_bytes(plan.required_free_bytes),
        free: fmt_bytes(plan.free_bytes),
        removed: plan.delete,
    }];
    if let Some(note) = &plan.note {
        lines.push(Text::FilesNote(note.clone()));
    }
    lines
}

pub(super) fn metadata_path() -> Result<PathBuf> {
    Ok(ascnet_launcher::local::resource_dir()?.join("supported-client.json"))
}

fn full_name(region: Region) -> &'static str {
    match region {
        Region::En => "English (Global)",
        Region::Tw => "繁體中文 (Taiwan)",
        Region::Kr => "한국어 (Korea)",
        Region::Jp => "日本語 (Japan)",
        Region::Cn => "简体中文 (China)",
    }
}

impl Controller {
    pub(super) fn files_view(&self) -> FilesView {
        let f = &self.files;
        let running = matches!(f.job, JobState::Running { .. });
        let stopping = matches!(f.job, JobState::Running { stop: Some(_), .. });
        let busy = self.busy.is_some();
        let info = if stopping {
            Text::FilesStopping
        } else {
            match &f.folder {
                SelectedFolder::Unselected => Text::FilesChoose,
                SelectedFolder::Selected { kind, .. } => match kind {
                    FolderKind::NotEmpty => Text::FilesNotEmpty,
                    FolderKind::Unreadable(e) => Text::FilesUnreadable(e.clone()),
                    FolderKind::Empty => Text::FilesEmptyFolder(f.region),
                    FolderKind::Resumable => Text::FilesResumable,
                    FolderKind::Game { detected: None, .. } => Text::FilesInspecting,
                    FolderKind::Game { detected: Some(d), .. } => Text::FilesGame {
                        region: d.region,
                        version: d.version.clone(),
                        steam: d.steam,
                        patched: d.launcher_patched,
                        assumed: f.region,
                    },
                },
            }
        };
        FilesView {
            tiles_enabled: !busy && !f.locked_region(),
            folder: f.dir().map(|p| p.display().to_string()).unwrap_or_default(),
            can_choose: !busy,
            info,
            plan: if running { Vec::new() } else { f.plan.clone() },
            slots: self.files_slots(),
            transfer: match &f.job {
                JobState::Running { transfer, .. } | JobState::Paused { transfer, .. } => transfer.clone(),
                JobState::Idle | JobState::Inspecting => None,
            },
            working_label: match &f.job {
                JobState::Running { kind, transfer: None, .. } => Some(Text::FilesRunning(*kind)),
                JobState::Inspecting => Some(Text::FilesInspecting),
                _ => None,
            },
            fraction: f.fraction_value(),
            paused: matches!(f.job, JobState::Paused { .. }) && !busy,
        }
    }

    fn files_slots(&self) -> Vec<Slot> {
        let s = &self.files;
        let slot = |label, action, enabled, primary| Slot { label, action, enabled, primary };
        let selected = self.settings.selected_game.as_deref();
        if self.busy.is_some() {
            match &s.job {
                JobState::Running { stop, .. } => vec![
                    slot(SlotLabel::Pause, Action::Pause, stop.is_none(), false),
                    slot(SlotLabel::Cancel, Action::Cancel, stop.is_none(), false),
                ],
                _ => vec![slot(SlotLabel::Working, Action::Busy, false, false)],
            }
        } else if let JobState::Paused { kind, .. } = s.job {
            vec![slot(SlotLabel::Resume, Action::Start(kind), true, true), slot(SlotLabel::Cancel, Action::Cancel, true, false)]
        } else {
            match &s.folder {
                SelectedFolder::Selected { kind: FolderKind::Empty | FolderKind::Resumable, .. } => {
                    vec![slot(SlotLabel::Download, Action::Start(Kind::Install), true, true)]
                }
                SelectedFolder::Selected { dir, kind: FolderKind::Game { detected, pinned } } => {
                    let older = match (detected.as_ref().and_then(|d| d.version.as_deref()), pinned.as_deref()) {
                        (Some(have), Some(want)) => {
                            package::compare_versions(have, want).is_ok_and(|o| o == std::cmp::Ordering::Less)
                        }
                        _ => false,
                    };
                    let new_to_launcher = Some(dir.as_path()) != selected;
                    let ready = detected.is_some();
                    vec![
                        slot(SlotLabel::Verify, Action::Start(Kind::Repair), ready, ready && !older && !new_to_launcher),
                        slot(SlotLabel::Update, Action::Start(Kind::Update), ready && older, ready && older),
                        slot(SlotLabel::Adopt, Action::Start(Kind::Adopt), ready && new_to_launcher, ready && new_to_launcher && !older),
                    ]
                }
                _ => vec![slot(SlotLabel::Download, Action::Busy, false, false)],
            }
        }
    }

    pub(super) fn files_opened(&mut self) {
        // Offer the folder the player already selected so Verify / Update act on it directly.
        if matches!(self.files.folder, SelectedFolder::Unselected) {
            if let Some(game) = self.settings.selected_game.clone() {
                self.files_set_folder(game);
            }
        }
    }

    /// The install-folder picker returned (`None` = cancelled).
    pub fn files_folder_picked(&mut self, path: Option<PathBuf>) {
        if let (Some(path), None) = (path, &self.dialog) {
            if self.busy.is_none() {
                self.files_set_folder(path);
            }
        }
    }

    pub(super) fn files_set_folder(&mut self, dir: PathBuf) {
        let kind = classify(&dir);
        let should_inspect = matches!(kind, FolderKind::Empty | FolderKind::Resumable | FolderKind::Game { .. });
        let f = &mut self.files;
        f.folder = SelectedFolder::Selected { dir, kind };
        f.plan.clear();
        f.job = JobState::Idle;
        if should_inspect {
            self.files_inspect();
        }
    }

    pub fn files_set_region(&mut self, region: Region) {
        if self.dialog.is_some() || self.busy.is_some() || self.files.locked_region() || self.files.region == region {
            return;
        }
        self.files.region = region;
        self.settings.region = Some(region);
        self.save();
        self.files.plan.clear();
        self.files.job = JobState::Idle;
        if matches!(
            self.files.folder,
            SelectedFolder::Selected { kind: FolderKind::Empty | FolderKind::Resumable, .. }
        ) {
            self.files_inspect();
        }
    }

    /// One of the action buttons, by its position in `FilesView::slots`.
    pub fn files_action(&mut self, index: usize) {
        if self.dialog.is_some() {
            return;
        }
        let Some(slot) = self.files_slots().get(index).copied().filter(|s| s.enabled) else { return };
        match slot.action {
            Action::Start(kind) => {
                if kind != Kind::Install && !matches!(self.files.job, JobState::Paused { .. }) {
                    if self.game_closed() {
                        self.dialog = Some(Dialog::ConfirmVerify(kind));
                    }
                } else {
                    self.files_start_job(kind);
                }
            }
            Action::Pause => {
                if let JobState::Running { stop, cancel, .. } = &mut self.files.job {
                    *stop = Some(Stop::Pause);
                    cancel.store(true, Ordering::SeqCst);
                }
            }
            // The download keeps going (or stays paused) until the player confirms.
            Action::Cancel => {
                if let Some(dir) = self.files.dir().map(Path::to_path_buf) {
                    let events = self.tx.clone();
                    thread::spawn(move || {
                        let size = partial_size(&dir);
                        let _ = events.send(Event::PartialSize { dir, size });
                    });
                } else {
                    self.dialog = Some(Dialog::ConfirmCancel(fmt_bytes(0)));
                }
            }
            Action::Busy => {}
        }
    }

    /// The player confirmed "delete the download": a running worker is stopped first (the delete happens when it
    /// reports back, so nothing is removed under its feet); a paused job is deleted now.
    pub(super) fn files_confirm_cancel(&mut self) {
        match &mut self.files.job {
            JobState::Running { stop, cancel, .. } => {
                *stop = Some(Stop::Cancel);
                cancel.store(true, Ordering::SeqCst);
            }
            JobState::Paused { .. } => self.files_discard(),
            JobState::Idle | JobState::Inspecting => {}
        }
    }

    pub(super) fn files_partial_size(&mut self, dir: PathBuf, size: u64) {
        if self.dialog.is_none() && self.files.dir() == Some(dir.as_path()) {
            self.dialog = Some(Dialog::ConfirmCancel(fmt_bytes(size)));
        }
    }

    /// Deletes the partial download off the UI thread; if that fails the job stays paused (resumable) and the player is told.
    fn files_discard(&mut self) {
        let Some(dir) = self.files.dir().map(Path::to_path_buf) else { return };
        let events = self.tx.clone();
        thread::spawn(move || {
            let result = discard_partial(&dir).map(|()| classify(&dir));
            let _ = events.send(Event::FilesDiscarded { dir, result });
        });
    }

    pub(super) fn files_discarded(&mut self, dir: PathBuf, result: Result<FolderKind>) {
        if self.files.dir() != Some(dir.as_path()) {
            return;
        }
        match result {
            Ok(kind) => {
                let f = &mut self.files;
                f.job = JobState::Idle;
                f.folder = SelectedFolder::Selected { dir, kind };
                self.log(Text::FilesCancelled);
                self.files_inspect();
            }
            Err(e) => {
                self.log(Text::FilesPaused);
                self.problem(Problem::CancelFailed, &e);
            }
        }
    }

    /// Detects the install and prices the job it would need; all network work stays off the UI thread.
    fn files_inspect(&mut self) {
        let SelectedFolder::Selected { dir, kind } = &self.files.folder else { return };
        if self.busy.is_some() {
            return;
        }
        let dir = dir.clone();
        let game = matches!(kind, FolderKind::Game { .. });
        let (generation, events) = self.begin(Busy::FilesInspect);
        self.files.job = JobState::Inspecting;
        let region = self.files.region;
        thread::spawn(move || {
            let result = (|| {
                let meta = metadata_path()?;
                let detected = game.then(|| download::detect(&dir));
                if let Some(detected) = &detected {
                    let _ = local::launcher_log(&match detected {
                        Ok(d) => format!("Client inspect: dir={} region={:?} version={:?}", dir.display(), d.region.map(full_name), d.version),
                        Err(e) => format!("Client inspect: dir={} region detection failed: {e:#}", dir.display()),
                    });
                }
                let region = detected.as_ref().and_then(|d| d.as_ref().ok()).and_then(|d| d.region).unwrap_or(region);
                let source = download::sources(&meta)?
                    .into_iter()
                    .find(|s| s.region() == region)
                    .with_context(|| format!("no pinned client for {}", full_name(region)))?;
                let pinned = Some(source.version().to_owned());
                let job = match detected.as_ref().and_then(|d| d.as_ref().ok()) {
                    None => Some(Job::Install { dir: dir.clone() }).filter(|_| !game),
                    Some(d) => d
                        .version
                        .as_deref()
                        .filter(|v| package::compare_versions(v, source.version()).is_ok_and(|o| o == std::cmp::Ordering::Less))
                        .map(|_| Job::Update { dir: dir.clone() }),
                };
                let plan = job.map(|job| download::plan(&source, job));
                Ok(WorkResult::Client(Done::Inspected { dir, detected, plan, pinned }))
            })();
            let _ = events.send(Event::Work(Work { generation, result }));
        });
    }

    pub(super) fn files_start_job(&mut self, kind: Kind) {
        let Some(dir) = self.files.dir().map(Path::to_path_buf) else { return };
        if !self.game_closed() || self.busy.is_some() || self.service.is_running() {
            return;
        }
        let region = self.files.effective_region();
        let cancel = Arc::new(AtomicBool::new(false));
        let (generation, events) = self.begin(Busy::Files(kind));
        self.files.job = JobState::Running {
            kind,
            stop: None,
            cancel: cancel.clone(),
            fraction: (0, 0),
            transfer: None,
            last_phase: None,
        };
        self.log(Text::FilesStarted(kind, region));
        thread::spawn(move || {
            let action = format!("Client {}", kind.log_name());
            let _ = local::launcher_log(&format!("{action}: dir={} region={}", dir.display(), full_name(region)));
            let result = (|| {
                let source = download::sources(&metadata_path()?)?
                    .into_iter()
                    .find(|s| s.region() == region)
                    .with_context(|| format!("no pinned client for {}", full_name(region)))?;
                let plan = download::plan(&source, kind.job(dir))?;
                let mut last = (Instant::now(), None);
                download::run(plan, &cancel, &mut |p: Progress| {
                    // Phase changes always go through; steady progress at most ~4 times a second.
                    let phase = discriminant(&p.phase);
                    if last.1 != Some(phase) || last.0.elapsed() >= Duration::from_millis(250) {
                        last = (Instant::now(), Some(phase));
                        let _ = events.send(Event::Download(p));
                    }
                })
            })();
            let result = match result {
                Ok(outcome) => Ok(WorkResult::Client(Done::Finished(outcome))),
                Err(e) if cancel.load(Ordering::SeqCst) || e.downcast_ref::<download::Cancelled>().is_some() => {
                    Ok(WorkResult::Client(Done::Stopped))
                }
                Err(e) => Err(e),
            };
            let _ = local::launcher_log(&match &result {
                Ok(WorkResult::Client(Done::Stopped)) => format!("{action}: stopped"),
                Ok(_) => format!("{action}: ok"),
                Err(e) => format!("{action}: failed: {e:#}"),
            });
            let _ = events.send(Event::Work(Work { generation, result }));
        });
    }

    pub(super) fn files_progress(&mut self, p: Progress) {
        let JobState::Running { fraction, transfer, last_phase, .. } = &mut self.files.job else {
            return;
        };
        let (done, total) = if p.bytes_total > 0 {
            (p.bytes_done, p.bytes_total)
        } else {
            (p.files_done as u64, p.files_total as u64)
        };
        *fraction = (done, total);
        *transfer = Some(Transfer {
            phase: p.phase,
            percent: (total > 0).then(|| (done.min(total) * 100 / total) as u32),
            bytes: (p.bytes_total > 0).then(|| fmt_pair(p.bytes_done, p.bytes_total)),
            eta_minutes: if p.bytes_total > 0 { eta_minutes(p.bytes_done, p.bytes_total, p.bytes_per_second) } else { None },
            files: (p.files_total > 0).then_some((p.files_done, p.files_total)),
            current: p.current,
        });
        if *last_phase != Some(discriminant(&p.phase)) {
            *last_phase = Some(discriminant(&p.phase));
            self.log(Text::FilesPhase(p.phase));
        }
    }

    /// Handles every worker result while this view has work in flight (success, stop, or error).
    pub(super) fn files_finish(&mut self, work: Work) {
        if work.generation != self.generation {
            return;
        }
        self.busy = None;
        let prev = std::mem::replace(&mut self.files.job, JobState::Idle);
        match work.result {
            Ok(WorkResult::Client(Done::Inspected { dir, detected, plan, pinned })) => {
                if let SelectedFolder::Selected { dir: current_dir, kind } = &mut self.files.folder {
                    if current_dir == &dir {
                        let mut inspect_error = None;
                        let is_game = if let FolderKind::Game { detected: slot_detected, pinned: slot_pinned } = kind {
                            *slot_pinned = pinned;
                            match detected {
                                Some(Ok(d)) => {
                                    if let Some(region) = d.region {
                                        self.files.region = region;
                                    }
                                    *slot_detected = Some(d);
                                }
                                Some(Err(e)) => {
                                    inspect_error = Some(Text::FilesInspectFailed(format!("{e:#}")));
                                    // Detection failed: still allow verify against the picked language.
                                    *slot_detected = Some(Detected { region: None, version: None, steam: false, launcher_patched: false });
                                }
                                None => {
                                    *slot_detected = Some(Detected { region: None, version: None, steam: false, launcher_patched: false });
                                }
                            }
                            true
                        } else {
                            false
                        };
                        self.files.plan = match plan {
                            Some(Ok(plan)) => plan_text(&plan),
                            Some(Err(e)) => vec![Text::FilesPlanError(format!("{e:#}"))],
                            None => inspect_error.into_iter().collect(),
                        };
                        let region = self.files.region;
                        if is_game && self.settings.region != Some(region) {
                            self.settings.region = Some(region);
                            self.save();
                        }
                    }
                }
            }
            Ok(WorkResult::Client(Done::Finished(outcome))) => {
                let _ = local::launcher_log(&format!(
                    "Game files ready: {} repaired, {} downloaded, {} removed, {} patch files restored{}{}",
                    outcome.repaired,
                    fmt_bytes(outcome.downloaded_bytes),
                    outcome.deleted,
                    outcome.document_files,
                    if outcome.skipped_variants.is_empty() { String::new() } else { format!(" (left as is: {})", outcome.skipped_variants.join(", ")) },
                    outcome.document_notes.iter().map(|n| format!("\n{n}")).collect::<String>(),
                ));
                self.log(Text::FilesDone {
                    repaired: outcome.repaired,
                    downloaded: fmt_bytes(outcome.downloaded_bytes),
                    removed: outcome.deleted,
                    patch_files: outcome.document_files,
                });
                let Some(dir) = self.files.dir().map(Path::to_path_buf).filter(|d| crate::steam::valid_game_directory(d)) else {
                    return;
                };
                self.set_selected_game(Some(dir));
                self.settings.region = Some(self.files.region);
                self.patch = None;
                self.generation += 1;
                self.save();
                if self.screen == Screen::Files {
                    self.screen = Screen::Home;
                }
                // Hand over to the normal flow: re-inspect the build/patch, then SETUP -> patch install -> PLAY.
                self.start_refresh(true, false);
                self.log(Text::NextSetup);
            }
            Ok(WorkResult::Client(Done::Stopped)) => {
                if let JobState::Running { kind, stop, fraction, transfer, .. } = prev {
                    self.files.job = JobState::Paused { kind, fraction, transfer };
                    if stop == Some(Stop::Pause) {
                        self.log(Text::FilesPaused);
                    } else {
                        self.files_discard();
                    }
                }
            }
            Ok(_) => {}
            Err(e) => {
                // A failed run is resumable: offer RESUME rather than losing the job.
                let kind = if let JobState::Running { kind, fraction, transfer, .. } = prev {
                    self.files.job = JobState::Paused { kind, fraction, transfer };
                    kind
                } else {
                    Kind::Install
                };
                self.log(Text::FilesFailed);
                self.problem(Problem::Files(kind), &e);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn byte_pairs_share_the_total_unit() {
        let gib = 1024u64 * 1024 * 1024;
        assert_eq!(fmt_pair(gib * 21 / 10, gib * 715 / 10), ("2.1".to_owned(), "71.5 GB".to_owned()));
        assert_eq!(fmt_pair(5 * 1024 * 1024, 300 * 1024 * 1024), ("5".to_owned(), "300 MB".to_owned()));
    }

    #[test]
    fn eta_rounds_up_to_whole_minutes() {
        assert_eq!(eta_minutes(0, 100, 0), None);
        assert_eq!(eta_minutes(100, 100, 5), None);
        assert_eq!(eta_minutes(0, 1000, 100), Some(1));
        assert_eq!(eta_minutes(0, 60 * 100 * 12, 100), Some(12));
        assert_eq!(eta_minutes(0, 60 * 100 * 12 + 1, 100), Some(13));
    }

    #[test]
    fn folders_classify_by_content() {
        let dir = std::env::temp_dir().join(format!("ascnet-files-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        assert!(matches!(classify(&dir), FolderKind::Empty));
        fs::create_dir(dir.join(STATE_DIR)).unwrap();
        assert!(matches!(classify(&dir), FolderKind::Resumable));
        fs::remove_dir(dir.join(STATE_DIR)).unwrap();
        fs::write(dir.join("other.txt"), b"x").unwrap();
        assert!(matches!(classify(&dir), FolderKind::NotEmpty));
        fs::write(dir.join("PGR.exe"), b"x").unwrap();
        assert!(matches!(classify(&dir), FolderKind::Game { .. }));
        fs::remove_dir_all(&dir).unwrap();
    }

    fn controller(dir: &Path) -> Controller {
        let (tx, rx) = mpsc::channel();
        let mut c = Controller {
            config: DistributorConfig { repository_url: String::new(), branch: String::new() },
            settings: Settings::default(),
            selected_game_canonical: None,
            build: None,
            package: None,
            patch: None,
            service: ServiceState::Stopped,
            update_check: UpdateCheck::Unchecked,
            official_build: None,
            busy: None,
            generation: 0,
            startup_launcher_pending: false,
            startup_refresh_pending: false,
            pending_auto_prepare: false,
            tx: EventTx::new(tx),
            rx,
            bgm: BgmState::Muted,
            music_path: PathBuf::new(),
            game_running: false,
            game_watch_stop: None,
            log: Default::default(),
            files: Files::new(Region::En),
            installed_version: None,
            patch_sync: None,
            screen: Screen::Files,
            dialog: None,
            mods: Vec::new(),
            mods_status: None,
            quit: false,
            #[cfg(target_os = "macos")]
            mac: super::mac::Mac::inspect(),
        };
        c.files.folder = SelectedFolder::Selected { dir: dir.to_path_buf(), kind: FolderKind::Resumable };
        c
    }

    /// A folder with a half-done download and an unrelated file next to it.
    fn partial_folder(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("ascnet-cancel-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join(STATE_DIR).join("parts")).unwrap();
        fs::write(dir.join(STATE_DIR).join("job.json"), b"{}").unwrap();
        fs::write(dir.join(STATE_DIR).join("parts").join("a.part"), vec![0u8; 4096]).unwrap();
        fs::write(dir.join("keep.txt"), b"mine").unwrap();
        dir
    }

    fn click(c: &mut Controller, label: SlotLabel) {
        let index = c.files_slots().iter().position(|s| s.label == label).unwrap();
        c.files_action(index);
    }

    fn running(c: &mut Controller) -> Arc<AtomicBool> {
        let cancel = Arc::new(AtomicBool::new(false));
        c.busy = Some(Busy::Files(Kind::Install));
        c.files.job = JobState::Running {
            kind: Kind::Install,
            stop: None,
            cancel: cancel.clone(),
            fraction: (0, 0),
            transfer: None,
            last_phase: None,
        };
        cancel
    }

    fn stopped(c: &mut Controller) {
        let generation = c.generation;
        c.files_finish(Work { generation, result: Ok(WorkResult::Client(Done::Stopped)) });
    }

    fn pump_until(c: &mut Controller, pred: impl Fn(&Controller) -> bool) {
        let deadline = Instant::now() + Duration::from_secs(5);
        while !pred(c) {
            assert!(Instant::now() < deadline, "timed out waiting for async files event");
            if !c.pump() {
                thread::sleep(Duration::from_millis(5));
            }
        }
    }

    #[test]
    fn cancel_confirmed_stops_the_worker_then_deletes_only_the_state() {
        let dir = partial_folder("confirm");
        let mut c = controller(&dir);
        let cancel = running(&mut c);
        click(&mut c, SlotLabel::Cancel);
        pump_until(&mut c, |c| matches!(&c.dialog, Some(Dialog::ConfirmCancel(size)) if size == "0 MB"));
        c.answer(true);
        assert!(cancel.load(Ordering::SeqCst));
        assert!(dir.join(STATE_DIR).exists(), "nothing is deleted before the worker has stopped");
        stopped(&mut c);
        pump_until(&mut c, |c| !matches!(c.files.job, JobState::Paused { .. }));
        assert!(!dir.join(STATE_DIR).exists());
        assert_eq!(fs::read(dir.join("keep.txt")).unwrap(), b"mine");
        assert!(c.dialog.is_none());
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn cancel_declined_keeps_the_download_running() {
        let dir = partial_folder("decline");
        let mut c = controller(&dir);
        let cancel = running(&mut c);
        click(&mut c, SlotLabel::Cancel);
        pump_until(&mut c, |c| matches!(c.dialog, Some(Dialog::ConfirmCancel(_))));
        c.answer(false);
        assert!(!cancel.load(Ordering::SeqCst));
        assert!(matches!(c.files.job, JobState::Running { stop: None, .. }) && c.dialog.is_none());
        assert!(dir.join(STATE_DIR).exists());
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn pause_keeps_the_state_and_stays_resumable() {
        let dir = partial_folder("pause");
        let mut c = controller(&dir);
        running(&mut c);
        click(&mut c, SlotLabel::Pause);
        assert!(c.dialog.is_none());
        stopped(&mut c);
        assert!(matches!(c.files.job, JobState::Paused { kind: Kind::Install, .. }));
        assert!(dir.join(STATE_DIR).join("job.json").exists());
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn cancel_while_paused_deletes() {
        let dir = partial_folder("paused");
        let mut c = controller(&dir);
        c.files.job = JobState::Paused { kind: Kind::Install, fraction: (0, 0), transfer: None };
        click(&mut c, SlotLabel::Cancel);
        pump_until(&mut c, |c| matches!(c.dialog, Some(Dialog::ConfirmCancel(_))));
        assert!(dir.join(STATE_DIR).exists());
        c.answer(true);
        pump_until(&mut c, |c| !matches!(c.files.job, JobState::Paused { .. }));
        assert!(!dir.join(STATE_DIR).exists());
        assert!(dir.join("keep.txt").exists());
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn failed_delete_reports_and_stays_resumable() {
        let dir = partial_folder("fail");
        let mut c = controller(&dir);
        c.files.job = JobState::Paused { kind: Kind::Install, fraction: (0, 0), transfer: None };
        // A file where the folder should be makes the delete refuse.
        fs::remove_dir_all(dir.join(STATE_DIR)).unwrap();
        fs::write(dir.join(STATE_DIR), b"x").unwrap();
        click(&mut c, SlotLabel::Cancel);
        pump_until(&mut c, |c| matches!(c.dialog, Some(Dialog::ConfirmCancel(_))));
        c.answer(true);
        pump_until(&mut c, |c| matches!(c.dialog, Some(Dialog::Problem(Problem::CancelFailed, _))));
        assert!(matches!(c.files.job, JobState::Paused { kind: Kind::Install, .. }));
        assert!(dir.join(STATE_DIR).exists());
        fs::remove_dir_all(&dir).unwrap();
    }
}
