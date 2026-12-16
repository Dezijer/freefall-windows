//! Private stdin/stdout protocol for the installed shell. Only this path can
//! defer a confirmation. It uses the same gates and OS backends as the CLI.
use std::io::{self, BufRead, Read, Write};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, TryRecvError};
use std::time::{Duration, Instant};

use freefall_client_core::backend::Backends;
use freefall_client_core::fakes;
use freefall_client_core::privacy::{CaptureScope, private_display};
use freefall_client_core::protocol::{BrainEvent, Envelope, Mode, ev};
use freefall_client_core::runner::RunHooks;
use freefall_client_core::session::{Client, ClientConfig};
use freefall_client_core::transport::{Incoming, Transport, WsTransport};
use serde::Deserialize;
use serde_json::{Value, json};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Request {
    text: String,
    mode: String,
    private: Option<String>,
    seconds: u64,
    provider: String,
    port: u16,
    nonce: String,
    app_proof: String,
    brain_proof: String,
}

impl Request {
    fn mode(&self) -> Result<Mode, String> {
        let mode = Mode::parse(&self.mode).ok_or("unknown desktop mode")?;
        let valid = |s: &str| s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit());
        if !valid(&self.nonce)
            || !valid(&self.app_proof)
            || !valid(&self.brain_proof)
            || self.app_proof == self.brain_proof
            || self.port == 0
        {
            return Err("invalid desktop session".into());
        }
        if self.text.trim().is_empty()
            || self.text.chars().count() > 4000
            || self.text.chars().any(char::is_control)
            || !(5..=600).contains(&self.seconds)
        {
            return Err("invalid task or duration".into());
        }
        if self
            .private
            .as_ref()
            .is_some_and(|s| s.trim().is_empty() || s.contains(['/', '\\', ':']))
        {
            return Err("choose a running app by name".into());
        }
        if mode == Mode::Drive || (mode == Mode::Background && self.private.is_none()) {
            return Err("desktop mode requires a supported scope".into());
        }
        if self.provider.starts_with("fake:")
            && (self.provider != "fake:demo" || self.private.is_some() || mode != Mode::DryRun)
        {
            return Err("Demo requires a synthetic dry run".into());
        }
        Ok(mode)
    }
}

/// The brain proves ownership *before* the Client sees any wire commands.
/// Its proof and the owner token never travel from the client to the server.
struct Owned<'a, T> {
    socket: T,
    request: &'a Request,
    verified: bool,
    disconnected: Arc<AtomicBool>,
}

impl<T: Transport> Transport for Owned<'_, T> {
    fn send_text(&mut self, text: String) -> Result<(), String> {
        if self.disconnected.load(Ordering::Acquire) {
            return Err("desktop disconnected".into());
        }
        if self.verified {
            return self.socket.send_text(text);
        }
        let mut msg: Envelope = serde_json::from_str(&text).map_err(|_| "invalid handshake")?;
        if msg.kind != ev::SESSION_CREATE {
            return Err("desktop brain not verified".into());
        }
        msg.data["owner_nonce"] = json!(self.request.nonce);
        msg.data["owner_proof"] = json!(self.request.app_proof);
        msg.data["app_notes"] = json!(false);
        msg.data["confirmations"] = json!(true);
        self.socket
            .send_text(serde_json::to_string(&msg).map_err(|_| "invalid session")?)
    }

    fn send_binary(&mut self, bytes: Vec<u8>) -> Result<(), String> {
        if self.disconnected.load(Ordering::Acquire) {
            return Err("desktop disconnected".into());
        }
        if !self.verified {
            return Err("desktop brain not verified".into());
        }
        self.socket.send_binary(bytes)
    }

    fn recv(&mut self, timeout: Duration) -> Result<Option<Incoming>, String> {
        let incoming = self.socket.recv(timeout)?;
        if self.verified || incoming.is_none() {
            return Ok(incoming);
        }
        let Some(Incoming::Text(text)) = &incoming else {
            return Err("expected a signed desktop session".into());
        };
        let msg: Envelope = serde_json::from_str(text).map_err(|_| "invalid desktop session")?;
        let proof = msg.data["owner_proof"].as_str().unwrap_or_default();
        if msg.kind != ev::SESSION_CREATED
            || proof.len() != 64
            || proof
                .bytes()
                .zip(self.request.brain_proof.bytes())
                .fold(0u8, |v, (a, b)| v | (a ^ b))
                != 0
            || msg.data["provider"] != self.request.provider
            || msg.data["decider"] != "local"
        {
            return Err("desktop brain identity or model mismatch".into());
        }
        self.verified = true;
        Ok(incoming)
    }
}

