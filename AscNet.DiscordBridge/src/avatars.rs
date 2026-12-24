use std::collections::{HashMap, HashSet};
use std::fs;
use std::io::Cursor;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::Duration;

use anyhow::{Context, Result};
use image::imageops::{self, FilterType};
use image::{ImageFormat, RgbaImage};
use serde::Deserialize;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::TcpListener;
use tokio::sync::{RwLock, Semaphore};
use tracing::{debug, info, warn};

use crate::config::{is_valid_dns_hostname, BridgeConfig};

pub const AVATAR_SIZE: u32 = 128;
pub const FRAMED_PORTRAIT_SIZE: u32 = 90;
pub const DEFAULT_PORTRAIT_ID: u32 = 9_000_001;
const AVATAR_RENDER_VERSION: u32 = 2;
const MAX_FRAME_ZOOM: f32 = 1.25;

const MAX_HTTP_HEADER_BYTES: usize = 4096;
const HTTP_IO_TIMEOUT: Duration = Duration::from_secs(5);
const MAX_CONCURRENT_HTTP: usize = 32;
const MAX_CONCURRENT_COMPOSITES: usize = 2;
const MAX_CACHED_COMPOSITES: usize = 512;
const MAX_PNG_FILE_BYTES: u64 = 512 * 1024;

static TMP_COUNTER: AtomicU64 = AtomicU64::new(1);

pub struct AvatarStore {
    dir: Option<PathBuf>,
    portraits: HashSet<u32>,
    frames: HashSet<u32>,
    titles: HashMap<i32, String>,
    static_base_url: Option<String>,
    dynamic_base_url: RwLock<Option<String>>,
    composite_sem: Arc<Semaphore>,
    cached_count: AtomicUsize,
}

impl AvatarStore {
    pub fn load(config: &BridgeConfig) -> Self {
        let mut portraits = HashSet::new();
        let mut frames = HashSet::new();
        let mut titles = HashMap::new();
        let mut existing_cache = 0usize;

        if let Some(ref dir) = config.avatars_dir {
            portraits = scan_png_ids(&dir.join("portraits"));
            frames = scan_png_ids(&dir.join("frames"));
            titles = load_titles(&dir.join("titles.json"));
            let cache_dir = dir.join("cache");
            if let Err(err) = fs::create_dir_all(&cache_dir) {
                warn!("could not create avatar cache dir {}: {err}", cache_dir.display());
            } else if let Ok(entries) = fs::read_dir(&cache_dir) {
                let current_suffix = format!("_v{AVATAR_RENDER_VERSION}.png");
                for entry in entries.flatten() {
                    let path = entry.path();
                    let Some(name) = path.file_name().and_then(|s| s.to_str()) else {
                        continue;
                    };
                    if name.ends_with(&current_suffix) {
                        existing_cache += 1;
                    } else if name.ends_with(".png") || name.starts_with(".tmp.") {
                        let _ = fs::remove_file(&path);
                    }
                }
            }
            info!(
                "loaded avatar assets from {} ({} portraits, {} frames, {} titles, {} cached)",
                dir.display(),
                portraits.len(),
                frames.len(),
                titles.len(),
                existing_cache
            );
        }

        Self {
            dir: config.avatars_dir.clone(),
            portraits,
            frames,
            titles,
            static_base_url: config.avatar_base_url.clone(),
            dynamic_base_url: RwLock::new(None),
            composite_sem: Arc::new(Semaphore::new(MAX_CONCURRENT_COMPOSITES)),
            cached_count: AtomicUsize::new(existing_cache),
        }
    }

    pub fn has_portraits(&self) -> bool {
        self.dir.is_some() && !self.portraits.is_empty()
    }

    pub fn title_for(&self, nameplate_id: i32) -> Option<&str> {
        if nameplate_id <= 0 {
            return None;
        }
        self.titles.get(&nameplate_id).map(String::as_str)
    }

