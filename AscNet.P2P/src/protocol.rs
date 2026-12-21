use iroh::EndpointId;
use iroh_gossip::TopicId;
use serde::{Deserialize, Serialize};

pub const DIRECT_ALPN: &[u8] = b"ascnet/p2p/1";
pub const MAX_WIRE_BYTES: usize = 256 * 1024;

/// Deterministic 32-bit synthetic PGR PlayerId in [0x4000_0000, 0x7FFF_FFFF] so remote peers
/// never collide with local database UIDs or NPC IDs (e.g. 88001).
pub fn synthetic_uid(endpoint_id: &EndpointId) -> u32 {
    let hash = blake3::hash(endpoint_id.as_bytes());
    let raw = u32::from_le_bytes([
        hash.as_bytes()[0],
        hash.as_bytes()[1],
        hash.as_bytes()[2],
        hash.as_bytes()[3],
    ]);
    0x4000_0000 | (raw & 0x3FFF_FFFF)
}

/// Deterministic gossip topic per World Chat channel.
pub fn channel_topic(channel: i32) -> TopicId {
    let label = format!("ascnet/v1/world-chat/{channel}");
    TopicId::from_bytes(*blake3::hash(label.as_bytes()).as_bytes())
}

/// Deterministic gossip topic for federated leaderboards (War Zone, PPC, Arena Forge).
pub fn leaderboard_topic() -> TopicId {
    TopicId::from_bytes(*blake3::hash(b"ascnet/v1/leaderboards").as_bytes())
}

