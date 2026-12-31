//! Main-thread bridge for Free Camera, Freeze Time, and Hide HUD (plus safe main-thread XQualityManager refresh).
use std::sync::atomic::{AtomicBool, Ordering::Relaxed};

use super::{
    graphics_fight_fov,
    graphics_live::{Desired, SessionControls},
    graphics_lua::LuaBridge,
    graphics_params::FREE_CAM_SPEED_RANGE,
    graphics_tweaks::QUALITY_SETTINGS_GROUP,
    ok,
};

const BOOTSTRAP: &str = "ascnet-camera-bootstrap";
const SYNC: &str = "ascnet-camera-sync";
const QUALITY_REFRESH: &str = "ascnet-quality-refresh";
const UNINSTALLED: &str = "uninstalled";

static OVERLAY_VISIBLE: AtomicBool = AtomicBool::new(false);

pub(super) fn set_overlay_visible(visible: bool) {
    OVERLAY_VISIBLE.store(visible, Relaxed);
}

#[derive(Default)]
pub(super) struct CameraController {
    boot_queued: bool,
    boot_ready: bool,
    boot_failed: bool,
    boot_seen: u64,
    sync_seen: u64,
    in_flight: bool,
    published_rev: Option<u64>,
    last_error: Option<String>,
    last_free_cam: bool,
    last_hide_hud: bool,
    last_freeze_time: bool,
    quality_refresh_seen: u64,
    quality_refresh_error: Option<String>,
    quality_refresh_pending: bool,
}

#[derive(Debug, Default, PartialEq)]
pub(super) struct SyncOutcome {
    pub rev: u64,
    pub dirty_hide: bool,
    pub dirty_cam: bool,
    pub dirty_freeze: bool,
    pub dirty_speed: bool,
    pub hide_hud: bool,
    pub free_cam: bool,
    pub freeze_time: bool,
    pub speed: Option<f32>,
    pub cam: String,
    pub err: String,
}

#[cfg(test)]
impl SyncOutcome {
    pub(super) fn any_dirty(&self) -> bool {
        self.dirty_hide || self.dirty_cam || self.dirty_freeze || self.dirty_speed
    }
}

fn parse_sync(text: &str) -> SyncOutcome {
    let mut out = SyncOutcome::default();
    for line in text.lines() {
        let Some((k, v)) = line.split_once('=') else { continue };
        match k {
            "rev" => out.rev = v.parse().unwrap_or(0),
            "d_hide" => out.dirty_hide = v == "1",
            "d_cam" => out.dirty_cam = v == "1",
            "d_freeze" => out.dirty_freeze = v == "1",
            "d_speed" => out.dirty_speed = v == "1",
            "hidehud" => out.hide_hud = v == "1",
            "freecam" => out.free_cam = v == "1",
            "freezetime" => out.freeze_time = v == "1",
            "speed" => {
                out.speed = v.parse::<f32>().ok().filter(|s| s.is_finite() && (FREE_CAM_SPEED_RANGE.0..=FREE_CAM_SPEED_RANGE.1).contains(s));
            }
            "cam" => out.cam = v.to_owned(),
            "err" => out.err = v.to_owned(),
            _ => {}
        }
    }
    out
}

/// Applies per-field dirty changes from Lua onto Rust state when the echoed revision matches `session.revision`,
/// preventing a stale in-flight response from clobbering a newer overlay or Settings edit.
fn merge_outcome(outcome: &SyncOutcome, session: &mut SessionControls, desired: &mut Desired) -> bool {
    if outcome.rev != session.revision {
        return false;
    }
    if outcome.dirty_hide {
        session.hide_hud = outcome.hide_hud;
    }
    if outcome.dirty_cam {
        session.free_cam = outcome.free_cam;
    }
    if outcome.dirty_freeze {
        session.freeze_time = outcome.freeze_time;
    }
    if outcome.dirty_speed {
        if let Some(speed) = outcome.speed {
            desired.free_cam_speed = speed;
        }
    }
    true
}

