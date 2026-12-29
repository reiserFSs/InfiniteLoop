use iroh::EndpointId;
use iroh_gossip::TopicId;
use serde::{Deserialize, Serialize};

pub const DIRECT_ALPN: &[u8] = b"ascnet/p2p/1";
pub const FIGHT_ALPN: &[u8] = b"ascnet/relink-fight/1";
pub const MAX_WIRE_BYTES: usize = 256 * 1024;
pub const MAX_FIGHT_FRAME_PAYLOAD_BYTES: usize = 1024 * 1024;
pub const MAX_BRIDGE_LINE_BYTES: usize = 2 * 1024 * 1024;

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

/// Deterministic 8-digit synthetic PGR GuildId in [50_000_000, 99_999_999] so federated guilds
/// satisfy the client's 8-digit search check without colliding with local IDs starting at 10_000_000.
pub fn synthetic_guild_id(host_peer: &EndpointId, source_guild_id: u32) -> u32 {
    let mut hasher = blake3::Hasher::new();
    hasher.update(b"ascnet/v1/guild-id/");
    hasher.update(host_peer.as_bytes());
    hasher.update(&source_guild_id.to_le_bytes());
    let hash = hasher.finalize();
    let raw = u32::from_le_bytes([
        hash.as_bytes()[0],
        hash.as_bytes()[1],
        hash.as_bytes()[2],
        hash.as_bytes()[3],
    ]);
    50_000_000 + (raw % 50_000_000)
}

/// Deterministic gossip topic per World Chat channel.
pub fn channel_topic(channel: i32) -> TopicId {
    let label = format!("ascnet/v1/world-chat/{channel}");
    TopicId::from_bytes(*blake3::hash(label.as_bytes()).as_bytes())
}

