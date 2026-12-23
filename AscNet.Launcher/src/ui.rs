//! Slint front end: renders `controller::View` into the `S` global, forwards user intent, and owns the
//! window, the background video, the renderer choice and the native pickers.
use crate::controller::{self as c, Controller};
use anyhow::Result;
use ascnet_launcher::{
    download::{Phase, Region},
    install, local,
    media::Video,
    updater,
};
use slint::{winit_030::WinitWindowAccessor, ComponentHandle, Image, Model, ModelRc, Timer, TimerMode, VecModel, Weak};
use std::{
    cell::RefCell,
    env,
    path::PathBuf,
    rc::Rc,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    time::Duration,
};

slint::include_modules!();

/// Checks window minimized state so background video pauses while minimized (no controller work).
const MINIMIZE_POLL: Duration = Duration::from_millis(500);
/// Set when a previous run could not start the GPU renderer.
const RENDERER_ENV: &str = "ASCNET_RENDERER";

type Shared = Rc<RefCell<Controller>>;

thread_local! {
    static UI_PUMP: RefCell<Option<(Weak<App>, Shared)>> = const { RefCell::new(None) };
    static VIDEO_UNAVAILABLE: RefCell<Option<(Weak<App>, Shared)>> = const { RefCell::new(None) };
}

// ----- startup ------------------------------------------------------------------------------

pub fn run() -> Result<()> {
    let _singleton = single_instance()?;
    let exe_dir = local::resource_dir()?;
    let controller: Shared = Rc::new(RefCell::new(Controller::new(&exe_dir)?));

    // Wine has no usable GPU path for femtovg; everywhere else try the GPU renderer first.
    let renderer = env::var(RENDERER_ENV).unwrap_or_else(|_| if install::running_under_wine() { "software" } else { "femtovg" }.to_owned());
    slint::BackendSelector::new()
        .backend_name("winit".into())
        .renderer_name(renderer.clone())
        .select()
        .map_err(|e| anyhow::anyhow!("selecting the {renderer} renderer: {e}"))?;
    let app = App::new()?;
    if let Err(error) = app.show() {
        if renderer != "software" {
            // The GPU renderer could not start (old driver, remote desktop, ...). The platform is
            // chosen once per process, so run again with the software renderer.
            let _ = local::launcher_log(&format!("{renderer} renderer unavailable ({error}); restarting with the software renderer"));
            drop(app);
            drop(controller);
            drop(_singleton);
            std::process::Command::new(env::current_exe()?).args(env::args_os().skip(1)).env(RENDERER_ENV, "software").spawn()?;
            return Ok(());
        }
        return Err(error.into());
    }
    let _ = local::launcher_log(&format!("Launcher window shown ({renderer} renderer)"));

    let weak = app.as_weak();
    let art = start_background(&app, &exe_dir, &controller);
    bind(&app, &controller);

    // Event-driven UI wakeup: worker threads coalesce into at most one queued event-loop pump.
    // Never hold a RefCell borrow across pump()/render() so nested Win32 modal loops cannot panic.
    let (pump_weak, pump_controller) = (weak.clone(), controller.clone());
    UI_PUMP.with(|slot| {
        *slot.borrow_mut() = Some((pump_weak, pump_controller));
    });
    let wake_pending = Arc::new(AtomicBool::new(false));
    let wake_weak = weak.clone();
    controller.borrow().set_wake(Arc::new(move || {
        if wake_pending.swap(true, Ordering::AcqRel) {
            return;
        }
        let pending = wake_pending.clone();
        if wake_weak
            .upgrade_in_event_loop(move |_app| {
                let target = UI_PUMP.with(|slot| slot.borrow().clone());
                let mut busy = false;
                if let Some((ref w, ref c)) = target {
                    let mut changed = false;
                    match c.try_borrow_mut() {
                        Ok(mut ctrl) => changed = ctrl.pump(),
                        Err(_) => busy = true,
                    }
                    if changed {
                        render(w, c);
                    }
                }
                pending.store(false, Ordering::Release);
                // Drain any event that arrived while wake_pending was set (or if controller was briefly busy).
                if let Some((ref w, ref c)) = target {
                    let mut changed = false;
                    if let Ok(mut ctrl) = c.try_borrow_mut() {
                        changed = ctrl.pump();
                    }
                    if changed {
                        render(w, c);
                    }
                }
                let _ = busy;
            })
            .is_err()
        {
            wake_pending.store(false, Ordering::Release);
        }
    }));

    // Screenshot aid for headless smoke runs (synthetic mouse input does not reach Wine on macOS).
    match env::var("ASCNET_UI_START").as_deref() {
        Ok("settings") => controller.borrow_mut().open_settings(),
        Ok("files") => controller.borrow_mut().open_files(),
        Ok("setup") => controller.borrow_mut().request_setup(),
        #[cfg(target_os = "macos")]
        Ok("crossover") => controller.borrow_mut().show_crossover_prompt(),
        _ => {}
    }

    updater::acknowledge_startup()?;
    controller.borrow_mut().start();
    render(&weak, &controller);

    let min_weak = weak.clone();
    let mut minimized = false;
    let timer = Timer::default();
    if art.is_some() {
        timer.start(TimerMode::Repeated, MINIMIZE_POLL, move || {
            if let Some(app) = min_weak.upgrade() {
                let now = app.window().is_minimized();
                if now != minimized {
                    minimized = now;
                    if let Some(video) = &art {
                        video.set_paused(now);
                    }
                }
            }
        });
    }

    slint::run_event_loop()?;
    drop(timer);
    UI_PUMP.with(|slot| *slot.borrow_mut() = None);
    VIDEO_UNAVAILABLE.with(|slot| *slot.borrow_mut() = None);
    Ok(())
}

/// Shows the still image at once, then opens and decodes the background video off the UI thread.
fn start_background(app: &App, exe_dir: &std::path::Path, controller: &Shared) -> Option<Video> {
    let s = app.global::<S>();
    if let Ok(still) = Image::load_from_path(&exe_dir.join("background.bmp")) {
        s.set_art(still);
    }
    let weak = app.as_weak();
    // At most one frame waits in the event loop; a slow UI thread skips YUV->RGBA instead of queueing.
    let pending = Arc::new(AtomicBool::new(false));
    let pending_cb = pending.clone();
    let err_weak = weak.clone();
    match Video::start_rgba_async(
        exe_dir.join("background.mp4"),
        pending,
        move |buffer| {
            let pending = pending_cb.clone();
            if weak
                .upgrade_in_event_loop(move |app| {
                    app.global::<S>().set_art(Image::from_rgba8(buffer));
                    pending.store(false, Ordering::Release);
                })
                .is_err()
            {
                pending_cb.store(false, Ordering::Release);
            }
        },
        move |error| {
            let _ = local::launcher_log(&format!("Background video unavailable, showing the still image: {error:#}"));
            let _ = err_weak.upgrade_in_event_loop(move |_app| {
                let target = VIDEO_UNAVAILABLE.with(|slot| slot.borrow().clone());
                if let Some((w, c)) = target {
                    if let Ok(mut ctrl) = c.try_borrow_mut() {
                        ctrl.video_unavailable();
                    }
                    render(&w, &c);
                }
            });
        },
    ) {
        Ok(video) => {
            let (c, w) = (controller.clone(), app.as_weak());
            VIDEO_UNAVAILABLE.with(|slot| {
                *slot.borrow_mut() = Some((w, c));
            });
            Some(video)
        }
        Err(error) => {
            let _ = local::launcher_log(&format!("Background video unavailable, showing the still image: {error:#}"));
            controller.borrow_mut().video_unavailable();
            None
        }
    }
}