    pub async fn set_dynamic_base_url(&self, base_url: Option<String>) {
        *self.dynamic_base_url.write().await = base_url;
    }

    pub async fn avatar_url(&self, portrait_id: i32, frame_id: i32) -> Option<String> {
        if !self.has_portraits() {
            return None;
        }
        let pid = u32::try_from(portrait_id)
            .ok()
            .filter(|id| *id > 0 && self.portraits.contains(id))
            .or_else(|| self.portraits.contains(&DEFAULT_PORTRAIT_ID).then_some(DEFAULT_PORTRAIT_ID))?;

        let base = match self.static_base_url.as_deref() {
            Some(url) => url.to_string(),
            None => self.dynamic_base_url.read().await.clone()?,
        };

        let fid = u32::try_from(frame_id)
            .ok()
            .filter(|id| *id > 0 && self.frames.contains(id));

        match fid {
            Some(fid) => Some(format!(
                "{base}/avatar/{pid}/{fid}.png?v={AVATAR_RENDER_VERSION}"
            )),
            None => Some(format!("{base}/avatar/{pid}.png")),
        }
    }

    pub async fn render_avatar_png(
        &self,
        portrait_id: u32,
        frame_id: Option<u32>,
    ) -> Result<Option<Vec<u8>>> {
        let Some(ref dir) = self.dir else {
            return Ok(None);
        };
        if !self.portraits.contains(&portrait_id) {
            return Ok(None);
        }

        let portrait_path = dir.join("portraits").join(format!("{portrait_id}.png"));
        let Some(fid) = frame_id.filter(|&id| id > 0) else {
            return read_bounded_png(&portrait_path).await;
        };
        if !self.frames.contains(&fid) {
            return Ok(None);
        }

        let cache_dir = dir.join("cache");
        let cache_path = cache_dir.join(format!("{portrait_id}_{fid}_v{AVATAR_RENDER_VERSION}.png"));
        if let Ok(Some(cached)) = read_bounded_png(&cache_path).await {
            return Ok(Some(cached));
        }

        let frame_path = dir.join("frames").join(format!("{fid}.png"));
        // Hold permit across spawn_blocking so timed-out HTTP requests cannot pile up Lanczos3 work.
        let permit = Arc::clone(&self.composite_sem)
            .acquire_owned()
            .await
            .context("avatar composite semaphore closed")?;
        let png = tokio::task::spawn_blocking(move || {
            let _permit = permit;
            composite_portrait_and_frame(&portrait_path, &frame_path)
        })
        .await
        .context("avatar composite task panicked")??;

        if self.cached_count.load(Ordering::Relaxed) < MAX_CACHED_COMPOSITES {
            let seq = TMP_COUNTER.fetch_add(1, Ordering::Relaxed);
            let tmp_path = cache_dir.join(format!(".tmp.{portrait_id}_{fid}.{seq}"));
            match tokio::fs::write(&tmp_path, &png).await {
                Ok(()) => match tokio::fs::rename(&tmp_path, &cache_path).await {
                    Ok(()) => {
                        self.cached_count.fetch_add(1, Ordering::Relaxed);
                    }
                    Err(_) => {
                        let _ = tokio::fs::remove_file(&tmp_path).await;
                    }
                },
                Err(_) => {
                    let _ = tokio::fs::remove_file(&tmp_path).await;
                }
            }
        }
        Ok(Some(png))
    }
}

fn scan_png_ids(dir: &Path) -> HashSet<u32> {
    let mut ids = HashSet::new();
    let Ok(entries) = fs::read_dir(dir) else {
        return ids;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        if path.extension().and_then(|e| e.to_str()) != Some("png") {
            continue;
        }
        let Some(stem) = path.file_stem().and_then(|s| s.to_str()) else {
            continue;
        };
        if !stem.is_empty() && stem.chars().all(|c| c.is_ascii_digit()) {
            if let Ok(id) = stem.parse::<u32>() {
                if id > 0 {
                    ids.insert(id);
                }
            }
        }
    }
    ids
}

