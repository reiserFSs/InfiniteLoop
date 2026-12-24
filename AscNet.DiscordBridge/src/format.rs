use std::collections::HashMap;

const MAX_WEBHOOK_USERNAME_CHARS: usize = 80;
const MAX_GUILD_TAG_CHARS: usize = 20;
const MAX_TITLE_CHARS: usize = 60;
const MAX_DISCORD_CONTENT_CHARS: usize = 1900;
const MAX_PGR_NICKNAME_CHARS: usize = 32;
const MAX_PGR_CONTENT_CHARS: usize = 200;

fn is_unicode_format_char(ch: char) -> bool {
    matches!(
        ch,
        '\u{00AD}'
            | '\u{061C}'
            | '\u{180E}'
            | '\u{200B}'..='\u{200F}'
            | '\u{202A}'..='\u{202E}'
            | '\u{2060}'..='\u{206F}'
            | '\u{FEFF}'
    )
}

/// Strips `<...>` Unity rich-text tags, control characters, and Unicode format/bidi characters.
pub fn strip_tags_and_controls(input: &str, keep_newlines: bool) -> String {
    let mut cleaned = input.to_string();
    for _ in 0..4 {
        let next = strip_angle_tag_pass(&cleaned);
        if next.len() == cleaned.len() {
            break;
        }
        cleaned = next;
    }
    let mut out = String::with_capacity(cleaned.len());
    for ch in cleaned.chars() {
        if ch == '<' || ch == '>' {
            continue;
        }
        if ch == '\n' && keep_newlines {
            out.push('\n');
            continue;
        }
        if ch == '\r' || ch == '\t' || ch == '\n' {
            out.push(' ');
            continue;
        }
        if ch.is_control() || is_unicode_format_char(ch) {
            continue;
        }
        out.push(ch);
    }
    out
}

fn strip_angle_tag_pass(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut chars = s.chars().peekable();
    while let Some(c) = chars.next() {
        if c == '<' {
            let mut buf = String::from('<');
            let mut closed = false;
            while let Some(&next_ch) = chars.peek() {
                if next_ch == '<' {
                    break;
                }
                let inner = chars.next().unwrap();
                buf.push(inner);
                if inner == '>' {
                    closed = true;
                    break;
                }
                if buf.len() > 64 {
                    break;
                }
            }
            if !closed {
                out.push_str(&buf);
            }
        } else {
            out.push(c);
        }
    }
    out
}

fn fold_gm_char(c: char) -> char {
    match c {
        'Ｇ' | 'ｇ' => 'g',
        'Ｍ' | 'ｍ' | 'Μ' | 'μ' | 'М' | 'м' => 'm',
        '［' | '【' | '〔' | '（' | '(' => '[',
        '］' | '】' | '〕' | '）' | ')' => ']',
        other => other.to_ascii_lowercase(),
    }
}

/// Strips spoofed leading `[GM]` / `[ GM ]` / `【GM】` / `(GM)` prefixes matching `P2PBridge.StripSpoofedGmPrefix`.
pub fn strip_spoofed_gm_prefix(input: &str) -> String {
    let mut current = input.trim_start();
    loop {
        let mut iter = current.char_indices();
        let Some((_, open)) = iter.next() else {
            break;
        };
        if fold_gm_char(open) != '[' {
            break;
        }
        let mut state = 0u8; // 0 = before G, 1 = before M, 2 = before ]
        let mut end_byte = None;
        for (idx, ch) in iter {
            if ch.is_whitespace() || is_unicode_format_char(ch) {
                continue;
            }
            let folded = fold_gm_char(ch);
            match (state, folded) {
                (0, 'g') => state = 1,
                (1, 'm') => state = 2,
                (2, ']') => {
                    end_byte = Some(idx + ch.len_utf8());
                    break;
                }
                _ => break,
            }
        }
        if let Some(next_start) = end_byte {
            current = current[next_start..].trim_start();
            continue;
        }
        break;
    }
    current.to_string()
}

fn clamp_chars(s: &str, max_chars: usize) -> String {
    s.chars().take(max_chars).collect()
}