/// Wires every Slint callback to a controller method, then redraws.
fn bind(app: &App, controller: &Shared) {
    let s = app.global::<S>();
    let weak = app.as_weak();
    // `act!(|c| c.method())` / `act!(|c, x: T| c.method(x))`: run on the controller, then re-render.
    macro_rules! act {
        (|$c:ident $(, $arg:ident : $ty:ty)*| $body:expr) => {{
            let (controller, weak) = (controller.clone(), weak.clone());
            move |$($arg: $ty),*| {
                {
                    let $c = &mut *controller.borrow_mut();
                    $body;
                }
                render(&weak, &controller);
            }
        }};
    }
    s.on_primary_clicked(act!(|c| c.primary()));
    s.on_cancel_patch_sync(act!(|c| c.cancel_patch_sync()));
    s.on_open_settings(act!(|c| c.open_settings()));
    s.on_open_files(act!(|c| c.open_files()));
    s.on_back(act!(|c| c.back()));
    s.on_close(act!(|c| c.request_close()));
    s.on_dialog_answer(act!(|c, yes: bool| c.answer(yes)));
    s.on_check_updates(act!(|c| c.check_updates()));
    s.on_reset_server_folder(act!(|c| c.reset_server_folder()));
    s.on_set_up_again(act!(|c| c.request_setup()));
    s.on_restore_files(act!(|c| c.restore()));
    s.on_music_toggled(act!(|c, on: bool| c.set_music(on)));
    s.on_use_running_mongo_toggled(act!(|c, on: bool| c.set_use_running_mongo(on)));
    s.on_p2p_mode_changed(act!(|c, online: bool| c.set_p2p_online(online)));
    s.on_mods_toggled(act!(|c, on: bool| c.set_mods_enabled(on)));
    s.on_mod_toggled(act!(|c, row: i32, on: bool| c.set_mod(row as usize, on)));
    s.on_open_official(|| open_official());
    s.on_region_picked(act!(|c, row: i32| c.files_set_region(c::REGIONS[row as usize])));
    s.on_slot_clicked(act!(|c, index: i32| c.files_action(index as usize)));

    let w = weak.clone();
    s.on_minimize(move || {
        if let Some(app) = w.upgrade() {
            app.window().set_minimized(true);
        }
    });
    let w = weak.clone();
    s.on_drag(move || {
        if let Some(app) = w.upgrade() {
            app.window().with_winit_window(|window| {
                let _ = window.drag_window();
            });
        }
    });
    let (controller_, w) = (controller.clone(), weak.clone());
    s.on_choose_game_folder(move || {
        pick_folder(&w, &controller_, MsgId::PickGameFolder, |c, path| c.game_folder_picked(path));
    });
    let (controller_, w) = (controller.clone(), weak.clone());
    s.on_choose_server_folder(move || {
        pick_folder(&w, &controller_, MsgId::PickServerFolder, |c, path| c.server_folder_picked(path));
    });
    let (controller_, w) = (controller.clone(), weak.clone());
    s.on_choose_files_folder(move || {
        pick_folder(&w, &controller_, MsgId::PickFilesFolder, |c, path| c.files_folder_picked(path));
    });
    #[cfg(target_os = "macos")]
    {
        s.on_new_bottle(act!(|c| c.mac_new_bottle()));
        s.on_adopt_clicked(act!(|c, index: i32| c.adopt_offer(index as usize)));
        let (controller_, w) = (controller.clone(), weak.clone());
        s.on_choose_prefix(move || {
            pick_folder(&w, &controller_, MsgId::PickPrefixFolder, |c, path| c.prefix_picked(path));
        });
    }
    // Alt+F4 / the taskbar close go through the same confirmation as the close button.
    let (controller_, w) = (controller.clone(), weak.clone());
    app.window().on_close_requested(move || {
        controller_.borrow_mut().request_close();
        render(&w, &controller_);
        slint::CloseRequestResponse::KeepWindowShown
    });
}

/// Native folder dialog, parented to the launcher; the controller is not borrowed while it is open.
fn pick_folder(weak: &Weak<App>, controller: &Shared, title: MsgId, done: fn(&mut Controller, Option<PathBuf>)) {
    let Some(app) = weak.upgrade() else { return };
    let title = app.global::<Tx>().invoke_text(Msg { id: title, ..Default::default() });
    let window = app.window().window_handle();
    let (weak, controller) = (weak.clone(), controller.clone());
    let _ = slint::spawn_local(async move {
        let picked = rfd::AsyncFileDialog::new().set_title(title.as_str()).set_parent(&window).pick_folder().await;
        done(&mut controller.borrow_mut(), picked.map(|handle| handle.path().to_path_buf()));
        render(&weak, &controller);
    });
}

const OFFICIAL_URL: &str = "https://github.com/reiserFSs/InfiniteLoop";

/// Default browser; a failure is only logged (the same address is printed in the UI).
fn open_official() {
    #[cfg(windows)]
    let opened = {
        use windows::{core::{w, PCWSTR}, Win32::UI::{Shell::ShellExecuteW, WindowsAndMessaging::SW_SHOWNORMAL}};
        let url: Vec<u16> = OFFICIAL_URL.encode_utf16().chain(Some(0)).collect();
        // ShellExecuteW reports success with a value greater than 32.
        unsafe { ShellExecuteW(None, w!("open"), PCWSTR(url.as_ptr()), None, None, SW_SHOWNORMAL).0 as isize > 32 }
    };
    #[cfg(not(windows))]
    let opened = std::process::Command::new(if cfg!(target_os = "macos") { "open" } else { "xdg-open" })
        .arg(OFFICIAL_URL).spawn().is_ok();
    if !opened {
        let _ = local::launcher_log(&format!("Couldn't open {OFFICIAL_URL}"));
    }
}

// ----- rendering ----------------------------------------------------------------------------