#[cfg(windows)]
fn native(r: &Request, mode: Mode) -> Result<(Backends, RunHooks), String> {
    use crate::win;
    win::init()?;
    let target = r.private.as_deref().map(win::find_target).transpose()?;
    let backends = win::backends(target, mode == Mode::Background)?;
    let monitor = win::monitor::Monitor::start()?;
    Ok((
        backends,
        RunHooks {
            target: target.unwrap_or(freefall_client_core::runner::FAKE_TARGET),
            user_events: Box::new(move || monitor.drain()),
        },
    ))
}

#[cfg(not(windows))]
fn native(_: &Request, _: Mode) -> Result<(Backends, RunHooks), String> {
    Err("real desktop sessions require Windows".into())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Answer {
    id: String,
    approved: bool,
}

fn read_line() -> Result<String, String> {
    let mut line = String::new();
    io::stdin()
        .lock()
        .take(65536)
        .read_line(&mut line)
        .map_err(|_| "lost desktop pipe")?;
    if !line.ends_with('\n') {
        return Err("desktop disconnected".into());
    }
    Ok(line)
}

fn emit(data: Value) -> Result<(), String> {
    let mut out = io::stdout().lock();
    writeln!(out, "{data}")
        .and_then(|_| out.flush())
        .map_err(|_| "desktop disconnected".into())
}

pub(super) fn run() -> Result<(), String> {
    let request: Request = serde_json::from_str(&read_line()?).map_err(|_| "invalid desktop request")?;
    let mode = request.mode()?;
    let (tx, rx) = mpsc::sync_channel(1);
    let disconnected = Arc::new(AtomicBool::new(false));
    let reader_stop = disconnected.clone();
    // Closing stdin on Stop or when the GUI exits drops tx. No key, task
    // text or response is ever put on a command line or written to disk.
    std::thread::spawn(move || {
        while let Ok(line) = read_line() {
            let Ok(answer) = serde_json::from_str::<Answer>(&line) else {
                break;
            };
            if tx.send(answer).is_err() {
                break;
            }
        }
        reader_stop.store(true, Ordering::Release);
    });
    let (backends, hooks) = if request.provider == "fake:demo" {
        (fakes::backends(None).0, RunHooks::fake())
    } else {
        native(&request, mode)?
    };
    let mut cfg = ClientConfig::new(crate::CLIENT_NAME);
    cfg.mode = mode;
    if let Some(name) = &request.private {
        let displays = backends.capture.displays();
        let display = private_display(hooks.target, &displays, &backends.capture.windows())
            .ok_or("no visible window for this app")?;
        cfg.scope = CaptureScope::Private {
            display,
            binding: hooks.target,
            name: name.clone(),
        };
    }
    let url = format!("ws://127.0.0.1:{}/v1/session", request.port);
    let socket = WsTransport::connect(&url, Duration::from_secs(5))?;
    let mut client = Client::new(
        cfg,
        Owned {
            socket,
            request: &request,
            verified: false,
            disconnected: disconnected.clone(),
        },
        backends,
    );
    client.defer_confirmations();
    let mut events = hooks.user_events;
    client.set_user_monitor(Box::new(move || {
        if disconnected.load(Ordering::Acquire) {
            // Treat loss of the UI like loss of the keyboard hooks, including
            // while executing a batch, not just between WebSocket messages.
            return crate::hooks::hooks_lost(0.0).to_vec();
        }
        events()
    }));
    client.start(Duration::from_secs(5))?;
    task(&mut client, &request, rx)
}

fn task<T: Transport>(c: &mut Client<T>, r: &Request, rx: Receiver<Answer>) -> Result<(), String> {
    let start = Instant::now();
    let mut next_frame = start;
    let mut submitted = false;
    let mut primary = None;
    loop {
        c.poll_user()?;
        match rx.try_recv() {
            Ok(answer) => c.answer_confirmation(&answer.id, answer.approved)?,
            Err(TryRecvError::Disconnected) => return Ok(()),
            Err(TryRecvError::Empty) => {}
        }
        if c.stopped() {
            return emit(json!({"kind":"stopped","text":"Esc twice"}));
        }
        if start.elapsed() >= Duration::from_secs(r.seconds) {
            return Err("task timed out".into());
        }
        if Instant::now() >= next_frame {
            if !c.capture_once()? {
                return Err("capture unavailable; check the selected app".into());
            }
            next_frame = Instant::now() + Duration::from_millis(800);
            c.poll_user()?;
            if c.stopped() {
                return emit(json!({"kind":"stopped","text":"Esc twice"}));
            }
            if !submitted {
                c.send_text(&r.text)?;
                submitted = true;
            }
        }
        match c.pump(Duration::from_millis(50))? {
            Some(BrainEvent::ConfirmRequest(q)) => emit(json!({
                "kind":"confirm", "id":q.confirm_id, "text":q.summary, "seconds":q.countdown_s
            }))?,
            Some(BrainEvent::Say(s)) => emit(json!({"kind":"answer","text":s.text}))?,
            Some(BrainEvent::Label(s)) => emit(json!({"kind":"status","text":s.label}))?,
            Some(BrainEvent::Commands(batch)) => {
                for cmd in batch.cmds {
                    if r.provider != "fake:demo"
                        && let Some((x, y)) = c.global_target(&cmd)
                    {
                        emit(json!({"kind":"point","x":x,"y":y}))?;
                    }
                    let verb = cmd.line.split_ascii_whitespace().next().unwrap_or("");
                    if !verb.is_empty() && verb.len() <= 32 && verb.bytes().all(|b| b.is_ascii_lowercase() || b == b'_')
                    {
                        emit(json!({"kind":"step","text":verb}))?;
                    }
                }
            }
            Some(BrainEvent::TaskUpdated(t)) => {
                // Isolated, empty task list: the user's task is published
                // first. A planner can finish a sub-task before the parent.
                let main = primary.get_or_insert(t.task_id.clone());
                if &t.task_id == main {
                    match t.state.as_str() {
                        "done" => return Ok(()),
                        "stopped" => return Err("task stopped".into()),
                        _ => {}
                    }
                }
            }
            Some(BrainEvent::Error(_)) => return Err("brain reported an error".into()),
            _ => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use freefall_client_core::protocol::{Target, WireCommand, encode};
    use freefall_client_core::transport::{MemTransport, mem_pair};

    fn request() -> Request {
        Request {
            text: "demo".into(),
            private: None,
            mode: "dry-run".into(),
            seconds: 30,
            port: 48761,
            provider: "fake:demo".into(),
            nonce: "1".repeat(64),
            app_proof: "2".repeat(64),
            brain_proof: "3".repeat(64),
        }
    }

    #[test]
    fn modes_and_scope_fail_closed() {
        let mut r = request();
        assert_eq!(r.mode().unwrap(), Mode::DryRun);
        r.private = Some("notepad".into());
        assert!(r.mode().is_err());
        r.provider = "openai:example".into();
        r.mode = "background".into();
        assert_eq!(r.mode().unwrap(), Mode::Background);
        r.private = None;
        assert!(r.mode().is_err());
        r.mode = "drive".into();
        assert!(r.mode().is_err());
        r.mode = "guide".into();
        assert_eq!(r.mode().unwrap(), Mode::Guide);
        r.brain_proof = r.app_proof.clone();
        assert!(r.mode().is_err());
    }

    fn incoming(socket: &mut MemTransport) -> Value {
        match socket.recv(Duration::ZERO).unwrap() {
            Some(Incoming::Text(s)) => serde_json::from_str(&s).unwrap(),
            other => panic!("expected text, got {other:?}"),
        }
    }

    #[test]
    fn no_frame_text_or_commands_before_owner_authentication() {
        let r = request();
        let (socket, mut brain) = mem_pair();
        let mut connection = Owned {
            socket,
            request: &r,
            verified: false,
            disconnected: Arc::new(AtomicBool::new(false)),
        };
        assert!(connection.send_binary(vec![1]).is_err());
        assert!(
            connection
                .send_text(encode(
                    ev::INPUT_TEXT_APPEND,
                    None,
                    0.0,
                    0,
                    &json!({"text":"never send"})
                ))
                .is_err()
        );
        connection
            .send_text(encode(ev::SESSION_CREATE, None, 0.0, 0, &json!({})))
            .unwrap();
        let data = incoming(&mut brain);
        assert_eq!(data["data"]["owner_proof"], r.app_proof);
        assert!(!data.to_string().contains(&r.brain_proof));
        assert_eq!(data["data"]["confirmations"], true);
        let good = json!({"owner_proof":r.brain_proof,"decider":"local","provider":r.provider});
        for (kind, object) in [
            (ev::COMMANDS, good.clone()),
            (
                ev::SESSION_CREATED,
                json!({"owner_proof":r.app_proof,"decider":"local","provider":r.provider}),
            ),
            (
                ev::SESSION_CREATED,
                json!({"owner_proof":r.brain_proof,"decider":"local","provider":"other"}),
            ),
            (
                ev::SESSION_CREATED,
                json!({"owner_proof":r.brain_proof,"decider":"other","provider":r.provider}),
            ),
        ] {
            brain.send_text(encode(kind, None, 0.0, 0, &object)).unwrap();
            assert!(connection.recv(Duration::ZERO).is_err());
            assert!(!connection.verified);
        }
        brain
            .send_text(encode(ev::SESSION_CREATED, None, 0.0, 0, &good))
            .unwrap();
        connection.recv(Duration::ZERO).unwrap();
        assert!(connection.verified);
        connection.send_binary(vec![1]).unwrap();
        connection.disconnected.store(true, Ordering::Release);
        assert!(connection.send_binary(vec![2]).is_err());
        assert!(connection.send_text("stale accessibility data".into()).is_err());
        assert_eq!(brain.recv(Duration::ZERO).unwrap(), Some(Incoming::Binary(vec![1])));
    }

    #[test]
    fn interactive_grant_is_one_shot_scoped_and_expires() {
        let (socket, mut brain) = mem_pair();
        let mut c = Client::new(ClientConfig::new(crate::CLIENT_NAME), socket, fakes::backends(None).0);
        c.defer_confirmations();
        for (id, ttl, approval) in [("first", 30, true), ("late", 0, false)] {
            brain
                .send_text(encode(
                    ev::CONFIRM_REQUEST,
                    None,
                    0.0,
                    0,
                    &json!({"confirm_id":id,"summary":"check","countdown_s":ttl}),
                ))
                .unwrap();
            c.pump(Duration::ZERO).unwrap();
            c.answer_confirmation("unrelated", true).unwrap();
            assert_eq!(brain.recv(Duration::ZERO).unwrap(), None);
            c.answer_confirmation(id, true).unwrap();
            let reply = incoming(&mut brain);
            assert_eq!(reply["type"], ev::CONFIRM_REPLY);
            assert_eq!(reply["data"]["approved"], approval);
            c.answer_confirmation(id, true).unwrap();
            assert_eq!(brain.recv(Duration::ZERO).unwrap(), None);
        }
    }

    #[test]
    fn overlay_rejects_an_expired_frame_or_an_off_frame_point() {
        let (t, _brain) = mem_pair();
        let mut c = Client::new(ClientConfig::new(crate::CLIENT_NAME), t, fakes::backends(None).0);
        c.capture_once().unwrap();
        let mut cmd = WireCommand {
            cmd_id: "p".into(),
            line: "point_at 1 2".into(),
            seq: None,
            frame_seq: Some(1),
            mode: None,
            target: Some(Target {
                x: 1.0,
                y: 2.0,
                display: None,
            }),
            element: None,
        };
        assert!(c.global_target(&cmd).is_some());
        cmd.frame_seq = Some(500);
        assert_eq!(c.global_target(&cmd), None);
        cmd.frame_seq = Some(1);
        cmd.target.as_mut().unwrap().x = -0.1;
        assert_eq!(c.global_target(&cmd), None);
    }
}
