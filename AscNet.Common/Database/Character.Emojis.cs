using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.chat;
using MongoDB.Bson.Serialization.Attributes;

namespace AscNet.Common.Database;

public sealed class OwnedChatEmoji
{
    public int Id { get; set; }
    public long EndTime { get; set; }
}

public sealed class ChatEmojiRewardOutcome
{
    public int Id { get; set; }
    public long EndTime { get; set; }
    public int ConvertItemId { get; set; }
    public int ConvertItemCount { get; set; }
}

public partial class Inventory
{
    [BsonElement("chat_emoji_reward_plans")]
    public Dictionary<string, List<ChatEmojiRewardOutcome>> ChatEmojiRewardPlans { get; set; } = [];
}

public partial class Character
{
    private static IReadOnlyDictionary<int, EmojiTable> EmojiCatalog =>
        TableReaderV2.GetOrBuildIndex<EmojiTable, int>("Id", row => row.Id);

    [BsonElement("chat_emojis")]
    public List<OwnedChatEmoji> ChatEmojis { get; set; } = [];

    public static EmojiTable? GetChatEmojiConfig(int id) => EmojiCatalog.GetValueOrDefault(id);

    public bool CanUseChatEmoji(int id, long now)
    {
        EmojiTable? row = GetChatEmojiConfig(id);
        if (row is null) return false;
        // Preserve the existing permanent-cosmetic availability policy, not timed ownership.
        if (Convert.ToInt32(row.IsFree) == 1 || row.TimeLimitType == 1) return true;
        return ChatEmojis.Any(emoji => emoji.Id == id && emoji.EndTime > now);
    }

    public List<NotifyChatLoginData.NotifyChatLoginDataUnlockEmoji> GetUnlockedEmojis(long now) =>
        EmojiCatalog.Values.Where(row => CanUseChatEmoji(row.Id, now)).Select(row =>
        {
            int endTime = 0;
            if (Convert.ToInt32(row.IsFree) != 1 && row.TimeLimitType != 1)
            {
                long maxEnd = ChatEmojis.Where(emoji => emoji.Id == row.Id && emoji.EndTime > now)
                    .Select(emoji => emoji.EndTime)
                    .DefaultIfEmpty(0)
                    .Max();
                endTime = (int)Math.Clamp(maxEnd, 0, int.MaxValue);
            }
            return new NotifyChatLoginData.NotifyChatLoginDataUnlockEmoji
            {
                Id = checked((uint)row.Id),
                EndTime = endTime
            };
        }).ToList();
}