fn render(weak: &Weak<App>, controller: &Shared) {
    let Some(app) = weak.upgrade() else { return };
    let (view, quit) = {
        let c = controller.borrow();
        (c.view(), c.should_quit())
    };
    if quit {
        let _ = slint::quit_event_loop();
        return;
    }
    let s = app.global::<S>();

    let language = region_index(view.language);
    if s.get_language() != language || s.get_launcher_version().is_empty() {
        apply_language(&s, view.language);
    }

    s.set_screen(match view.screen {
        c::Screen::Home => Screen::Home,
        c::Screen::Settings => Screen::Settings,
        c::Screen::Files => Screen::Files,
    });
    match &view.dialog {
        Some(dialog) => {
            let (id, details) = dialog_parts(dialog);
            s.set_dialog_id(id);
            s.set_dialog_details(details.into());
            let amount = match dialog {
                c::Dialog::ConfirmCancel(amount) => amount.clone(),
                #[cfg(target_os = "macos")]
                c::Dialog::ConfirmAdopt(candidate) => candidate.display_name(),
                _ => String::new(),
            };
            s.set_dialog_amount(amount.into());
            s.set_dialog_open(true);
        }
        None => s.set_dialog_open(false),
    }

    let home = &view.home;
    s.set_mac(home.mac.is_some());
    if let Some(mac) = &home.mac {
        s.set_crossover(match mac.crossover {
            c::CrossOverLabel::Missing => CrossOverLabel::Missing,
            c::CrossOverLabel::Working => CrossOverLabel::Working,
            c::CrossOverLabel::Ready => CrossOverLabel::Ready,
        });
        s.set_bottle(match mac.bottle {
            c::BottleLabel::Missing => BottleLabel::Missing,
            c::BottleLabel::Working => BottleLabel::Working,
            c::BottleLabel::Ready => BottleLabel::Ready,
            c::BottleLabel::Repair => BottleLabel::Repair,
            c::BottleLabel::Adopted => BottleLabel::Adopted,
        });
    }
    s.set_found(sync(
        s.get_found(),
        home.found.iter().map(|f| Found { name: f.name.as_str().into(), info: msg(&f.info) }).collect(),
    ));
    s.set_has_game(home.game.is_some());
    if let Some((region, version)) = &home.game {
        s.set_game_region(region_index(*region));
        s.set_game_version(version.as_str().into());
    }
    s.set_chip(home.chip.as_str().into());
    s.set_patch(match home.patch {
        c::PatchLabel::NotInstalled => PatchLabel::NotInstalled,
        c::PatchLabel::Current => PatchLabel::Current,
        c::PatchLabel::UpdateAvailable => PatchLabel::UpdateAvailable,
        c::PatchLabel::Unsupported => PatchLabel::Unsupported,
        c::PatchLabel::RepairNeeded => PatchLabel::RepairNeeded,
    });
    s.set_server(match home.server {
        c::ServerLabel::Stopped => ServerLabel::Stopped,
        c::ServerLabel::Stopping => ServerLabel::Stopping,
        c::ServerLabel::Maintenance => ServerLabel::Maintenance,
        c::ServerLabel::Running => ServerLabel::Running,
        c::ServerLabel::Offline => ServerLabel::Offline,
    });
    s.set_primary(match home.primary {
        c::Primary::SelectGame => Primary::SelectGame,
        c::Primary::Setup => Primary::Setup,
        c::Primary::Update => Primary::Update,
        c::Primary::Play => Primary::Play,
        c::Primary::Working => Primary::Working,
        c::Primary::Running => Primary::Running,
        c::Primary::Stopping => Primary::Stopping,
        c::Primary::InstallCrossOver => Primary::InstallCrossover,
        c::Primary::UseFound => Primary::UseFound,
        c::Primary::CreateBottle => Primary::CreateBottle,
    });
    s.set_primary_enabled(home.primary_enabled);
    s.set_hint(msg(&home.hint));
    s.set_build(match view.official_build {
        Some(true) => BuildLabel::Official,
        Some(false) => BuildLabel::Unofficial,
        None => BuildLabel::Unknown,
    });
    s.set_busy(home.busy.is_some());
    if let Some(busy) = &home.busy {
        s.set_busy_msg(msg(busy));
    }
    s.set_progress(home.progress.unwrap_or(-1.0));
    s.set_patch_sync(home.patch_sync);
    s.set_p2p_online(home.p2p_online);
    s.set_p2p_editable(home.p2p_editable);
    s.set_activity(sync(
        s.get_activity(),
        view.activity.iter().map(|line| Activity { time: line.time.as_str().into(), msg: msg(&line.text) }).collect(),
    ));

    if let Some(settings) = &view.settings {
        s.set_folder(settings.folder.as_str().into());
        s.set_server_folder(settings.server_folder.as_str().into());
        s.set_server_folder_custom(settings.server_folder_custom);
        s.set_can_change_server_folder(settings.can_change_server_folder);
        s.set_music_on(settings.music_on);
        s.set_use_running_mongo(settings.use_running_mongo);
        s.set_can_check(settings.can_check);
        s.set_can_setup(settings.can_setup);
        s.set_can_restore(settings.can_restore);
        s.set_mods_on(settings.mods_on);
        s.set_mods_editable(settings.mods_editable);
        s.set_mods(sync(
            s.get_mods(),
            settings
                .mods
                .iter()
                .map(|m| ModRow {
                    id: m.id.as_str().into(),
                    name: m.name.as_str().into(),
                    description: m.description.as_str().into(),
                    on: m.on,
                })
                .collect(),
        ));
        s.set_mods_status(msg(&settings.mods_status));
    }

    if let Some(files) = &view.files {
        s.set_tiles_enabled(files.tiles_enabled);
        s.set_files_folder(files.folder.as_str().into());
        s.set_files_can_choose(files.can_choose);
        s.set_files_info(msg(&files.info));
        s.set_files_plan(sync(s.get_files_plan(), files.plan.iter().map(msg).collect()));
        s.set_slots(sync(
            s.get_slots(),
            files
                .slots
                .iter()
                .map(|slot| SlotView {
                    label: match slot.label {
                        c::SlotLabel::Download => SlotLabel::Download,
                        c::SlotLabel::Verify => SlotLabel::Verify,
                        c::SlotLabel::Update => SlotLabel::Update,
                        c::SlotLabel::Adopt => SlotLabel::Adopt,
                        c::SlotLabel::Pause => SlotLabel::Pause,
                        c::SlotLabel::Resume => SlotLabel::Resume,
                        c::SlotLabel::Cancel => SlotLabel::Cancel,
                        c::SlotLabel::Working => SlotLabel::Working,
                    },
                    enabled: slot.enabled,
                    primary: slot.primary,
                })
                .collect(),
        ));
        s.set_has_transfer(files.transfer.is_some());
        if let Some(t) = &files.transfer {
            s.set_transfer(transfer(t));
        }
        s.set_has_working_label(files.working_label.is_some());
        if let Some(label) = &files.working_label {
            s.set_working_label(msg(label));
        }
        s.set_files_progress(files.fraction.unwrap_or(-1.0));
        s.set_files_paused(files.paused);
    }
}

/// Writes `rows` into the existing list model in place. Replacing the model on every render
/// destroys and recreates the repeated elements, so a click pressed on one generation is never
/// released on the same element; during a download (several renders a second) buttons needed
/// a second click. Only a length change rebuilds the list.
fn sync<T: Clone + PartialEq + 'static>(current: ModelRc<T>, rows: Vec<T>) -> ModelRc<T> {
    if let Some(model) = current.as_any().downcast_ref::<VecModel<T>>() {
        if model.row_count() == rows.len() {
            for (index, row) in rows.into_iter().enumerate() {
                if model.row_data(index).as_ref() != Some(&row) {
                    model.set_row_data(index, row);
                }
            }
            return current;
        }
    }
    ModelRc::new(VecModel::from(rows))
}