/// Deterministic gossip topic for federated Guild Dorm presence & movement.
pub fn guild_dorm_topic(theme_id: i32, channel_id: i32) -> TopicId {
    let label = format!("ascnet/v1/guild-dorm/{theme_id}/{channel_id}");
    TopicId::from_bytes(*blake3::hash(label.as_bytes()).as_bytes())
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct DormPeerState {
    pub theme_id: i32,
    pub channel_id: i32,
    pub player_name: String,
    pub character_id: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub angle: f32,
    pub state: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct ScoreEntry {
    pub board: String,
    pub bracket: i32,
    pub sub_key: i32,
    pub score: i64,
    #[serde(default)]
    pub character_ids: Vec<i32>,
    #[serde(default)]
    pub timestamp: i64,
    #[serde(default)]
    pub profile: Option<PeerProfile>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct PeerProfile {
    pub name: String,
    pub level: i32,
    #[serde(default)]
    pub honor_level: i32,
    #[serde(default)]
    pub head_portrait_id: u32,
    #[serde(default)]
    pub head_frame_id: u32,
    #[serde(default)]
    pub medal_id: u32,
    #[serde(default)]
    pub sign: String,
    #[serde(default)]
    pub likes: i32,
    #[serde(default)]
    pub guild_name: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct ChatPayload {
    pub msg_type: i32,
    pub content: String,
    pub nick_name: String,
    #[serde(default)]
    pub icon: i32,
    #[serde(default)]
    pub head_frame_id: i32,
    #[serde(default)]
    pub nameplate_id: i32,
    #[serde(default)]
    pub chat_board_id: i32,
    #[serde(default)]
    pub medal_id: i32,
    #[serde(default)]
    pub guild_name: String,
    #[serde(default)]
    pub create_time: i64,
    #[serde(default)]
    pub profile: Option<PeerProfile>,
}

/// Wire message exchanged over direct QUIC streams (`DIRECT_ALPN`).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum DirectWireMessage {
    GetProfile,
    Profile { profile: PeerProfile },
    DirectChat { msg: ChatPayload },
    FriendApply { profile: PeerProfile },
    FriendAccept { profile: PeerProfile },
    FriendRefuse,
    FriendDelete,
    MentorApply { profile: PeerProfile, is_teacher_applying: bool },
    MentorAccept { profile: PeerProfile, is_teacher_accepting: bool },
    MentorRefuse,
    MentorDismiss,
    MentorChat { msg: ChatPayload },
    Ack,
}

/// Wire message broadcast over `iroh-gossip` channel topics.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum GossipWireMessage {
    WorldChat {
        channel: i32,
        msg: ChatPayload,
    },
    ScoreUpdate {
        entry: ScoreEntry,
    },
    DormSync {
        state: DormPeerState,
    },
    DormAction {
        theme_id: i32,
        channel_id: i32,
        action_id: i32,
    },
    DormNote {
        theme_id: i32,
        channel_id: i32,
        note: i32,
    },
    DormExit {
        theme_id: i32,
        channel_id: i32,
    },
}

/// NDJSON commands sent by `AscNet.GameServer` to `ascnet-p2p` over loopback TCP.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum BridgeCommand {
    Hello {
        profile: PeerProfile,
    },
    UpdateProfile {
        profile: PeerProfile,
    },
    JoinChannel {
        channel: i32,
        #[serde(default)]
        bootstrap_peers: Vec<String>,
    },
    LeaveChannel {
        channel: i32,
    },
    PublishChat {
        channel: i32,
        msg: ChatPayload,
    },
    SendDm {
        peer_id: String,
        msg: ChatPayload,
    },
    AddPeer {
        peer_id: String,
    },
    RemovePeer {
        peer_id: String,
    },
    GetProfile {
        peer_id: String,
    },
    SendFriendApply {
        peer_id: String,
    },
    SendFriendAccept {
        peer_id: String,
    },
    SendFriendRefuse {
        peer_id: String,
    },
    SendFriendDelete {
        peer_id: String,
    },
    PublishScore {
        entry: ScoreEntry,
    },
    SendMentorApply {
        peer_id: String,
        is_teacher_applying: bool,
    },
    SendMentorAccept {
        peer_id: String,
        is_teacher_accepting: bool,
    },
    SendMentorRefuse {
        peer_id: String,
    },
    SendMentorDismiss {
        peer_id: String,
    },
    SendMentorChat {
        peer_id: String,
        msg: ChatPayload,
    },
    JoinDorm {
        theme_id: i32,
        channel_id: i32,
        #[serde(default)]
        bootstrap_peers: Vec<String>,
    },
    LeaveDorm {
        theme_id: i32,
        channel_id: i32,
    },
    PublishDormSync {
        state: DormPeerState,
    },
    PublishDormAction {
        theme_id: i32,
        channel_id: i32,
        action_id: i32,
    },
    PublishDormNote {
        theme_id: i32,
        channel_id: i32,
        note: i32,
    },
    PublishDormExit {
        theme_id: i32,
        channel_id: i32,
    },
    Status,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PeerSummary {
    pub peer_id: String,
    pub uid: u32,
    pub online: bool,
    #[serde(default)]
    pub profile: Option<PeerProfile>,
}

/// NDJSON events pushed by `ascnet-p2p` to `AscNet.GameServer` over loopback TCP.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "event", rename_all = "snake_case")]
pub enum BridgeEvent {
    Ready {
        node_id: String,
        synthetic_uid: u32,
    },
    WorldChat {
        channel: i32,
        from_peer: String,
        from_uid: u32,
        msg: ChatPayload,
    },
    DirectChat {
        from_peer: String,
        from_uid: u32,
        msg: ChatPayload,
    },
    PeerProfile {
        peer_id: String,
        uid: u32,
        online: bool,
        profile: PeerProfile,
    },
    FriendApply {
        from_peer: String,
        from_uid: u32,
        profile: PeerProfile,
    },
    FriendAccepted {
        from_peer: String,
        from_uid: u32,
        profile: PeerProfile,
    },
    FriendRefused {
        from_peer: String,
        from_uid: u32,
    },
    FriendDeleted {
        from_peer: String,
        from_uid: u32,
    },
    ScoreUpdate {
        from_peer: String,
        from_uid: u32,
        entry: ScoreEntry,
    },
    MentorApply {
        from_peer: String,
        from_uid: u32,
        is_teacher_applying: bool,
        profile: PeerProfile,
    },
    MentorAccepted {
        from_peer: String,
        from_uid: u32,
        is_teacher_accepting: bool,
        profile: PeerProfile,
    },
    MentorRefused {
        from_peer: String,
        from_uid: u32,
    },
    MentorDismissed {
        from_peer: String,
        from_uid: u32,
    },
    MentorChat {
        from_peer: String,
        from_uid: u32,
        msg: ChatPayload,
    },
    DormSync {
        from_peer: String,
        from_uid: u32,
        state: DormPeerState,
    },
    DormAction {
        from_peer: String,
        from_uid: u32,
        theme_id: i32,
        channel_id: i32,
        action_id: i32,
    },
    DormNote {
        from_peer: String,
        from_uid: u32,
        theme_id: i32,
        channel_id: i32,
        note: i32,
    },
    DormExit {
        from_peer: String,
        from_uid: u32,
        theme_id: i32,
        channel_id: i32,
    },
    Status {
        node_id: String,
        synthetic_uid: u32,
        channels: Vec<i32>,
        peers: Vec<PeerSummary>,
    },
    Error {
        message: String,
    },
}

#[cfg(test)]
mod tests {
    use super::*;
    use iroh::SecretKey;

    #[test]
    fn synthetic_uid_is_deterministic_and_in_reserved_range() {
        let key = SecretKey::from_bytes(&[7u8; 32]);
        let id = key.public();
        let uid1 = synthetic_uid(&id);
        let uid2 = synthetic_uid(&id);
        assert_eq!(uid1, uid2);
        assert!(uid1 >= 0x4000_0000);
        assert!(uid1 <= 0x7FFF_FFFF);
    }

    #[test]
    fn channel_topics_are_distinct_and_deterministic() {
        assert_eq!(channel_topic(1), channel_topic(1));
        assert_ne!(channel_topic(1), channel_topic(2));
    }
}
