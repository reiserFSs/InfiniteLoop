using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.Table.V2.share.photomode;

namespace AscNet.GameServer.Handlers;

internal static class MainUiSkinModule
{
    private const int MainUiSkinTemplateNotFound = 40001031;
    private const int MainUiSkinNotUnlock = 40001032;

    private static readonly Lazy<Dictionary<int, MainUiSkinTable>> SkinsById = new(() =>
        TableReaderV2.Parse<MainUiSkinTable>().ToDictionary(row => row.Id));

    private static readonly Lazy<int[]> FreeSkinIds = new(() =>
        TableReaderV2.Parse<MainUiSkinTable>()
            .Where(row => row.Id > 0 && row.IsFree == 1)
            .Select(row => row.Id)
            .Distinct()
            .OrderBy(id => id)
            .ToArray());

    private static readonly Lazy<int> DefaultSkinIdCache = new(() =>
        TableReaderV2.Parse<MainUiSkinTable>()
            .FirstOrDefault(row => row.Id > 0 && row.IsMainScene == 1)?.Id
        ?? FreeSkinIds.Value.FirstOrDefault(35000001));

    private static readonly Lazy<Dictionary<int, int>> BackgroundToSkinId = new(() =>
    {
        Dictionary<int, int> map = [];
        foreach (BackgroundTable bg in TableReaderV2.Parse<BackgroundTable>())
        {
            if (bg.Id > 0 && bg.LinkMainUiSkin > 0 && SkinsById.Value.ContainsKey(bg.LinkMainUiSkin))
                map[bg.Id] = bg.LinkMainUiSkin;
        }
        foreach (MainUiSkinTable skin in SkinsById.Value.Values)
        {
            if (skin.Id > 0 && skin.LinkBackground > 0)
                map.TryAdd(skin.LinkBackground, skin.Id);
        }
        return map;
    });

    internal static int DefaultSkinId => DefaultSkinIdCache.Value;

    internal static bool SkinExists(int skinId) => skinId > 0 && SkinsById.Value.ContainsKey(skinId);

    /// <summary>
    /// Idempotently backfills owned MainUiSkin IDs from already-owned backgrounds via Background.LinkMainUiSkin
    /// (client XMainUiSkinAgency B4 migration boundary). Returns true if persisted player state changed.
    /// </summary>
    internal static bool BackfillFromOwnedBackgrounds(Player player, bool persist = true)
    {
        player.OwnedMainUiSkinIds ??= [];
        HashSet<int> owned = new(player.OwnedMainUiSkinIds);
        HashSet<int> free = new(FreeSkinIds.Value);
        bool changed = false;

        foreach (int backgroundId in AccountModule.BuildHaveBackgroundIds(player))
        {
            if (BackgroundToSkinId.Value.TryGetValue(backgroundId, out int skinId)
                && !free.Contains(skinId)
                && owned.Add(skinId))
            {
                player.OwnedMainUiSkinIds.Add(skinId);
                changed = true;
            }
        }

        if (changed)
            player.OwnedMainUiSkinIds.Sort();

        int resolvedUse = ResolveUseMainUiSkinId(player);
        if (player.UseMainUiSkinId != resolvedUse)
        {
            player.UseMainUiSkinId = resolvedUse;
            changed = true;
        }

        if (changed && persist && Player.collection is not null)
            player.Save();

        return changed;
    }

    internal static List<int> BuildHaveMainUiSkinIds(Player player)
    {
        int[] freeIds = FreeSkinIds.Value;
        HashSet<int> skinIds = new(freeIds);
        if (player.OwnedMainUiSkinIds is not null)
        {
            foreach (int id in player.OwnedMainUiSkinIds)
            {
                if (SkinExists(id))
                    skinIds.Add(id);
            }
        }

        int useId = player.UseMainUiSkinId;
        if (SkinExists(useId) && (Array.BinarySearch(freeIds, useId) >= 0 || player.OwnedMainUiSkinIds?.Contains(useId) == true))
            skinIds.Add(useId);

        List<int> sorted = new(skinIds);
        sorted.Sort();
        return sorted;
    }

    internal static int ResolveUseMainUiSkinId(Player player)
    {
        int current = player.UseMainUiSkinId;
        if (current > 0 && BuildHaveMainUiSkinIds(player).Contains(current))
            return current;
        return DefaultSkinId;
    }

    [RequestPacketHandler("ChangeMainUiSkinRequest")]
    public static void ChangeMainUiSkinRequestHandler(Session session, Packet.Request packet)
    {
        ChangeMainUiSkinRequest request = packet.Deserialize<ChangeMainUiSkinRequest>();
        ChangeMainUiSkinResponse response = new();
        lock (session.player)
        {
            if (!SkinExists(request.MainUiSkinId))
            {
                response.Code = MainUiSkinTemplateNotFound;
            }
            else if (!BuildHaveMainUiSkinIds(session.player).Contains(request.MainUiSkinId))
            {
                response.Code = MainUiSkinNotUnlock;
            }
            else if (session.player.UseMainUiSkinId != request.MainUiSkinId)
            {
                int previous = session.player.UseMainUiSkinId;
                session.player.UseMainUiSkinId = request.MainUiSkinId;
                try
                {
                    session.player.SaveChecked();
                }
                catch
                {
                    session.player.UseMainUiSkinId = previous;
                    throw;
                }
            }
        }

        session.SendResponse(response, packet.Id);
    }
}