/// Selects the translation and the face that covers its script. English falls back to the source strings.
fn apply_language(s: &S, region: Region) {
    let (code, font) = match region {
        Region::En => ("en", "Noto Sans"),
        Region::Tw => ("zh-TW", "Noto Sans TC"),
        Region::Kr => ("ko", "Noto Sans KR"),
        Region::Jp => ("ja", "Noto Sans JP"),
        Region::Cn => ("zh-CN", "Noto Sans SC"),
    };
    if let Err(error) = slint::select_bundled_translation(code) {
        let _ = local::launcher_log(&format!("UI language {code} unavailable: {error}"));
    }
    s.set_ui_font(font.into());
    s.set_language(region_index(region));
    s.set_launcher_version(c::LAUNCHER_VERSION.into());
}

fn region_index(region: Region) -> i32 {
    c::REGIONS.iter().position(|r| *r == region).unwrap_or(0) as i32
}

fn kind_index(kind: c::Kind) -> i32 {
    match kind {
        c::Kind::Install => 0,
        c::Kind::Repair => 1,
        c::Kind::Update => 2,
        c::Kind::Adopt => 3,
    }
}

fn phase_index(phase: Phase) -> i32 {
    match phase {
        Phase::FetchingIndex => 0,
        Phase::Verifying => 1,
        Phase::Downloading => 2,
        Phase::Extracting => 3,
        Phase::Deleting => 4,
        Phase::Finalizing => 5,
    }
}

fn transfer(t: &c::Transfer) -> Transfer {
    let (done, total) = t.bytes.clone().unwrap_or_default();
    let (files_done, files_total) = t.files.unwrap_or_default();
    Transfer {
        phase: phase_index(t.phase),
        percent: t.percent.map_or(-1, |p| p as i32),
        has_bytes: t.bytes.is_some(),
        done: done.into(),
        total: total.into(),
        eta: t.eta_minutes.map_or(-1, |m| m as i32),
        has_files: t.files.is_some(),
        files_done: files_done as i32,
        files_total: files_total as i32,
        current: t.current.clone().unwrap_or_default().into(),
    }
}

fn dialog_parts(dialog: &c::Dialog) -> (DialogId, String) {
    match dialog {
        c::Dialog::ConfirmSetup => (DialogId::ConfirmSetup, String::new()),
        c::Dialog::ConfirmVerify(_) => (DialogId::ConfirmVerify, String::new()),
        c::Dialog::ConfirmCancel(_) => (DialogId::ConfirmCancel, String::new()),
        c::Dialog::ConfirmCrossOver => (DialogId::ConfirmCrossover, String::new()),
        #[cfg(target_os = "macos")]
        c::Dialog::ConfirmAdopt(candidate) => (if candidate.steam { DialogId::ConfirmAdoptSteam } else { DialogId::ConfirmAdopt }, candidate.report()),
        c::Dialog::ConfirmClose { .. } => (DialogId::ConfirmClose, String::new()),
        c::Dialog::Problem(problem, details) => {
            use c::PlayBlock as B;
            let id = match problem {
                c::Problem::Busy => DialogId::Busy,
                c::Problem::GameRunning => DialogId::GameRunning,
                c::Problem::GameStillRunning => DialogId::GameStillRunning,
                c::Problem::GameCheck => DialogId::GameCheck,
                c::Problem::NoFolder => DialogId::NoFolder,
                c::Problem::InvalidFolder => DialogId::InvalidFolder,
                c::Problem::InvalidServerFolder => DialogId::InvalidServerFolder,
                c::Problem::Save => DialogId::Save,
                c::Problem::Stop => DialogId::Stop,
                c::Problem::Check => DialogId::Check,
                c::Problem::Setup => DialogId::Setup,
                c::Problem::Restore => DialogId::Restore,
                c::Problem::Play => DialogId::Play,
                c::Problem::Files(_) => DialogId::FilesFailed,
                c::Problem::CancelFailed => DialogId::CancelFailed,
                c::Problem::CrossOver => DialogId::CrossoverFailed,
                c::Problem::Bottle => DialogId::BottleFailed,
                c::Problem::Blocked(block) => match block {
                    B::NoGame => DialogId::NoFolder,
                    B::NeedsBuild | B::NeedsPatch => DialogId::NeedsSetup,
                    B::Stopping | B::AlreadyRunning => DialogId::Busy,
                    B::Maintenance | B::Offline => DialogId::ServerUnavailable,
                    B::LauncherOutdated => DialogId::LauncherOutdated,
                    B::PatchOutdated => DialogId::PatchOutdated,
                    B::UnsupportedSchema => DialogId::ServerIncompatible,
                    B::UnsupportedClient => DialogId::ClientUnsupported,
                },
            };
            (id, details.clone())
        }
    }
}