fn load_titles(path: &Path) -> HashMap<i32, String> {
    let Ok(text) = fs::read_to_string(path) else {
        return HashMap::new();
    };
    let Ok(raw) = serde_json::from_str::<HashMap<String, String>>(&text) else {
        warn!("failed to parse {}", path.display());
        return HashMap::new();
    };
    let mut out = HashMap::with_capacity(raw.len());
    for (k, v) in raw {
        let trimmed = v.trim();
        if trimmed.is_empty() {
            continue;
        }
        if let Ok(id) = k.parse::<i32>() {
            if id > 0 {
                out.insert(id, trimmed.to_string());
            }
        }
    }
    out
}

async fn read_bounded_png(path: &Path) -> Result<Option<Vec<u8>>> {
    let meta = match tokio::fs::metadata(path).await {
        Ok(m) if m.is_file() && m.len() > 0 && m.len() <= MAX_PNG_FILE_BYTES => m,
        _ => return Ok(None),
    };
    let mut bytes = Vec::with_capacity(meta.len() as usize);
    let file = tokio::fs::File::open(path).await?;
    file.take(MAX_PNG_FILE_BYTES + 1).read_to_end(&mut bytes).await?;
    if bytes.is_empty() || bytes.len() as u64 > MAX_PNG_FILE_BYTES {
        return Ok(None);
    }
    Ok(Some(bytes))
}

/// Computes a centered zoom factor (1.0..=1.25) so PGR frames with transparent
/// outer margins fill Discord's circular avatar slot at full size.
fn compute_frame_zoom(frame: &RgbaImage) -> f32 {
    let (w, h) = frame.dimensions();
    if w == 0 || h == 0 {
        return 1.0;
    }
    let cx = (w as f32 - 1.0) * 0.5;
    let cy = (h as f32 - 1.0) * 0.5;
    let half = (w.min(h) as f32 - 1.0) * 0.5;
    if half <= 0.0 {
        return 1.0;
    }
    let mut radii = Vec::with_capacity((w as usize).saturating_mul(h as usize) / 4);
    for (x, y, px) in frame.enumerate_pixels() {
        if px[3] > 64 {
            let dx = x as f32 - cx;
            let dy = y as f32 - cy;
            radii.push(dx.hypot(dy));
        }
    }
    if radii.is_empty() {
        return 1.0;
    }
    radii.sort_unstable_by(|a, b| a.total_cmp(b));
    let r92 = radii[(radii.len() - 1) * 92 / 100];
    if r92 <= 1.0 {
        return 1.0;
    }
    (half / r92).clamp(1.0, MAX_FRAME_ZOOM)
}

pub fn composite_portrait_and_frame(portrait_path: &Path, frame_path: &Path) -> Result<Vec<u8>> {
    let portrait = image::open(portrait_path)
        .with_context(|| format!("failed to decode portrait {}", portrait_path.display()))?
        .to_rgba8();
    let frame = image::open(frame_path)
        .with_context(|| format!("failed to decode frame {}", frame_path.display()))?
        .to_rgba8();

    let zoom = compute_frame_zoom(&frame);
    let portrait_sz = ((FRAMED_PORTRAIT_SIZE as f32 * zoom).round() as u32).max(1);
    let frame_sz = ((AVATAR_SIZE as f32 * zoom).round() as u32).max(AVATAR_SIZE);

    let scaled_portrait =
        imageops::resize(&portrait, portrait_sz, portrait_sz, FilterType::Lanczos3);
    let scaled_frame = if frame.width() == frame_sz && frame.height() == frame_sz {
        frame
    } else {
        imageops::resize(&frame, frame_sz, frame_sz, FilterType::Lanczos3)
    };

    let mut canvas = RgbaImage::new(AVATAR_SIZE, AVATAR_SIZE);
    let p_off = (AVATAR_SIZE as i64 - portrait_sz as i64) / 2;
    let f_off = (AVATAR_SIZE as i64 - frame_sz as i64) / 2;
    imageops::overlay(&mut canvas, &scaled_portrait, p_off, p_off);
    imageops::overlay(&mut canvas, &scaled_frame, f_off, f_off);

    let mut out = Cursor::new(Vec::with_capacity(16 * 1024));
    canvas.write_to(&mut out, ImageFormat::Png)?;
    Ok(out.into_inner())
}