/// Deterministic content-addressed ID for a signed gossip envelope.
pub fn gossip_msg_id(sender_id: &[u8; 32], timestamp_ms: i64, nonce: &[u8; 12]) -> String {
    let mut hasher = blake3::Hasher::new();
    hasher.update(sender_id);
    hasher.update(&timestamp_ms.to_le_bytes());
    hasher.update(nonce);
    hasher.finalize().to_hex().to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct WorldChatHistoryItem {
    pub from_peer: String,
    pub from_uid: u32,
    pub msg_id: String,
    pub msg: ChatPayload,
}

/// Deterministic gossip topic for federated leaderboards (War Zone, PPC, Arena Forge).
pub fn leaderboard_topic() -> TopicId {
    TopicId::from_bytes(*blake3::hash(b"ascnet/v1/leaderboards").as_bytes())
}

/// Deterministic gossip topic for federated guild directory announcements.
pub fn guild_directory_topic() -> TopicId {
    TopicId::from_bytes(*blake3::hash(b"ascnet/v1/guild-directory").as_bytes())
}

/// Deterministic gossip topic for Relink (WorldId 902) public room recruitment / matchmaking.
pub fn relink_recruit_topic() -> TopicId {
    TopicId::from_bytes(*blake3::hash(b"ascnet/v1/relink-recruit").as_bytes())
}

/// Deterministic gossip topic for a single federated guild (chat, state sync, leave, disband).
pub fn guild_topic(guild_key: &str) -> TopicId {
    let label = format!("ascnet/v1/guild/{guild_key}");
    TopicId::from_bytes(*blake3::hash(label.as_bytes()).as_bytes())
}

/// Deterministic gossip topic for federated Guild Dorm presence & movement, isolated per guild.
pub fn guild_dorm_topic(guild_key: &str, theme_id: i32, channel_id: i32) -> TopicId {
    let label = if guild_key.is_empty() {
        format!("ascnet/v1/guild-dorm/{theme_id}/{channel_id}")
    } else {
        format!("ascnet/v1/guild-dorm/{guild_key}/{theme_id}/{channel_id}")
    };
    TopicId::from_bytes(*blake3::hash(label.as_bytes()).as_bytes())
}

/// Public Babylonia (SkyGarden) hub levels shared over P2P (District A, District B, F.O.S.).
pub fn is_public_bigworld_hub(level_id: i32) -> bool {
    matches!(level_id, 4001 | 5001 | 6001)
}

/// Deterministic gossip topic for a shared Babylonia public hub level.
pub fn bigworld_hub_topic(level_id: i32) -> TopicId {
    let label = format!("ascnet/v1/bigworld/{level_id}");
    TopicId::from_bytes(*blake3::hash(label.as_bytes()).as_bytes())
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct BigWorldPeerState {
    pub level_id: i32,
    #[serde(default)]
    pub player_name: String,
    pub npc_id: i32,
    #[serde(default)]
    pub character_id: i32,
    #[serde(default)]
    pub fashion_id: i32,
    #[serde(default)]
    pub fashion_color_id: i32,
    #[serde(default)]
    pub style_type: i32,
    #[serde(default)]
    pub is_player_self: bool,
    #[serde(default)]
    pub gender: i32,
    #[serde(default)]
    pub parts: Vec<(i32, i32)>,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub qx: f32,
    pub qy: f32,
    pub qz: f32,
    pub qw: f32,
    #[serde(default)]
    pub pos_sync_type: i32,
    #[serde(default)]
    pub rot_sync_type: i32,
    #[serde(default)]
    pub move_type: i32,
    #[serde(default)]
    pub on_air_type: i32,
    #[serde(default)]
    pub is_on_move_platform: bool,
    #[serde(default)]
    pub is_sitting: bool,
    #[serde(default)]
    pub sit_pos: Option<[f32; 3]>,
    #[serde(default)]
    pub sit_rot: Option<[f32; 3]>,
    #[serde(default)]
    pub pose_action_id: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct BigWorldBehaviorPayload {
    pub behavior_type: i32,
    #[serde(default)]
    pub float3: Vec<[f32; 3]>,
    #[serde(default)]
    pub ints: Vec<i32>,
    #[serde(default)]
    pub floats: Vec<f32>,
    #[serde(default)]
    pub strings: Vec<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct DormPeerState {
    #[serde(default)]
    pub guild_key: String,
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

fn is_zero_i32(v: &i32) -> bool {
    *v == 0
}

fn is_zero_i64(v: &i64) -> bool {
    *v == 0
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GuildMemberSummary {
    pub peer_id: String,
    pub uid: u32,
    pub rank: i32,
    #[serde(default)]
    pub joined_at: i64,
    #[serde(default)]
    pub profile: PeerProfile,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub contribute_in_7_days: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub contribute_act: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub contribute_history: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub popularity: i32,
    #[serde(default, skip_serializing_if = "is_zero_i64")]
    pub last_login_time: i64,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub online_flag: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GuildNewsSummary {
    #[serde(default)]
    pub id: i64,
    pub msg_id: i32,
    #[serde(default)]
    pub time: i64,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub params: Vec<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GuildMemberStatsPayload {
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub contribute_in_7_days: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub contribute_act: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub contribute_history: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub popularity: i32,
    #[serde(default, skip_serializing_if = "is_zero_i64")]
    pub last_login_time: i64,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub online_flag: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub profile: Option<PeerProfile>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GuildSummary {
    pub guild_key: String,
    pub host_peer_id: String,
    pub guild_id: u32,
    pub source_guild_id: u32,
    pub name: String,
    #[serde(default)]
    pub icon_id: i32,
    #[serde(default)]
    pub level: i32,
    #[serde(default)]
    pub declaration: String,
    #[serde(default)]
    pub notice: String,
    #[serde(default)]
    pub option: i32,
    #[serde(default)]
    pub min_level: i32,
    #[serde(default)]
    pub member_count: i32,
    #[serde(default)]
    pub max_members: i32,
    #[serde(default)]
    pub contribute_in_7_days: i32,
    #[serde(default)]
    pub leader_name: String,
    #[serde(default)]
    pub created_at: i64,
    #[serde(default)]
    pub active: bool,
    #[serde(default)]
    pub rank_names: String,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub talent_point_from_build: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub build: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub gift_contribute: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub contribute_left: i32,
    #[serde(default, skip_serializing_if = "is_zero_i32")]
    pub dorm_theme_id: i32,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub dorm_bgm_ids: Vec<i32>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub dorm_themes: Vec<i32>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub dorm_bgms: Vec<i32>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub head_portraits: Vec<i32>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct GuildSnapshot {
    pub summary: GuildSummary,
    #[serde(default)]
    pub members: Vec<GuildMemberSummary>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub news: Vec<GuildNewsSummary>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct ArenaAreaRecord {
    #[serde(default)]
    pub area_id: i32,
    #[serde(default)]
    pub point: i32,
    #[serde(default)]
    pub select_environment: i32,
    #[serde(default)]
    pub character_list: Vec<i32>,
    #[serde(default)]
    pub head_fashion_ids: Vec<i32>,
    #[serde(default)]
    pub head_fashion_types: Vec<i32>,
    #[serde(default)]
    pub ability_list: Vec<i32>,
    #[serde(default)]
    pub partner_list: Vec<i32>,
    #[serde(default)]
    pub quality_list: Vec<i32>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct RelinkRankPlayerInfo {
    pub player_id: i64,
    #[serde(default)]
    pub peer_id: String,
    #[serde(default)]
    pub name: String,
    pub character_id: i32,
    #[serde(default)]
    pub style_type: i32,
    #[serde(default)]
    pub head_portrait_id: i32,
    #[serde(default)]
    pub head_frame_id: i32,
    #[serde(default)]
    pub team_id: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct RelinkFinalRankingRecord {
    pub challenge_rank_id: i32,
    pub finish_time: i32,
    #[serde(default)]
    pub member_key: String,
    #[serde(default)]
    pub players: Vec<RelinkRankPlayerInfo>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct RelinkRecruitListing {
    #[serde(default)]
    pub host_peer_id: String,
    pub room_id: String,
    pub world_id: i32,
    #[serde(default)]
    pub sub_mode: i32,
    #[serde(default)]
    pub preferred_levels: Vec<i32>,
    #[serde(default)]
    pub member_count: i32,
    #[serde(default)]
    pub max_members: i32,
    #[serde(default)]
    pub ability_limit: i32,
    #[serde(default)]
    pub need_match_teammate: bool,
    #[serde(default)]
    pub final_ranking_exact_match: bool,
    #[serde(default)]
    pub host_rank_id: i32,
    #[serde(default)]
    pub host_name: String,
    #[serde(default)]
    pub active: bool,
    #[serde(default)]
    pub updated_at: i64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct RelinkFightPeer {
    pub peer_id: String,
    pub ctrl_id: u8,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct LeaderboardSnapshotItem {
    pub from_peer: String,
    pub from_uid: u32,
    pub entry: ScoreEntry,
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
    pub arena_records: Vec<ArenaAreaRecord>,
    #[serde(default)]
    pub timestamp: i64,
    #[serde(default)]
    pub profile: Option<PeerProfile>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub relink_final_ranking: Option<RelinkFinalRankingRecord>,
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
    pub nameplate_id: i32,
    #[serde(default)]
    pub sign: String,
    #[serde(default)]
    pub likes: i32,
    #[serde(default)]
    pub guild_name: String,
}

impl PeerProfile {
    pub fn is_meaningful(&self) -> bool {
        !self.name.trim().is_empty() || self.level > 0
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct DlcRoomRecruitInfoWire {
    #[serde(default)]
    pub node_id: String,
    #[serde(default)]
    pub room_id: String,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub world: i32,
    #[serde(default)]
    pub level: i32,
    #[serde(default)]
    pub cur_num: i32,
    #[serde(default)]
    pub max_num: i32,
    #[serde(default)]
    pub ability_limit: i32,
    #[serde(default)]
    pub version: i32,
    #[serde(default)]
    pub sub_mode: i32,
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
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dlc_room_recruit_info: Option<DlcRoomRecruitInfoWire>,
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
    GuildApply {
        guild_key: String,
        profile: PeerProfile,
    },
    GuildApplyAck {
        guild_key: String,
        approved: bool,
        #[serde(default)]
        snapshot: Option<GuildSnapshot>,
    },
    GuildMemberLeave {
        guild_key: String,
    },
    GuildMemberKick {
        guild_key: String,
    },
    GuildInvite {
        summary: GuildSummary,
        inviter: PeerProfile,
    },
    GuildInviteAck {
        guild_key: String,
        accepted: bool,
        profile: PeerProfile,
    },
    GuildStateSync {
        snapshot: GuildSnapshot,
    },
    GetChannelHistory {
        channel: i32,
    },
    ChannelHistory {
        channel: i32,
        envelopes_hex: Vec<String>,
    },
    GetLeaderboardSnapshot,
    LeaderboardSnapshot {
        envelopes_hex: Vec<String>,
    },
    GetLeaderboardSnapshotPage {
        #[serde(default)]
        cursor: usize,
    },
    LeaderboardSnapshotPage {
        envelopes_hex: Vec<String>,
        #[serde(default)]
        next_cursor: Option<usize>,
    },
    GetProfileShowcase {
        section: String,
        #[serde(default)]
        character_id: i64,
    },
    ProfileShowcase {
        section: String,
        #[serde(default)]
        character_id: i64,
        code: i32,
        #[serde(default)]
        payload: Option<serde_json::Value>,
    },
    RelinkRoomJoin {
        room_id: String,
        profile: PeerProfile,
        #[serde(default)]
        payload: serde_json::Value,
    },
    RelinkRoomJoinAck {
        room_id: String,
        accepted: bool,
        #[serde(default)]
        code: i32,
        #[serde(default)]
        payload: serde_json::Value,
    },
    RelinkRoomLeave {
        room_id: String,
        #[serde(default)]
        reason: i32,
    },
    RelinkRoomKick {
        room_id: String,
        #[serde(default)]
        reason: i32,
    },
    RelinkRoomInvite {
        room_id: String,
        world_id: i32,
        sub_mode: i32,
        inviter: PeerProfile,
        #[serde(default)]
        payload: serde_json::Value,
    },
    RelinkRoomAction {
        room_id: String,
        action: String,
        #[serde(default)]
        payload: serde_json::Value,
    },
    RelinkRoomState {
        room_id: String,
        #[serde(default)]
        seq: u64,
        #[serde(default)]
        is_delta: bool,
        #[serde(default)]
        payload: serde_json::Value,
    },
    RelinkFightStart {
        room_id: String,
        fight_id: String,
        #[serde(default)]
        payload: serde_json::Value,
    },
    RelinkRoomPing {
        room_id: String,
    },
    Ack,
    RetryLater,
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
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        action_id: i32,
    },
    DormNote {
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        note: i32,
    },
    DormExit {
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
    },
    ProfileUpdate {
        profile: PeerProfile,
    },
    GuildAnnounce {
        summary: GuildSummary,
    },
    GuildStateSync {
        snapshot: GuildSnapshot,
    },
    GuildChat {
        guild_key: String,
        msg: ChatPayload,
        #[serde(default)]
        guild_rank_level: i32,
    },
    GuildMemberStats {
        guild_key: String,
        stats: GuildMemberStatsPayload,
    },
    GuildMemberLeft {
        guild_key: String,
    },
    GuildDisbanded {
        guild_key: String,
    },
    BigWorldSync {
        state: BigWorldPeerState,
    },
    BigWorldExit {
        level_id: i32,
    },
    BigWorldChat {
        level_id: i32,
        msg: ChatPayload,
    },
    BigWorldBehavior {
        level_id: i32,
        behavior: BigWorldBehaviorPayload,
    },
    RelinkRecruit {
        listing: RelinkRecruitListing,
    },
}

/// NDJSON commands sent by `AscNet.GameServer` to `ascnet-p2p` over loopback TCP.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum BridgeCommand {
    ReadInbound { after: u64 },
    AckInbound { ids: Vec<u64> },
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
    QueryLeaderboard {
        #[serde(default)]
        board: Option<String>,
        #[serde(default)]
        bracket: Option<i32>,
        #[serde(default)]
        sub_key: Option<i32>,
        #[serde(default)]
        include_self: bool,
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
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        #[serde(default)]
        bootstrap_peers: Vec<String>,
    },
    LeaveDorm {
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
    },
    PublishDormSync {
        state: DormPeerState,
    },
    PublishDormAction {
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        action_id: i32,
    },
    PublishDormNote {
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        note: i32,
    },
    PublishDormExit {
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
    },
    #[serde(rename = "join_bigworld", alias = "join_big_world")]
    JoinBigWorld {
        level_id: i32,
        #[serde(default)]
        bootstrap_peers: Vec<String>,
    },
    #[serde(rename = "leave_bigworld", alias = "leave_big_world")]
    LeaveBigWorld {
        level_id: i32,
    },
    #[serde(rename = "publish_bigworld_sync", alias = "publish_big_world_sync")]
    PublishBigWorldSync {
        state: BigWorldPeerState,
    },
    #[serde(rename = "publish_bigworld_exit", alias = "publish_big_world_exit")]
    PublishBigWorldExit {
        level_id: i32,
    },
    #[serde(rename = "publish_bigworld_chat", alias = "publish_big_world_chat")]
    PublishBigWorldChat {
        level_id: i32,
        msg: ChatPayload,
    },
    #[serde(rename = "publish_bigworld_behavior", alias = "publish_big_world_behavior")]
    PublishBigWorldBehavior {
        level_id: i32,
        behavior: BigWorldBehaviorPayload,
    },
    PublishGuildAnnounce {
        summary: GuildSummary,
    },
    JoinGuild {
        guild_key: String,
        #[serde(default)]
        bootstrap_peers: Vec<String>,
    },
    LeaveGuild {
        guild_key: String,
    },
    /// Never read from the wire: the part of `SendGuildLeave` that has to run before a following `LeaveGuild`.
    #[serde(skip)]
    AnnounceGuildLeave {
        guild_key: String,
    },
    PublishGuildState {
        snapshot: GuildSnapshot,
    },
    PublishGuildDisband {
        guild_key: String,
    },
    PublishGuildChat {
        guild_key: String,
        msg: ChatPayload,
        #[serde(default)]
        guild_rank_level: i32,
    },
    PublishGuildMemberStats {
        guild_key: String,
        stats: GuildMemberStatsPayload,
    },
    SendGuildApply {
        peer_id: String,
        guild_key: String,
    },
    SendGuildApplyAck {
        peer_id: String,
        guild_key: String,
        approved: bool,
        #[serde(default)]
        snapshot: Option<GuildSnapshot>,
    },
    SendGuildLeave {
        peer_id: String,
        guild_key: String,
    },
    SendGuildKick {
        peer_id: String,
        guild_key: String,
    },
    SendGuildInvite {
        peer_id: String,
        summary: GuildSummary,
        inviter: PeerProfile,
    },
    SendGuildInviteAck {
        peer_id: String,
        guild_key: String,
        accepted: bool,
        profile: PeerProfile,
    },
    GetProfileShowcase {
        request_id: String,
        peer_id: String,
        section: String,
        #[serde(default)]
        character_id: i64,
    },
    ReplyProfileShowcase {
        request_id: String,
        code: i32,
        #[serde(default)]
        payload_json: String,
    },
    JoinRelinkRecruit {
        #[serde(default)]
        bootstrap_peers: Vec<String>,
    },
    LeaveRelinkRecruit,
    PublishRelinkRecruit {
        listing: RelinkRecruitListing,
    },
    SendRelinkRoomJoin {
        peer_id: String,
        room_id: String,
        #[serde(default)]
        payload_json: String,
    },
    SendRelinkRoomJoinAck {
        peer_id: String,
        room_id: String,
        accepted: bool,
        #[serde(default)]
        code: i32,
        #[serde(default)]
        payload_json: String,
    },
    SendRelinkRoomLeave {
        peer_id: String,
        room_id: String,
        #[serde(default)]
        reason: i32,
    },
    SendRelinkRoomKick {
        peer_id: String,
        room_id: String,
        #[serde(default)]
        reason: i32,
    },
    SendRelinkRoomInvite {
        peer_id: String,
        room_id: String,
        world_id: i32,
        sub_mode: i32,
        #[serde(default)]
        payload_json: String,
    },
    SendRelinkRoomAction {
        peer_id: String,
        room_id: String,
        action: String,
        #[serde(default)]
        payload_json: String,
    },
    SendRelinkRoomState {
        peer_id: String,
        room_id: String,
        #[serde(default)]
        seq: u64,
        #[serde(default)]
        is_delta: bool,
        #[serde(default)]
        payload_json: String,
    },
    SendRelinkFightStart {
        peer_id: String,
        room_id: String,
        fight_id: String,
        #[serde(default)]
        payload_json: String,
    },
    WatchRelinkRoom {
        room_id: String,
        #[serde(default)]
        peers: Vec<String>,
    },
    UnwatchRelinkRoom {
        room_id: String,
    },
    JoinRelinkFight {
        fight_id: String,
        local_ctrl_id: u8,
        #[serde(default)]
        peers: Vec<RelinkFightPeer>,
    },
    LeaveRelinkFight {
        fight_id: String,
    },
    SendRelinkFightFrame {
        fight_id: String,
        from_ctrl_id: u8,
        to_ctrl_id: u8,
        packet_name: String,
        payload_b64: String,
    },
    Status {
        #[serde(default)]
        inbound_queue: bool,
    },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PeerSummary {
    pub peer_id: String,
    pub uid: u32,
    pub online: bool,
    #[serde(default)]
    pub profile: Option<PeerProfile>,
    #[serde(default)]
    pub updated_at: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct InboundDelivery {
    pub id: u64,
    pub received_at: i64,
    pub payload: BridgeEvent,
}

/// NDJSON events pushed by `ascnet-p2p` to `AscNet.GameServer` over loopback TCP.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "event", rename_all = "snake_case")]
pub enum BridgeEvent {
    InboundReady,
    InboundPending { deliveries: Vec<InboundDelivery> },
    Ready {
        node_id: String,
        synthetic_uid: u32,
        #[serde(default)]
        inbound_queue: bool,
    },
    WorldChat {
        channel: i32,
        from_peer: String,
        from_uid: u32,
        #[serde(default)]
        msg_id: String,
        msg: ChatPayload,
    },
    WorldChatHistory {
        channel: i32,
        messages: Vec<WorldChatHistoryItem>,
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
        #[serde(default)]
        historical: bool,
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
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        action_id: i32,
    },
    DormNote {
        from_peer: String,
        from_uid: u32,
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
        note: i32,
    },
    DormExit {
        from_peer: String,
        from_uid: u32,
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
    },
    DormNeighborUp {
        #[serde(default)]
        guild_key: String,
        theme_id: i32,
        channel_id: i32,
    },
    #[serde(rename = "bigworld_sync")]
    BigWorldSync {
        from_peer: String,
        from_uid: u32,
        state: BigWorldPeerState,
    },
    #[serde(rename = "bigworld_exit")]
    BigWorldExit {
        from_peer: String,
        from_uid: u32,
        level_id: i32,
    },
    #[serde(rename = "bigworld_chat")]
    BigWorldChat {
        level_id: i32,
        from_peer: String,
        from_uid: u32,
        msg: ChatPayload,
    },
    #[serde(rename = "bigworld_behavior")]
    BigWorldBehavior {
        level_id: i32,
        from_peer: String,
        from_uid: u32,
        behavior: BigWorldBehaviorPayload,
    },
    GuildAnnounce {
        from_peer: String,
        summary: GuildSummary,
    },
    GuildApply {
        from_peer: String,
        from_uid: u32,
        guild_key: String,
        profile: PeerProfile,
    },
    GuildApplyAck {
        from_peer: String,
        guild_key: String,
        approved: bool,
        snapshot: Option<GuildSnapshot>,
    },
    GuildInvite {
        from_peer: String,
        from_uid: u32,
        summary: GuildSummary,
        inviter: PeerProfile,
    },
    GuildInviteAck {
        from_peer: String,
        from_uid: u32,
        guild_key: String,
        accepted: bool,
        profile: PeerProfile,
    },
    GuildStateSync {
        from_peer: String,
        snapshot: GuildSnapshot,
    },
    GuildChat {
        guild_key: String,
        from_peer: String,
        from_uid: u32,
        msg: ChatPayload,
        guild_rank_level: i32,
    },
    GuildMemberStats {
        guild_key: String,
        from_peer: String,
        from_uid: u32,
        stats: GuildMemberStatsPayload,
    },
    GuildMemberLeft {
        from_peer: String,
        from_uid: u32,
        guild_key: String,
    },
    GuildMemberKicked {
        from_peer: String,
        guild_key: String,
    },
    GuildDisbanded {
        from_peer: String,
        guild_key: String,
    },
    ProfileShowcaseRequest {
        request_id: String,
        from_peer: String,
        from_uid: u32,
        section: String,
        #[serde(default)]
        character_id: i64,
    },
    ProfileShowcaseResponse {
        request_id: String,
        from_peer: String,
        from_uid: u32,
        section: String,
        #[serde(default)]
        character_id: i64,
        code: i32,
        #[serde(default)]
        payload_json: String,
    },
    LeaderboardSnapshot {
        entries: Vec<LeaderboardSnapshotItem>,
    },
    RelinkRecruit {
        from_peer: String,
        from_uid: u32,
        listing: RelinkRecruitListing,
    },
    RelinkRoomJoin {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        profile: PeerProfile,
        #[serde(default)]
        payload_json: String,
    },
    RelinkRoomJoinAck {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        accepted: bool,
        code: i32,
        #[serde(default)]
        payload_json: String,
    },
    RelinkRoomLeave {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        reason: i32,
    },
    RelinkRoomKick {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        reason: i32,
    },
    RelinkRoomInvite {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        world_id: i32,
        sub_mode: i32,
        inviter: PeerProfile,
        #[serde(default)]
        payload_json: String,
    },
    RelinkRoomAction {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        action: String,
        #[serde(default)]
        payload_json: String,
    },
    RelinkRoomState {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        seq: u64,
        is_delta: bool,
        #[serde(default)]
        payload_json: String,
    },
    RelinkFightStart {
        from_peer: String,
        from_uid: u32,
        room_id: String,
        fight_id: String,
        #[serde(default)]
        payload_json: String,
    },
    RelinkRoomPeerDisconnected {
        room_id: String,
        peer_id: String,
        uid: u32,
        reason: String,
    },
    PeerDisconnected {
        peer_id: String,
        uid: u32,
        reason: String,
    },
    RelinkFightFrame {
        fight_id: String,
        from_peer: String,
        from_uid: u32,
        seq: u64,
        from_ctrl_id: u8,
        to_ctrl_id: u8,
        packet_name: String,
        payload_b64: String,
    },
    RelinkFightPeerLeft {
        fight_id: String,
        peer_id: String,
        uid: u32,
        ctrl_id: u8,
        reason: String,
    },
    Status {
        node_id: String,
        synthetic_uid: u32,
        /// Whether this node has reached the network (a home relay); the Android launcher shows it.
        #[serde(default)]
        network: bool,
        channels: Vec<i32>,
        peers: Vec<PeerSummary>,
    },
    Error {
        message: String,
    },
    #[serde(skip)]
    RetryableSend { message: String },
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

    #[test]
    fn synthetic_guild_id_is_deterministic_and_eight_digits() {
        let key = SecretKey::from_bytes(&[9u8; 32]);
        let id = key.public();
        let gid1 = synthetic_guild_id(&id, 10_000_001);
        let gid2 = synthetic_guild_id(&id, 10_000_001);
        let gid3 = synthetic_guild_id(&id, 10_000_002);
        assert_eq!(gid1, gid2);
        assert_ne!(gid1, gid3);
        assert!((50_000_000..=99_999_999).contains(&gid1));
        assert!((50_000_000..=99_999_999).contains(&gid3));
    }

    #[test]
    fn guild_dorm_topics_isolate_by_guild_key() {
        assert_ne!(
            guild_dorm_topic("peerA:10000001", 1, 1),
            guild_dorm_topic("peerB:10000001", 1, 1)
        );
        assert_ne!(
            guild_dorm_topic("peerA:10000001", 1, 1),
            guild_dorm_topic("", 1, 1)
        );
    }

    #[test]
    fn bigworld_hub_topics_and_allowlist() {
        assert!(is_public_bigworld_hub(4001));
        assert!(is_public_bigworld_hub(5001));
        assert!(is_public_bigworld_hub(6001));
        assert!(!is_public_bigworld_hub(4003));
        assert!(!is_public_bigworld_hub(4004));
        assert_ne!(bigworld_hub_topic(4001), bigworld_hub_topic(5001));
        assert_ne!(bigworld_hub_topic(5001), bigworld_hub_topic(6001));
    }

    #[test]
    fn bigworld_bridge_json_names_match_gameserver() {
        let join: BridgeCommand = serde_json::from_str(r#"{"op":"join_bigworld","level_id":4001}"#).unwrap();
        assert!(matches!(join, BridgeCommand::JoinBigWorld { level_id: 4001, .. }));
        let leave: BridgeCommand = serde_json::from_str(r#"{"op":"leave_bigworld","level_id":4001}"#).unwrap();
        assert!(matches!(leave, BridgeCommand::LeaveBigWorld { level_id: 4001 }));
        let exit: BridgeCommand = serde_json::from_str(r#"{"op":"publish_bigworld_exit","level_id":4001}"#).unwrap();
        assert!(matches!(exit, BridgeCommand::PublishBigWorldExit { level_id: 4001 }));
        let sync: BridgeCommand = serde_json::from_str(
            r#"{"op":"publish_bigworld_sync","state":{"level_id":4001,"npc_id":3004,"x":1.0,"y":2.0,"z":3.0,"qx":0.0,"qy":0.0,"qz":0.0,"qw":1.0}}"#,
        )
        .unwrap();
        assert!(matches!(sync, BridgeCommand::PublishBigWorldSync { .. }));
        let chat_json = serde_json::json!({
            "op": "publish_bigworld_chat",
            "level_id": 4001,
            "msg": ChatPayload::default(),
        });
        let chat: BridgeCommand = serde_json::from_value(chat_json).unwrap();
        assert!(matches!(chat, BridgeCommand::PublishBigWorldChat { level_id: 4001, .. }));
        let beh: BridgeCommand = serde_json::from_str(
            r#"{"op":"publish_bigworld_behavior","level_id":4001,"behavior":{"behavior_type":36,"float3":[[1.0,2.0,3.0],[0.0,90.0,0.0]]}}"#,
        )
        .unwrap();
        assert!(matches!(beh, BridgeCommand::PublishBigWorldBehavior { level_id: 4001, .. }));

        let ev_sync = serde_json::to_string(&BridgeEvent::BigWorldSync {
            from_peer: "p".into(),
            from_uid: 1300000001,
            state: BigWorldPeerState::default(),
        }).unwrap();
        assert!(ev_sync.contains(r#""event":"bigworld_sync""#));
        let ev_exit = serde_json::to_string(&BridgeEvent::BigWorldExit {
            from_peer: "p".into(),
            from_uid: 1300000001,
            level_id: 4001,
        }).unwrap();
        assert!(ev_exit.contains(r#""event":"bigworld_exit""#));
        let ev_chat = serde_json::to_string(&BridgeEvent::BigWorldChat {
            level_id: 4001,
            from_peer: "p".into(),
            from_uid: 1300000001,
            msg: ChatPayload::default(),
        }).unwrap();
        assert!(ev_chat.contains(r#""event":"bigworld_chat""#));
        let ev_beh = serde_json::to_string(&BridgeEvent::BigWorldBehavior {
            level_id: 4001,
            from_peer: "p".into(),
            from_uid: 1300000001,
            behavior: BigWorldBehaviorPayload {
                behavior_type: 37,
                ..Default::default()
            },
        }).unwrap();
        assert!(ev_beh.contains(r#""event":"bigworld_behavior""#));
    }

    #[test]
    fn relink_bridge_json_names_match_contract() {
        let q: BridgeCommand = serde_json::from_str(
            r#"{"op":"query_leaderboard","board":"relink_final_ranking","bracket":1,"sub_key":1001}"#,
        )
        .unwrap();
        assert!(matches!(q, BridgeCommand::QueryLeaderboard { include_self: false, .. }));

        let join_recruit: BridgeCommand =
            serde_json::from_str(r#"{"op":"join_relink_recruit"}"#).unwrap();
        assert!(matches!(join_recruit, BridgeCommand::JoinRelinkRecruit { .. }));

        let room_join: BridgeCommand = serde_json::from_str(
            r#"{"op":"send_relink_room_join","peer_id":"aa","room_id":"r1","payload_json":"{}"}"#,
        )
        .unwrap();
        assert!(matches!(room_join, BridgeCommand::SendRelinkRoomJoin { .. }));

        let room_ack: BridgeCommand = serde_json::from_str(
            r#"{"op":"send_relink_room_join_ack","peer_id":"aa","room_id":"r1","accepted":true,"code":0,"payload_json":"{}"}"#,
        )
        .unwrap();
        assert!(matches!(room_ack, BridgeCommand::SendRelinkRoomJoinAck { accepted: true, .. }));

        let fight_start: BridgeCommand = serde_json::from_str(
            r#"{"op":"send_relink_fight_start","peer_id":"aa","room_id":"r1","fight_id":"f1","payload_json":"{}"}"#,
        )
        .unwrap();
        assert!(matches!(fight_start, BridgeCommand::SendRelinkFightStart { .. }));

        let join_fight: BridgeCommand = serde_json::from_str(
            r#"{"op":"join_relink_fight","fight_id":"f1","local_ctrl_id":1,"peers":[{"peer_id":"bb","ctrl_id":2}]}"#,
        )
        .unwrap();
        assert!(matches!(join_fight, BridgeCommand::JoinRelinkFight { local_ctrl_id: 1, .. }));

        let send_frame: BridgeCommand = serde_json::from_str(
            r#"{"op":"send_relink_fight_frame","fight_id":"f1","from_ctrl_id":1,"to_ctrl_id":0,"packet_name":"XRpcActorReplicate","payload_b64":"AQID"}"#,
        )
        .unwrap();
        assert!(matches!(send_frame, BridgeCommand::SendRelinkFightFrame { to_ctrl_id: 0, .. }));

        // ChatPayload round-trips dlc_room_recruit_info and stays compatible with legacy JSON lacking it.
        let recruit_cmd: BridgeCommand = serde_json::from_str(
            r#"{"op":"publish_chat","channel":8,"msg":{"msg_type":9,"content":"Join my team!","nick_name":"Host","dlc_room_recruit_info":{"node_id":"aa","room_id":"r1","title":"Join my team!","world":902,"level":9002,"cur_num":1,"max_num":3,"ability_limit":0,"version":2,"sub_mode":0}}}"#,
        )
        .unwrap();
        let BridgeCommand::PublishChat { channel, msg } = recruit_cmd else {
            panic!("expected PublishChat");
        };
        assert_eq!(channel, 8);
        assert_eq!(msg.msg_type, 9);
        let info = msg.dlc_room_recruit_info.as_ref().expect("dlc_room_recruit_info");
        assert_eq!(info.room_id, "r1");
        assert_eq!(info.world, 902);
        assert_eq!(info.level, 9002);
        let reencoded = serde_json::to_string(&msg).unwrap();
        assert!(reencoded.contains(r#""dlc_room_recruit_info""#));

        let legacy: ChatPayload =
            serde_json::from_str(r#"{"msg_type":1,"content":"hi","nick_name":"Old"}"#).unwrap();
        assert!(legacy.dlc_room_recruit_info.is_none());
        assert!(!serde_json::to_string(&legacy).unwrap().contains("dlc_room_recruit_info"));

        let ev_frame = serde_json::to_string(&BridgeEvent::RelinkFightFrame {
            fight_id: "f1".into(),
            from_peer: "aa".into(),
            from_uid: 1_200_000_001,
            seq: 7,
            from_ctrl_id: 1,
            to_ctrl_id: 2,
            packet_name: "XRpcMagic".into(),
            payload_b64: "AQID".into(),
        })
        .unwrap();
        assert!(ev_frame.contains(r#""event":"relink_fight_frame""#));

        // Legacy ScoreEntry without relink_final_ranking must not emit the optional field.
        let legacy_score = ScoreEntry {
            board: "warzone".into(),
            bracket: 15,
            sub_key: 100,
            score: 12345,
            ..Default::default()
        };
        let legacy_json = serde_json::to_string(&legacy_score).unwrap();
        assert!(!legacy_json.contains("relink_final_ranking"));
    }

    #[test]
    fn guild_sync_and_stats_bridge_json_roundtrip_and_compat() {
        // Legacy GuildSnapshot JSON lacking news, stats, and dorm theme must deserialize cleanly.
        let legacy_snap: GuildSnapshot = serde_json::from_str(
            r#"{"summary":{"guild_key":"aa:10000000","host_peer_id":"aa","guild_id":70000001,"source_guild_id":10000000,"name":"Legacy","active":true},"members":[{"peer_id":"aa","uid":1300000001,"rank":1,"profile":{"name":"Leader","level":100}}]}"#,
        )
        .unwrap();
        assert!(legacy_snap.news.is_empty());
        assert_eq!(legacy_snap.summary.dorm_theme_id, 0);
        assert_eq!(legacy_snap.members[0].contribute_act, 0);
        let compact = serde_json::to_string(&legacy_snap).unwrap();
        assert!(!compact.contains("contribute_act"));
        assert!(!compact.contains("dorm_theme_id"));
        assert!(!compact.contains("\"news\""));

        // PublishGuildMemberStats command & new bridge events match C# P2PBridge contract.
        let cmd: BridgeCommand = serde_json::from_str(
            r#"{"op":"publish_guild_member_stats","guild_key":"aa:10000000","stats":{"contribute_in_7_days":200,"contribute_act":150,"contribute_history":500,"popularity":10,"last_login_time":1700000000,"online_flag":1}}"#,
        )
        .unwrap();
        let BridgeCommand::PublishGuildMemberStats { guild_key, stats } = cmd else {
            panic!("expected PublishGuildMemberStats");
        };
        assert_eq!(guild_key, "aa:10000000");
        assert_eq!(stats.contribute_act, 150);

        let ev_ready = serde_json::to_string(&BridgeEvent::InboundReady).unwrap();
        assert!(ev_ready.contains(r#""event":"inbound_ready""#));
        let ev_neighbor = serde_json::to_string(&BridgeEvent::DormNeighborUp {
            guild_key: "aa:10000000".into(),
            theme_id: 2,
            channel_id: 1,
        })
        .unwrap();
        assert!(ev_neighbor.contains(r#""event":"dorm_neighbor_up""#));
        let ev_stats = serde_json::to_string(&BridgeEvent::GuildMemberStats {
            guild_key: "aa:10000000".into(),
            from_peer: "bb".into(),
            from_uid: 1_300_000_002,
            stats,
        })
        .unwrap();
        assert!(ev_stats.contains(r#""event":"guild_member_stats""#));
    }
}
