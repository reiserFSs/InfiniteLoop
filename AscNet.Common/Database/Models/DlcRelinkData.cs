using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Driver;

namespace AscNet.Common.Database;

public partial class Player
{
    [BsonElement("dlc_relink")]
    public PlayerDlcRelinkState DlcRelink { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class PlayerDlcRelinkState
{
    [BsonElement("activity_id")]
    public int ActivityId { get; set; }

    [BsonElement("fight_character_id")]
    public int FightCharacterId { get; set; }

    [BsonElement("finished_tutorial")]
    public bool FinishedTutorial { get; set; }

    [BsonElement("next_equip_uid")]
    public long NextEquipUid { get; set; } = 1;

    [BsonElement("characters")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkCharacterRecord> Characters { get; set; } = new();

    [BsonElement("equips")]
    public List<DlcRelinkEquipRecord> Equips { get; set; } = new();

    [BsonElement("equips_mark_settings")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkEquipMarkSettingRecord> EquipsMarkSettings { get; set; } = new();

    [BsonElement("levels")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkLevelRecord> Levels { get; set; } = new();

    [BsonElement("emoji_wheel_ids")]
    public List<int> EmojiWheelIds { get; set; } = new();

    [BsonElement("equip_presets")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkEquipPresetRecord> EquipPresets { get; set; } = new();

    [BsonElement("casual_drop_up_times_used")]
    public int CasualDropUpTimesUsed { get; set; }

    [BsonElement("rank_drop_up_times_used")]
    public int RankDropUpTimesUsed { get; set; }

    [BsonElement("drop_up_reset_week")]
    public long DropUpResetWeek { get; set; } = -1;

    [BsonElement("daily_reset_day")]
    public long DailyResetDay { get; set; } = -1;

    [BsonElement("relink_items")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, int> RelinkItems { get; set; } = new();

    [BsonElement("final_ranking_id")]
    public int FinalRankingId { get; set; }

    [BsonElement("final_ranking_history_max_rank_id")]
    public int FinalRankingHistoryMaxRankId { get; set; }

    [BsonElement("final_ranking_score")]
    public int FinalRankingScore { get; set; }

    [BsonElement("final_ranking_protect_num")]
    public int FinalRankingProtectNum { get; set; }

    [BsonElement("final_ranking_top_teams")]
    public List<DlcRelinkRankTeamRecord> FinalRankingTopTeams { get; set; } = new();

    [BsonElement("pending_single_fight")]
    public DlcRelinkPendingSingleFightRecord? PendingSingleFight { get; set; }
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkCharacterRecord
{
    [BsonElement("character_id")]
    public int CharacterId { get; set; }

    [BsonElement("style_type")]
    public int StyleType { get; set; } = 1;

    [BsonElement("level")]
    public int Level { get; set; } = 1;

    [BsonElement("exp")]
    public long Exp { get; set; }

    [BsonElement("total_talent_point")]
    public int TotalTalentPoint { get; set; }

    [BsonElement("style_pass_infos")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkCharacterStylePassRecord> StylePassInfos { get; set; } = new();

    [BsonElement("equip")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, long> Equip { get; set; } = new();

    [BsonElement("talent_trees")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkTalentTreeRecord> TalentTrees { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkCharacterStylePassRecord
{
    [BsonElement("style_type")]
    public int StyleType { get; set; }

    [BsonElement("level_pass_counts")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, int> LevelPassCounts { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkTalentTreeRecord
{
    [BsonElement("tree_id")]
    public int TreeId { get; set; }

    [BsonElement("used_talent_points")]
    public int UsedTalentPoints { get; set; }

    [BsonElement("talents")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkTalentRecord> Talents { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkTalentRecord
{
    [BsonElement("talent_id")]
    public int TalentId { get; set; }

    [BsonElement("level")]
    public int Level { get; set; }

    [BsonElement("state")]
    public int State { get; set; }

    [BsonElement("used_points")]
    public int UsedPoints { get; set; }

    [BsonElement("paid_cost_bitmap")]
    public byte[]? PaidCostBitmap { get; set; }
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkEquipRecord
{
    [BsonElement("uid")]
    public long Uid { get; set; }

    [BsonElement("is_locked")]
    public bool IsLocked { get; set; }

    [BsonElement("is_discarded")]
    public bool IsDiscarded { get; set; }

    [BsonElement("template_id")]
    public int TemplateId { get; set; }

    [BsonElement("equip_ability")]
    public int EquipAbility { get; set; }

    [BsonElement("main_factors")]
    public List<DlcRelinkEquipAttributeRecord> MainFactors { get; set; } = new();

    [BsonElement("attribute_slots")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, DlcRelinkEquipAttributeSlotRecord> AttributeSlots { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkEquipAttributeRecord
{
    [BsonElement("factor_id")]
    public int FactorId { get; set; }

    [BsonElement("level")]
    public int Level { get; set; }

    [BsonElement("equip_template")]
    public int EquipTemplate { get; set; }

    [BsonElement("is_active")]
    public bool IsActive { get; set; } = true;

    [BsonElement("second_factors")]
    public List<DlcRelinkEquipAttributeRecord> SecondFactors { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkEquipAttributeSlotRecord
{
    [BsonElement("attributes")]
    public List<DlcRelinkEquipAttributeRecord> Attributes { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkLevelRecord
{
    [BsonElement("level")]
    public int Level { get; set; }

    [BsonElement("first_pass")]
    public bool FirstPass { get; set; }

    [BsonElement("score")]
    public int Score { get; set; }

    [BsonElement("good_finish_time")]
    public int GoodFinishTime { get; set; }

    [BsonElement("pass_count")]
    public int PassCount { get; set; }

    [BsonElement("fight_times")]
    public int FightTimes { get; set; }
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkEquipPresetRecord
{
    [BsonElement("slot_to_equip_uid")]
    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)]
    public Dictionary<int, long> Slot2EquipUid { get; set; } = new();

    [BsonElement("name")]
    public string Name { get; set; } = string.Empty;
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkEquipMarkSettingRecord
{
    [BsonElement("equip_types")]
    public int EquipTypes { get; set; }

    [BsonElement("quality_types")]
    public int QualityTypes { get; set; }

    [BsonElement("factor_ids")]
    public List<int> FactorIds { get; set; } = new();
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkRankPlayerRecord
{
    [BsonElement("player_id")]
    public long PlayerId { get; set; }

    [BsonElement("name")]
    public string Name { get; set; } = string.Empty;

    [BsonElement("character_id")]
    public int CharacterId { get; set; }

    [BsonElement("style_type")]
    public int StyleType { get; set; }

    [BsonElement("head_portrait_id")]
    public int HeadPortraitId { get; set; }

    [BsonElement("head_frame_id")]
    public int HeadFrameId { get; set; }

    [BsonElement("team_id")]
    public int TeamId { get; set; }
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkRankTeamRecord
{
    [BsonElement("member_key")]
    public string MemberKey { get; set; } = string.Empty;

    [BsonElement("score")]
    public long Score { get; set; }

    [BsonElement("player_infos")]
    public List<DlcRelinkRankPlayerRecord> PlayerInfos { get; set; } = new();

    [BsonElement("challenge_rank_id")]
    public int ChallengeRankId { get; set; }

    [BsonElement("finish_time")]
    public int FinishTime { get; set; }

    [BsonElement("record_time")]
    public long RecordTime { get; set; }
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkPendingSingleFightRecord
{
    [BsonElement("world_id")]
    public int WorldId { get; set; }

    [BsonElement("level_id")]
    public int LevelId { get; set; }

    [BsonElement("character_id")]
    public int CharacterId { get; set; }

    [BsonElement("style_type")]
    public int StyleType { get; set; }

    [BsonElement("room_id")]
    public string RoomId { get; set; } = string.Empty;

    [BsonElement("fight_uid")]
    public string FightUid { get; set; } = string.Empty;

    [BsonElement("seed")]
    public int Seed { get; set; }

    [BsonElement("started_at")]
    public long StartedAt { get; set; }
}

[BsonIgnoreExtraElements]
public sealed class DlcRelinkFinalRankingEntry
{
    public static IMongoCollection<DlcRelinkFinalRankingEntry> Collection =>
        Common.db.GetCollection<DlcRelinkFinalRankingEntry>("dlc_relink_final_ranking_entries");

    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("activity_id")]
    [BsonRequired]
    public int ActivityId { get; set; }

    [BsonElement("member_key")]
    [BsonRequired]
    public string MemberKey { get; set; } = string.Empty;

    [BsonElement("player_ids")]
    public List<long> PlayerIds { get; set; } = new();

    [BsonElement("score")]
    [BsonRequired]
    public long Score { get; set; }

    [BsonElement("challenge_rank_id")]
    [BsonRequired]
    public int ChallengeRankId { get; set; }

    [BsonElement("finish_time")]
    [BsonRequired]
    public int FinishTime { get; set; }

    [BsonElement("record_time")]
    [BsonRequired]
    public long RecordTime { get; set; }

    [BsonElement("player_infos")]
    public List<DlcRelinkRankPlayerRecord> PlayerInfos { get; set; } = new();

    public static string BuildId(int activityId, string memberKey) => $"{activityId}:{memberKey}";
}