fn break_banned_word_ci(input: &str, needle_lower: &str) -> String {
    let mut out = String::with_capacity(input.len() + 8);
    let chars: Vec<char> = input.chars().collect();
    let needle: Vec<char> = needle_lower.chars().collect();
    let n = needle.len();
    let mut i = 0;
    while i < chars.len() {
        if i + n <= chars.len()
            && chars[i..i + n]
                .iter()
                .zip(&needle)
                .all(|(a, b)| a.to_ascii_lowercase() == *b)
        {
            out.push(chars[i]);
            out.push('\u{200B}');
            i += 1;
        } else {
            out.push(chars[i]);
            i += 1;
        }
    }
    out
}

/// Sanitizes a guild name for bracketed display inside a webhook username.
fn sanitize_guild_tag(raw_guild: &str) -> Option<String> {
    let cleaned = strip_spoofed_gm_prefix(&strip_tags_and_controls(raw_guild, false))
        .replace("```", "")
        .replace(['[', ']', '［', '］', '【', '】', '〔', '〕'], "")
        .trim()
        .to_string();
    if cleaned.is_empty() {
        return None;
    }
    let clamped = clamp_chars(&cleaned, MAX_GUILD_TAG_CHARS)
        .trim()
        .to_string();
    if clamped.is_empty() || strip_spoofed_gm_prefix(&format!("[{clamped}]")).is_empty() {
        None
    } else {
        Some(clamped)
    }
}

/// Formats a PGR player's display name for a Discord Webhook `username`.
/// Enforces Discord webhook rules (2..=80 chars, no `clyde`/`discord`, no ```` ``` ````).
pub fn sanitize_webhook_username(
    raw_name: &str,
    peer_id: &str,
    is_gm: bool,
    channel_tag: Option<i32>,
    guild_name: Option<&str>,
) -> String {
    let clean = strip_spoofed_gm_prefix(&strip_tags_and_controls(raw_name, false))
        .replace("```", "")
        .trim()
        .to_string();

    let base = if clean.is_empty() {
        let prefix: String = peer_id.chars().take(8).collect();
        if prefix.is_empty() {
            "Commandant".to_string()
        } else {
            format!("Peer-{prefix}")
        }
    } else {
        clean
    };

    let mut prefix_parts: Vec<String> = Vec::with_capacity(3);
    if let Some(ch) = channel_tag {
        prefix_parts.push(format!("[CH{ch}]"));
    }
    if let Some(guild) = guild_name.and_then(sanitize_guild_tag) {
        prefix_parts.push(format!("[{guild}]"));
    }
    if is_gm {
        prefix_parts.push("[GM]".to_string());
    }
    let tagged = if prefix_parts.is_empty() {
        base
    } else {
        format!("{} {base}", prefix_parts.join(" "))
    };

    let mut safe = break_banned_word_ci(&tagged, "discord");
    safe = break_banned_word_ci(&safe, "clyde");
    safe = clamp_chars(&safe, MAX_WEBHOOK_USERNAME_CHARS)
        .trim()
        .to_string();
    if safe.eq_ignore_ascii_case("everyone") || safe.eq_ignore_ascii_case("here") {
        safe.push('_');
    }
    if safe.chars().count() < 2 {
        safe.push('_');
    }
    safe
}

/// Formats a PGR nameplate title as a subtle Discord subtext line (`-# Title`).
pub fn format_pgr_title_line(raw_title: &str) -> Option<String> {
    let cleaned = strip_tags_and_controls(raw_title, false).trim().to_string();
    if cleaned.is_empty() {
        return None;
    }
    let mut safe = break_banned_word_ci(&cleaned, "@everyone");
    safe = break_banned_word_ci(&safe, "@here");
    let clamped = clamp_chars(&safe, MAX_TITLE_CHARS).trim().to_string();
    if clamped.is_empty() {
        None
    } else {
        Some(format!("-# {clamped}"))
    }
}

/// Prepends an optional Discord subtext title line above a message body while respecting Discord's limit.
pub fn prepend_title_line(content: String, title_line: Option<&str>) -> String {
    match title_line {
        Some(line) if !line.is_empty() => {
            clamp_chars(&format!("{line}\n{content}"), MAX_DISCORD_CONTENT_CHARS)
        }
        _ => content,
    }
}

