//! Pure-Rust launcher background media: H.264 video (mp4 demuxer + OpenH264) and looping WAV music (cpal).
//! No Media Foundation, AVFoundation or GStreamer, so Windows, Wine and macOS share one path.

use std::sync::atomic::{AtomicU8, Ordering};

pub mod music;
pub mod video;

pub use music::Music;
pub use video::{Frame, Video};

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum PlaybackState {
    Playing = 0,
    Paused = 1,
    Stopped = 2,
}

impl PlaybackState {
    fn from_u8(v: u8) -> Self {
        match v {
            0 => Self::Playing,
            1 => Self::Paused,
            _ => Self::Stopped,
        }
    }
}

pub(crate) struct AtomicPlaybackState(AtomicU8);

impl AtomicPlaybackState {
    pub(crate) fn new(state: PlaybackState) -> Self {
        Self(AtomicU8::new(state as u8))
    }

    pub(crate) fn load(&self, order: Ordering) -> PlaybackState {
        PlaybackState::from_u8(self.0.load(order))
    }

    pub(crate) fn set_paused(&self, paused: bool) {
        let target = if paused { PlaybackState::Paused } else { PlaybackState::Playing } as u8;
        let _ = self.0.fetch_update(Ordering::Release, Ordering::Acquire, |cur| {
            if cur == PlaybackState::Stopped as u8 { None } else { Some(target) }
        });
    }

    pub(crate) fn stop(&self) {
        self.0.store(PlaybackState::Stopped as u8, Ordering::Release);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn playback_state_transitions_and_terminal_stop() {
        let state = AtomicPlaybackState::new(PlaybackState::Playing);
        assert_eq!(state.load(Ordering::Acquire), PlaybackState::Playing);
        state.set_paused(true);
        assert_eq!(state.load(Ordering::Acquire), PlaybackState::Paused);
        state.set_paused(false);
        assert_eq!(state.load(Ordering::Acquire), PlaybackState::Playing);
        state.stop();
        assert_eq!(state.load(Ordering::Acquire), PlaybackState::Stopped);
        state.set_paused(false);
        state.set_paused(true);
        assert_eq!(state.load(Ordering::Acquire), PlaybackState::Stopped);
    }
}
