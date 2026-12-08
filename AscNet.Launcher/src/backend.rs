//! Finds a MongoDB or AscNet server that already runs on this computer, so Play uses it instead of starting its own.
//!
//! Detection talks to the port: MongoDB must answer an OP_MSG `hello` (the wire protocol), AscNet must answer
//! `GET /api/launcher/status` (schemaVersion 1) with its game port listening. Anything else on a port the launcher needs is
//! an error, never a victim: the launcher starts, stops and shuts down only what it started itself.
use anyhow::{bail, Context, Result};
use std::{
    io::{ErrorKind, Read, Write},
    net::{Ipv4Addr, SocketAddr, TcpListener, TcpStream},
    sync::OnceLock,
    time::Duration,
};

/// Where a hand-run server and `mongod` listen without any configuration (`Config.cs`, `launch-pgr-ascnet.sh`).
pub const DEFAULT: Ports = Ports { mongo: 27017, sdk: 8080, game: 2335 };

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Ports {
    pub mongo: u16,
    pub sdk: u16,
    pub game: u16,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ServerPlan {
    /// Start the build's own server on the build's ports.
    Own,
    /// An AscNet server already answers here; it is left alone.
    Reuse { sdk: u16, game: u16 },
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum MongoPlan {
    Own,
    /// A MongoDB already answers on this port; it is left alone (and never shut down).
    Reuse(u16),
    /// The server in use brings its own database.
    NotNeeded,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Plan {
    pub server: ServerPlan,
    pub mongo: MongoPlan,
}

impl Plan {
    pub const OWN: Plan = Plan { server: ServerPlan::Own, mongo: MongoPlan::Own };

    /// The SDK port the game's patch must talk to.
    pub fn sdk_port(&self, build: u16) -> u16 {
        match self.server {
            ServerPlan::Reuse { sdk, .. } => sdk,
            ServerPlan::Own => build,
        }
    }
}

/// What the launcher should start, given the build's ports. `use_running_mongo`: a server the launcher starts may point at
/// the MongoDB already running on [`DEFAULT`]'s port (the player's data) instead of a database of its own.
pub fn plan(build: Ports, use_running_mongo: bool) -> Result<Plan> {
    plan_against(build, DEFAULT, use_running_mongo)
}

/// [`plan`] with the well-known ports given (tests pass spare ones).
pub fn plan_against(build: Ports, known: Ports, use_running_mongo: bool) -> Result<Plan> {
    let server_occupied = !can_bind(build.sdk)
        || ((known.sdk, known.game) != (build.sdk, build.game) && !can_bind(known.sdk));
    let mongo_occupied = !can_bind(build.mongo)
        || (use_running_mongo && known.mongo != build.mongo && !can_bind(known.mongo));
    if server_occupied && mongo_occupied {
        let (server, mongo) = std::thread::scope(|scope| {
            let server = scope.spawn(|| server_plan(build, known));
            let mongo = scope.spawn(|| mongo_plan(build.mongo, known.mongo, use_running_mongo));
            (server.join().expect("server probe thread"), mongo.join().expect("mongo probe thread"))
        });
        let server = server?;
        let mongo = if matches!(server, ServerPlan::Reuse { .. }) { MongoPlan::NotNeeded } else { mongo? };
        return Ok(Plan { server, mongo });
    }
    let server = server_plan(build, known)?;
    let mongo = if matches!(server, ServerPlan::Reuse { .. }) { MongoPlan::NotNeeded } else { mongo_plan(build.mongo, known.mongo, use_running_mongo)? };
    Ok(Plan { server, mongo })
}

fn server_plan(build: Ports, known: Ports) -> Result<ServerPlan> {
    let check_known = (known.sdk, known.game) != (build.sdk, build.game);
    let (build_probe, known_probe) = if check_known && !can_bind(build.sdk) && !can_bind(known.sdk) {
        std::thread::scope(|scope| {
            let b = scope.spawn(|| probe_server(build.sdk, build.game));
            let k = scope.spawn(|| probe_server(known.sdk, known.game));
            (b.join().expect("build server probe"), Some(k.join().expect("known server probe")))
        })
    } else {
        (probe_server(build.sdk, build.game), None)
    };
    match build_probe {
        Probe::Running => Ok(ServerPlan::Reuse { sdk: build.sdk, game: build.game }),
        Probe::Taken(why) => bail!("{why}"),
        Probe::Free if check_known && known_probe.unwrap_or_else(|| probe_server(known.sdk, known.game)) == Probe::Running => {
            Ok(ServerPlan::Reuse { sdk: known.sdk, game: known.game })
        }
        Probe::Free => Ok(ServerPlan::Own),
    }
}

fn mongo_plan(build: u16, known: u16, use_running: bool) -> Result<MongoPlan> {
    let check_known = use_running && known != build;
    let (build_probe, known_probe) = if check_known && !can_bind(build) && !can_bind(known) {
        std::thread::scope(|scope| {
            let b = scope.spawn(|| probe_mongo(build));
            let k = scope.spawn(|| probe_mongo(known));
            (b.join().expect("build mongo probe"), Some(k.join().expect("known mongo probe")))
        })
    } else {
        (probe_mongo(build), None)
    };
    match build_probe {
        Port::Mongo => Ok(MongoPlan::Reuse(build)),
        Port::Other => bail!("local port {build} is already occupied by something that is not MongoDB; stop it or run Set up again to pick new ports"),
        Port::Free if check_known && known_probe.unwrap_or_else(|| probe_mongo(known)) == Port::Mongo => Ok(MongoPlan::Reuse(known)),
        Port::Free => Ok(MongoPlan::Own),
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum Port {
    Free,
    Mongo,
    Other,
}

fn can_bind(port: u16) -> bool {
    TcpListener::bind((Ipv4Addr::LOCALHOST, port)).is_ok()
}

fn listening(port: u16) -> bool {
    TcpStream::connect_timeout(&SocketAddr::new(Ipv4Addr::LOCALHOST.into(), port), Duration::from_millis(100)).is_ok()
}

const OP_MSG: i32 = 2013;
const REQUEST_ID: i32 = 0x4153_434e; // "ASCN"
const MAX_REPLY: usize = 65_536;
const LOOPBACK_CONNECT_TIMEOUT: Duration = Duration::from_millis(100);
const LOOPBACK_IO_TIMEOUT: Duration = Duration::from_millis(500);

/// Builds an OP_MSG `{<cmd>: 1, $db: "admin"}` at compile time (`N == 47 + cmd.len()`).
const fn op_msg_admin_int32<const N: usize>(cmd: &[u8]) -> [u8; N] {
    let doc_len = (26 + cmd.len()) as i32;
    let msg_len = 21 + doc_len;
    assert!(msg_len as usize == N);
    let mut msg = [0u8; N];
    let mut pos = 0usize;

    macro_rules! push_bytes {
        ($slice:expr) => {{
            let s: &[u8] = $slice;
            let mut i = 0;
            while i < s.len() {
                msg[pos] = s[i];
                pos += 1;
                i += 1;
            }
        }};
    }

    push_bytes!(&msg_len.to_le_bytes());
    push_bytes!(&REQUEST_ID.to_le_bytes());
    push_bytes!(&0i32.to_le_bytes());
    push_bytes!(&OP_MSG.to_le_bytes());
    push_bytes!(&0u32.to_le_bytes());
    push_bytes!(&[0u8]); // section kind 0 (body)
    push_bytes!(&doc_len.to_le_bytes());
    push_bytes!(&[0x10u8]); // int32
    push_bytes!(cmd);
    push_bytes!(&[0u8]);
    push_bytes!(&1i32.to_le_bytes());
    push_bytes!(&[0x02u8]); // utf8 string
    push_bytes!(b"$db\0");
    push_bytes!(&6i32.to_le_bytes());
    push_bytes!(b"admin\0");
    push_bytes!(&[0u8]); // document terminator
    assert!(pos == N);
    msg
}

/// `{hello: 1, $db: "admin"}` as an OP_MSG: the handshake every MongoDB since 3.6 answers without authentication.
const HELLO_MSG: [u8; 52] = op_msg_admin_int32(b"hello");

/// `{shutdown: 1, $db: "admin"}` as an OP_MSG: cleanly shuts down a local unauthenticated `mongod`.
#[cfg_attr(not(windows), allow(dead_code))]
const SHUTDOWN_MSG: [u8; 55] = op_msg_admin_int32(b"shutdown");

/// Sends `{shutdown: 1, $db: "admin"}` directly over loopback OP_MSG.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn shutdown_mongo(port: u16) -> Result<()> {
    let mut stream = TcpStream::connect_timeout(
        &SocketAddr::new(Ipv4Addr::LOCALHOST.into(), port),
        Duration::from_secs(2),
    )
    .with_context(|| format!("connect to MongoDB on port {port}"))?;
    let _ = stream.set_read_timeout(Some(Duration::from_secs(2)));
    let _ = stream.set_write_timeout(Some(Duration::from_secs(2)));
    stream
        .write_all(&SHUTDOWN_MSG)
        .and_then(|_| stream.flush())
        .with_context(|| format!("send shutdown to MongoDB on port {port}"))?;
    // mongod normally closes the connection before replying to shutdown.
    let mut header = [0u8; 16];
    match stream.read_exact(&mut header) {
        Ok(()) => {
            let length = i32::from_le_bytes(header[0..4].try_into().unwrap());
            let response_to = i32::from_le_bytes(header[8..12].try_into().unwrap());
            let opcode = i32::from_le_bytes(header[12..16].try_into().unwrap());
            if response_to == REQUEST_ID && opcode == OP_MSG && length >= 21 && (length as usize) <= MAX_REPLY {
                let mut body = vec![0u8; length as usize - 16];
                let _ = stream.read_exact(&mut body);
            }
            Ok(())
        }
        Err(error)
            if matches!(
                error.kind(),
                ErrorKind::UnexpectedEof | ErrorKind::ConnectionReset | ErrorKind::ConnectionAborted
            ) =>
        {
            Ok(())
        }
        Err(error) => Err(error).with_context(|| format!("read shutdown reply from MongoDB on port {port}")),
    }
}

/// Whether the reply is an OP_MSG answering [`HELLO_MSG`]. Anything else (HTTP, silence, a closed socket) is not MongoDB.
fn is_hello_reply(stream: &mut TcpStream) -> bool {
    let mut header = [0u8; 16];
    if stream.read_exact(&mut header).is_err() {
        return false;
    }
    let field = |at: usize| i32::from_le_bytes(header[at..at + 4].try_into().unwrap());
    let length = field(0);
    if field(8) != REQUEST_ID || field(12) != OP_MSG || length < 21 || length as usize > MAX_REPLY {
        return false;
    }
    // The whole reply must arrive: a real server's reply is complete, a lookalike's is not.
    stream.read_exact(&mut vec![0u8; length as usize - 16]).is_ok()
}

/// What listens on `port`: nothing, a MongoDB, or something else.
pub fn probe_mongo(port: u16) -> Port {
    if can_bind(port) {
        return Port::Free;
    }
    let Ok(mut stream) = TcpStream::connect_timeout(
        &SocketAddr::new(Ipv4Addr::LOCALHOST.into(), port),
        LOOPBACK_CONNECT_TIMEOUT,
    ) else {
        return Port::Other;
    };
    let _ = stream.set_read_timeout(Some(LOOPBACK_IO_TIMEOUT));
    let _ = stream.set_write_timeout(Some(LOOPBACK_IO_TIMEOUT));
    if stream.write_all(&HELLO_MSG).is_ok() && is_hello_reply(&mut stream) {
        Port::Mongo
    } else {
        Port::Other
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum Probe {
    Free,
    Running,
    /// Player-facing reason the ports cannot be used.
    Taken(String),
}

/// Whether `GET {origin}/api/launcher/status` is an AscNet server's answer.
pub fn ascnet_answers(client: &reqwest::blocking::Client, origin: &str) -> bool {
    client
        .get(format!("{origin}/api/launcher/status"))
        .send()
        .and_then(reqwest::blocking::Response::error_for_status)
        .ok()
        .and_then(|mut response| {
            let length = response.content_length();
            if length.is_some_and(|n| n > 65_536) {
                return None;
            }
            let bytes = crate::download::read_body(&mut response, length, 65_536).ok()?;
            if bytes.len() > 65_536 || length.is_some_and(|n| bytes.len() as u64 != n) {
                return None;
            }
            serde_json::from_slice::<serde_json::Value>(&bytes).ok()
        })
        .and_then(|value| value.get("schemaVersion").and_then(serde_json::Value::as_u64))
        == Some(1)
}

static STATUS_CLIENT: OnceLock<reqwest::blocking::Client> = OnceLock::new();

pub fn status_client() -> Result<reqwest::blocking::Client> {
    if let Some(client) = STATUS_CLIENT.get() {
        return Ok(client.clone());
    }
    let client = crate::download::wine_safe(
        reqwest::blocking::Client::builder()
            .no_proxy()
            .connect_timeout(LOOPBACK_CONNECT_TIMEOUT)
            .timeout(LOOPBACK_IO_TIMEOUT),
    )
    .build()?;
    Ok(STATUS_CLIENT.get_or_init(|| client).clone())
}

pub fn probe_server(sdk: u16, game: u16) -> Probe {
    if can_bind(sdk) {
        if !can_bind(game) {
            return Probe::Taken(format!(
                "local game port {game} is already occupied by something that is not an AscNet server; stop it or run Set up again to pick new ports"
            ));
        }
        return Probe::Free;
    }
    let answers = status_client().is_ok_and(|client| ascnet_answers(&client, &format!("http://127.0.0.1:{sdk}")));
    if answers {
        return if listening(game) {
            Probe::Running
        } else {
            Probe::Taken(format!("an AscNet server answers on port {sdk}, but nothing listens on its game port {game}; stop it or run Set up again to pick new ports"))
        };
    }
    Probe::Taken(format!("local SDK port {sdk} is already occupied by something that is not an AscNet server; stop it or run Set up again to pick new ports"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        io::{BufRead, BufReader},
        process::{Child, Command, Stdio},
        thread,
    };

    /// A free port outside the OS ephemeral range (49152+ on Windows and macOS): a released `bind(0)` port can be handed to
    /// a listener in a parallel test, which made the plan tests flaky on Windows CI.
    fn spare() -> u16 {
        static NEXT: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
        let start = std::process::id() % 12_000;
        loop {
            let offset = NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
            let port = 20_000 + ((start + offset) % 12_000) as u16;
            if can_bind(port) {
                return port;
            }
        }
    }

    fn spare_ports() -> Ports {
        Ports { mongo: spare(), sdk: spare(), game: spare() }
    }

    /// Accepts connections and never answers (a plain TCP service).
    fn silent() -> (TcpListener, u16) {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        let port = listener.local_addr().unwrap().port();
        (listener, port)
    }

    /// A fake status endpoint: answers `GET /api/launcher/status` with `body`.
    fn status_endpoint(body: &'static str) -> u16 {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        let port = listener.local_addr().unwrap().port();
        thread::spawn(move || {
            for stream in listener.incoming().flatten() {
                let mut stream = stream;
                let mut reader = BufReader::new(stream.try_clone().unwrap());
                let mut line = String::new();
                let _ = reader.read_line(&mut line);
                let ok = line.starts_with("GET /api/launcher/status ");
                let reply = if ok {
                    format!("HTTP/1.1 200 OK\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{body}", body.len())
                } else {
                    "HTTP/1.1 404 Not Found\r\ncontent-length: 0\r\nconnection: close\r\n\r\n".to_owned()
                };
                let _ = stream.write_all(reply.as_bytes());
            }
        });
        port
    }

    fn mongod() -> Option<std::path::PathBuf> {
        let from_build = crate::local::load_build().ok().flatten().map(|b| b.mongod);
        let from_env = std::env::var_os("ASCNET_TEST_MONGOD").map(std::path::PathBuf::from);
        [from_env, from_build, Some("mongod".into())].into_iter().flatten().find(|p| Command::new(p).arg("--version").stdout(Stdio::null()).stderr(Stdio::null()).status().is_ok_and(|s| s.success()))
    }

    struct Mongo(Child, std::path::PathBuf);
    impl Drop for Mongo {
        fn drop(&mut self) {
            let _ = self.0.kill();
            let _ = self.0.wait();
            let _ = std::fs::remove_dir_all(&self.1);
        }
    }

    fn start_mongod(binary: &std::path::Path, port: u16) -> Mongo {
        let dir = std::env::temp_dir().join(format!("ascnet-backend-mongo-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        let child = Command::new(binary)
            .args(["--bind_ip", "127.0.0.1", "--port", &port.to_string(), "--dbpath"])
            .arg(&dir)
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn()
            .unwrap();
        let mongo = Mongo(child, dir);
        for _ in 0..100 {
            if listening(port) {
                return mongo;
            }
            thread::sleep(Duration::from_millis(100));
        }
        panic!("throwaway mongod did not start");
    }

    #[test]
    fn mongo_probe_tells_mongo_from_a_plain_listener_and_a_free_port() {
        assert_eq!(probe_mongo(spare()), Port::Free);
        let (_listener, port) = silent();
        assert_eq!(probe_mongo(port), Port::Other, "a TCP listener that never answers");
        let http = status_endpoint("{}");
        assert_eq!(probe_mongo(http), Port::Other, "an HTTP server");
        let Some(binary) = mongod() else {
            eprintln!("no mongod found (set ASCNET_TEST_MONGOD); skipping the real-mongod half");
            return;
        };
        let port = spare();
        let _mongo = start_mongod(&binary, port);
        assert_eq!(probe_mongo(port), Port::Mongo);
    }

    #[test]
    fn mongo_plan_reuses_starts_own_or_refuses() {
        let ports = spare_ports();
        // Free: start our own.
        assert_eq!(plan_against(ports, spare_ports(), true).unwrap(), Plan::OWN);
        // Something that is not MongoDB on the configured port: a clear error.
        let (_listener, taken) = silent();
        let error = plan_against(Ports { mongo: taken, ..ports }, spare_ports(), true).unwrap_err().to_string();
        assert!(error.contains(&taken.to_string()) && error.contains("not MongoDB"), "{error}");
        let Some(binary) = mongod() else { return };
        // A MongoDB on the configured port is used, whatever the setting says.
        let port = spare();
        let _mongo = start_mongod(&binary, port);
        for opt in [true, false] {
            assert_eq!(plan_against(Ports { mongo: port, ..ports }, spare_ports(), opt).unwrap().mongo, MongoPlan::Reuse(port));
        }
        // The player's MongoDB on the well-known port: used only when they opted in.
        let known = Ports { mongo: port, ..spare_ports() };
        assert_eq!(plan_against(ports, known, true).unwrap().mongo, MongoPlan::Reuse(port));
        assert_eq!(plan_against(ports, known, false).unwrap().mongo, MongoPlan::Own);
    }

    #[test]
    fn server_plan_reuses_an_ascnet_status_endpoint_only() {
        let build = spare_ports();
        let none = spare_ports();
        assert_eq!(plan_against(build, none, false).unwrap(), Plan::OWN);

        let sdk = status_endpoint(r#"{"schemaVersion":1,"online":true}"#);
        let (_game, game_port) = silent();
        // At the build's ports.
        let plan = plan_against(Ports { sdk, game: game_port, ..build }, none, false).unwrap();
        assert_eq!(plan.server, ServerPlan::Reuse { sdk, game: game_port });
        assert_eq!(plan.mongo, MongoPlan::NotNeeded, "a running server brings its own database");
        assert_eq!(plan.sdk_port(build.sdk), sdk);
        // At the well-known ports while the build's are free.
        let plan = plan_against(build, Ports { sdk, game: game_port, ..none }, false).unwrap();
        assert_eq!(plan.server, ServerPlan::Reuse { sdk, game: game_port });
        // Status answers but the game port is dead: refuse.
        let error = plan_against(Ports { sdk, ..build }, none, false).unwrap_err().to_string();
        assert!(error.contains("game port"), "{error}");
        // Something else on the SDK port (wrong schema, plain listener): refuse.
        let other = status_endpoint(r#"{"schemaVersion":2}"#);
        assert!(plan_against(Ports { sdk: other, ..build }, none, false).unwrap_err().to_string().contains("not an AscNet server"));
        let (_listener, plain) = silent();
        assert!(plan_against(Ports { sdk: plain, ..build }, none, false).is_err());
        // A stranger on the game port while the SDK port is free.
        assert!(plan_against(Ports { game: plain, ..build }, none, false).is_err());
    }

    #[test]
    fn op_msg_const_payloads_match_bson_wire_format() {
        assert_eq!(i32::from_le_bytes(HELLO_MSG[0..4].try_into().unwrap()), 52);
        assert_eq!(i32::from_le_bytes(HELLO_MSG[4..8].try_into().unwrap()), REQUEST_ID);
        assert_eq!(i32::from_le_bytes(HELLO_MSG[12..16].try_into().unwrap()), OP_MSG);
        assert_eq!(HELLO_MSG[20], 0);
        assert_eq!(i32::from_le_bytes(HELLO_MSG[21..25].try_into().unwrap()), 31);
        assert_eq!(&HELLO_MSG[25..36], b"\x10hello\0\x01\x00\x00\x00");
        assert_eq!(&HELLO_MSG[36..52], b"\x02$db\0\x06\x00\x00\x00admin\0\0");

        assert_eq!(i32::from_le_bytes(SHUTDOWN_MSG[0..4].try_into().unwrap()), 55);
        assert_eq!(i32::from_le_bytes(SHUTDOWN_MSG[21..25].try_into().unwrap()), 34);
        assert_eq!(&SHUTDOWN_MSG[25..39], b"\x10shutdown\0\x01\x00\x00\x00");
        assert_eq!(&SHUTDOWN_MSG[39..55], b"\x02$db\0\x06\x00\x00\x00admin\0\0");
    }

    #[test]
    fn shutdown_mongo_sends_op_msg_and_accepts_peer_close() {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        let port = listener.local_addr().unwrap().port();
        let receiver = thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut buf = [0u8; SHUTDOWN_MSG.len()];
            stream.read_exact(&mut buf).unwrap();
            buf
        });
        shutdown_mongo(port).unwrap();
        assert_eq!(receiver.join().unwrap(), SHUTDOWN_MSG);
        assert!(shutdown_mongo(spare()).is_err());
    }

    /// Read-only report on this machine (a `hello` and a `GET`): `cargo test --offline real_machine -- --ignored --nocapture`
    #[test]
    #[ignore]
    fn real_machine_report() {
        let build = spare_ports();
        for opt in [true, false] {
            eprintln!("use_running_mongo={opt}: {:?}", plan(build, opt));
        }
        eprintln!("mongo {}: {:?}, server {}/{}: {:?}", DEFAULT.mongo, probe_mongo(DEFAULT.mongo), DEFAULT.sdk, DEFAULT.game, probe_server(DEFAULT.sdk, DEFAULT.game));
    }
}