#[derive(Debug, PartialEq, Eq)]
enum AvatarRoute {
    Health,
    Portrait(u32),
    Framed { portrait: u32, frame: u32 },
}

fn parse_avatar_route(raw_target: &str) -> Option<AvatarRoute> {
    let path = raw_target.split('?').next().unwrap_or(raw_target);
    if path == "/health" {
        return Some(AvatarRoute::Health);
    }
    let rest = path.strip_prefix("/avatar/")?;
    let rest = rest.strip_suffix(".png")?;
    if let Some((pid_str, fid_str)) = rest.split_once('/') {
        if fid_str.contains('/') {
            return None;
        }
        let pid = parse_pos_u32(pid_str)?;
        let fid = parse_pos_u32(fid_str)?;
        return Some(AvatarRoute::Framed {
            portrait: pid,
            frame: fid,
        });
    }
    Some(AvatarRoute::Portrait(parse_pos_u32(rest)?))
}

fn parse_pos_u32(s: &str) -> Option<u32> {
    if s.is_empty() || !s.chars().all(|c| c.is_ascii_digit()) {
        return None;
    }
    s.parse::<u32>().ok().filter(|&v| v > 0)
}

pub async fn run_avatar_http_server(store: Arc<AvatarStore>, listen_addr: String) {
    let listener = match TcpListener::bind(&listen_addr).await {
        Ok(l) => l,
        Err(err) => {
            warn!("failed to bind avatar HTTP server on {listen_addr}: {err}");
            return;
        }
    };
    info!("avatar HTTP server listening on http://{listen_addr}");
    let sem = Arc::new(Semaphore::new(MAX_CONCURRENT_HTTP));

    loop {
        let Ok((stream, _peer)) = listener.accept().await else {
            tokio::time::sleep(Duration::from_millis(100)).await;
            continue;
        };
        let Ok(permit) = Arc::clone(&sem).try_acquire_owned() else {
            continue;
        };
        let store = Arc::clone(&store);
        tokio::spawn(async move {
            let _permit = permit;
            let _ = tokio::time::timeout(HTTP_IO_TIMEOUT, handle_http_conn(stream, store)).await;
        });
    }
}