/// Parses a numeric PGR chat sticker/emoji ID (`msg_type == 2`).
pub fn parse_sticker_id(content: &str) -> Option<u32> {
    let trimmed = content.trim();
    if trimmed.is_empty() || !trimmed.chars().all(|c| c.is_ascii_digit()) {
        return None;
    }
    trimmed.parse::<u32>().ok().filter(|&id| id > 0)
}

/// Formats an incoming PGR world chat payload for Discord. Returns `None` if it should not be relayed.
pub fn format_pgr_content(msg_type: i32, content: &str, relay_stickers: bool) -> Option<String> {
    if msg_type == 1 && content.trim_start_matches(['\r', '\n']).starts_with('/') {
        return None;
    }
    if msg_type == 2 {
        return if relay_stickers {
            Some("*[Sticker]*".to_string())
        } else {
            None
        };
    }
    if msg_type != 1 {
        return None;
    }
    let cleaned = strip_tags_and_controls(content, true).trim().to_string();
    if cleaned.is_empty() {
        return None;
    }
    let mut safe = break_banned_word_ci(&cleaned, "@everyone");
    safe = break_banned_word_ci(&safe, "@here");
    Some(clamp_chars(&safe, MAX_DISCORD_CONTENT_CHARS))
}

/// Formats a Discord user's display name for PGR World Chat (`[Discord] <name>`).
pub fn format_discord_author(display_name: &str) -> String {
    let clean = strip_spoofed_gm_prefix(&strip_tags_and_controls(display_name, false))
        .trim()
        .to_string();
    let name = if clean.is_empty() { "User" } else { clean.as_str() };
    clamp_chars(&format!("[Discord] {name}"), MAX_PGR_NICKNAME_CHARS)
}

/// Resolves Discord user/role/channel mentions and custom emojis without dropping normal `<` / `>` comparisons.
fn expand_discord_tokens(input: &str, mentions: &HashMap<String, String>) -> String {
    let mut out = String::with_capacity(input.len());
    let mut chars = input.chars().peekable();
    while let Some(c) = chars.next() {
        if c != '<' {
            out.push(c);
            continue;
        }
        let mut token = String::new();
        let mut closed = false;
        while let Some(&ch) = chars.peek() {
            if ch == '<' || ch.is_whitespace() {
                break;
            }
            chars.next();
            if ch == '>' {
                closed = true;
                break;
            }
            token.push(ch);
            if token.len() > 80 {
                break;
            }
        }
        if !closed {
            out.push('<');
            out.push_str(&token);
            continue;
        }
        if let Some(rest) = token.strip_prefix('@') {
            let id = rest.strip_prefix('!').unwrap_or(rest);
            if !id.is_empty() && id.chars().all(|d| d.is_ascii_digit()) {
                if let Some(name) = mentions.get(id) {
                    out.push('@');
                    out.push_str(name);
                } else {
                    out.push_str("@user");
                }
                continue;
            }
            if let Some(role_id) = rest.strip_prefix('&') {
                if !role_id.is_empty() && role_id.chars().all(|d| d.is_ascii_digit()) {
                    out.push_str("@role");
                    continue;
                }
            }
        } else if let Some(ch_id) = token.strip_prefix('#') {
            if !ch_id.is_empty() && ch_id.chars().all(|d| d.is_ascii_digit()) {
                out.push_str("#channel");
                continue;
            }
        } else if token.starts_with(':') || token.starts_with("a:") {
            let mut parts = token.split(':');
            let _prefix = parts.next();
            if let (Some(name), Some(id)) = (parts.next(), parts.next()) {
                if !name.is_empty() && id.chars().all(|d| d.is_ascii_digit()) {
                    out.push(':');
                    out.push_str(name);
                    out.push(':');
                    continue;
                }
            }
        }
        // Preserve unrecognized non-tag angle content as plain text for strip_tags_and_controls to sanitize.
        out.push('<');
        out.push_str(&token);
        out.push('>');
    }
    out
}

