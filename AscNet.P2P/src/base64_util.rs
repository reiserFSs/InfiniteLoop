//! Minimal zero-dependency RFC 4648 standard base64 encoder/decoder for binary fight frames over NDJSON.

use anyhow::{bail, Result};

const ENCODE_TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

pub fn encode(input: &[u8]) -> String {
    if input.is_empty() {
        return String::new();
    }
    let out_len = input.len().div_ceil(3) * 4;
    let mut out = String::with_capacity(out_len);
    let mut i = 0;
    while i + 3 <= input.len() {
        let n = ((input[i] as u32) << 16) | ((input[i + 1] as u32) << 8) | (input[i + 2] as u32);
        out.push(ENCODE_TABLE[((n >> 18) & 0x3F) as usize] as char);
        out.push(ENCODE_TABLE[((n >> 12) & 0x3F) as usize] as char);
        out.push(ENCODE_TABLE[((n >> 6) & 0x3F) as usize] as char);
        out.push(ENCODE_TABLE[(n & 0x3F) as usize] as char);
        i += 3;
    }
    let rem = input.len() - i;
    if rem == 1 {
        let n = (input[i] as u32) << 16;
        out.push(ENCODE_TABLE[((n >> 18) & 0x3F) as usize] as char);
        out.push(ENCODE_TABLE[((n >> 12) & 0x3F) as usize] as char);
        out.push('=');
        out.push('=');
    } else if rem == 2 {
        let n = ((input[i] as u32) << 16) | ((input[i + 1] as u32) << 8);
        out.push(ENCODE_TABLE[((n >> 18) & 0x3F) as usize] as char);
        out.push(ENCODE_TABLE[((n >> 12) & 0x3F) as usize] as char);
        out.push(ENCODE_TABLE[((n >> 6) & 0x3F) as usize] as char);
        out.push('=');
    }
    out
}

#[inline]
fn decode_val(b: u8) -> Option<u8> {
    match b {
        b'A'..=b'Z' => Some(b - b'A'),
        b'a'..=b'z' => Some(b - b'a' + 26),
        b'0'..=b'9' => Some(b - b'0' + 52),
        b'+' => Some(62),
        b'/' => Some(63),
        _ => None,
    }
}

pub fn decode(input: &str, max_decoded_bytes: usize) -> Result<Vec<u8>> {
    let bytes = input.as_bytes();
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    if !bytes.len().is_multiple_of(4) {
        bail!("invalid base64 length");
    }
    let pad = if bytes.ends_with(b"==") {
        2
    } else if bytes.ends_with(b"=") {
        1
    } else {
        0
    };
    let expected = (bytes.len() / 4) * 3 - pad;
    if expected > max_decoded_bytes {
        bail!("decoded base64 payload exceeds limit ({expected} > {max_decoded_bytes})");
    }
    let mut out = Vec::with_capacity(expected);
    let chunks = bytes.chunks_exact(4);
    let last_idx = bytes.len() / 4 - 1;
    for (idx, chunk) in chunks.enumerate() {
        let is_last = idx == last_idx;
        let v0 = decode_val(chunk[0]).ok_or_else(|| anyhow::anyhow!("invalid base64 byte"))?;
        let v1 = decode_val(chunk[1]).ok_or_else(|| anyhow::anyhow!("invalid base64 byte"))?;
        if is_last && chunk[2] == b'=' && chunk[3] == b'=' {
            if (v1 & 0x0F) != 0 {
                bail!("non-canonical base64 padding bits");
            }
            out.push((v0 << 2) | (v1 >> 4));
            break;
        }
        let v2 = decode_val(chunk[2]).ok_or_else(|| anyhow::anyhow!("invalid base64 byte"))?;
        if is_last && chunk[3] == b'=' {
            if (v2 & 0x03) != 0 {
                bail!("non-canonical base64 padding bits");
            }
            out.push((v0 << 2) | (v1 >> 4));
            out.push((v1 << 4) | (v2 >> 2));
            break;
        }
        let v3 = decode_val(chunk[3]).ok_or_else(|| anyhow::anyhow!("invalid base64 byte"))?;
        out.push((v0 << 2) | (v1 >> 4));
        out.push((v1 << 4) | (v2 >> 2));
        out.push((v2 << 6) | v3);
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn roundtrip_standard_vectors_and_large_payload() {
        for (raw, expected) in [
            (&b""[..], ""),
            (b"f", "Zg=="),
            (b"fo", "Zm8="),
            (b"foo", "Zm9v"),
            (b"foob", "Zm9vYg=="),
            (b"fooba", "Zm9vYmE="),
            (b"foobar", "Zm9vYmFy"),
        ] {
            let enc = encode(raw);
            assert_eq!(enc, expected);
            let dec = decode(&enc, 64).expect("decode");
            assert_eq!(dec, raw);
        }

        let big: Vec<u8> = (0..500_000).map(|i| (i % 251) as u8).collect();
        let enc = encode(&big);
        let dec = decode(&enc, 1024 * 1024).expect("decode big");
        assert_eq!(dec, big);
        assert!(decode(&enc, 100).is_err());
        assert!(decode("abc", 16).is_err());
        assert!(decode("@@@@", 16).is_err());
        // Non-canonical trailing bits and embedded padding must be rejected.
        assert!(decode("Zh==", 16).is_err());
        assert!(decode("Zm9=", 16).is_err());
        assert!(decode("Zg=a", 16).is_err());
        assert!(decode("Z=g=", 16).is_err());
        assert!(decode("Zg==Zg==", 16).is_err());
    }
}