async fn handle_http_conn<S: AsyncRead + AsyncWrite + Unpin>(
    mut stream: S,
    store: Arc<AvatarStore>,
) -> Result<()> {
    let mut buf = Vec::with_capacity(512);
    let mut chunk = [0u8; 512];
    loop {
        let n = stream.read(&mut chunk).await?;
        if n == 0 {
            return Ok(());
        }
        buf.extend_from_slice(&chunk[..n]);
        if buf.len() > MAX_HTTP_HEADER_BYTES {
            write_text_response(
                &mut stream,
                "431 Request Header Fields Too Large",
                "",
                "too large\n",
                false,
            )
            .await?;
            return Ok(());
        }
        if buf.windows(4).any(|w| w == b"\r\n\r\n") {
            break;
        }
    }

    let line_end = buf
        .iter()
        .position(|&b| b == b'\r' || b == b'\n')
        .unwrap_or(buf.len());
    let first_line = std::str::from_utf8(&buf[..line_end]).unwrap_or("");
    let mut parts = first_line.split_whitespace();
    let method = parts.next().unwrap_or("");
    let target = parts.next().unwrap_or("");

    let head_only = match method {
        "GET" => false,
        "HEAD" => true,
        _ => {
            write_text_response(
                &mut stream,
                "405 Method Not Allowed",
                "Allow: GET, HEAD\r\n",
                "method not allowed\n",
                false,
            )
            .await?;
            return Ok(());
        }
    };

    let Some(route) = parse_avatar_route(target) else {
        write_text_response(&mut stream, "404 Not Found", "", "not found\n", head_only).await?;
        return Ok(());
    };

    match route {
        AvatarRoute::Health => {
            write_text_response(&mut stream, "200 OK", "", "ok\n", head_only).await?;
        }
        AvatarRoute::Portrait(pid) => match store.render_avatar_png(pid, None).await {
            Ok(Some(png)) => write_png_response(&mut stream, &png, head_only).await?,
            Ok(None) => {
                write_text_response(&mut stream, "404 Not Found", "", "not found\n", head_only)
                    .await?
            }
            Err(err) => {
                debug!("avatar portrait {pid} render error: {err:#}");
                write_text_response(
                    &mut stream,
                    "500 Internal Server Error",
                    "",
                    "error\n",
                    head_only,
                )
                .await?;
            }
        },
        AvatarRoute::Framed { portrait, frame } => {
            match store.render_avatar_png(portrait, Some(frame)).await {
                Ok(Some(png)) => write_png_response(&mut stream, &png, head_only).await?,
                Ok(None) => {
                    write_text_response(&mut stream, "404 Not Found", "", "not found\n", head_only)
                        .await?
                }
                Err(err) => {
                    debug!("avatar {portrait}/{frame} render error: {err:#}");
                    write_text_response(
                        &mut stream,
                        "500 Internal Server Error",
                        "",
                        "error\n",
                        head_only,
                    )
                    .await?;
                }
            }
        }
    }
    Ok(())
}