/// Returns true when a whitespace-delimited token is a GIF URL (Tenor/Giphy/Klipy or direct `.gif`/`.gifv`).
fn is_gif_url(token: &str) -> bool {
    let rest = if token
        .get(..8)
        .is_some_and(|p| p.eq_ignore_ascii_case("https://"))
    {
        &token[8..]
    } else if token
        .get(..7)
        .is_some_and(|p| p.eq_ignore_ascii_case("http://"))
    {
        &token[7..]
    } else {
        return false;
    };

    let auth_end = rest.find(['/', '?', '#']).unwrap_or(rest.len());
    let authority = &rest[..auth_end];
    let host_port = authority
        .rsplit_once('@')
        .map_or(authority, |(_, hp)| hp);

    let host = if let Some(after_open) = host_port.strip_prefix('[') {
        let Some((ipv6, port_part)) = after_open.split_once(']') else {
            return false;
        };
        if ipv6.is_empty() {
            return false;
        }
        if !port_part.is_empty() {
            let Some(port) = port_part.strip_prefix(':') else {
                return false;
            };
            if port.is_empty() || !port.chars().all(|c| c.is_ascii_digit()) {
                return false;
            }
        }
        ipv6.to_ascii_lowercase()
    } else {
        let (raw_host, port_opt) = match host_port.split_once(':') {
            Some((h, p)) => (h, Some(p)),
            None => (host_port, None),
        };
        if let Some(port) = port_opt {
            if port.is_empty() || !port.chars().all(|c| c.is_ascii_digit()) {
                return false;
            }
        }
        let normalized = raw_host.trim_end_matches('.').to_ascii_lowercase();
        if normalized.is_empty() || normalized.starts_with('.') || normalized.contains("..") {
            return false;
        }
        normalized
    };

    let tail = &rest[auth_end..];
    let path_end = tail.find(['?', '#']).unwrap_or(tail.len());
    let path = &tail[..path_end];
    let has_path = path.starts_with('/') && !path.trim_matches('/').is_empty();

    if has_path
        && (host == "tenor.com"
            || host.ends_with(".tenor.com")
            || host == "giphy.com"
            || host.ends_with(".giphy.com")
            || host == "klipy.com"
            || host.ends_with(".klipy.com"))
    {
        return true;
    }

    let path_lower = path.to_ascii_lowercase();
    path_lower.ends_with(".gif") || path_lower.ends_with(".gifv")
}