/// Controller wording -> Slint `Msg` (`Tx.text` in state.slint owns the sentences).
fn msg(text: &c::Text) -> Msg {
    use c::Text as T;
    let id = |id| Msg { id, ..Default::default() };
    let with_a = |id, a: &str| Msg { id, a: a.into(), ..Default::default() };
    match text {
        T::LauncherReady => id(MsgId::LauncherReady),
        T::GameFoundSteam => id(MsgId::GameFoundSteam),
        T::HintUseFound => id(MsgId::HintUseFound),
        T::GameAdopted(name) => with_a(MsgId::GameAdopted, name),
        T::MongoReused(port) => with_a(MsgId::MongoReused, port),
        T::MongoStarted => id(MsgId::MongoStarted),
        T::ServerReused(origin) => with_a(MsgId::ServerReused, origin),
        T::ServerStarted => id(MsgId::ServerStarted),
        T::MusicUnavailable => id(MsgId::MusicUnavailable),
        T::VideoUnavailable => id(MsgId::VideoUnavailable),
        T::MusicChangeFailed => id(MsgId::MusicChangeFailed),
        T::CheckingLauncher => id(MsgId::CheckingLauncher),
        T::DownloadingLauncherUpdate => id(MsgId::DownloadingLauncherUpdate),
        T::LauncherUpdateRestarting => id(MsgId::LauncherUpdateRestarting),
        T::LauncherUpdateDeferred => id(MsgId::LauncherUpdateDeferred),
        T::LauncherCurrent(version) => with_a(MsgId::LauncherCurrent, version),
        T::LauncherCheckFailed => id(MsgId::LauncherCheckFailed),
        T::LauncherUpdateFailed => id(MsgId::LauncherUpdateFailed),
        T::SetupStarting => id(MsgId::SetupStarting),
        T::MongoStarting => id(MsgId::MongoStarting),
        T::ServerStarting => id(MsgId::ServerStarting),
        T::ServerReady => id(MsgId::ServerReady),
        T::ServerUpdateAvailable => id(MsgId::ServerUpdateAvailable),
        T::ServerCurrent => id(MsgId::ServerCurrent),
        T::ServerCheckFailed => id(MsgId::ServerCheckFailed),
        T::ServerUpdateDeferred => id(MsgId::ServerUpdateDeferred),
        T::ServerUpdateFailed => id(MsgId::ServerUpdateFailed),
        T::SetupDone => id(MsgId::SetupDone),
        T::SetupFailed => id(MsgId::SetupFailed),
        T::Restored => id(MsgId::Restored),
        T::RestoreFailed => id(MsgId::RestoreFailed),
        T::PlayFailed => id(MsgId::PlayFailed),
        T::CheckFailed => id(MsgId::CheckFailed),
        T::ModsUpdated => id(MsgId::ModsUpdated),
        T::ModsFailed => id(MsgId::ModsFailed),
        T::ElevationCancelled => id(MsgId::ElevationCancelled),
        T::PatchUnavailable => id(MsgId::PatchUnavailable),
        T::FpsMigrated => id(MsgId::FpsMigrated),
        T::FpsMigrationFailed => id(MsgId::FpsMigrationFailed),
        T::ClosingAfterStop => id(MsgId::ClosingAfterStop),
        T::ServicesStopping => id(MsgId::ServicesStopping),
        T::ServicesStopped => id(MsgId::ServicesStopped),
        T::ServicesStopFailed => id(MsgId::ServicesStopFailed),
        T::FilesStarted(kind, region) => Msg { id: MsgId::FilesStarted, n: kind_index(*kind), m: region_index(*region), ..Default::default() },
        T::FilesPhase(phase) => Msg { id: MsgId::FilesPhase, n: phase_index(*phase), ..Default::default() },
        T::FilesDone { downloaded, .. } => with_a(MsgId::FilesDone, downloaded),
        T::FilesNote(note) => with_a(MsgId::FilesNote, note),
        T::FilesPaused => id(MsgId::FilesPaused),
        T::FilesCancelled => id(MsgId::FilesCancelled),
        T::FilesFailed => id(MsgId::FilesFailed),
        T::NextSetup => id(MsgId::NextSetup),
        T::PatchFilesUpdating(size) => with_a(MsgId::PatchFilesUpdating, size),
        T::PatchFilesOutdated => id(MsgId::PatchFilesOutdated),
        T::HintSelectGame => id(MsgId::HintSelectGame),
        T::HintSetup => id(MsgId::HintSetup),
        T::HintUpdate => id(MsgId::HintUpdate),
        T::HintPlay => id(MsgId::HintPlay),
        T::HintRunning => id(MsgId::HintRunning),
        T::HintStopping => id(MsgId::HintStopping),
        T::HintPatchUnsupported => id(MsgId::HintPatchUnsupported),
        T::HintPatchRepair => id(MsgId::HintPatchRepair),
        T::HintWorkingInspect => id(MsgId::WorkingInspect),
        T::HintWorkingSetup => id(MsgId::WorkingSetup),
        T::HintWorkingRestore => id(MsgId::WorkingRestore),
        T::HintWorkingPlay => id(MsgId::WorkingPlay),
        T::FilesRunning(kind) => Msg { id: MsgId::FilesRunning, n: kind_index(*kind), ..Default::default() },
        T::ModsNone => id(MsgId::ModsNone),
        T::ModsUnavailable(error) => with_a(MsgId::ModsUnavailable, error),
        T::ModsHint => id(MsgId::ModsHint),
        T::ModsApplying => id(MsgId::ModsApplying),
        T::ModsApplied { applied, skipped } => Msg { id: MsgId::ModsApplied, a: applied.as_str().into(), b: skipped.as_str().into(), ..Default::default() },
        T::ModsDisabled => id(MsgId::ModsDisabled),
        T::ModsChangeFailed(error) => with_a(MsgId::ModsChangeFailed, error),
        T::FilesChoose => id(MsgId::FilesChoose),
        T::FilesNotEmpty => id(MsgId::FilesNotEmpty),
        T::FilesUnreadable(error) => with_a(MsgId::FilesUnreadable, error),
        T::FilesEmptyFolder(region) => Msg { id: MsgId::FilesEmptyFolder, m: region_index(*region), ..Default::default() },
        T::FilesResumable => id(MsgId::FilesResumable),
        T::FilesInspecting => id(MsgId::FilesInspecting),
        T::FilesGame { region, version, steam, patched, assumed } => Msg {
            id: MsgId::FilesGame,
            a: version.clone().unwrap_or_default().into(),
            n: *steam as i32 + 2 * *patched as i32,
            m: region.map_or(-1, region_index),
            k: region_index(*assumed),
            ..Default::default()
        },
        T::FilesPlan { download, files, needs, free, removed } => Msg {
            id: MsgId::FilesPlan,
            a: download.as_str().into(),
            b: needs.as_str().into(),
            c: free.as_str().into(),
            n: *files as i32,
            m: *removed as i32,
            ..Default::default()
        },
        T::FilesPlanError(error) => with_a(MsgId::FilesPlanError, error),
        T::FilesInspectFailed(error) => with_a(MsgId::FilesInspectFailed, error),
        T::FilesStopping => id(MsgId::FilesStopping),
        T::CrossOverPhase(phase) => Msg { id: MsgId::CrossoverPhase, n: *phase as i32, ..Default::default() },
        T::CrossOverInstalled => id(MsgId::CrossoverInstalled),
        T::CrossOverFailed => id(MsgId::CrossoverFailed),
        T::BottleCreating => id(MsgId::BottleCreating),
        T::BottleReady => id(MsgId::BottleReady),
        T::BottleFailed => id(MsgId::BottleFailed),
        T::WorkingBottle => id(MsgId::WorkingBottle),
        T::HintInstallCrossOver => id(MsgId::HintInstallCrossover),
        T::HintCreateBottle => id(MsgId::HintCreateBottle),
        T::HintRepairBottle => id(MsgId::HintRepairBottle),
    }
}

// ----- Win32 odds and ends --------------------------------------------------------------------

/// One launcher window per user session.
#[cfg(windows)]
fn single_instance() -> Result<impl Drop> {
    use windows::{
        core::w,
        Win32::{
            Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS, HANDLE},
            System::Threading::CreateMutexW,
        },
    };
    struct Mutex(HANDLE);
    impl Drop for Mutex {
        fn drop(&mut self) {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }
    unsafe {
        let mutex = Mutex(CreateMutexW(None, true, w!("Local\\AscNetLauncherUI"))?);
        if GetLastError() == ERROR_ALREADY_EXISTS {
            anyhow::bail!("AscNet Launcher is already open")
        }
        Ok(mutex)
    }
}
#[cfg(not(windows))]
fn single_instance() -> Result<impl Drop> {
    struct Nothing;
    impl Drop for Nothing {
        fn drop(&mut self) {}
    }
    Ok(Nothing)
}