async fn write_text_response<S: AsyncWrite + Unpin>(
    stream: &mut S,
    status: &str,
    extra_headers: &str,
    body: &str,
    head_only: bool,
) -> Result<()> {
    let header = format!(
        "HTTP/1.1 {status}\r\n{extra_headers}Content-Type: text/plain; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    stream.write_all(header.as_bytes()).await?;
    if !head_only {
        stream.write_all(body.as_bytes()).await?;
    }
    stream.flush().await?;
    Ok(())
}

async fn write_png_response<S: AsyncWrite + Unpin>(
    stream: &mut S,
    png: &[u8],
    head_only: bool,
) -> Result<()> {
    let header = format!(
        "HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {}\r\nCache-Control: public, max-age=604800, immutable\r\nConnection: close\r\n\r\n",
        png.len()
    );
    stream.write_all(header.as_bytes()).await?;
    if !head_only {
        stream.write_all(png).await?;
    }
    stream.flush().await?;
    Ok(())
}

#[derive(Debug, Deserialize)]
struct QuickTunnelResponse {
    hostname: String,
}

fn validate_tunnel_hostname(raw: &str) -> Option<String> {
    let trimmed = raw
        .trim()
        .strip_prefix("https://")
        .unwrap_or(raw.trim())
        .trim_end_matches('/');
    if is_valid_dns_hostname(trimmed) {
        Some(format!("https://{trimmed}"))
    } else {
        None
    }
}

pub async fn run_cloudflared_watcher(store: Arc<AvatarStore>, metrics_url: String) {
    let client = match reqwest::Client::builder()
        .timeout(Duration::from_secs(5))
        .redirect(reqwest::redirect::Policy::none())
        .no_proxy()
        .build()
    {
        Ok(c) => c,
        Err(err) => {
            warn!("failed to build HTTP client for cloudflared watcher: {err}");
            return;
        }
    };

    let mut last_url: Option<String> = None;
    let mut fast_retries = 15u32;

    loop {
        match client.get(&metrics_url).send().await {
            Ok(resp) if resp.status().is_success() => {
                if let Ok(parsed) = resp.json::<QuickTunnelResponse>().await {
                    if let Some(url) = validate_tunnel_hostname(&parsed.hostname) {
                        if last_url.as_deref() != Some(url.as_str()) {
                            info!("discovered cloudflared avatar base URL: {url}");
                            store.set_dynamic_base_url(Some(url.clone())).await;
                            last_url = Some(url);
                        }
                        fast_retries = 0;
                    }
                }
            }
            Ok(resp) => {
                debug!("cloudflared metrics {} returned HTTP {}", metrics_url, resp.status());
            }
            Err(err) => {
                debug!("cloudflared metrics poll failed: {}", err.without_url());
            }
        }

        let delay = if last_url.is_none() && fast_retries > 0 {
            fast_retries -= 1;
            Duration::from_secs(2)
        } else {
            Duration::from_secs(30)
        };
        tokio::time::sleep(delay).await;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use image::Rgba;

    #[test]
    fn route_parser_accepts_valid_and_rejects_traversal() {
        assert_eq!(parse_avatar_route("/health"), Some(AvatarRoute::Health));
        assert_eq!(
            parse_avatar_route("/avatar/9000001.png"),
            Some(AvatarRoute::Portrait(9000001))
        );
        assert_eq!(
            parse_avatar_route("/avatar/9010103/9090008.png?v=1"),
            Some(AvatarRoute::Framed {
                portrait: 9010103,
                frame: 9090008
            })
        );
        assert_eq!(parse_avatar_route("/avatar/0.png"), None);
        assert_eq!(parse_avatar_route("/avatar/9000001/0.png"), None);
        assert_eq!(parse_avatar_route("/avatar/../etc/passwd.png"), None);
        assert_eq!(parse_avatar_route("/avatar/1/2/3.png"), None);
        assert_eq!(parse_avatar_route("/"), None);
    }

    #[test]
    fn tunnel_hostname_validation_strips_scheme_and_rejects_injection() {
        assert_eq!(
            validate_tunnel_hostname("foo-bar.trycloudflare.com"),
            Some("https://foo-bar.trycloudflare.com".into())
        );
        assert_eq!(
            validate_tunnel_hostname("https://avatars.example.com/"),
            Some("https://avatars.example.com".into())
        );
        assert_eq!(validate_tunnel_hostname("evil.com/path"), None);
        assert_eq!(validate_tunnel_hostname("localhost"), None);
        assert_eq!(validate_tunnel_hostname("."), None);
        assert_eq!(validate_tunnel_hostname(".."), None);
        assert_eq!(validate_tunnel_hostname("-.example.com"), None);
        assert_eq!(validate_tunnel_hostname("foo..bar.com"), None);
        assert_eq!(validate_tunnel_hostname(".example.com"), None);
        assert_eq!(validate_tunnel_hostname(""), None);
    }

    #[test]
    fn composite_overlays_frame_over_scaled_portrait() {
        let tmp = std::env::temp_dir().join(format!(
            "ascnet_avatar_test_{}",
            TMP_COUNTER.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = fs::remove_dir_all(&tmp);
        fs::create_dir_all(&tmp).unwrap();

        let p_path = tmp.join("p.png");
        let f_path = tmp.join("f.png");

        // Solid red portrait
        let portrait = RgbaImage::from_pixel(128, 128, Rgba([255, 0, 0, 255]));
        portrait.save(&p_path).unwrap();

        // Transparent frame with solid blue outer border
        let mut frame = RgbaImage::from_pixel(128, 128, Rgba([0, 0, 0, 0]));
        for x in 0..128 {
            frame.put_pixel(x, 0, Rgba([0, 0, 255, 255]));
            frame.put_pixel(x, 127, Rgba([0, 0, 255, 255]));
        }
        frame.save(&f_path).unwrap();

        let bytes = composite_portrait_and_frame(&p_path, &f_path).unwrap();
        let decoded = image::load_from_memory(&bytes).unwrap().to_rgba8();
        assert_eq!(decoded.dimensions(), (AVATAR_SIZE, AVATAR_SIZE));
        // Center is portrait (red)
        assert_eq!(*decoded.get_pixel(64, 64), Rgba([255, 0, 0, 255]));
        // Outer top border is frame (blue)
        assert_eq!(*decoded.get_pixel(64, 0), Rgba([0, 0, 255, 255]));
        // Margin between frame border and scaled portrait (at y=5, x=64) is transparent
        assert_eq!(decoded.get_pixel(64, 5)[3], 0);

        // Padded circular ring frame (r=50) should auto-zoom closer to the 128x128 edge
        let mut padded_frame = RgbaImage::from_pixel(128, 128, Rgba([0, 0, 0, 0]));
        for y in 0..128u32 {
            for x in 0..128u32 {
                let r = (x as f32 - 63.5).hypot(y as f32 - 63.5);
                if (46.0..=51.0).contains(&r) {
                    padded_frame.put_pixel(x, y, Rgba([0, 255, 0, 255]));
                }
            }
        }
        assert!(compute_frame_zoom(&padded_frame) > 1.2);
        assert_eq!(compute_frame_zoom(&RgbaImage::new(0, 0)), 1.0);
        assert_eq!(compute_frame_zoom(&RgbaImage::new(1, 1)), 1.0);
        assert_eq!(compute_frame_zoom(&RgbaImage::from_pixel(128, 128, Rgba([0, 0, 0, 0]))), 1.0);
        assert!(compute_frame_zoom(&RgbaImage::from_pixel(128, 64, Rgba([255, 255, 255, 255]))) >= 1.0);

        let padded_path = tmp.join("padded_frame.png");
        padded_frame.save(&padded_path).unwrap();
        let zoomed_bytes = composite_portrait_and_frame(&p_path, &padded_path).unwrap();
        let zoomed = image::load_from_memory(&zoomed_bytes).unwrap().to_rgba8();
        assert_eq!(zoomed.dimensions(), (AVATAR_SIZE, AVATAR_SIZE));
        assert_eq!(*zoomed.get_pixel(64, 64), Rgba([255, 0, 0, 255]));
        // Zoomed green ring (r=46..51 * ~1.25 = 57.5..63.75) now reaches near y=2 (r≈61.5)
        assert!(zoomed.get_pixel(64, 2)[1] > 180 && zoomed.get_pixel(64, 2)[3] > 180);

        let _ = fs::remove_dir_all(&tmp);
    }

    #[tokio::test]
    async fn avatar_store_resolves_urls_titles_and_caches_composites() {
        let tmp = std::env::temp_dir().join(format!(
            "ascnet_avatar_store_test_{}",
            TMP_COUNTER.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = fs::remove_dir_all(&tmp);
        fs::create_dir_all(tmp.join("portraits")).unwrap();
        fs::create_dir_all(tmp.join("frames")).unwrap();

        RgbaImage::from_pixel(128, 128, Rgba([200, 10, 10, 255]))
            .save(tmp.join("portraits/9000001.png"))
            .unwrap();
        RgbaImage::from_pixel(128, 128, Rgba([10, 200, 10, 255]))
            .save(tmp.join("portraits/9010103.png"))
            .unwrap();
        RgbaImage::from_pixel(128, 128, Rgba([0, 0, 255, 128]))
            .save(tmp.join("frames/9090008.png"))
            .unwrap();
        fs::write(
            tmp.join("titles.json"),
            r#"{"17064501": "Night Sovereign", "17000000": "  "}"#,
        )
        .unwrap();

        let store = AvatarStore {
            dir: Some(tmp.clone()),
            portraits: scan_png_ids(&tmp.join("portraits")),
            frames: scan_png_ids(&tmp.join("frames")),
            titles: load_titles(&tmp.join("titles.json")),
            static_base_url: Some("https://avatars.example.com".into()),
            dynamic_base_url: RwLock::new(None),
            composite_sem: Arc::new(Semaphore::new(MAX_CONCURRENT_COMPOSITES)),
            cached_count: AtomicUsize::new(0),
        };
        fs::create_dir_all(tmp.join("cache")).unwrap();

        assert_eq!(store.title_for(17064501), Some("Night Sovereign"));
        assert_eq!(store.title_for(0), None);
        assert_eq!(store.title_for(17000000), None);

        assert_eq!(
            store.avatar_url(9010103, 9090008).await.as_deref(),
            Some("https://avatars.example.com/avatar/9010103/9090008.png?v=2")
        );
        assert_eq!(
            store.avatar_url(9010103, 0).await.as_deref(),
            Some("https://avatars.example.com/avatar/9010103.png")
        );
        // Unknown portrait falls back to default Gray Raven portrait
        assert_eq!(
            store.avatar_url(9999999, 9999999).await.as_deref(),
            Some("https://avatars.example.com/avatar/9000001.png")
        );

        let png = store.render_avatar_png(9010103, Some(9090008)).await.unwrap().unwrap();
        assert!(png.starts_with(b"\x89PNG\r\n\x1a\n"));
        assert!(tmp.join("cache/9010103_9090008_v2.png").is_file());
        // Unknown portrait/frame returns None (404)
        assert!(store.render_avatar_png(9999999, None).await.unwrap().is_none());
        assert!(store.render_avatar_png(9010103, Some(9999999)).await.unwrap().is_none());

        // End-to-end HTTP wire check via in-memory duplex streams
        let store_arc = Arc::new(store);
        async fn http_req(store: Arc<AvatarStore>, req: &str) -> Vec<u8> {
            let (mut client, server) = tokio::io::duplex(64 * 1024);
            let h = tokio::spawn(handle_http_conn(server, store));
            client.write_all(req.as_bytes()).await.unwrap();
            let mut resp = Vec::new();
            client.read_to_end(&mut resp).await.unwrap();
            h.await.unwrap().unwrap();
            resp
        }

        let r_ok = http_req(
            Arc::clone(&store_arc),
            "GET /avatar/9010103/9090008.png HTTP/1.1\r\nHost: localhost\r\n\r\n",
        )
        .await;
        assert!(r_ok.starts_with(b"HTTP/1.1 200 OK\r\n"));
        assert!(r_ok.windows(8).any(|w| w == b"\x89PNG\r\n\x1a\n"));

        let r_head = http_req(
            Arc::clone(&store_arc),
            "HEAD /avatar/9010103.png HTTP/1.1\r\nHost: localhost\r\n\r\n",
        )
        .await;
        assert!(r_head.starts_with(b"HTTP/1.1 200 OK\r\n"));
        assert!(!r_head.windows(8).any(|w| w == b"\x89PNG\r\n\x1a\n"));

        let r_404 = http_req(
            Arc::clone(&store_arc),
            "GET /avatar/9999999.png HTTP/1.1\r\nHost: localhost\r\n\r\n",
        )
        .await;
        assert!(r_404.starts_with(b"HTTP/1.1 404 Not Found\r\n"));

        let r_health = http_req(
            Arc::clone(&store_arc),
            "GET /health HTTP/1.1\r\nHost: localhost\r\n\r\n",
        )
        .await;
        assert!(r_health.starts_with(b"HTTP/1.1 200 OK\r\n"));
        assert!(r_health.ends_with(b"\r\n\r\nok\n"));

        let r_405 = http_req(
            Arc::clone(&store_arc),
            "POST /avatar/9010103.png HTTP/1.1\r\nHost: localhost\r\n\r\n",
        )
        .await;
        assert!(r_405.starts_with(b"HTTP/1.1 405 Method Not Allowed\r\n"));
        assert!(String::from_utf8_lossy(&r_405).contains("Allow: GET, HEAD\r\n"));

        let huge_req = format!("GET /health HTTP/1.1\r\nX-Pad: {}\r\n\r\n", "a".repeat(5000));
        let r_431 = http_req(Arc::clone(&store_arc), &huge_req).await;
        assert!(r_431.starts_with(b"HTTP/1.1 431 Request Header Fields Too Large\r\n"));

        let _ = fs::remove_dir_all(&tmp);
    }
}