/// Formats a Discord message for PGR World Chat. Returns `None` if nothing renderable remains.
pub fn format_discord_message(
    content: &str,
    mentions: &HashMap<String, String>,
    attachments: &[(String, Option<String>)],
    stickers: &[String],
    reply_author: Option<&str>,
) -> Option<String> {
    let expanded = expand_discord_tokens(content, mentions);
    let mut body = strip_tags_and_controls(&expanded, false)
        .split_whitespace()
        .map(|tok| if is_gif_url(tok) { "[GIF]" } else { tok })
        .collect::<Vec<_>>()
        .join(" ");

    let mut extras: Vec<String> = Vec::new();
    for (filename, content_type) in attachments {
        let mime = content_type.as_deref().map(|ct| {
            ct.split(';')
                .next()
                .unwrap_or("")
                .trim()
                .to_ascii_lowercase()
        });
        let ext = filename
            .rsplit_once('.')
            .filter(|(stem, ext)| !stem.is_empty() && !ext.is_empty())
            .map(|(_, ext)| ext.to_ascii_lowercase());
        let is_gif = mime.as_deref() == Some("image/gif")
            || matches!(ext.as_deref(), Some("gif" | "gifv"));
        let is_image = mime.as_deref().is_some_and(|m| m.starts_with("image/"))
            || matches!(ext.as_deref(), Some("png" | "jpg" | "jpeg" | "webp"));
        let tag = if is_gif {
            "[GIF]"
        } else if is_image {
            "[Image]"
        } else {
            "[Attachment]"
        };
        extras.push(tag.to_string());
    }
    for sticker in stickers {
        let clean = strip_tags_and_controls(sticker, false).trim().to_string();
        if clean.is_empty() {
            extras.push("[Sticker]".to_string());
        } else {
            extras.push(format!("[Sticker: {clean}]"));
        }
    }
    if !extras.is_empty() {
        let joined = extras.join(" ");
        if body.is_empty() {
            body = joined;
        } else {
            body.push(' ');
            body.push_str(&joined);
        }
    }

    if body.is_empty() {
        return None;
    }

    if let Some(reply) = reply_author {
        let clean_reply = strip_tags_and_controls(reply, false).trim().to_string();
        if !clean_reply.is_empty() {
            body = format!("(reply @{clean_reply}) {body}");
        }
    }

    // Prevent leading '/' from being dropped by ascnet-p2p's slash-command filter.
    if body.starts_with('/') {
        body.insert(0, ' ');
    }

    let char_count = body.chars().count();
    if char_count > MAX_PGR_CONTENT_CHARS {
        let mut truncated: String = body.chars().take(MAX_PGR_CONTENT_CHARS - 3).collect();
        truncated.push_str("...");
        Some(truncated)
    } else {
        Some(body)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn webhook_username_sanitizes_gm_spoof_tags_format_chars_and_banned_words() {
        assert_eq!(sanitize_webhook_username("[GM] Sneaky", "abcd1234", false, None, None), "Sneaky");
        assert_eq!(sanitize_webhook_username("[ GM ] Admin", "abcd1234", false, Some(3), None), "[CH3] Admin");
        assert_eq!(
            sanitize_webhook_username("[G\u{200B}M] Fake", "abcd1234", false, None, None),
            "Fake"
        );
        assert_eq!(
            sanitize_webhook_username("\u{200B}\u{202E}", "1234567890", false, None, None),
            "Peer-12345678"
        );
        assert_eq!(
            sanitize_webhook_username("<color=red>Lucia</color>", "abcd1234", true, Some(1), Some("Infiniteloop")),
            "[CH1] [Infiniteloop] [GM] Lucia"
        );
        assert_eq!(
            sanitize_webhook_username("Lucia", "abcd1234", false, Some(1), Some("[GM]")),
            "[CH1] Lucia"
        );
        for spoof in ["ＧＭ", "GМ", "GΜ", "[[ＧＭ]]", "G M", "G\u{00A0}M"] {
            assert_eq!(
                sanitize_webhook_username("Lucia", "abcd1234", false, Some(1), Some(spoof)),
                "[CH1] Lucia",
                "guild spoof should be rejected: {spoof:?}"
            );
        }
        assert_eq!(
            sanitize_webhook_username("Lucia", "abcd1234", false, None, Some("Gray[Raven]【1】")),
            "[GrayRaven1] Lucia"
        );
        let long_name = "X".repeat(90);
        let clamped = sanitize_webhook_username(&long_name, "abcd1234", true, Some(1), Some("Infiniteloop"));
        assert_eq!(clamped.chars().count(), MAX_WEBHOOK_USERNAME_CHARS);
        assert!(clamped.starts_with("[CH1] [Infiniteloop] [GM] "));
        let everyone_padded = format!("everyone{}x", " ".repeat(72));
        assert_eq!(
            sanitize_webhook_username(&everyone_padded, "abcd1234", false, None, None),
            "everyone_"
        );
        let clyde = sanitize_webhook_username("ClydeDiscord", "abcd1234", false, None, None);
        assert!(!clyde.to_ascii_lowercase().contains("clyde"));
        assert!(!clyde.to_ascii_lowercase().contains("discord"));
        assert_eq!(sanitize_webhook_username("a", "abcd1234", false, None, None), "a_");
        let padded = format!("A{}B", " ".repeat(79));
        assert_eq!(sanitize_webhook_username(&padded, "abcd1234", false, None, None), "A_");
    }

    #[test]
    fn pgr_title_line_sanitizes_and_prepends() {
        assert_eq!(
            format_pgr_title_line("Night Sovereign"),
            Some("-# Night Sovereign".into())
        );
        assert_eq!(format_pgr_title_line("   "), None);
        let ping = format_pgr_title_line("Lord @everyone").unwrap();
        assert!(ping.starts_with("-# "));
        assert!(!ping.contains("@everyone"));
        assert_eq!(
            prepend_title_line("Hello".into(), Some("-# Night Sovereign")),
            "-# Night Sovereign\nHello"
        );
        assert_eq!(prepend_title_line("Hello".into(), None), "Hello");
    }

    #[test]
    fn pgr_content_skips_slash_handles_stickers_and_neutralizes_pings() {
        assert_eq!(parse_sticker_id("11000001"), Some(11000001));
        assert_eq!(parse_sticker_id("  11000365\n"), Some(11000365));
        assert_eq!(parse_sticker_id("../etc/passwd"), None);
        assert_eq!(parse_sticker_id("0"), None);
        assert_eq!(format_pgr_content(1, "/help", true), None);
        assert_eq!(format_pgr_content(2, "5001", true), Some("*[Sticker]*".into()));
        assert_eq!(format_pgr_content(2, "5001", false), None);
        let ping = format_pgr_content(1, "hey @everyone and @here!", true).unwrap();
        assert!(!ping.contains("@everyone"));
        assert!(!ping.contains("@here"));
    }

    #[test]
    fn discord_message_expands_mentions_emojis_preserves_angle_math_and_escapes_slash() {
        let mentions = HashMap::from([("42".to_string(), "Lucia".to_string())]);
        let msg = format_discord_message(
            "hi <@!42> <:wave:999> <color=red>bad</color>",
            &mentions,
            &[("pic.png".into(), Some("image/png".into()))],
            &[],
            Some("Luna"),
        )
        .unwrap();
        assert_eq!(msg, "(reply @Luna) hi @Lucia :wave: bad [Image]");

        let math = format_discord_message("3 < 5 and <@42>", &mentions, &[], &[], None).unwrap();
        assert_eq!(math, "3 5 and @Lucia");

        let slash = format_discord_message("/shrug", &mentions, &[], &[], None).unwrap();
        assert_eq!(slash, " /shrug");
        assert!(!slash.starts_with('/'));
    }

    #[test]
    fn discord_message_collapses_gif_urls_and_gif_attachments() {
        let mentions = HashMap::new();

        assert_eq!(
            format_discord_message(
                "https://tenor.com/view/lucia-wave-gif-12345",
                &mentions,
                &[],
                &[],
                None,
            )
            .unwrap(),
            "[GIF]"
        );
        assert_eq!(
            format_discord_message(
                "look https://media.giphy.com/media/abc/giphy.gif?cid=123",
                &mentions,
                &[],
                &[],
                None,
            )
            .unwrap(),
            "look [GIF]"
        );
        assert_eq!(
            format_discord_message(
                "https://klipy.com/gifs/cool-dance https://cdn.discordapp.com/attachments/1/2/cat.GIF?ex=abc",
                &mentions,
                &[],
                &[],
                None,
            )
            .unwrap(),
            "[GIF] [GIF]"
        );
        assert_eq!(
            format_discord_message(
                "https://not-tenor.com/view/abc https://example.com/pic.png",
                &mentions,
                &[],
                &[],
                None,
            )
            .unwrap(),
            "https://not-tenor.com/view/abc https://example.com/pic.png"
        );
        assert_eq!(
            format_discord_message(
                "https://tenor.com https://tenor.com/ https://tenor.com/// https://.tenor.com/view/abc",
                &mentions,
                &[],
                &[],
                None,
            )
            .unwrap(),
            "https://tenor.com https://tenor.com/ https://tenor.com/// https://.tenor.com/view/abc"
        );
        assert_eq!(
            format_discord_message(
                "https://tenor.com:pass@evil.com/page http://[/a.gif https:/猫",
                &mentions,
                &[],
                &[],
                None,
            )
            .unwrap(),
            "https://tenor.com:pass@evil.com/page http://[/a.gif https:/猫"
        );
        assert_eq!(
            format_discord_message(
                "HTTPS://TENOR.COM.:443/view/abc https://user@tenor.com/view/xyz http://[::1]:8080/a.gifv https://example.com/猫.gif",
                &mentions,
                &[],
                &[],
                None,
            )
            .unwrap(),
            "[GIF] [GIF] [GIF] [GIF]"
        );
        assert_eq!(
            format_discord_message(
                "",
                &mentions,
                &[
                    ("dance.gif".into(), Some("IMAGE/GIF; charset=utf-8".into())),
                    ("clip.gifv".into(), None),
                    ("shot.bin".into(), Some(" IMAGE/PNG ".into())),
                    ("gif".into(), None),
                    ("gif".into(), Some("text/plain".into())),
                ],
                &[],
                None,
            )
            .unwrap(),
            "[GIF] [GIF] [Image] [Attachment] [Attachment]"
        );
    }
}