/// Last-resort error box for failures before (or without) the Slint window.
#[cfg_attr(not(windows), allow(dead_code))]
pub fn show_fatal(message: &str) {
    let message = local::logged_error(message);
    #[cfg(windows)]
    unsafe {
        use windows::{
            core::{w, PCWSTR},
            Win32::UI::WindowsAndMessaging::{MessageBoxW, MB_ICONERROR, MB_OK},
        };
        let text: Vec<u16> = message.encode_utf16().chain(Some(0)).collect();
        MessageBoxW(None, PCWSTR(text.as_ptr()), w!("AscNet Launcher"), MB_OK | MB_ICONERROR);
    }
    #[cfg(not(windows))]
    eprintln!("{message}");
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A `MsgId` with no branch in `Tx.text` renders an empty line; the compiler can't see that.
    #[test]
    fn every_message_id_has_wording() {
        let source = include_str!("../ui/state.slint");
        let enum_body = source.split("export enum MsgId {").nth(1).unwrap().split('}').next().unwrap();
        let ids: Vec<&str> = enum_body.split(|c: char| c == ',' || c.is_whitespace()).filter(|id| !id.is_empty() && *id != "none").collect();
        assert!(ids.len() > 50);
        let text_fn = source.split("pure public function text(").nth(1).unwrap().split("pure public function dialog-title").next().unwrap();
        for id in ids {
            assert!(text_fn.contains(&format!("MsgId.{id})")), "Tx.text has no branch for MsgId.{id}");
        }
    }

    fn ttf_cmap_codepoints(bytes: &[u8]) -> std::collections::HashSet<u32> {
        let u16_be = |off: usize| u16::from_be_bytes([bytes[off], bytes[off + 1]]);
        let u32_be = |off: usize| u32::from_be_bytes([bytes[off], bytes[off + 1], bytes[off + 2], bytes[off + 3]]);
        let num_tables = u16_be(4) as usize;
        let mut cmap_off = None;
        for i in 0..num_tables {
            let rec = 12 + i * 16;
            if &bytes[rec..rec + 4] == b"cmap" {
                cmap_off = Some(u32_be(rec + 8) as usize);
                break;
            }
        }
        let cmap = cmap_off.expect("TTF missing cmap table");
        let num_sub = u16_be(cmap + 2) as usize;
        let mut out = std::collections::HashSet::new();
        for i in 0..num_sub {
            let rec = cmap + 4 + i * 8;
            let platform = u16_be(rec);
            let encoding = u16_be(rec + 2);
            if !(platform == 0 || (platform == 3 && matches!(encoding, 1 | 10))) {
                continue;
            }
            let sub = cmap + u32_be(rec + 4) as usize;
            match u16_be(sub) {
                4 => {
                    let seg_count = (u16_be(sub + 6) / 2) as usize;
                    let end_off = sub + 14;
                    let start_off = end_off + seg_count * 2 + 2;
                    let delta_off = start_off + seg_count * 2;
                    let range_off = delta_off + seg_count * 2;
                    for s in 0..seg_count {
                        let start = u16_be(start_off + s * 2);
                        let end = u16_be(end_off + s * 2);
                        if start == 0xFFFF && end == 0xFFFF {
                            continue;
                        }
                        let id_delta = u16_be(delta_off + s * 2);
                        let id_range_pos = range_off + s * 2;
                        let id_range = u16_be(id_range_pos) as usize;
                        for cp in start..=end {
                            let gid = if id_range == 0 {
                                cp.wrapping_add(id_delta)
                            } else {
                                let glyph_idx_pos = id_range_pos + id_range + ((cp - start) as usize) * 2;
                                let raw = u16_be(glyph_idx_pos);
                                if raw == 0 { 0 } else { raw.wrapping_add(id_delta) }
                            };
                            if gid != 0 {
                                out.insert(cp as u32);
                            }
                        }
                    }
                }
                12 => {
                    let num_groups = u32_be(sub + 12) as usize;
                    for g in 0..num_groups {
                        let base = sub + 16 + g * 12;
                        let start = u32_be(base);
                        let end = u32_be(base + 4);
                        let start_gid = u32_be(base + 8);
                        for cp in start..=end {
                            if start_gid.wrapping_add(cp - start) != 0 {
                                out.insert(cp);
                            }
                        }
                    }
                }
                _ => {}
            }
        }
        out
    }

    fn unescape_po(s: &str) -> String {
        let mut out = String::with_capacity(s.len());
        let mut chars = s.chars();
        while let Some(c) = chars.next() {
            if c == '\\' {
                match chars.next() {
                    Some('n') => out.push('\n'),
                    Some('t') => out.push('\t'),
                    Some('"') => out.push('"'),
                    Some('\\') => out.push('\\'),
                    Some(other) => {
                        out.push('\\');
                        out.push(other);
                    }
                    None => out.push('\\'),
                }
            } else {
                out.push(c);
            }
        }
        out
    }

    fn parse_po(text: &str) -> std::collections::HashMap<String, String> {
        let mut map = std::collections::HashMap::new();
        let mut cur_id: Option<String> = None;
        let mut cur_str: Option<String> = None;
        let mut in_str = false;
        let flush = |id: &mut Option<String>, val: &mut Option<String>, map: &mut std::collections::HashMap<String, String>| {
            if let (Some(k), Some(v)) = (id.take(), val.take()) {
                if !k.is_empty() {
                    let prev = map.insert(k.clone(), v);
                    assert!(prev.is_none(), "duplicate msgid in .po: {k}");
                }
            }
        };
        for raw in text.lines() {
            let line = raw.trim();
            if let Some(rest) = line.strip_prefix("msgid \"") {
                flush(&mut cur_id, &mut cur_str, &mut map);
                cur_id = rest.strip_suffix('"').map(unescape_po);
                in_str = false;
            } else if let Some(rest) = line.strip_prefix("msgstr \"") {
                cur_str = rest.strip_suffix('"').map(unescape_po);
                in_str = true;
            } else if let Some(rest) = line.strip_prefix('"').and_then(|s| s.strip_suffix('"')) {
                let part = unescape_po(rest);
                if in_str {
                    if let Some(v) = &mut cur_str {
                        v.push_str(&part);
                    }
                } else if let Some(k) = &mut cur_id {
                    k.push_str(&part);
                }
            } else if line.is_empty() {
                flush(&mut cur_id, &mut cur_str, &mut map);
                in_str = false;
            }
        }
        flush(&mut cur_id, &mut cur_str, &mut map);
        map
    }

    /// Guards against untranslated `@tr(...)` literals, unlocalized desktop mods, and subsetted fonts missing `.po` glyphs.
    #[test]
    fn translations_and_font_subsets_cover_all_ui_strings_and_mods() {
        let ui_sources = [
            include_str!("../ui/app.slint"),
            include_str!("../ui/plates.slint"),
            include_str!("../ui/state.slint"),
            include_str!("../ui/widgets.slint"),
        ];
        let mut tr_strings = std::collections::BTreeSet::new();
        for src in ui_sources {
            let mut rest = src;
            while let Some(idx) = rest.find("@tr(") {
                rest = &rest[idx + 4..];
                let trimmed = rest.trim_start();
                if let Some(after_quote) = trimmed.strip_prefix('"') {
                    let mut lit = String::new();
                    let mut chars = after_quote.chars();
                    while let Some(c) = chars.next() {
                        if c == '\\' {
                            if let Some(esc) = chars.next() {
                                lit.push('\\');
                                lit.push(esc);
                            }
                        } else if c == '"' {
                            break;
                        } else {
                            lit.push(c);
                        }
                    }
                    tr_strings.insert(unescape_po(&lit));
                }
            }
        }
        assert!(tr_strings.len() > 250);

        let state_src = include_str!("../ui/state.slint");
        let mod_name_fn = state_src.split("pure public function mod-name(").nth(1).unwrap().split("pure public function mod-desc(").next().unwrap();
        let mod_desc_fn = state_src.split("pure public function mod-desc(").nth(1).unwrap();
        let mods_root = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../Mods");
        if mods_root.is_dir() {
            for mod_info in ascnet_launcher::mods::discover(&mods_root).unwrap() {
                let needle = format!("id == \"{}\"", mod_info.id);
                assert!(mod_name_fn.contains(&needle), "Tx.mod-name missing branch for mod {}", mod_info.id);
                assert!(mod_desc_fn.contains(&needle), "Tx.mod-desc missing branch for mod {}", mod_info.id);
            }
        }

        let locales: [(&str, &str, &[u8], &[u8]); 4] = [
            ("ja", include_str!("../lang/ja/LC_MESSAGES/ascnet-launcher.po"), include_bytes!("../fonts/NotoSansJP-Regular.ttf"), include_bytes!("../fonts/NotoSansJP-SemiBold.ttf")),
            ("ko", include_str!("../lang/ko/LC_MESSAGES/ascnet-launcher.po"), include_bytes!("../fonts/NotoSansKR-Regular.ttf"), include_bytes!("../fonts/NotoSansKR-SemiBold.ttf")),
            ("zh-CN", include_str!("../lang/zh-CN/LC_MESSAGES/ascnet-launcher.po"), include_bytes!("../fonts/NotoSansSC-Regular.ttf"), include_bytes!("../fonts/NotoSansSC-SemiBold.ttf")),
            ("zh-TW", include_str!("../lang/zh-TW/LC_MESSAGES/ascnet-launcher.po"), include_bytes!("../fonts/NotoSansTC-Regular.ttf"), include_bytes!("../fonts/NotoSansTC-SemiBold.ttf")),
        ];
        for (code, po_text, regular_ttf, semibold_ttf) in locales {
            let map = parse_po(po_text);
            let missing_tr: Vec<&String> = tr_strings.iter().filter(|k| map.get(*k).is_none_or(|v| v.is_empty())).collect();
            assert!(missing_tr.is_empty(), "locale {code} missing translations: {missing_tr:?}");

            let reg_cmap = ttf_cmap_codepoints(regular_ttf);
            let sb_cmap = ttf_cmap_codepoints(semibold_ttf);
            let mut missing_reg = std::collections::BTreeSet::new();
            let mut missing_sb = std::collections::BTreeSet::new();
            for val in map.values() {
                for ch in val.chars().filter(|c| *c as u32 > 0x7F) {
                    let cp = ch as u32;
                    if !reg_cmap.contains(&cp) {
                        missing_reg.insert(ch);
                    }
                    if !sb_cmap.contains(&cp) {
                        missing_sb.insert(ch);
                    }
                }
            }
            assert!(missing_reg.is_empty(), "locale {code} Regular font subset missing glyphs: {missing_reg:?}");
            assert!(missing_sb.is_empty(), "locale {code} SemiBold font subset missing glyphs: {missing_sb:?}");
        }
    }

    /// Writes an RGBA buffer as a PNG using `flate2` (no extra image-encoding crate).
    fn write_png(path: &std::path::Path, width: u32, height: u32, rgba: &[u8]) {
        use flate2::{write::ZlibEncoder, Compression};
        use std::io::Write;

        fn crc32(data: &[u8]) -> u32 {
            let mut c: u32 = 0xffff_ffff;
            for &b in data {
                c ^= b as u32;
                for _ in 0..8 {
                    c = if c & 1 != 0 { 0xedb8_8320 ^ (c >> 1) } else { c >> 1 };
                }
            }
            !c
        }
        fn chunk(out: &mut Vec<u8>, tag: &[u8; 4], data: &[u8]) {
            out.extend_from_slice(&(data.len() as u32).to_be_bytes());
            let start = out.len();
            out.extend_from_slice(tag);
            out.extend_from_slice(data);
            let crc = crc32(&out[start..]);
            out.extend_from_slice(&crc.to_be_bytes());
        }

        let mut raw = Vec::with_capacity(((width * 4) + 1) as usize * height as usize);
        for y in 0..height as usize {
            raw.push(0);
            let row_start = y * width as usize * 4;
            raw.extend_from_slice(&rgba[row_start..row_start + width as usize * 4]);
        }
        let mut encoder = ZlibEncoder::new(Vec::new(), Compression::fast());
        encoder.write_all(&raw).unwrap();
        let compressed = encoder.finish().unwrap();

        let mut ihdr = Vec::with_capacity(13);
        ihdr.extend_from_slice(&width.to_be_bytes());
        ihdr.extend_from_slice(&height.to_be_bytes());
        ihdr.extend_from_slice(&[8, 6, 0, 0, 0]);

        let mut png = Vec::new();
        png.extend_from_slice(b"\x89PNG\r\n\x1a\n");
        chunk(&mut png, b"IHDR", &ihdr);
        chunk(&mut png, b"IDAT", &compressed);
        chunk(&mut png, b"IEND", &[]);
        std::fs::write(path, png).unwrap();
    }

    struct HeadlessPlatform {
        window: Rc<slint::platform::software_renderer::MinimalSoftwareWindow>,
    }

    impl slint::platform::Platform for HeadlessPlatform {
        fn create_window_adapter(&self) -> Result<Rc<dyn slint::platform::WindowAdapter>, slint::PlatformError> {
            Ok(self.window.clone())
        }
    }

    fn render_rgba(window: &slint::platform::software_renderer::MinimalSoftwareWindow, w: u32, h: u32) -> Vec<u8> {
        use slint::platform::software_renderer::PremultipliedRgbaColor;
        let mut buf = vec![PremultipliedRgbaColor::default(); (w * h) as usize];
        window.request_redraw();
        slint::platform::update_timers_and_animations();
        window.draw_if_needed(|renderer| {
            renderer.render(&mut buf, w as usize);
        });
        let mut rgba = Vec::with_capacity((w * h * 4) as usize);
        for p in buf {
            rgba.extend_from_slice(&[p.red, p.green, p.blue, 255]);
        }
        rgba
    }

    /// Detects the vertical scrollbar thumb inside the centred 560px SettingsPlate.
    /// `VScrollBar` is 6px wide at the right edge of the plate inner area (`x = plate_right - 20 - 6`).
    fn scrollbar_visible(rgba: &[u8], w: u32, h: u32) -> bool {
        let plate_right = (w as i32 + 560) / 2;
        let bar_x = (plate_right - 20 - 3) as usize;
        // Scan the full possible body vertical range so short thumbs at the top aren't missed.
        let y_start = 102usize.min(h as usize);
        let y_end = (h as usize).saturating_sub(40);
        let mut thumb_pixels = 0;
        for y in y_start..y_end {
            let idx = (y * w as usize + bar_x) * 4;
            let (r, g, b) = (rgba[idx], rgba[idx + 1], rgba[idx + 2]);
            // VScrollBar thumb is #7d838e (r=125,g=131,b=142); plate background is #0b0c0f (r~11).
            if r > 90 && g > 95 && b > 105 {
                thumb_pixels += 1;
            }
        }
        thumb_pixels >= 20
    }

    fn setup_settings(s: &S, mac: bool, mods: &[(&str, &str, &str, bool)]) {
        s.set_ui_font("Noto Sans".into());
        s.set_language(0);
        s.set_screen(Screen::Settings);
        s.set_mac(mac);
        s.set_folder(
            if mac {
                "/Users/player/Library/Application Support/Steam/steamapps/common/Punishing Gray Raven/PGR"
            } else {
                r"D:\Punishing Gray Raven\PGR"
            }
            .into(),
        );
        s.set_server_folder(
            if mac {
                "/Users/player/Library/Application Support/AscNetLauncher/local"
            } else {
                r"C:\Users\Player\AppData\Local\AscNetLauncher\local"
            }
            .into(),
        );
        s.set_server_folder_custom(false);
        s.set_can_check(true);
        s.set_can_change_server_folder(true);
        s.set_can_setup(true);
        s.set_can_restore(true);
        s.set_use_running_mongo(true);
        s.set_music_on(true);
        s.set_mods_on(false);
        s.set_mods_editable(true);
        s.set_mods(ModelRc::new(VecModel::from(
            mods.iter()
                .map(|(id, n, d, on)| ModRow { id: (*id).into(), name: (*n).into(), description: (*d).into(), on: *on })
                .collect::<Vec<_>>(),
        )));
        s.set_mods_status(msg(&c::Text::ModsHint));
        s.set_launcher_version(c::LAUNCHER_VERSION.into());
        s.set_build(BuildLabel::Official);
    }

    #[test]
    fn settings_plate_layout_and_scroll() {
        use slint::platform::{software_renderer::MinimalSoftwareWindow, WindowEvent};
        use slint::{LogicalPosition, PhysicalSize};

        let window = MinimalSoftwareWindow::new(slint::platform::software_renderer::RepaintBufferType::NewBuffer);
        slint::platform::set_platform(Box::new(HeadlessPlatform { window: window.clone() })).unwrap();
        let app = App::new().unwrap();
        let s = app.global::<S>();
        let out_dir = env::var_os("ASCNET_RENDER_UI_DIR").map(PathBuf::from);
        if let Some(dir) = &out_dir {
            std::fs::create_dir_all(dir).unwrap();
        }

        let two_mods = [
            ("ascnet-menu", "AscNet Menu", "AscNet chat commands as forms: Ctrl+Shift+M, or AscNet Menu in the second menu.", false),
            ("gm-menu", "GM Menu", "The game's own GM menu. Ctrl+Shift+D or the second menu.", false),
        ];
        let four_mods = [
            ("arena-forge", "Arena Forge", "Custom multi-wave & dual-boss composer with share codes. Ctrl+Shift+F or second menu.", false),
            ("ascnet-menu", "AscNet Menu", "Server commands as forms. Ctrl+Shift+M or the second menu.", false),
            ("babylonia-social", "Babylonia Social", "In-world chat (Enter/button) and player names in Babylonia hubs.", false),
            ("gm-menu", "GM Menu", "The game's own GM menu. Ctrl+Shift+D or the second menu.", false),
            ("hidden-coatings", "Hidden Coatings", "Unhides region-gated coatings, weapons, portraits, and chat board.", false),
        ];

        let cases = [
            ("mac_2mods_1280x720", true, &two_mods[..], 1280u32, 720u32),
            ("mac_4mods_1280x720", true, &four_mods[..], 1280, 720),
            ("win_4mods_1280x720", false, &four_mods[..], 1280, 720),
            ("win_4mods_1024x640", false, &four_mods[..], 1024, 640),
        ];

        for (name, mac, mods, w, h) in cases {
            window.set_size(PhysicalSize::new(w, h));
            setup_settings(&s, mac, mods);
            let top = render_rgba(&window, w, h);
            let has_bar = scrollbar_visible(&top, w, h);
            if let Some(dir) = &out_dir {
                write_png(&dir.join(format!("{name}_top.png")), w, h, &top);
            }

            // Scroll to the bottom of the Settings body.
            let center = LogicalPosition::new(w as f32 / 2.0, h as f32 / 2.0);
            window.dispatch_event(WindowEvent::PointerMoved { position: center });
            window.dispatch_event(WindowEvent::PointerScrolled { position: center, delta_x: 0.0, delta_y: -4000.0 });
            let bottom = render_rgba(&window, w, h);
            if let Some(dir) = &out_dir {
                write_png(&dir.join(format!("{name}_bottom.png")), w, h, &bottom);
            }

            // Reset scroll back to top before the next scenario.
            window.dispatch_event(WindowEvent::PointerScrolled { position: center, delta_x: 0.0, delta_y: 4000.0 });
            let _ = render_rgba(&window, w, h);

            let changed = top != bottom;
            eprintln!("[settings_layout] {name}: scrollbar_visible={has_bar}, scrolled_changed={changed}");
            if has_bar {
                assert!(changed, "{name}: scrollbar is visible but scrolling did not change rendered pixels");
            }
            if name == "mac_4mods_1280x720" || name == "win_4mods_1024x640" {
                assert!(has_bar, "{name}: expected visible scrollbar when Settings overflows");
                assert!(changed, "{name}: expected scrolling to reveal bottom content");
            }
        }

        if let Some(dir) = &out_dir {
            for (tag, region) in [("ko", Region::Kr), ("ja", Region::Jp), ("zh-CN", Region::Cn), ("zh-TW", Region::Tw)] {
                window.set_size(PhysicalSize::new(1280, 720));
                setup_settings(&s, false, &four_mods);
                apply_language(&s, region);
                let center = LogicalPosition::new(640.0, 360.0);
                window.dispatch_event(WindowEvent::PointerMoved { position: center });
                window.dispatch_event(WindowEvent::PointerScrolled { position: center, delta_x: 0.0, delta_y: -4000.0 });
                let bottom = render_rgba(&window, 1280, 720);
                write_png(&dir.join(format!("settings_{tag}_bottom.png")), 1280, 720, &bottom);
                window.dispatch_event(WindowEvent::PointerScrolled { position: center, delta_x: 0.0, delta_y: 4000.0 });
                let _ = render_rgba(&window, 1280, 720);
            }
            apply_language(&s, Region::En);
        }
    }
}