impl CameraController {
    /// Queues a safe main-thread `XQualityManager.Instance:UpdateCurrentQualitySetting()` after an `XQualitySettings.*` write.
    /// Waits (`"pending"`) while `XGlobalIllumination.SceneType` is unset at early boot so the apply is not silently skipped.
    pub(super) fn refresh_quality_settings(&mut self, bridge: &Result<LuaBridge, String>) {
        self.quality_refresh_pending = true;
        let Ok(bridge) = bridge else { return };
        bridge.queue(QUALITY_REFRESH, r#"
local CS = rawget(_G, "CS")
local XLuaUiManager = rawget(_G, "XLuaUiManager")
local qm = CS and CS.XQualityManager and CS.XQualityManager.Instance
if not (qm and XLuaUiManager and XLuaUiManager.New) then return "pending" end
local okGi, sceneType = pcall(function() return CS.XGlobalIllumination and CS.XGlobalIllumination.SceneType end)
if okGi and sceneType ~= nil then
    local okStr, name = pcall(function() return sceneType:ToString() end)
    local label = (okStr and type(name) == "string") and name or tostring(sceneType)
    if label == "None" or label:match("^None%f[^%w]") then return "pending" end
end
qm:UpdateCurrentQualitySetting()
return "refreshed XQualitySettings"
"#.to_owned());
    }

    /// Consumes the latest Lua camera/HUD poll and quality-refresh outcomes, merging accepted hotkey changes into `session`/`desired`.
    pub(super) fn receive(
        &mut self,
        bridge: &Result<LuaBridge, String>,
        session: &mut SessionControls,
        desired: &mut Desired,
        errors: &mut Vec<(String, String)>,
    ) {
        let has_quality_override = desired.overrides.iter().any(|o| o.setting == QUALITY_SETTINGS_GROUP);
        let bridge = match bridge {
            Ok(bridge) => bridge,
            Err(msg) => {
                if session.hide_hud || session.free_cam || session.freeze_time {
                    errors.push(("camera".into(), msg.clone()));
                }
                if self.quality_refresh_pending || has_quality_override {
                    errors.push((QUALITY_SETTINGS_GROUP.into(), msg.clone()));
                }
                return;
            }
        };
        if let Some((seq, result)) = bridge.outcome(BOOTSTRAP) {
            if seq != self.boot_seen {
                self.boot_seen = seq;
                match result {
                    Ok(msg) => {
                        self.boot_failed = false;
                        self.boot_ready = true;
                        crate::diag::log(&msg);
                    }
                    Err(err) => {
                        self.boot_failed = true;
                        self.boot_ready = false;
                        let line = format!("FAILED lua camera/HUD helper: {err}");
                        crate::diag::log(&line);
                        self.last_error = Some(err);
                    }
                }
            }
        }
        if let Some((seq, result)) = bridge.outcome(QUALITY_REFRESH) {
            if seq != self.quality_refresh_seen {
                self.quality_refresh_seen = seq;
                self.quality_refresh_pending = false;
                match result {
                    Ok(msg) => {
                        self.quality_refresh_error = None;
                        if !msg.is_empty() {
                            ok(QUALITY_SETTINGS_GROUP, &msg);
                        }
                    }
                    Err(err) => {
                        self.quality_refresh_error = Some(err);
                    }
                }
            }
        }
        if let Some(err) = &self.quality_refresh_error {
            errors.push((QUALITY_SETTINGS_GROUP.into(), err.clone()));
        }
        if let Some((seq, result)) = bridge.outcome(SYNC) {
            if seq != self.sync_seen {
                self.sync_seen = seq;
                self.in_flight = false;
                match result {
                    Ok(text) if text == UNINSTALLED => {
                        // XLuaEngine.Reload() replaced LuaEnv: re-bootstrap on the next publish.
                        self.published_rev = None;
                        self.boot_ready = false;
                        if !self.boot_failed {
                            self.boot_queued = false;
                        }
                    }
                    Ok(text) => {
                        let outcome = parse_sync(&text);
                        if merge_outcome(&outcome, session, desired) {
                            graphics_fight_fov::set_free_cam_active(session.free_cam);
                            if session.free_cam != self.last_free_cam {
                                self.last_free_cam = session.free_cam;
                                let detail = if session.free_cam {
                                    format!("enabled (camera={:?})", outcome.cam)
                                } else {
                                    "disabled".to_owned()
                                };
                                ok("freecam", &detail);
                            }
                            if session.hide_hud != self.last_hide_hud {
                                self.last_hide_hud = session.hide_hud;
                                ok("hidehud", if session.hide_hud { "enabled" } else { "disabled" });
                            }
                            if session.freeze_time != self.last_freeze_time {
                                self.last_freeze_time = session.freeze_time;
                                ok("freezetime", if session.freeze_time { "enabled" } else { "disabled" });
                            }
                            self.last_error = (!outcome.err.is_empty()).then_some(outcome.err);
                        }
                    }
                    Err(err) => {
                        self.last_error = Some(err);
                    }
                }
            }
        }
        if let Some(err) = &self.last_error {
            errors.push(("camera".into(), err.clone()));
        }
    }

    pub(super) fn publish(&mut self, bridge: &Result<LuaBridge, String>, session: &SessionControls, speed: f32) {
        let Ok(bridge) = bridge else { return };
        if self.boot_failed {
            return;
        }
        if !self.boot_queued {
            bridge.queue(BOOTSTRAP, include_str!("graphics_camera.lua").to_owned());
            self.boot_queued = true;
        }
        if !self.boot_ready || self.in_flight {
            return;
        }
        let overlay_visible = OVERLAY_VISIBLE.load(Relaxed);
        let speed = speed.clamp(FREE_CAM_SPEED_RANGE.0, FREE_CAM_SPEED_RANGE.1);
        let chunk = format!(
            "local b = rawget(_G, '__lucia_camera'); if not (b and b.sync) then return '{UNINSTALLED}' end; return b.sync({}, {}, {}, {}, {}, {:.3}, {})",
            session.revision,
            session.hide_hud,
            session.free_cam,
            session.freeze_time,
            session.free_cam_reset,
            speed,
            overlay_visible,
        );
        bridge.queue(SYNC, chunk);
        self.published_rev = Some(session.revision);
        self.in_flight = true;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_sync_decodes_revision_dirty_bits_speed_and_error() {
        let out = parse_sync("rev=7\nd_hide=1\nd_cam=1\nd_freeze=0\nd_speed=1\nhidehud=1\nfreecam=1\nfreezetime=0\nspeed=14.25\ncam=FightCamera\nerr=\n");
        assert_eq!(out.rev, 7);
        assert!(out.any_dirty() && out.dirty_hide && out.dirty_cam && !out.dirty_freeze && out.dirty_speed);
        assert!(out.hide_hud && out.free_cam && !out.freeze_time);
        assert_eq!(out.speed, Some(14.25));
        assert_eq!(out.cam, "FightCamera");
        assert!(out.err.is_empty());

        let bad = parse_sync("rev=2\nd_hide=0\nd_cam=0\nd_freeze=0\nd_speed=0\nhidehud=0\nfreecam=0\nfreezetime=1\nspeed=999\ncam=\nerr=no active 3D camera found\n");
        assert!(!bad.any_dirty() && !bad.hide_hud && !bad.free_cam && bad.freeze_time);
        assert_eq!(bad.speed, None);
        assert_eq!(bad.err, "no active 3D camera found");
    }

    #[test]
    fn merge_outcome_rejects_stale_revisions_and_merges_per_field_dirty_bits() {
        let mut session = SessionControls { hide_hud: false, free_cam: false, freeze_time: false, free_cam_reset: 0, revision: 3 };
        let mut desired = Desired::default();
        // Stale revision 2 must not clobber newer revision 3.
        let stale = parse_sync("rev=2\nd_hide=1\nd_cam=1\nd_freeze=0\nd_speed=1\nhidehud=1\nfreecam=1\nfreezetime=0\nspeed=25.0\ncam=Main\nerr=\n");
        assert!(!merge_outcome(&stale, &mut session, &mut desired));
        assert!(!session.hide_hud && !session.free_cam && desired.free_cam_speed == 8.0);

        // Matching revision 3 merges only dirty fields, preserving non-dirty fields.
        session.freeze_time = true;
        let fresh = parse_sync("rev=3\nd_hide=1\nd_cam=0\nd_freeze=0\nd_speed=1\nhidehud=1\nfreecam=1\nfreezetime=0\nspeed=25.0\ncam=Main\nerr=\n");
        assert!(merge_outcome(&fresh, &mut session, &mut desired));
        assert!(session.hide_hud && !session.free_cam && session.freeze_time && desired.free_cam_speed == 25.0);
    }
}
